using System.Globalization;
using System.IO;
using System.Text.Json;
using Denon.App.PluginSdk;

namespace Denon.Plugin.Shared.Sessions;

/// <summary>One event that closes something open: its name, payload and the time it happened.</summary>
internal sealed record WatchSessionEnd(string Event, Dictionary<string, object?> Data, DateTimeOffset EndedUtc);

/// <summary>
/// Keeps a plugin's open sessions on disk, so a crash does not lose them, the way the app keeps its own
/// (<c>open-sessions.json</c> in the event log folder):
/// - <see cref="Tick"/> (every few seconds) saves the events that would close what is open now, once a minute and at
///   the next tick after a session started or ended (so a session that ended is not closed again from an older file).
/// - A clean stop ends every session and then calls <see cref="Clear"/>: the file is gone.
/// - So a file at the next start means the plugin did not stop cleanly (the app crashed or was killed).
///   <see cref="CloseLeftOpen"/> writes its events, each at the time the plugin last saw it open, with
///   <c>reason: "app_crashed"</c> (a deferred end keeps its own time and reason), and deletes the file.
/// - While event logging is off, nothing is saved and the file is deleted: no viewing activity stays on disk.
/// </summary>
internal sealed class WatchSessionCheckpoint
{
    public const string FileName = "open-sessions.json";

    public const string CrashReason = "app_crashed";

    public static readonly TimeSpan SaveInterval = TimeSpan.FromMinutes(1);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly object _gate = new();
    private readonly string _path;
    private readonly WatchSessionLog _log;
    private readonly Func<bool> _isLoggingEnabled;
    private DateTimeOffset _lastSaveUtc = DateTimeOffset.MinValue;
    private int _savedVersion = -1;
    private bool _stopped;

    /// <param name="directory">The plugin's data folder.</param>
    /// <param name="log">The plugin's session log.</param>
    /// <param name="isLoggingEnabled">False while event logging is off (the host's <c>Events.IsEnabled</c>).</param>
    public WatchSessionCheckpoint(string directory, WatchSessionLog log, Func<bool> isLoggingEnabled)
    {
        _path = Path.Combine(directory, FileName);
        _log = log;
        _isLoggingEnabled = isLoggingEnabled;
    }

    public string FilePath => _path;

    /// <summary>
    /// At start: writes the ends that the last run left open (it did not stop cleanly) through
    /// <paramref name="record"/> (event, payload, when it happened) and deletes the file. Saving starts again.
    /// </summary>
    /// <returns>The time the last run was last seen and the number of events written; null when it stopped cleanly.</returns>
    public (DateTimeOffset LastSeenUtc, int Count)? CloseLeftOpen(Action<string, Dictionary<string, object?>, DateTimeOffset> record)
    {
        lock (_gate)
        {
            _stopped = false;
            _savedVersion = -1;
            _lastSaveUtc = DateTimeOffset.MinValue;
            CheckpointFile? left;
            try
            {
                if (!File.Exists(_path))
                {
                    return null;
                }

                left = JsonSerializer.Deserialize<CheckpointFile>(File.ReadAllText(_path), Json);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                left = null;
            }

            TryDelete();
            if (left is null)
            {
                return null;
            }

            var count = 0;
            foreach (var end in left.Ends ?? [])
            {
                if (string.IsNullOrWhiteSpace(end.Event))
                {
                    continue;
                }

                var data = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                foreach (var (key, value) in end.Data ?? [])
                {
                    data[key] = FromJson(value);
                }

                record(end.Event, data, end.EndedUtc);
                count++;
            }

            return (left.LastSeenUtc, count);
        }
    }

    /// <summary>
    /// The checkpoint of a plugin: <see cref="FileName"/> in its data folder, saved while the host logs events.
    /// </summary>
    public static WatchSessionCheckpoint For(IPluginContext context, WatchSessionLog log) =>
        new(context.Storage.PluginDataDirectory, log, () => context.Events.IsEnabled);

    /// <summary>
    /// <see cref="CloseLeftOpen(Action{string, Dictionary{string, object?}, DateTimeOffset})"/> into the host's
    /// <paramref name="stream"/>, with a warning in the app log when the last run did not stop cleanly.
    /// </summary>
    public void CloseLeftOpen(IPluginContext context, string stream, string origin = "external")
    {
        var left = CloseLeftOpen((name, data, at) =>
        {
            try
            {
                context.Events.RecordEvent(name, data, stream, origin, at);
            }
            catch
            {
                // The host keeps its own log of what failed.
            }
        });

        if (left is { } l)
        {
            context.Logger.Warning(
                $"Did not stop cleanly last time (last seen {l.LastSeenUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)}). " +
                $"Closed {l.Count} open session(s) at that time.");
        }
    }

    /// <summary>Call every few seconds, after the log's own tick.</summary>
    public void Tick(DateTimeOffset now)
    {
        lock (_gate)
        {
            if (_stopped)
            {
                return;
            }

            if (!_isLoggingEnabled())
            {
                _savedVersion = -1;
                TryDelete();
                return;
            }

            var version = _log.Version;
            if (version == _savedVersion && now - _lastSaveUtc < SaveInterval)
            {
                return;
            }

            // The ends are built before the version is kept: a change in between is saved at the next tick.
            _savedVersion = version;
            _lastSaveUtc = now;
            Save(_log.OpenEnds(now, CrashReason), now);
        }
    }

    /// <summary>
    /// A clean stop, after the sessions were ended: deletes the file, and saves nothing more until the next
    /// <see cref="CloseLeftOpen"/> (a tick that runs late cannot bring it back).
    /// </summary>
    public void Clear()
    {
        lock (_gate)
        {
            _stopped = true;
            TryDelete();
        }
    }

    private void Save(IReadOnlyList<WatchSessionEnd> ends, DateTimeOffset now)
    {
        if (ends.Count == 0)
        {
            TryDelete();
            return;
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var temp = _path + ".tmp";
            var file = new CheckpointFile(now, [.. ends.Select(static e => new CheckpointEnd(e.Event, e.Data, e.EndedUtc))]);
            File.WriteAllText(temp, JsonSerializer.Serialize(file, Json));
            File.Move(temp, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // Next minute.
            _savedVersion = -1;
        }
    }

    private void TryDelete()
    {
        try
        {
            File.Delete(_path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static object? FromJson(object? value) => value is JsonElement el ? FromJson(el) : value;

    private static object? FromJson(JsonElement el) => el.ValueKind switch
    {
        JsonValueKind.String => el.GetString(),
        JsonValueKind.Number => el.TryGetInt64(out var l) ? (object)l : el.GetDouble(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Array => el.EnumerateArray().Select(FromJson).ToList(),
        _ => null,
    };

    private sealed record CheckpointFile(DateTimeOffset LastSeenUtc, List<CheckpointEnd>? Ends);

    private sealed record CheckpointEnd(string Event, Dictionary<string, object?>? Data, DateTimeOffset EndedUtc);
}
