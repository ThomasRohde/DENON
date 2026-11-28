using System.Globalization;
using Denon.App.PluginSdk;

namespace Denon.Plugin.Shared.Sessions;

/// <summary>
/// What a plugin's sessions are called and which rules it turns on. One per plugin.
/// </summary>
/// <param name="Kind">The <c>kind</c> of each session (<c>cast</c>, <c>appletv</c>, <c>homepod</c>).</param>
/// <param name="DeviceKey">The payload key of the device name (<c>castDevice</c>).</param>
/// <param name="ModelKey">The payload key of the device model (<c>castDeviceModel</c>).</param>
/// <param name="AppEndedEvent">The event of one app run's summary (<c>cast.app_ended</c>), or null for none.</param>
/// <param name="StandbyGracePeriod">
/// How long an <c>app_closed</c> end waits for the device to report sleep, so it ends as <c>standby</c> instead
/// (zero: no wait).
/// </param>
/// <param name="KeepSessionWhenTitleGoes">True: an item of the same app without a title keeps the open session.</param>
internal sealed record WatchSessionKind(
    string Kind,
    string DeviceKey,
    string ModelKey,
    string? AppEndedEvent,
    TimeSpan StandbyGracePeriod = default,
    bool KeepSessionWhenTitleGoes = false);

/// <summary>The device a state belongs to. <paramref name="Fields"/> go into every session payload.</summary>
internal sealed record WatchDevice(string Id, string Name, string Model, IReadOnlyList<KeyValuePair<string, object?>>? Fields = null);

/// <summary>
/// One state of a device.
/// </summary>
/// <param name="IsPlaying">Playing now (play time counts only then).</param>
/// <param name="Item">What shows now, or null when nothing does.</param>
/// <param name="EndReason">Why a session ends when <paramref name="Item"/> is null (<c>app_closed</c>, <c>stopped</c>, ...).</param>
/// <param name="AppRunKey">The app run (an app from start to close), or null; only with an app-ended event.</param>
/// <param name="AppRunName">The app's name for the app run summary.</param>
/// <param name="AppRunId">The app id for the app run summary.</param>
/// <param name="ReceiverInput">The receiver input when the receiver is on, else null (for the app run).</param>
/// <param name="IsConnected">The link to the device is up.</param>
/// <param name="IsAsleep">The device reports sleep (standby).</param>
internal sealed record WatchState(
    bool IsPlaying,
    WatchItem? Item,
    string EndReason,
    string? AppRunKey = null,
    string? AppRunName = null,
    string? AppRunId = null,
    string? ReceiverInput = null,
    bool IsConnected = true,
    bool IsAsleep = false);

/// <summary>
/// One program, song or stream: the unit of a session. Build a new one for each state; the log keeps and changes
/// the one that is open.
/// </summary>
internal sealed class WatchItem
{
    /// <param name="appKey">Identity of the app: the same key and title is the same session.</param>
    /// <param name="appName">The app's name (<c>app</c>; the <c>title</c> when there is none).</param>
    /// <param name="appId">The payload <c>appId</c>.</param>
    /// <param name="source">The payload <c>source</c>; the app name when null.</param>
    public WatchItem(string appKey, string appName, string? appId, string? source = null)
    {
        AppKey = appKey;
        AppName = appName;
        AppId = appId;
        Source = source ?? appName;
    }

    public string AppKey { get; }

    public string AppName { get; }

    public string? AppId { get; }

    public string Source { get; }

    public string? Title { get; set; }

    /// <summary>Extra payload keys (artist, album, subtitle, season, episode), in order. Write only values to send.</summary>
    public List<KeyValuePair<string, object?>> Details { get; set; } = [];

    /// <summary>The receiver input and sound mode when the receiver is on; the log fills them in at the dwell.</summary>
    public string? ReceiverInput { get; set; }

    public string? ReceiverSoundMode { get; set; }

    public DateTimeOffset StartedUtc { get; set; }

