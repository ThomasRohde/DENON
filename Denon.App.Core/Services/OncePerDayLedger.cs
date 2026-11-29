using System.Globalization;
using System.Text.Json;

namespace Denon.App.Core.Services;

/// <summary>
/// The days each "Once a day" check said yes (automation id / node id → day), kept in <c>automation-state.json</c> next
/// to the settings, so a restart of the app does not let it say yes again the same day. Without a path (tests) it
/// keeps them in memory only.
/// </summary>
public sealed class OncePerDayLedger(string? path, AppLogStore? log = null)
{
    /// <summary>Days older than this are dropped when the file is written: the check only asks about today.</summary>
    private const int KeepDays = 7;

    private readonly object _gate = new();
    private readonly Dictionary<string, DateOnly> _days = new(StringComparer.Ordinal);
    private bool _loaded;

    /// <summary>
    /// True when <paramref name="key"/> has not said yes on <paramref name="day"/> (or later); with <paramref name="use"/>
    /// it is marked as used for that day and saved.
    /// </summary>
    public bool TryUse(string key, DateOnly day, bool use)
    {
        lock (_gate)
        {
            Load();
            if (_days.TryGetValue(key, out var last) && last >= day)
            {
                return false;
            }

            if (use)
            {
                _days[key] = day;
                Save(day);
            }

            return true;
        }
    }

    private void Load()
    {
        if (_loaded)
        {
            return;
        }

        _loaded = true;
        if (path is null || !File.Exists(path))
        {
            return;
        }

        try
        {
            var stored = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path)) ?? [];
            foreach (var (key, text) in stored)
            {
                if (DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                {
                    _days[key] = day;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            log?.Warning($"[Automation] Could not read {Path.GetFileName(path)}: {ex.Message}");
        }
    }

    private void Save(DateOnly today)
    {
        if (path is null)
        {
            return;
        }

        foreach (var old in _days.Where(kv => kv.Value < today.AddDays(-KeepDays)).Select(static kv => kv.Key).ToList())
        {
            _days.Remove(old);
        }

        try
        {
            var json = JsonSerializer.Serialize(
                _days.ToDictionary(static kv => kv.Key, static kv => kv.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
                new JsonSerializerOptions { WriteIndented = true });
            var temp = path + ".tmp";
            File.WriteAllText(temp, json);
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log?.Warning($"[Automation] Could not save {Path.GetFileName(path)}: {ex.Message}");
        }
    }
}
