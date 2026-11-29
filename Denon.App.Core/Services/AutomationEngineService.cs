using System.Diagnostics;
using System.Globalization;
using System.Threading.Channels;
using Denon.App.Core.Mcp;
using Denon.App.Core.Models;
using Denon.App.Core.Plugins;
using Denon.App.PluginSdk;
using Microsoft.Extensions.Hosting;

namespace Denon.App.Core.Services;

/// <summary>
/// A line for the automation activity log. <see cref="Skipped"/>: the trigger fired but the automation did not run
/// (its cooldown), which is neither a success nor a failure.
/// </summary>
public enum TriggerOutcomeKind
{
    /// <summary>The run started; <see cref="TriggerOutcome.Run"/> completes with its result.</summary>
    Started,

    /// <summary>The cooldown held it back until <see cref="TriggerOutcome.Until"/>.</summary>
    Skipped,

    /// <summary>The loop guard has paused event triggers.</summary>
    Paused,
}

/// <summary>What one automation did with one trigger.</summary>
public sealed record TriggerOutcome(AutomationGraph Graph, TriggerOutcomeKind Kind, DateTimeOffset? Until, Task<AutomationRun>? Run, AutomationNode? Trigger = null);

public sealed record AutomationActivityEntry(DateTimeOffset Timestamp, string RuleName, string TriggerDetail, bool Success, bool Skipped = false);

/// <summary>
/// Runs the automation graphs in settings: room events and webhooks from the <see cref="RoomEventBus"/>, schedules
/// and app starts from a 3-second tick. See docs/automation-graphs.md.
/// </summary>
public sealed class AutomationEngineService : BackgroundService
{
    /// <summary>Event triggers start a graph at most this often, whatever its cooldown says.</summary>
    public static readonly TimeSpan MinEventCooldown = TimeSpan.FromSeconds(10);

    /// <summary>App-start triggers start a graph at most this often.</summary>
    public static readonly TimeSpan MinAppLaunchCooldown = TimeSpan.FromSeconds(10);

    /// <summary>More event-started runs than this within <see cref="LoopWindow"/> pauses event triggers.</summary>
    public const int LoopRunLimit = 20;

    public static readonly TimeSpan LoopWindow = TimeSpan.FromMinutes(1);

    private readonly AppSettingsStore _settingsStore;
    private readonly ReceiverController _receiverController;
    private readonly ReceiverStateStore _stateStore;
    private readonly PluginHostService _pluginHost;
    private readonly EventTelemetryLog _telemetry;
    private readonly RoomEventBus _eventBus;
    private readonly AppLogStore _logStore;
    private readonly RoomEffects _effects;

    private readonly object _gate = new();
    /// <summary>
    /// The last run per trigger ("graphId/triggerId"): each trigger has its own cooldown, so a busy trigger (a source
    /// change) cannot block another one of the same automation (a "goodnight" webhook).
    /// </summary>
    private readonly Dictionary<string, DateTimeOffset> _lastRunByTrigger = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateOnly> _lastScheduleDayByNode = new(StringComparer.Ordinal);
    private readonly Dictionary<string, AutomationRun> _lastRunResult = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _lastSkipNoticeByTrigger = new(StringComparer.Ordinal);
    /// <summary>The held triggers (volume stays high, nothing plays, long session); only the tick uses it.</summary>
    private readonly AutomationHoldTracker _holds = new();
    /// <summary>Once a day: the last day each node said yes ("graphId/nodeId"), since the app started; under <see cref="_gate"/>.</summary>
    /// <summary>When each plugin's last refresh before a check finished (the 30 s spacing counts from there).</summary>
    private readonly Dictionary<string, DateTimeOffset> _lastPluginRefresh = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A refresh that is still running: a second check of the same plugin waits for it instead of reading old state.</summary>
    private readonly Dictionary<string, Task> _pluginRefreshInFlight = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The days the "Once a day" checks said yes. The app sets a ledger with a file (automation-state.json), so a
    /// restart does not reset them; without one (tests) they live in memory.
    /// </summary>
    public OncePerDayLedger OncePerDay { get; set; } = new(null);

    /// <summary>A plugin-state check refreshes the plugin's own state at most this often (its read-only refresh action).</summary>
    public static readonly TimeSpan PluginRefreshEvery = TimeSpan.FromSeconds(30);

    /// <summary>How long a check waits for that refresh. A slower one goes on in the background; it is never cancelled.</summary>
    public TimeSpan PluginRefreshWait { get; set; } = TimeSpan.FromSeconds(3);
    /// <summary>One ticket per event-started run in the loop window; under <see cref="_gate"/> (runs finish on other threads).</summary>
    private readonly List<LoopTicket> _recentEventRuns = [];
    private readonly Channel<RoomEvent> _pendingEvents = Channel.CreateBounded<RoomEvent>(new BoundedChannelOptions(256)
    {
        SingleReader = true,
        SingleWriter = true,
        FullMode = BoundedChannelFullMode.DropOldest,
    });
    private HashSet<string> _previousProcessNames = new(StringComparer.OrdinalIgnoreCase);
    private bool _hasBaselineSnapshot;
    private DateTimeOffset _eventTriggersPausedUntil = DateTimeOffset.MinValue;
    private CancellationToken _stopping = CancellationToken.None;
    private readonly VolumeMemoryService? _volumeMemory;
    private readonly RoomIntelligenceService? _intelligence;

    public AutomationEngineService(
        AppSettingsStore settingsStore,
        ReceiverController receiverController,
        ReceiverStateStore stateStore,
        PluginHostService pluginHost,
        EventTelemetryLog telemetry,
        RoomEventBus eventBus,
        AppLogStore logStore,
        VolumeMemoryService? volumeMemory = null,
        RoomIntelligenceService? intelligence = null)
    {
        _volumeMemory = volumeMemory;
        _intelligence = intelligence;
        _settingsStore = settingsStore;
        _receiverController = receiverController;
        _stateStore = stateStore;
        _pluginHost = pluginHost;
        _telemetry = telemetry;
        _eventBus = eventBus;
        _logStore = logStore;
        _effects = new RoomEffects(this);
    }

    /// <summary>A short line per finished run (not dry runs), for the activity log in the app.</summary>
    public event Action<AutomationActivityEntry>? ActivityLogged;

    /// <summary>Every finished run, dry runs included.</summary>
    public event Action<AutomationRun>? RunCompleted;

    /// <summary>Lets tests replace the room. Null: the real receiver, scenes and plugins.</summary>
    public IAutomationEffects? EffectsOverride { get; set; }

    /// <summary>True while the loop guard pauses event triggers.</summary>
    public bool EventTriggersPaused
    {
        get
        {
            lock (_gate)
            {
                return DateTimeOffset.Now < _eventTriggersPausedUntil;
            }
        }
    }

    /// <summary>The latest room events from the live bus, newest first.</summary>
    public IReadOnlyList<RoomEvent> GetRecentEvents(int max = 20) => _eventBus.GetRecent(max);