    /// <summary>Playing seconds since <see cref="StartedUtc"/>, the dwell included.</summary>
    public double PlayedSec { get; set; }

    /// <summary>A copy that starts again (after a long pause).</summary>
    public WatchItem Restart(DateTimeOffset now) => new(AppKey, AppName, AppId, Source)
    {
        Title = Title,
        Details = [.. Details],
        ReceiverInput = ReceiverInput,
        ReceiverSoundMode = ReceiverSoundMode,
        StartedUtc = now,
    };
}

/// <summary>
/// Turns live device state into habit-ready sessions on the host's <c>media</c> stream, the same way for every
/// external plugin: <c>session.started</c> / <c>session.ended</c> with kind, title, source, app, appId, the device,
/// durationSec, watchedSec, reason and avgVolume, as the host's AVR and LG TV sessions.
///
/// Rules:
/// - One session per item (app + title). A new item ends the old session (<c>switched</c>). A title that arrives
///   after the app gives the open session its title; it does not restart.
/// - A session is logged after <see cref="DwellSeconds"/>. The dwell starts at the first play; an item that never
///   plays is not logged, and a paused item needs that much real play first.
/// - <c>watchedSec</c> counts playing time only; <c>durationSec</c> is wall-clock time. Both start when the item first
///   shows. One step of play time is at most <see cref="MaxStepSeconds"/> (a PC that slept adds no hours).
/// - Paused for <see cref="PauseTimeout"/> ends the session (<c>paused</c>); playing again starts a new one.
/// - With an app-ended event: one summary per app run, with the titles seen (at most 50).
/// - With a standby grace period: an <c>app_closed</c> end waits; when the device reports sleep in time it is
///   <c>standby</c>, and <c>endedAt</c> keeps the real end time.
/// - <see cref="OpenEnds"/> gives the ends that a crash would lose, for <see cref="WatchSessionCheckpoint"/>.
/// </summary>
internal sealed class WatchSessionLog
{
    public const int DwellSeconds = 15;

    /// <summary>Most play time one step may add. Ticks come every few seconds; a longer gap is a PC sleep.</summary>
    public const double MaxStepSeconds = 120;

    public static readonly TimeSpan PauseTimeout = TimeSpan.FromMinutes(10);

    private readonly object _gate = new();
    private readonly Dictionary<string, Slot> _slots = new(StringComparer.OrdinalIgnoreCase);
    private readonly Action<string, Dictionary<string, object?>> _record;
    private readonly WatchSessionKind _kind;
    private int _version;
    private DateTimeOffset _now;

    public WatchSessionLog(Action<string, Dictionary<string, object?>> record, WatchSessionKind kind)
    {
        // What is open changes first, then the event is written: a crash in between loses the event at most, and
        // never brings an ended session back from the checkpoint.
        _record = (name, data) =>
        {
            MarkChanged();
            record(name, data);
        };
        _kind = kind;
    }

    /// <summary>
    /// Raised when what is open changes (a session starts or ends, an end is deferred), with the time of the call,
    /// after the change and before its event is written. It runs inside the log's lock: <see cref="OpenEnds"/> may
    /// be called from it, nothing that waits for another thread.
    /// </summary>
    public event Action<DateTimeOffset>? Changed;

    /// <summary>Goes up when what is open changes (see <see cref="Changed"/>).</summary>
    public int Version => Volatile.Read(ref _version);

    /// <summary>
    /// The events that would close what is open now, without closing it: each logged session's
    /// <c>session.ended</c> and each app run's summary with <paramref name="reason"/> at <paramref name="now"/>, and
    /// the deferred ends as they are, at their own end time. Items that are not logged yet (within the dwell) are left
    /// out. Play time is counted up to <paramref name="now"/>.
    /// </summary>
    public IReadOnlyList<WatchSessionEnd> OpenEnds(DateTimeOffset now, string reason) => OpenEnds(now, reason, out _);

    /// <inheritdoc cref="OpenEnds(DateTimeOffset, string)"/>
    /// <param name="version">The <see cref="Version"/> these ends belong to.</param>
    public IReadOnlyList<WatchSessionEnd> OpenEnds(DateTimeOffset now, string reason, out int version)
    {
        lock (_gate)
        {
            version = _version;
            var ends = new List<WatchSessionEnd>();
            foreach (var slot in _slots.Values)
            {
                slot.Accumulate(now);
                if (slot.DeferredSessionEnd is { } deferredSession)
                {
                    ends.Add(new WatchSessionEnd("session.ended", new(deferredSession.Data, StringComparer.OrdinalIgnoreCase), deferredSession.EndedUtc));
                }

                if (slot.Active is { } active)
                {
                    ends.Add(new WatchSessionEnd("session.ended", BuildSessionEnd(slot, active, now, reason, deferred: false), now));
                }

                if (_kind.AppEndedEvent is { } appEnded)
                {
                    if (slot.DeferredAppRunEnd is { } deferredRun)
                    {
                        ends.Add(new WatchSessionEnd(appEnded, new(deferredRun.Data, StringComparer.OrdinalIgnoreCase), deferredRun.EndedUtc));
                    }

                    if (slot.AppRun is { } run && BuildAppRunEnd(slot, run, now, reason) is { } runData)
                    {
                        ends.Add(new WatchSessionEnd(appEnded, runData, now));
                    }
                }
            }

            return ends;
        }
    }

    /// <summary>Call on every state change of a device.</summary>
    public void Update(WatchDevice device, WatchState state, DateTimeOffset now)
    {
        lock (_gate)
        {
            _now = now;
            var slot = GetSlot(device);
            slot.Accumulate(now);

            // It played until now (a pause starts now) or plays from now: either way it last played now.
            if (slot.IsPlaying || state.IsPlaying)
            {
                slot.LastPlayingUtc = now;
            }

            slot.IsPlaying = state.IsPlaying;

            var next = state.Item;
            if (next is not null)
            {
                next.StartedUtc = now;
            }

            CheckDeferredEnds(slot, state, next is not null, now);
            var current = slot.Active?.Item ?? slot.Pending;
            if (current is not null && next is not null && current.AppKey == next.AppKey)
            {
                if (current.Title == next.Title)
                {
                    AddMissingDetails(current, next);
                    return;
                }

                // The title arrived late (or, when allowed, the app briefly shows none): keep the open session.
                if (current.Title is null || (next.Title is null && _kind.KeepSessionWhenTitleGoes))
                {
                    if (next.Title is not null)
                    {
                        current.Title = next.Title;
                        current.Details = [.. next.Details];
                        RememberTitle(slot, next.Title);
                    }

                    return;
                }
            }

            if (slot.Active is not null)
            {
                var reason = next is not null ? "switched" : state.EndReason;
                if (reason == "app_closed" && _kind.StandbyGracePeriod > TimeSpan.Zero)
                {
                    slot.DeferredSessionEnd = new DeferredEnd(now, SessionEndData(slot, now, reason, deferred: true));
                    MarkChanged();
                }
                else
                {
                    _record("session.ended", SessionEndData(slot, now, reason, deferred: false));
                }
            }

            UpdateAppRun(slot, state, now);
            slot.Pending = next;
            if (next?.Title is not null)
            {
                RememberTitle(slot, next.Title);
            }
        }
    }