    /// <summary>The last run of each graph since the app started.</summary>
    public IReadOnlyDictionary<string, AutomationRun> GetLastRuns()
    {
        lock (_gate)
        {
            return new Dictionary<string, AutomationRun>(_lastRunResult, StringComparer.Ordinal);
        }
    }

    /// <summary>
    /// Runs <paramref name="graph"/> now from one trigger (the first one when <paramref name="triggerNodeId"/> is
    /// null), as the editor's Dry run and Run now do. <paramref name="data"/> stands in for the event data. Ignores
    /// the enabled state and the cooldown.
    /// </summary>
    public async Task<AutomationRun> RunGraphNowAsync(
        AutomationGraph graph,
        string? triggerNodeId,
        IReadOnlyDictionary<string, object?>? data,
        bool dryRun,
        CancellationToken ct = default)
    {
        var trigger = (triggerNodeId is null ? null : graph.FindNode(triggerNodeId))
                      ?? graph.Nodes.FirstOrDefault(static n => AutomationNodeTypes.IsTrigger(n.Type))
                      ?? throw new InvalidOperationException("The automation has no trigger.");
        var roomEvent = new RoomEvent(DateTimeOffset.Now, "control", "automation", "manual", "desktop_ui", data);
        return await RunAsync(graph, trigger, roomEvent, dryRun ? "Dry run" : "Run now", dryRun, ct);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _stopping = stoppingToken;
        // Room events and webhooks: the bus handler only queues; one loop runs the graphs in order.
        using var subscription = _eventBus.Subscribe(e => _pendingEvents.Writer.TryWrite(e));
        var eventLoop = RunEventTriggersAsync(stoppingToken);

        try
        {
            // Let the app start, and take a process baseline so programs that already run do not fire.
            await Task.Delay(TimeSpan.FromSeconds(4), stoppingToken);
            _previousProcessNames = SnapshotRunningProcessNames();
            _hasBaselineSnapshot = true;

            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(3));
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                // Runs go on in the background: a graph that waits must not stall the next tick.
                Observe(EvaluateTickAsync(DateTimeOffset.Now, stoppingToken), "Schedule");
            }
        }
        catch (OperationCanceledException)
        {
        }

        try
        {
            await eventLoop;
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task RunEventTriggersAsync(CancellationToken ct)
    {
        await foreach (var roomEvent in _pendingEvents.Reader.ReadAllAsync(ct))
        {
            // A webhook call is started by the webhook API itself (HandleWebhookCall), which answers with the outcome.
            if (roomEvent.Event == AutomationTriggers.WebhookEventName && roomEvent.Origin == AutomationTriggers.WebhookOrigin)
            {
                continue;
            }

            // The graphs are chosen, checked and marked here, in order; their runs go on in the background, so a
            // graph that waits neither holds up the next event nor starts later graphs with a stale clock.
            Observe(HandleRoomEventAsync(roomEvent, DateTimeOffset.Now, ct), $"Event trigger on {roomEvent.Event}");
        }
    }

    private void Observe(Task task, string what) =>
        _ = task.ContinueWith(
            t => _logStore.Warning($"[Automation] {what} failed: {t.Exception?.GetBaseException().Message}"),
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted,
            TaskScheduler.Default);

    /// <summary>
    /// Starts every enabled graph with an event or webhook trigger that matches <paramref name="roomEvent"/> and is out
    /// of its cooldown (one run per graph). The choice, the cooldowns and the loop guard are settled before this
    /// returns its task, all at <paramref name="now"/>; the runs then go side by side. The task completes with the
    /// finished runs. Public for tests.
    /// </summary>
    public Task<IReadOnlyList<AutomationRun>> HandleRoomEventAsync(RoomEvent roomEvent, DateTimeOffset now, CancellationToken ct = default) =>
        WhenAllRuns(StartForEvent(roomEvent, now, ct).Where(static o => o.Run is not null).Select(static o => o.Run!).ToList());

    /// <summary>
    /// A webhook call (POST /api/hooks/{name}): starts the listening automations at once and says what each one did,
    /// so the caller (an iPhone Shortcut) can show it. The engine does not also take this event from the bus.
    /// </summary>
    public IReadOnlyList<TriggerOutcome> HandleWebhookCall(RoomEvent webhookEvent) =>
        StartForEvent(webhookEvent, DateTimeOffset.Now, _stopping);

    private List<TriggerOutcome> StartForEvent(RoomEvent roomEvent, DateTimeOffset now, CancellationToken ct)
    {
        var outcomes = new List<TriggerOutcome>();
        foreach (var graph in EnabledGraphs())
        {
            var trigger = graph.Nodes.FirstOrDefault(n => AutomationTriggers.Matches(n, roomEvent));
            if (trigger is null)
            {
                continue;
            }

            var isWebhook = trigger.Type == AutomationNodeTypes.TriggerWebhook;
            var minimum = isWebhook ? TimeSpan.Zero : MinEventCooldown;
            var detail = isWebhook
                ? $"Webhook '{roomEvent.GetText("hook")}'"
                : $"Event {AutomationTriggers.Describe(roomEvent)}";
            if (!IsOutOfCooldown(graph, trigger, now, minimum))
            {
                ReportCooldownSkip(graph, trigger, now, minimum, detail);
                outcomes.Add(new TriggerOutcome(graph, TriggerOutcomeKind.Skipped, CooldownUntil(graph, trigger, minimum), null, trigger));
                continue;
            }

            LoopTicket? ticket = null;
            if (!isWebhook && (ticket = AllowEventRun(now, graph.Name)) is null)
            {
                outcomes.Add(new TriggerOutcome(graph, TriggerOutcomeKind.Paused, null, null, trigger));
                continue;
            }

            if (!TryMarkRun(graph, trigger, now, minimum, out var mark))
            {
                ReturnLoopTicket(ticket); // Another start of this trigger got there first: no run, no count.
                ReportCooldownSkip(graph, trigger, now, minimum, detail);
                outcomes.Add(new TriggerOutcome(graph, TriggerOutcomeKind.Skipped, CooldownUntil(graph, trigger, minimum), null, trigger));
                continue;
            }

            outcomes.Add(new TriggerOutcome(graph, TriggerOutcomeKind.Started, null,
                RunAsync(graph, trigger, roomEvent, detail, dryRun: false, ct, now, mark, ticket), trigger));
        }

        return outcomes;
    }

    /// <summary>When the trigger's cooldown ends, from its last run (null when it has none).</summary>
    private DateTimeOffset? CooldownUntil(AutomationGraph graph, AutomationNode trigger, TimeSpan minimum)
    {
        lock (_gate)
        {
            if (!_lastRunByTrigger.TryGetValue(CooldownKey(graph, trigger), out var last))
            {
                return null;
            }

            var cooldown = TimeSpan.FromSeconds(Math.Clamp(graph.CooldownSeconds, 0, 86400));
            return last + (cooldown < minimum ? minimum : cooldown);
        }
    }

    /// <summary>True when the run changed the room (a scene, plugin or receiver step ran or failed). Public for the webhook reply.</summary>
    public static bool RunActed(AutomationGraph graph, AutomationRun run) => ActedOnTheRoom(graph, run);

    private static async Task<IReadOnlyList<AutomationRun>> WhenAllRuns(List<Task<AutomationRun>> runs) =>
        runs.Count == 0 ? [] : await Task.WhenAll(runs);

    /// <summary>
    /// Schedules and app starts. As for events, the checks happen before the task is returned and the runs go side
    /// by side; the task completes when they have finished. Public for tests.
    /// </summary>
    public Task EvaluateTickAsync(DateTimeOffset now, CancellationToken ct)
    {
        var graphs = EnabledGraphs();
        if (graphs.Count == 0)
        {
            _holds.Retain(new HashSet<string>());
            return Task.CompletedTask;
        }

        var runs = new List<Task<AutomationRun>>();

        var today = DateOnly.FromDateTime(now.LocalDateTime);
        var currentTime = TimeOnly.FromDateTime(now.LocalDateTime);

        var appTriggers = graphs.SelectMany(g => g.Nodes.Where(static n => n.Type == AutomationNodeTypes.TriggerAppLaunch).Select(n => (g, n))).ToList();
        if (appTriggers.Count > 0)
        {
            var current = SnapshotRunningProcessNames();
            if (_hasBaselineSnapshot)
            {
                foreach (var (graph, node) in appTriggers)
                {
                    var started = ParseProcessList(node.Get("processes"))
                        .FirstOrDefault(p => current.Contains(p) && !_previousProcessNames.Contains(p));
                    if (started is null)
                    {
                        continue;
                    }

                    var detail = $"'{started}.exe' started";
                    if (TryMarkRun(graph, node, now, MinAppLaunchCooldown, out var mark))
                    {
                        runs.Add(RunAsync(graph, node, null, detail, dryRun: false, ct, now, mark));
                    }
                    else
                    {
                        ReportCooldownSkip(graph, node, now, MinAppLaunchCooldown, detail);
                    }
                }
            }

            _previousProcessNames = current;
            _hasBaselineSnapshot = true;
        }

        foreach (var graph in graphs)
        {
            foreach (var node in graph.Nodes.Where(static n => n.Type == AutomationNodeTypes.TriggerSchedule))
            {
                if (!AutomationTriggers.MatchesDays(node.Get("days"), now.LocalDateTime.DayOfWeek) ||
                    !AutomationGraphValidator.TryParseTime(node.Get("time"), out var at) ||
                    currentTime.Hour != at.Hour || currentTime.Minute != at.Minute)
                {
                    continue;
                }

                var key = $"{graph.Id}/{node.Id}";
                if (_lastScheduleDayByNode.TryGetValue(key, out var lastDay) && lastDay == today)
                {
                    continue;
                }

                // Today's slot is used up either way: a run the cooldown blocks is skipped, not retried later
                // in the same minute.
                _lastScheduleDayByNode[key] = today;
                var scheduled = $"Scheduled {at:HH\\:mm}";
                if (!TryMarkRun(graph, node, now, TimeSpan.Zero, out var mark))
                {
                    ReportCooldownSkip(graph, node, now, TimeSpan.Zero, scheduled);
                    continue;
                }

                runs.Add(RunAsync(graph, node, null, scheduled, dryRun: false, ct, now, mark));
            }
        }

        StartSunTriggers(graphs, now, runs, ct);
        StartHeldTriggers(graphs, now, runs, ct);
        return WhenAllRuns(runs);
    }

    /// <summary>
    /// Sunset and sunrise: once per sun event, in the minute of the sun time plus the offset. An offset of up to 4 h
    /// can move it to the next day (sunset 23:50 + 30 min) or the day before (a 02:55 sunrise − 4 h), so yesterday's
    /// and tomorrow's sun count too. The days filter tests the day it fires.
    /// </summary>
    private void StartSunTriggers(List<AutomationGraph> graphs, DateTimeOffset now, List<Task<AutomationRun>> runs, CancellationToken ct)
    {
        var location = _settingsStore.Current.Location;
        if (!location.IsSet)
        {
            return;
        }

        var today = DateOnly.FromDateTime(now.LocalDateTime);
        foreach (var graph in graphs)
        {
            foreach (var node in graph.Nodes.Where(static n => n.Type == AutomationNodeTypes.TriggerSun))
            {
                foreach (var day in new[] { today.AddDays(-1), today, today.AddDays(1) })
                {
                    if (AutomationTriggers.SunTriggerTime(node, location, day) is not { } hit ||
                        now < hit.At || now >= hit.At + TimeSpan.FromMinutes(1) ||
                        !AutomationTriggers.MatchesDays(node.Get("days"), hit.At.ToLocalTime().DayOfWeek))
                    {
                        continue;
                    }

                    var key = $"{graph.Id}/{node.Id}/sun";
                    if (_lastScheduleDayByNode.TryGetValue(key, out var lastDay) && lastDay == day)
                    {
                        continue;
                    }

                    _lastScheduleDayByNode[key] = day;
                    var detail = AutomationTriggers.DescribeSun(node, hit.Sun);
                    if (!TryMarkRun(graph, node, now, TimeSpan.Zero, out var mark))
                    {
                        ReportCooldownSkip(graph, node, now, TimeSpan.Zero, detail);
                        continue;
                    }

                    var sunEvent = TickEvent(now, node, ("event", node.Get("event") == "sunrise" ? "sunrise" : "sunset"),
                        ("sun", hit.Sun.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture)));
                    runs.Add(RunAsync(graph, node, sunEvent, detail, dryRun: false, ct, now, mark));
                }
            }
        }
    }

    /// <summary>
    /// The triggers that start when a state has held for a while: the volume stays high, nothing plays, a long
    /// session. Each fires once per stretch (<see cref="AutomationHoldTracker"/>).
    /// </summary>
    private void StartHeldTriggers(List<AutomationGraph> graphs, DateTimeOffset now, List<Task<AutomationRun>> runs, CancellationToken ct)
    {
        var effects = EffectsOverride ?? _effects;
        var keys = new HashSet<string>(StringComparer.Ordinal);
        ReceiverFacts? facts = null;
        ListeningSource? source = null;
        var sourceRead = false;
        ListeningSource? Source()
        {
            if (!sourceRead)
            {
                source = effects.GetCurrentSource();
                sourceRead = true;
            }

            return source;
        }

        foreach (var graph in graphs)
        {
            foreach (var node in graph.Nodes.Where(static n => n.Type is AutomationNodeTypes.TriggerVolumeAbove or AutomationNodeTypes.TriggerIdle or AutomationNodeTypes.TriggerLongSession))
            {
                facts ??= effects.GetReceiverFacts();
                if (HeldState(node, facts, Source) is not { } held)
                {
                    continue; // Not set up.
                }

                var key = $"{graph.Id}/{node.Id}/{string.Join("|", node.Config.OrderBy(static kv => kv.Key, StringComparer.Ordinal).Select(static kv => $"{kv.Key}={kv.Value}"))}";
                keys.Add(key);
                if (!_holds.Update(key, held.Holds, now, held.Need, held.Grace, out _))
                {
                    continue;
                }

                if (!TryMarkRun(graph, node, now, TimeSpan.Zero, out var mark))
                {
                    ReportCooldownSkip(graph, node, now, TimeSpan.Zero, held.Detail);
                    continue;
                }

                runs.Add(RunAsync(graph, node, TickEvent(now, node, held.Data), held.Detail, dryRun: false, ct, now, mark));
            }
        }

        _holds.Retain(keys);
    }

    /// <summary>What a held trigger watches now; null when its numbers are not set.</summary>
    internal static (bool Holds, TimeSpan Need, TimeSpan Grace, string Detail, (string Key, object? Value)[] Data)? HeldState(
        AutomationNode node, ReceiverFacts facts, Func<ListeningSource?> source)
    {
        static int? Whole(AutomationNode node, string key, int min, int max) =>
            int.TryParse(node.Get(key), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? Math.Clamp(value, min, max) : null;

        switch (node.Type)
        {
            case AutomationNodeTypes.TriggerVolumeAbove:
            {
                if (Whole(node, "level", 0, 98) is not { } level || Whole(node, "seconds", 1, 3600) is not { } seconds)
                {
                    return null;
                }

                var volume = facts.Volume ?? 0;
                return (facts.IsOn == true && facts.Volume > level, TimeSpan.FromSeconds(seconds), TimeSpan.Zero,
                    $"Volume {volume:0.#} above {level} for {seconds} s",
                    [("volume", Math.Round(volume, 1)), ("level", level), ("seconds", seconds)]);
            }

            case AutomationNodeTypes.TriggerIdle:
            {
                if (Whole(node, "minutes", 1, 1440) is not { } minutes)
                {
                    return null;
                }

                // Unknown (no connection yet) is neither idle nor playing: the stretch starts again.
                var idle = facts.IsOn == false ? node.Get("power") == "any" : facts.IsOn == true && facts.IsPlaying == false;
                return (idle, TimeSpan.FromMinutes(minutes), TimeSpan.Zero,
                    $"Nothing played for {minutes} min",
                    [("minutes", minutes), ("power", facts.IsOn == true ? "on" : "standby")]);
            }

            case AutomationNodeTypes.TriggerLongSession:
            {
                if (Whole(node, "minutes", 1, 1440) is not { } minutes)
                {
                    return null;
                }

                var names = node.Get("source");
                var kind = node.Get("kind");
                var filtered = names.Length > 0 || (kind.Length > 0 && kind != "any");
                var current = filtered || facts.IsOn == true ? source() : null;
                var playing = facts.IsOn == true && facts.IsPlaying == true &&
                              (!filtered || AutomationGraphRunner.SourceMatches(current, names, kind));
                var what = current?.Label ?? "Something";
                return (playing, TimeSpan.FromMinutes(minutes), SessionGap,
                    $"{what} has played for {minutes} min",
                    [("minutes", minutes), ("source", current?.Label), ("kind", current?.Kind)]);
            }

            default:
                return null;
        }
    }

    /// <summary>The volume as the status knows it (the exact one when there is one), 0 included; null when unknown.</summary>
    internal static double? KnownVolume(ReceiverStatus? status) =>
        status is null ? null : status.VolumeExact > 0.01 ? status.VolumeExact : status.Volume;

    /// <summary>A break in a long session shorter than this (a TV that reconnects, a track change) does not end it.</summary>
    public static readonly TimeSpan SessionGap = TimeSpan.FromMinutes(1);

    /// <summary>The event a tick trigger hands its run: its data is what the run's checks see.</summary>
    private static RoomEvent TickEvent(DateTimeOffset now, AutomationNode node, params (string Key, object? Value)[] data) =>
        new(now, EventTelemetryLog.StreamControl, "automation", node.Type, "tick",
            data.Where(static d => d.Value is not null).ToDictionary(static d => d.Key, static d => d.Value));

    private List<AutomationGraph> EnabledGraphs() =>
        (_settingsStore.Current.AutomationGraphs ?? []).Where(static g => g.Enabled).ToList();

    private static string CooldownKey(AutomationGraph graph, AutomationNode trigger) => $"{graph.Id}/{trigger.Id}";

    private bool IsOutOfCooldown(AutomationGraph graph, AutomationNode trigger, DateTimeOffset now, TimeSpan minimum)
    {
        lock (_gate)
        {
            return IsOutOfCooldownLocked(graph, trigger, now, minimum);
        }
    }

    /// <summary>
    /// Checks the cooldown and marks the run in one step: the event loop and the 3-second tick run on different
    /// threads, and both may try to start the same graph.
    /// </summary>
    private bool TryMarkRun(AutomationGraph graph, AutomationNode trigger, DateTimeOffset now, TimeSpan minimum, out CooldownMark mark)
    {
        lock (_gate)
        {
            var key = CooldownKey(graph, trigger);
            mark = new CooldownMark(key, now, _lastRunByTrigger.TryGetValue(key, out var previous) ? previous : null);
            if (!IsOutOfCooldownLocked(graph, trigger, now, minimum))
            {
                return false;
            }

            _lastRunByTrigger[key] = now;
            return true;
        }
    }

    /// <summary>The cooldown mark a run set, and the one before it, so a run that changed nothing can give it back.</summary>
    private readonly record struct CooldownMark(string Key, DateTimeOffset At, DateTimeOffset? Previous);

    /// <summary>
    /// Gives the cooldown back after a run that changed nothing (its checks said no, or it only waited): the cooldown
    /// is there to space out actions, so a test or a "no" must not block the next real run. Only undone while the
    /// mark is still this run's own.
    /// </summary>
    private void ReleaseCooldownMark(CooldownMark mark)
    {
        lock (_gate)
        {
            if (!_lastRunByTrigger.TryGetValue(mark.Key, out var current) || current != mark.At)
            {
                return;
            }

            if (mark.Previous is { } previous)
            {
                _lastRunByTrigger[mark.Key] = previous;
            }
            else
            {
                _lastRunByTrigger.Remove(mark.Key);
            }
        }
    }

    /// <summary>True when a scene, plugin or receiver step ran (or failed trying). Waits and checks do not count.</summary>
    private static bool ActedOnTheRoom(AutomationGraph graph, AutomationRun run) =>
        run.Steps.Any(step => step.Outcome is "ran" or "failed" &&
                              graph.FindNode(step.NodeId) is { } node &&
                              AutomationNodeTypes.Find(node.Type)?.Group == AutomationNodeTypes.GroupAction &&
                              !AutomationGraphRunner.IsWaitStep(node.Type));

    /// <summary>
    /// Says in the activity log that the cooldown blocked a trigger, so a webhook or event that seems to do nothing
    /// can be explained. At most once a minute per automation, so a busy event trigger cannot flood the log.
    /// </summary>
    private void ReportCooldownSkip(AutomationGraph graph, AutomationNode trigger, DateTimeOffset now, TimeSpan minimum, string detail)
    {
        DateTimeOffset last, until;
        var key = CooldownKey(graph, trigger);
        lock (_gate)
        {
            if (!_lastRunByTrigger.TryGetValue(key, out last) ||
                (_lastSkipNoticeByTrigger.TryGetValue(key, out var lastNotice) && now - lastNotice < TimeSpan.FromMinutes(1)))
            {
                return;
            }

            _lastSkipNoticeByTrigger[key] = now;
            var cooldown = TimeSpan.FromSeconds(Math.Clamp(graph.CooldownSeconds, 0, 86400));
            until = last + (cooldown < minimum ? minimum : cooldown);
        }

        var message = $"{detail} → skipped: in its cooldown until {until.LocalDateTime:HH:mm:ss} (last run {last.LocalDateTime:HH:mm:ss}).";
        _logStore.Info($"[Automation] {graph.Name}: {message}");
        ActivityLogged?.Invoke(new AutomationActivityEntry(now, graph.Name, message, Success: false, Skipped: true));
    }

    private bool IsOutOfCooldownLocked(AutomationGraph graph, AutomationNode trigger, DateTimeOffset now, TimeSpan minimum)
    {
        var cooldown = TimeSpan.FromSeconds(Math.Clamp(graph.CooldownSeconds, 0, 86400));
        if (cooldown < minimum)
        {
            cooldown = minimum;
        }

        return !_lastRunByTrigger.TryGetValue(CooldownKey(graph, trigger), out var last) || now - last >= cooldown;
    }

    /// <summary>
    /// Loop breaker: graphs that react to room events can set off each other (scene → power.changed → scene).
    /// After <see cref="LoopRunLimit"/> event-started runs within <see cref="LoopWindow"/>, event triggers pause for
    /// one window. Webhooks are not counted: each one is a call from outside. A run that changed nothing gives its
    /// ticket back (<see cref="ReturnLoopTicket"/>): it cannot have caused a loop, and a check that keeps saying no must
    /// not pause every other event automation. Returns the run's ticket, or null when event triggers are paused.
    /// </summary>
    private LoopTicket? AllowEventRun(DateTimeOffset now, string graphName)
    {
        string? pausedMessage = null;
        lock (_gate)
        {
            if (now < _eventTriggersPausedUntil)
            {
                return null;
            }

            _recentEventRuns.RemoveAll(t => now - t.At > LoopWindow);
            if (_recentEventRuns.Count < LoopRunLimit)
            {
                var ticket = new LoopTicket(now);
                _recentEventRuns.Add(ticket);
                return ticket;
            }

            _eventTriggersPausedUntil = now + LoopWindow;
            _recentEventRuns.Clear();
            pausedMessage = $"Paused event triggers for {LoopWindow.TotalSeconds:0} s: {LoopRunLimit} runs in {LoopWindow.TotalSeconds:0} s looks like a loop (last: '{graphName}').";
        }

        _logStore.Warning($"[Automation] {pausedMessage}");
        ActivityLogged?.Invoke(new AutomationActivityEntry(now, "Loop guard", pausedMessage, false));
        return null;
    }

    private void ReturnLoopTicket(LoopTicket? ticket)
    {
        if (ticket is null)
        {
            return;
        }

        lock (_gate)
        {
            _recentEventRuns.Remove(ticket);
        }
    }

    /// <summary>One event-started run counted by the loop guard (a reference, so the same run's count can be returned).</summary>
    private sealed class LoopTicket(DateTimeOffset at)
    {
        public DateTimeOffset At { get; } = at;
    }

    private async Task<AutomationRun> RunAsync(
        AutomationGraph graph,
        AutomationNode trigger,
        RoomEvent? roomEvent,
        string detail,
        bool dryRun,
        CancellationToken ct,
        DateTimeOffset? at = null,
        CooldownMark? mark = null,
        LoopTicket? ticket = null)
    {
        var effects = dryRun
            ? EffectsOverride ?? _effects
            : new OriginStampingEffects(EffectsOverride ?? _effects, _telemetry, PluginDomains, () => _intelligence?.CaptureSnapshot($"Automation: {graph.Name}"));

        AutomationRun run;
        try
        {
            run = await AutomationGraphRunner.RunAsync(graph, trigger, roomEvent, detail, effects, dryRun, at ?? DateTimeOffset.Now, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            run = new AutomationRun(at ?? DateTimeOffset.Now, graph.Id, graph.Name, detail, dryRun, false, $"{detail} → failed: {ex.Message}", []);
        }

        lock (_gate)
        {
            _lastRunResult[graph.Id] = run;
        }

        // A run that changed nothing gives back its cooldown and its loop-guard count.
        if (!dryRun && !ActedOnTheRoom(graph, run))
        {
            if (mark is { } own)
            {
                ReleaseCooldownMark(own);
            }

            ReturnLoopTicket(ticket);
        }

        if (!dryRun)
        {
            // The event says what the run did (after it ran), so Insights counts only runs that acted. The "automation"
            // origin is stamped by each step right before it changes a domain (OriginStampingEffects): a run that
            // waits or whose checks say no must not hide the user's own changes from event triggers.
            var acted = ActedOnTheRoom(graph, run);
            _telemetry.Record(EventTelemetryLog.StreamControl, "automation", "automation.triggered", AutomationTriggers.AutomationOrigin, new Dictionary<string, object?>
            {
                ["automation"] = graph.Name,
                ["trigger"] = detail,
                ["outcome"] = !run.Success ? "failed" : acted ? "acted" : "nothing",
                ["summary"] = run.Summary,
            });

            if (run.Success)
            {
                _logStore.Info($"[Automation] {graph.Name}: {run.Summary}");
            }
            else
            {
                _logStore.Warning($"[Automation] {graph.Name}: {run.Summary}");
            }

            ActivityLogged?.Invoke(new AutomationActivityEntry(run.At, graph.Name, run.Summary, run.Success));
        }

        RunCompleted?.Invoke(run);
        return run;
    }

    private static HashSet<string> SnapshotRunningProcessNames()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var proc in Process.GetProcesses())
            {
                try
                {
                    if (!string.IsNullOrWhiteSpace(proc.ProcessName))
                    {
                        names.Add(proc.ProcessName);
                    }
                }
                catch
                {
                }
                finally
                {
                    proc.Dispose();
                }
            }
        }
        catch
        {
        }

        return names;
    }

    private static List<string> ParseProcessList(string? raw) =>
        string.IsNullOrWhiteSpace(raw)
            ? []
            : raw.Split([',', ';', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(static s => s.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? s[..^4] : s)
                .Where(static s => !string.IsNullOrWhiteSpace(s))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

    /// <summary>
    /// Stamps the "automation" origin on the domains a step changes right before it runs, so the room events it
    /// causes never start an event trigger, however long the run has waited before the step.
    /// </summary>
    /// <summary>
    /// The origin domains a plugin action can change: the plugin's own (tv for the LG TV, lighting for Hue, else
    /// plugin:&lt;id&gt;), plus the receiver only for a plugin that may control it (<see cref="PluginCapabilities.ReceiverControl"/>).
    /// A Hue-only action must not hide the user's own receiver power-on from event triggers.
    /// </summary>
    private IReadOnlyList<string> PluginDomains(string pluginId)
    {
        var domain = PluginHostService.MapPluginToDomain(pluginId);
        var record = _pluginHost.GetPlugins().FirstOrDefault(p => string.Equals(p.Id, pluginId, StringComparison.OrdinalIgnoreCase));
        return record?.Capabilities.HasFlag(PluginCapabilities.ReceiverControl) == true
            ? [domain, EventTelemetryLog.StreamAvr]
            : [domain];
    }

    /// <summary>
    /// Also saves one undo point per run, right before its first receiver change (a scene, a receiver command, a
    /// learned volume or a fade), so Undo (the app, MCP, or an Undo node later in the run) can put the receiver back.
    /// </summary>
    private sealed class OriginStampingEffects(
        IAutomationEffects inner,
        EventTelemetryLog telemetry,
        Func<string, IReadOnlyList<string>> pluginDomains,
        Action captureUndoPoint) : IAutomationEffects
    {
        private int _undoPointSaved;

        private void SaveUndoPointOnce()
        {
            if (Interlocked.Exchange(ref _undoPointSaved, 1) == 0)
            {
                captureUndoPoint();
            }
        }

        public ReceiverFacts GetReceiverFacts() => inner.GetReceiverFacts();

        public IReadOnlyList<RoomEvent> GetRecentEvents() => inner.GetRecentEvents();

        public string DescribeScene(string sceneId) => inner.DescribeScene(sceneId);

        public string DescribePluginAction(string pluginId, string actionId) => inner.DescribePluginAction(pluginId, actionId);

        public Task RunSceneAsync(string sceneId, CancellationToken ct)
        {
            SaveUndoPointOnce();
            Stamp(EventTelemetryLog.StreamAvr, EventTelemetryLog.StreamTv, EventTelemetryLog.StreamLighting);
            return inner.RunSceneAsync(sceneId, ct);
        }

        public Task<(bool Success, string Message)> RunPluginActionAsync(
            string pluginId, string actionId, IReadOnlyDictionary<string, string>? parameters, CancellationToken ct)
        {
            Stamp([.. pluginDomains(pluginId)]);
            return inner.RunPluginActionAsync(pluginId, actionId, parameters, ct);
        }

        public Task<string> RunReceiverCommandAsync(string command, string value, CancellationToken ct)
        {
            SaveUndoPointOnce();
            Stamp(EventTelemetryLog.StreamAvr);
            return inner.RunReceiverCommandAsync(command, value, ct);
        }

        public Task DelayAsync(TimeSpan delay, CancellationToken ct) => inner.DelayAsync(delay, ct);

        public Task<string> SetLearnedVolumeAsync(int? pinTo, CancellationToken ct)
        {
            SaveUndoPointOnce();
            Stamp(EventTelemetryLog.StreamAvr);
            return inner.SetLearnedVolumeAsync(pinTo, ct);
        }

        public Task<string> FadeVolumeAsync(int target, TimeSpan duration, CancellationToken ct)
        {
            SaveUndoPointOnce();
            Stamp(EventTelemetryLog.StreamAvr);
            return inner.FadeVolumeAsync(target, duration, ct);
        }

        public Task<string> UndoLastChangeAsync(CancellationToken ct)
        {
            Stamp(EventTelemetryLog.StreamAvr);
            return inner.UndoLastChangeAsync(ct);
        }

        public Task<RoomEvent?> WaitForEventAsync(string names, IReadOnlyList<AutomationTriggers.FilterTerm> terms, TimeSpan timeout, CancellationToken ct) =>
            inner.WaitForEventAsync(names, terms, timeout, ct);

        public string DescribeUndo() => inner.DescribeUndo();

        public IReadOnlyList<string>? CheckPluginAction(string pluginId, string actionId, IReadOnlyDictionary<string, string> parameters) =>
            inner.CheckPluginAction(pluginId, actionId, parameters);

        public ListeningSource? GetCurrentSource() => inner.GetCurrentSource();

        public (double Level, bool Pinned)? GetLearnedLevel(string key) => inner.GetLearnedLevel(key);

        public int GetSafeVolume() => inner.GetSafeVolume();

        public PluginStateFacts? GetPluginState(string pluginId) => inner.GetPluginState(pluginId);

        public bool TryUseOncePerDay(string key, DateOnly day, bool use) => inner.TryUseOncePerDay(key, day, use);


        public Task RefreshPluginStateAsync(string pluginId, CancellationToken ct) => inner.RefreshPluginStateAsync(pluginId, ct);

        private void Stamp(params string[] domains)
        {
            foreach (var domain in domains)
            {
                telemetry.MarkOrigin(domain, AutomationTriggers.AutomationOrigin);
            }
        }
    }

    /// <summary>The real room: the receiver, the Smart Scenes and the plugins.</summary>
    private sealed class RoomEffects(AutomationEngineService engine) : IAutomationEffects
    {
        public IReadOnlyList<RoomEvent> GetRecentEvents() => engine._eventBus.GetRecent(200);

        public ReceiverFacts GetReceiverFacts()
        {
            var snapshot = engine._stateStore.Snapshot;
            var status = snapshot.Status;
            if (status is null || !snapshot.IsConnected)
            {
                return new ReceiverFacts(null, null, null);
            }

            var on = status is { IsPoweredOn: true, IsMainZoneOn: true };
            return new ReceiverFacts(
                on, status.InputSource, status.IsMuted,
                HeosPlaying(status), KnownVolume(status),
                ListeningSource.IsPlayingKnown(status, engine._pluginHost.GetPlugins()));
        }

        public PluginStateFacts? GetPluginState(string pluginId)
        {
            var plugin = engine._pluginHost.GetPlugins().FirstOrDefault(p => string.Equals(p.Id, pluginId, StringComparison.OrdinalIgnoreCase));
            return plugin is null
                ? null
                : new PluginStateFacts(plugin.Id, plugin.Name, plugin.IsEnabled && plugin.IsStarted,
                    plugin.Health.ToString().ToLowerInvariant(), plugin.StatusText, plugin.StatusDetails);
        }

        public bool TryUseOncePerDay(string key, DateOnly day, bool use) => engine.OncePerDay.TryUse(key, day, use);

        /// <summary>
        /// Before a plugin-state check: runs the plugin's read-only refresh action (an action id ending in "refresh",
        /// such as hue.refresh or ha.refresh), at most every 30 s, so a light switched in the Hue app is seen. Checks of
        /// the same plugin at the same time share one refresh. A check waits for it at most 3 s; a slower refresh is not
        /// cancelled (the plugin host would count a cancel as the plugin failing) but finishes in the background, and the
        /// check reads the state as the plugin last reported it. A plugin without a refresh action is read as it is.
        /// </summary>
        public async Task RefreshPluginStateAsync(string pluginId, CancellationToken ct)
        {
            var plugin = engine._pluginHost.GetPlugins().FirstOrDefault(p => string.Equals(p.Id, pluginId, StringComparison.OrdinalIgnoreCase));
            var refresh = plugin is { IsEnabled: true, IsStarted: true }
                ? plugin.Actions.FirstOrDefault(static a => a.IsReadOnly == true &&
                    (a.ActionId.Equals("refresh", StringComparison.OrdinalIgnoreCase) || a.ActionId.EndsWith(".refresh", StringComparison.OrdinalIgnoreCase)))
                : null;
            if (plugin is null || refresh is null)
            {
                return;
            }

            Task running;
            lock (engine._gate)
            {
                if (!engine._pluginRefreshInFlight.TryGetValue(plugin.Id, out running!))
                {
                    if (engine._lastPluginRefresh.TryGetValue(plugin.Id, out var last) && DateTimeOffset.UtcNow - last < PluginRefreshEvery)
                    {
                        return;
                    }

                    // Started on the pool: its end takes the gate, so it is listed before it can remove itself.
                    running = Task.Run(() => RunRefreshAsync(plugin.Id, plugin.Name, refresh.ActionId));
                    engine._pluginRefreshInFlight[plugin.Id] = running;
                }
            }

            await Task.WhenAny(running, Task.Delay(engine.PluginRefreshWait, ct));
            ct.ThrowIfCancellationRequested();
        }

        private async Task RunRefreshAsync(string pluginId, string pluginName, string actionId)
        {
            try
            {
                var result = await engine._pluginHost.ExecuteActionAsync(pluginId, actionId, null, engine._stopping);
                if (!result.Success)
                {
                    engine._logStore.Info($"[Automation] Could not refresh {pluginName} before a check: {result.Message}");
                }
            }
            catch (Exception ex)
            {
                engine._logStore.Info($"[Automation] Could not refresh {pluginName} before a check: {ex.Message}");
            }
            finally
            {
                lock (engine._gate)
                {
                    engine._lastPluginRefresh[pluginId] = DateTimeOffset.UtcNow;
                    engine._pluginRefreshInFlight.Remove(pluginId);
                }
            }
        }

        /// <summary>
        /// Null (unknown) for a play state other than play, stop or pause, or when the AVR did not confirm the input: with port 23 down the
        /// status is a synthetic "on, NET" from HEOS alone, while the receiver may play TV audio.
        /// </summary>
        private static bool? HeosPlaying(ReceiverStatus status)
        {
            // Only "play", "stop" and "pause" are known states; HEOS gives "unknown" when it omits the state.
            return !status.IsAvrConfirmed
                ? null
                : status.PlayState?.Trim().ToLowerInvariant() switch
                {
                    "play" => true,
                    "stop" or "pause" => false,
                    _ => null,
                };
        }

        public string DescribeScene(string sceneId) =>
            FindScene(sceneId)?.Name ?? sceneId;

        public string DescribePluginAction(string pluginId, string actionId)
        {
            var plugin = engine._pluginHost.GetPlugins().FirstOrDefault(p => string.Equals(p.Id, pluginId, StringComparison.OrdinalIgnoreCase));
            var action = plugin?.Actions.FirstOrDefault(a => string.Equals(a.ActionId, actionId, StringComparison.OrdinalIgnoreCase));
            return plugin is null ? $"{pluginId}: {actionId}" : $"{plugin.Name}: {action?.DisplayName ?? actionId}";
        }

        public async Task RunSceneAsync(string sceneId, CancellationToken ct)
        {
            var scene = FindScene(sceneId) ?? throw new InvalidOperationException($"No Smart Scene '{sceneId}'.");
            await engine._receiverController.ApplySceneAsync(scene, ct);

            // ApplySceneAsync returns after the receiver part; the scene's plugin chain runs in the background.
            // Wait for it, so the next node runs after the whole scene (e.g. a Hue step after the scene's own dim).
            await engine._pluginHost.WhenSceneActionsDoneAsync(scene.Id, ct);
        }

        public async Task<(bool Success, string Message)> RunPluginActionAsync(
            string pluginId, string actionId, IReadOnlyDictionary<string, string>? parameters, CancellationToken ct)
        {
            var result = await engine._pluginHost.ExecuteActionAsync(pluginId, actionId, parameters, ct);
            return (result.Success, result.Message);
        }

        public async Task<string> RunReceiverCommandAsync(string command, string value, CancellationToken ct)
        {
            var receiver = engine._receiverController;
            switch (command)
            {
                case "power_on":
                    await receiver.SetPowerAsync(true, ct);
                    return "Receiver on";
                case "power_off":
                    await receiver.SetPowerAsync(false, ct);
                    return "Receiver standby";
                case "mute":
                    await receiver.SetMuteAsync(true, ct);
                    return "Receiver muted";
                case "unmute":
                    await receiver.SetMuteAsync(false, ct);
                    return "Receiver unmuted";
                case "volume":
                {
                    var (level, note) = CapAtSafeVolume(value);
                    await receiver.SetVolumeAsync(level, ct);
                    return $"Receiver volume {level}{note}";
                }
                case "input":
                    await receiver.SetInputSourceAsync(value, ct);
                    return $"Receiver input {DenonCatalog.GetFriendlyInputName(value)}";
                case "sound_mode":
                    await receiver.SetSoundModeAsync(value, ct);
                    return $"Receiver sound mode {value}";
                case "zone2_on":
                    await receiver.SetZone2PowerAsync(true, ct);
                    return "Zone 2 on";
                case "zone2_off":
                    await receiver.SetZone2PowerAsync(false, ct);
                    return "Zone 2 off";
                case "zone2_volume":
                {
                    var (level, note) = CapAtSafeVolume(value);
                    await receiver.SetZone2VolumeAsync(level, ct);
                    return $"Zone 2 volume {level}{note}";
                }
                case "zone2_source":
                    await receiver.SetZone2SourceAsync(value, ct);
                    return $"Zone 2 source {DenonCatalog.GetFriendlyZone2SourceName(value)}";
                case "zone2_mute":
                    await receiver.SetZone2MuteAsync(true, ct);
                    return "Zone 2 muted";
                case "zone2_unmute":
                    await receiver.SetZone2MuteAsync(false, ct);
                    return "Zone 2 unmuted";
                case "group_with":
                {
                    var own = await receiver.GetOwnHeosPlayerAsync(ct);
                    var members = await receiver.ResolveHeosPlayerIdsAsync(value.Split(','), ct);
                    await receiver.SetHeosGroupAsync([own.PlayerId, .. members.Where(p => p != own.PlayerId)], ct);
                    return $"HEOS group: {own.Name} with {value.Trim()}";
                }
                case "ungroup":
                {
                    var own = await receiver.GetOwnHeosPlayerAsync(ct);
                    await receiver.LeaveHeosGroupAsync(own.PlayerId, ct);
                    return $"{own.Name} plays alone";
                }
                case "sleep_timer":
                {
                    // "off" or 0 ends it; otherwise minutes, 1–120 (the receiver's range).
                    var minutes = AutomationGraphValidator.SleepMinutes(value);
                    await receiver.SetSleepTimerAsync(minutes, ct);
                    return minutes is { } m ? $"Sleep timer {m} min" : "Sleep timer off";
                }
                case "dynamic_volume":
                {
                    var mode = AutomationGraphValidator.DynamicVolumeMode(value)
                               ?? throw new InvalidOperationException($"'{value}' is not a Dynamic Volume setting (off, light, medium, heavy).");
                    await receiver.SetDynamicVolumeAsync(mode, ct);
                    return $"Dynamic Volume {mode}";
                }
                case "dynamic_eq":
                {
                    var on = AutomationGraphValidator.OnOff(value)
                             ?? throw new InvalidOperationException($"Dynamic EQ takes on or off, not '{value}'.");
                    await receiver.SetDynamicEqAsync(on, ct);
                    return on ? "Dynamic EQ on" : "Dynamic EQ off";
                }
                case "group_volume":
                {
                    var own = await receiver.GetOwnHeosPlayerAsync(ct);
                    var groups = await receiver.RefreshHeosGroupsAsync(ct);
                    var group = groups.GroupOf(own.PlayerId)
                        ?? throw new InvalidOperationException($"{own.Name} is not in a HEOS group.");
                    var (level, note) = CapAtSafeVolume(value);
                    await receiver.SetHeosGroupVolumeAsync(group.GroupId, level, ct);
                    return $"HEOS group volume {level}{note}";
                }
                default:
                    throw new InvalidOperationException($"Unknown receiver command '{command}'.");
            }
        }

        /// <summary>The volume a node asks for, capped at the safe volume (Settings → MCP), and a note when it was capped.</summary>
        private (int Level, string Note) CapAtSafeVolume(string value)
        {
            var requested = int.Parse(value, NumberStyles.Integer, CultureInfo.InvariantCulture);
            var ceiling = Math.Clamp(engine._settingsStore.Current.Mcp.MaxSafeVolume, 15, 98);
            var level = Math.Clamp(requested, 0, ceiling);
            return (level, level < requested ? $" (capped from {requested} at the safe volume {ceiling})" : string.Empty);
        }

        public Task DelayAsync(TimeSpan delay, CancellationToken ct) => Task.Delay(delay, ct);

        public Task<string> SetLearnedVolumeAsync(int? pinTo, CancellationToken ct) =>
            engine._volumeMemory?.ApplyLearnedNowAsync(AutomationTriggers.AutomationOrigin, ct, pinTo)
            ?? throw new InvalidOperationException("Volume memory is not running.");

        public ListeningSource? GetCurrentSource()
        {
            var snapshot = engine._stateStore.Snapshot;
            return ListeningSource.From(snapshot.IsConnected ? snapshot.Status : null, engine._pluginHost.GetPlugins());
        }

        public (double Level, bool Pinned)? GetLearnedLevel(string key) =>
            engine._volumeMemory?.Store.Find(key) is { } learned ? (learned.Level, learned.Pinned) : null;

        public int GetSafeVolume() => Math.Clamp(engine._settingsStore.Current.Mcp.MaxSafeVolume, 15, 98);

        /// <summary>The shortest time between two fade steps.</summary>
        private static readonly TimeSpan MinFadeStep = TimeSpan.FromMilliseconds(500);

        public async Task<string> FadeVolumeAsync(int target, TimeSpan duration, CancellationToken ct)
        {
            var ceiling = GetSafeVolume();
            var level = Math.Clamp(target, 0, ceiling);
            var note = level < target ? $" (capped from {target} at the safe volume {ceiling})" : string.Empty;
            if (GetReceiverFacts() is not { IsOn: true, Volume: { } from })
            {
                throw new InvalidOperationException("The receiver is not on, so there is no volume to fade.");
            }

            var start = (int)Math.Round(from);
            var delta = level - start;
            if (delta == 0)
            {
                return $"Volume already {level}{note}";
            }

            // One whole step at a time when there is time for it; bigger steps on a short fade. The steps update the
            // known status without a full read, so a turn of the knob in between shows as a jump.
            var steps = Math.Max(1, Math.Min(Math.Abs(delta), (int)(duration / MinFadeStep)));
            var interval = duration / steps;
            var last = (double)start;
            var clock = Stopwatch.StartNew();
            for (var i = 1; i <= steps; i++)
            {
                // Step i is due at i × interval from the start: the time the receiver takes for a step is not added.
                var wait = (interval * i) - clock.Elapsed;
                if (wait > TimeSpan.Zero)
                {
                    await Task.Delay(wait, ct);
                }

                if (KnownVolume(engine._stateStore.Snapshot.Status) is { } now && Math.Abs(now - last) > 1.5)
                {
                    return $"Fade stopped at {now:0.#}: the volume was turned by hand";
                }

                var stepLevel = start + (int)Math.Round(delta * (double)i / steps);
                var lastStep = i == steps;
                // The origin stamp lasts a few seconds: stamp every step, so a long fade's own volume events stay the
                // automation's (they must not start an event trigger or count as a person's change).
                engine._telemetry.MarkOrigin(EventTelemetryLog.StreamAvr, AutomationTriggers.AutomationOrigin);
                await engine._receiverController.SetVolumeAsync(stepLevel, ct, logSuccess: lastStep, refreshStatus: lastStep);
                last = stepLevel;
            }

            return $"Volume faded from {start} to {level}{note} in {duration.TotalSeconds:0} s";
        }

        public async Task<RoomEvent?> WaitForEventAsync(string names, IReadOnlyList<AutomationTriggers.FilterTerm> terms, TimeSpan timeout, CancellationToken ct)
        {
            var hit = new TaskCompletionSource<RoomEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
            var since = DateTimeOffset.Now;
            using var subscription = engine._eventBus.Subscribe(e =>
            {
                // The bus hands queued events to the subscribers of the moment: one from before the wait must not count.
                if (e.Timestamp >= since && AutomationTriggers.EventNameMatches(e.Event, names) && AutomationTriggers.FilterMatches(e, terms))
                {
                    hit.TrySetResult(e);
                }
            });
            try
            {
                return await hit.Task.WaitAsync(timeout, ct);
            }
            catch (TimeoutException)
            {
                return null;
            }
        }

        public async Task<string> UndoLastChangeAsync(CancellationToken ct)
        {
            var intelligence = engine._intelligence ?? throw new InvalidOperationException("Undo is not available.");
            var (ok, message) = await intelligence.RestoreLastSnapshotAsync(GetSafeVolume(), ct);
            return ok ? message : throw new InvalidOperationException(message);
        }

        public string DescribeUndo() =>
            engine._intelligence?.LastSnapshot is { } snapshot
                ? $"Undo: back to before '{snapshot.Reason}' ({(snapshot.IsPoweredOn ? "on" : "standby")}, volume {Math.Min(snapshot.Volume, GetSafeVolume())}, input {snapshot.InputSource})"
                : "Undo (nothing to undo now)";

        public IReadOnlyList<string>? CheckPluginAction(string pluginId, string actionId, IReadOnlyDictionary<string, string> parameters) =>
            engine._pluginHost.CheckActionParameters(pluginId, actionId, parameters);

        private ScenePreset? FindScene(string sceneId) =>
            engine._settingsStore.Current.Receiver.Scenes.FirstOrDefault(s => string.Equals(s.Id, sceneId, StringComparison.OrdinalIgnoreCase));
    }
}