    /// <summary>
    /// Call every few seconds: counts play time, confirms the dwell, ends long pauses, ends deferred sessions whose
    /// grace period is over, and samples the receiver volume. <paramref name="receiverFor"/> (by device id) fills in
    /// the receiver at the dwell and gives the volume; null for a plugin that does not log them.
    /// </summary>
    public void Tick(DateTimeOffset now, Func<string, PluginReceiverSnapshot>? receiverFor = null)
    {
        lock (_gate)
        {
            _now = now;
            foreach (var slot in _slots.Values)
            {
                slot.Accumulate(now);
                if (slot.IsPlaying)
                {
                    slot.LastPlayingUtc = now;
                }

                CheckDeferredEnds(slot, state: null, hasNextItem: false, now);

                // An item that has not played yet (opened paused, or still loading) is not a session yet: the dwell
                // starts at the first play, not when the app shows the title.
                if (slot.Active is null && slot.Pending is { PlayedSec: <= 0 } notStarted && !slot.IsPlaying)
                {
                    notStarted.StartedUtc = now;
                    continue;
                }

                if (slot.Active is null && slot.Pending is { } pending &&
                    (now - pending.StartedUtc).TotalSeconds >= DwellSeconds &&
                    (slot.IsPlaying || pending.PlayedSec >= DwellSeconds))
                {
                    // The receiver may not have been known when the item started (the plugin just loaded).
                    if (pending.ReceiverInput is null && receiverFor?.Invoke(slot.DeviceId) is { IsPoweredOn: true } rx)
                    {
                        pending.ReceiverInput = rx.InputSource;
                        pending.ReceiverSoundMode = rx.SoundMode;
                    }

                    if (slot.AppRun is { ReceiverInput: null or "" } run && !string.IsNullOrEmpty(pending.ReceiverInput))
                    {
                        run.ReceiverInput = pending.ReceiverInput;
                    }

                    slot.Pending = null;
                    slot.Active = new Session(pending);
                    var data = Payload(slot, pending);
                    data["dwellConfirmedSec"] = (int)Math.Round((now - pending.StartedUtc).TotalSeconds);
                    _record("session.started", data);
                }

                // Paused for a long time: end it. Playing again starts a new session, so one evening of pause and
                // play does not become one huge session.
                if (slot.Active is { } paused && !slot.IsPlaying && now - slot.LastPlayingUtc >= PauseTimeout)
                {
                    var item = paused.Item;
                    _record("session.ended", SessionEndData(slot, now, "paused", deferred: false));
                    slot.Pending = item.Restart(now);
                    continue;
                }

                if (slot.Active is not null && receiverFor?.Invoke(slot.DeviceId) is { IsPoweredOn: true, Volume: > 0 } receiver)
                {
                    slot.Active.AddVolume(receiver.Volume);
                }
            }
        }
    }

    /// <summary>Ends every open and deferred session, or those of one device (plugin stop, app exit, device removed).</summary>
    public void EndAll(DateTimeOffset now, string reason, string? deviceId = null)
    {
        lock (_gate)
        {
            _now = now;
            foreach (var slot in _slots.Values.Where(s => deviceId is null || s.DeviceId.Equals(deviceId, StringComparison.OrdinalIgnoreCase)))
            {
                slot.Accumulate(now);
                FlushDeferredEnds(slot, "app_closed");
                if (slot.Active is not null)
                {
                    _record("session.ended", SessionEndData(slot, now, reason, deferred: false));
                }

                slot.Pending = null;
                EndAppRun(slot, now, reason, defer: false);
            }
        }
    }

    private void MarkChanged()
    {
        Interlocked.Increment(ref _version);
        try
        {
            Changed?.Invoke(_now);
        }
        catch
        {
            // The checkpoint must never stop the session log.
        }
    }

    private void CheckDeferredEnds(Slot slot, WatchState? state, bool hasNextItem, DateTimeOffset now)
    {
        if ((slot.DeferredSessionEnd ?? slot.DeferredAppRunEnd) is not { } first)
        {
            return;
        }

        var elapsed = now - first.EndedUtc;
        if (state is { IsConnected: true, IsAsleep: true } && elapsed <= _kind.StandbyGracePeriod)
        {
            FlushDeferredEnds(slot, "standby");
            return;
        }

        if (elapsed >= _kind.StandbyGracePeriod || hasNextItem || state is { IsConnected: false })
        {
            FlushDeferredEnds(slot, "app_closed");
        }
    }

    private void FlushDeferredEnds(Slot slot, string reason)
    {
        if (slot.DeferredSessionEnd is { } session)
        {
            slot.DeferredSessionEnd = null;
            session.Data["reason"] = reason;
            _record("session.ended", session.Data);
        }

        if (slot.DeferredAppRunEnd is { } appRun && _kind.AppEndedEvent is { } appEnded)
        {
            slot.DeferredAppRunEnd = null;
            appRun.Data["reason"] = reason;
            _record(appEnded, appRun.Data);
        }
    }

    private void UpdateAppRun(Slot slot, WatchState state, DateTimeOffset now)
    {
        if (_kind.AppEndedEvent is null)
        {
            return;
        }

        if (slot.AppRun?.Key == state.AppRunKey)
        {
            return;
        }

        var reason = state.AppRunKey is not null ? "switched" : state.EndReason;
        EndAppRun(slot, now, reason, defer: reason == "app_closed" && _kind.StandbyGracePeriod > TimeSpan.Zero);
        if (state.AppRunKey is not null)
        {
            slot.AppRun = new AppRun(state.AppRunKey, state.AppRunName ?? "Unknown app", state.AppRunId, now, state.ReceiverInput);
        }
    }

    private void EndAppRun(Slot slot, DateTimeOffset now, string reason, bool defer)
    {
        if (slot.AppRun is not { } run || _kind.AppEndedEvent is not { } appEnded)
        {
            return;
        }

        slot.AppRun = null;
        if (BuildAppRunEnd(slot, run, now, reason) is not { } data)
        {
            return;
        }

        if (defer)
        {
            slot.DeferredAppRunEnd = new DeferredEnd(now, data);
            MarkChanged();
        }
        else
        {
            _record(appEnded, data);
        }
    }

    /// <summary>The app run's summary, or null for a run shorter than the dwell.</summary>
    private Dictionary<string, object?>? BuildAppRunEnd(Slot slot, AppRun run, DateTimeOffset now, string reason)
    {
        var duration = (now - run.StartedUtc).TotalSeconds;
        if (duration < DwellSeconds)
        {
            return null;
        }

        return new Dictionary<string, object?>
        {
            [_kind.DeviceKey] = slot.Name,
            ["app"] = run.AppName,
            ["appId"] = run.AppId,
            ["durationSec"] = (int)Math.Round(duration),
            ["watchedSec"] = (int)Math.Round(run.PlayedSec),
            ["titles"] = run.Titles.ToList(),
            ["receiverInput"] = run.ReceiverInput,
            ["reason"] = reason,
        };
    }

    /// <summary>Closes the open session and gives its <c>session.ended</c> payload.</summary>
    private Dictionary<string, object?> SessionEndData(Slot slot, DateTimeOffset now, string reason, bool deferred)
    {
        var active = slot.Active!;
        slot.Active = null;
        return BuildSessionEnd(slot, active, now, reason, deferred);
    }

    private Dictionary<string, object?> BuildSessionEnd(Slot slot, Session active, DateTimeOffset now, string reason, bool deferred)
    {
        var item = active.Item;
        var wall = (now - item.StartedUtc).TotalSeconds;
        var data = Payload(slot, item);
        data["durationSec"] = Math.Max(1, (int)Math.Round(wall));
        data["watchedSec"] = (int)Math.Round(Math.Min(item.PlayedSec, wall));
        data["reason"] = reason;
        if (active.AverageVolume is { } volume)
        {
            data["avgVolume"] = Math.Round(volume, 1);
        }

        if (deferred)
        {
            // The host writes the event when the grace period ends; "endedAt" keeps the real end for its overlap math.
            data["endedAt"] = now.ToString("o", CultureInfo.InvariantCulture);
        }

        return data;
    }

    private Dictionary<string, object?> Payload(Slot slot, WatchItem item)
    {
        var data = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["kind"] = _kind.Kind,
            ["title"] = item.Title ?? item.AppName,
            ["source"] = item.Source,
            ["app"] = item.AppName,
            ["appId"] = item.AppId,
            [_kind.DeviceKey] = slot.Name,
            [_kind.ModelKey] = slot.Model,
            ["hasTitle"] = item.Title is not null,
        };

        foreach (var (key, value) in item.Details)
        {
            data[key] = value;
        }

        foreach (var (key, value) in slot.Fields)
        {
            data[key] = value;
        }

        if (!string.IsNullOrWhiteSpace(item.ReceiverInput))
        {
            data["receiverInput"] = item.ReceiverInput;
            data["receiverSoundMode"] = item.ReceiverSoundMode;
        }

        return data;
    }

    private static void AddMissingDetails(WatchItem current, WatchItem next)
    {
        // A detail that is missing, or null so far (a season without its episode yet), takes the later value.
        foreach (var detail in next.Details)
        {
            if (detail.Value is null)
            {
                continue;
            }

            var index = current.Details.FindIndex(d => string.Equals(d.Key, detail.Key, StringComparison.OrdinalIgnoreCase));
            if (index < 0)
            {
                current.Details.Add(detail);
            }
            else if (current.Details[index].Value is null)
            {
                current.Details[index] = detail;
            }
        }
    }

    private static void RememberTitle(Slot slot, string title)
    {
        if (slot.AppRun is { } run && run.Titles.Count < 50)
        {
            run.Titles.Add(title);
        }
    }

    private Slot GetSlot(WatchDevice device)
    {
        if (!_slots.TryGetValue(device.Id, out var slot))
        {
            slot = new Slot(device.Id);
            _slots[device.Id] = slot;
        }

        slot.Name = device.Name;
        slot.Model = device.Model;
        slot.Fields = device.Fields ?? [];
        return slot;
    }

    private sealed class Slot(string deviceId)
    {
        private DateTimeOffset? _lastTick;

        public string DeviceId { get; } = deviceId;

        public string Name { get; set; } = deviceId;

        public string Model { get; set; } = string.Empty;

        public IReadOnlyList<KeyValuePair<string, object?>> Fields { get; set; } = [];

        public bool IsPlaying { get; set; }

        public DateTimeOffset LastPlayingUtc { get; set; }

        public WatchItem? Pending { get; set; }

        public Session? Active { get; set; }

        public AppRun? AppRun { get; set; }

        public DeferredEnd? DeferredSessionEnd { get; set; }

        public DeferredEnd? DeferredAppRunEnd { get; set; }

        /// <summary>
        /// Adds the time since the last call to the play time of the item (and the app run), when it played. Each
        /// step is clamped to [0, <see cref="MaxStepSeconds"/>].
        /// </summary>
        public void Accumulate(DateTimeOffset now)
        {
            if (_lastTick is { } last && IsPlaying)
            {
                var seconds = Math.Clamp((now - last).TotalSeconds, 0, MaxStepSeconds);
                if ((Active?.Item ?? Pending) is { } item)
                {
                    item.PlayedSec += seconds;
                }

                if (AppRun is not null)
                {
                    AppRun.PlayedSec += seconds;
                }
            }

            _lastTick = now;
        }
    }

    private sealed class Session(WatchItem item)
    {
        private double _volumeSum;
        private int _volumeSamples;

        public WatchItem Item { get; } = item;

        public double? AverageVolume => _volumeSamples > 0 ? _volumeSum / _volumeSamples : null;

        public void AddVolume(double volume)
        {
            _volumeSum += volume;
            _volumeSamples++;
        }
    }

    private sealed class AppRun(string key, string appName, string? appId, DateTimeOffset startedUtc, string? receiverInput)
    {
        public string Key { get; } = key;

        public string AppName { get; } = appName;

        public string? AppId { get; } = appId;

        public DateTimeOffset StartedUtc { get; } = startedUtc;

        public string? ReceiverInput { get; set; } = receiverInput;

        public double PlayedSec { get; set; }

        public HashSet<string> Titles { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private sealed record DeferredEnd(DateTimeOffset EndedUtc, Dictionary<string, object?> Data);
}
