using System.Globalization;
using Denon.App.Core.Models;

namespace Denon.App.Core.Services;

/// <summary>What a run did at one node. <see cref="Outcome"/>: ran, yes, no, failed, skipped or would-run.</summary>
public sealed record AutomationStep(string NodeId, string Outcome, string Message);

public sealed record AutomationRun(
    DateTimeOffset At,
    string GraphId,
    string GraphName,
    string Trigger,
    bool DryRun,
    bool Success,
    string Summary,
    IReadOnlyList<AutomationStep> Steps);

/// <summary>
/// The receiver as a condition sees it. Null values are unknown (no connection yet). <paramref name="IsHeosPlaying"/>
/// is true when HEOS plays (play state "play"), false when it is stopped or paused. <paramref name="IsPlaying"/>:
/// something plays now (false in standby; a paused cast app or HEOS is not playing; another input always plays while
/// the receiver is on).
/// </summary>
public sealed record ReceiverFacts(bool? IsOn, string? Input, bool? IsMuted, bool? IsHeosPlaying = null, double? Volume = null, bool? IsPlaying = null);

/// <summary>
/// A plugin as the Plugin state check sees it. <paramref name="Health"/> is lower case: connected, idle, warning,
/// error or disabled. <paramref name="Details"/> are the structured details of its last status report.
/// </summary>
public sealed record PluginStateFacts(string Id, string Name, bool IsRunning, string Health, string StatusText, IReadOnlyDictionary<string, string> Details);

/// <summary>
/// What a check needs to know about the run: the graph (a group finds its checks in it) and whether it is a dry run
/// (a dry run does not use up Once a day). A group puts the answers of its checks in <see cref="SubSteps"/>.
/// </summary>
public sealed class AutomationCheckContext(AutomationGraph graph, bool dryRun)
{
    public AutomationGraph Graph { get; } = graph;

    public bool DryRun { get; } = dryRun;

    public List<AutomationStep> SubSteps { get; } = [];

    internal int Depth { get; set; }
}

/// <summary>What a run can read and change. The engine passes the real room; tests pass a fake.</summary>
public interface IAutomationEffects
{
    ReceiverFacts GetReceiverFacts();

    string DescribeScene(string sceneId);

    string DescribePluginAction(string pluginId, string actionId);

    /// <summary>Runs a Smart Scene. Throws when it fails.</summary>
    Task RunSceneAsync(string sceneId, CancellationToken ct);

    Task<(bool Success, string Message)> RunPluginActionAsync(string pluginId, string actionId, IReadOnlyDictionary<string, string>? parameters, CancellationToken ct);

    /// <summary>Sends one receiver command and returns what it did. Throws when it fails.</summary>
    Task<string> RunReceiverCommandAsync(string command, string value, CancellationToken ct);

    Task DelayAsync(TimeSpan delay, CancellationToken ct);

    /// <summary>
    /// Sets the learned volume of what plays now (Volume memory) and returns what it did; with <paramref name="pinTo"/>
    /// it pins that source's level there first. Throws when it fails.
    /// </summary>
    Task<string> SetLearnedVolumeAsync(int? pinTo, CancellationToken ct);

    /// <summary>What plays through the receiver now, as Volume memory names it; null in standby or while not known.</summary>
    ListeningSource? GetCurrentSource();

    /// <summary>The Volume memory level of a source (and whether it is pinned); null when it has none.</summary>
    (double Level, bool Pinned)? GetLearnedLevel(string key);

    /// <summary>The safe volume (Settings → MCP) that receiver volumes, pins and learned levels are capped at.</summary>
    int GetSafeVolume();

    /// <summary>The latest room events, newest first (the bus keeps the last 200).</summary>
    IReadOnlyList<RoomEvent> GetRecentEvents();

    /// <summary>What a plugin reports now; null when no plugin has that id.</summary>
    PluginStateFacts? GetPluginState(string pluginId);

    /// <summary>
    /// Once a day: true when <paramref name="key"/> has not had <paramref name="day"/> yet. With
    /// <paramref name="use"/>, the day is used up now.
    /// </summary>
    bool TryUseOncePerDay(string key, DateOnly day, bool use);

    /// <summary>
    /// Before a plugin-state check: lets the plugin read its device again (at most every 30 s), so the check sees a
    /// change made outside the app. Does nothing for a plugin that cannot refresh.
    /// </summary>
    Task RefreshPluginStateAsync(string pluginId, CancellationToken ct);

    /// <summary>
    /// Moves the receiver volume to <paramref name="target"/> (0–98, capped at the safe volume) step by step over
    /// <paramref name="duration"/> and returns what it did. Stops early when the volume is turned by hand. Throws when
    /// it fails.
    /// </summary>
    Task<string> FadeVolumeAsync(int target, TimeSpan duration, CancellationToken ct);

    /// <summary>The first room event from now on that matches, or null when <paramref name="timeout"/> runs out.</summary>
    Task<RoomEvent?> WaitForEventAsync(string names, IReadOnlyList<AutomationTriggers.FilterTerm> terms, TimeSpan timeout, CancellationToken ct);

    /// <summary>Puts the receiver back from the last undo point and returns what it did. Throws when there is none or it fails.</summary>
    Task<string> UndoLastChangeAsync(CancellationToken ct);

    /// <summary>For a dry run: what Undo would restore, or that there is nothing to undo.</summary>
    string DescribeUndo();

    /// <summary>
    /// What is wrong with a plugin action's parameters (an unknown name, a missing required one, a device the plugin
    /// does not know); null when it cannot be told (the plugin is not running).
    /// </summary>
    IReadOnlyList<string>? CheckPluginAction(string pluginId, string actionId, IReadOnlyDictionary<string, string> parameters);
}

/// <summary>Walks an automation graph from one trigger. See docs/automation-graphs.md, "How a run works".</summary>
public static class AutomationGraphRunner
{
    public const int MaxSteps = 100;

    public static async Task<AutomationRun> RunAsync(
        AutomationGraph graph,
        AutomationNode trigger,
        RoomEvent? roomEvent,
        string triggerDetail,
        IAutomationEffects effects,
        bool dryRun,
        DateTimeOffset now,
        CancellationToken ct,
        Func<TimeSpan>? elapsed = null)
    {
        // Conditions are checked when they are reached: a Wait or a slow step before a time window moves the clock.
        // `now` is the run's start; `elapsed` is the real time since then (tests can pass their own).
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        elapsed ??= () => System.Diagnostics.Stopwatch.GetElapsedTime(started);
        var steps = new List<AutomationStep> { new(trigger.Id, dryRun ? "would-run" : "ran", triggerDetail) };
        var done = new List<string>();
        var success = true;
        var stoppedAtLimit = false;
        var eventForConditions = roomEvent ?? new RoomEvent(now, "control", "automation", "manual", "desktop_ui", null);

        async Task FollowAsync(AutomationNode node, string port)
        {
            foreach (var edge in graph.Edges.Where(e => e.From == node.Id && e.Port == port).ToList())
            {
                if (graph.FindNode(edge.To) is { } next)
                {
                    await VisitAsync(next);
                }
            }
        }

        async Task VisitAsync(AutomationNode node)
        {
            ct.ThrowIfCancellationRequested();
            if (steps.Count >= MaxSteps)
            {
                stoppedAtLimit = true;
                return;
            }

            if (AutomationNodeTypes.IsCondition(node.Type))
            {
                foreach (var pluginId in PluginIdsChecked(graph, node))
                {
                    await effects.RefreshPluginStateAsync(pluginId, ct);
                }

                var context = new AutomationCheckContext(graph, dryRun);
                var (pass, why) = Evaluate(node, eventForConditions, effects, now + elapsed(), context);
                // A group's checks first, then its answer: "nothing to do" quotes the last answer, the group's.
                steps.AddRange(context.SubSteps);
                steps.Add(new(node.Id, pass ? "yes" : "no", why));
                await FollowAsync(node, pass ? AutomationNodeTypes.PortYes : AutomationNodeTypes.PortNo);
                return;
            }

            if (AutomationNodeTypes.Find(node.Type)?.Group != AutomationNodeTypes.GroupAction)
            {
                steps.Add(new(node.Id, "skipped", "Not an action or a condition."));
                return;
            }

            if (node.Type == AutomationNodeTypes.ActionWaitEvent)
            {
                await WaitForEventAsync(node);
                return;
            }

            try
            {
                var message = dryRun ? Describe(node, effects) : await ExecuteAsync(node, effects, ct);
                steps.Add(new(node.Id, dryRun ? "would-run" : "ran", message));
                if (!IsWaitStep(node.Type))
                {
                    done.Add(message);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                success = false;
                steps.Add(new(node.Id, "failed", ex.Message));
                return; // A failed step ends its branch.
            }

            await FollowAsync(node, AutomationNodeTypes.PortOut);
        }

        // Wait for an event: yes when one came, no when the time ran out. A dry run does not wait; it shows both.
        async Task WaitForEventAsync(AutomationNode node)
        {
            var names = node.Get("event");
            var seconds = WaitEventSeconds(node);
            var filter = node.Get("filter");
            var what = $"{names}{(filter.Length > 0 ? $" ({filter})" : string.Empty)}";
            if (dryRun)
            {
                steps.Add(new(node.Id, "would-run", $"Would wait up to {seconds} s for {what}; a dry run shows both branches"));
                await FollowAsync(node, AutomationNodeTypes.PortYes);
                await FollowAsync(node, AutomationNodeTypes.PortNo);
                return;
            }

            RoomEvent? hit;
            try
            {
                hit = await effects.WaitForEventAsync(names, AutomationTriggers.ParseFilter(filter), TimeSpan.FromSeconds(seconds), ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                success = false;
                steps.Add(new(node.Id, "failed", ex.Message));
                return;
            }

            steps.Add(hit is null
                ? new(node.Id, "no", $"No {what} within {seconds} s.")
                : new(node.Id, "yes", $"{hit.Event} from {hit.Device} came."));
            await FollowAsync(node, hit is null ? AutomationNodeTypes.PortNo : AutomationNodeTypes.PortYes);
        }

        await FollowAsync(trigger, AutomationNodeTypes.PortOut);

        if (stoppedAtLimit)
        {
            success = false;
            steps.Add(new(trigger.Id, "failed", $"Stopped after {MaxSteps} steps."));
        }

        var failed = steps.Where(static s => s.Outcome == "failed").Select(static s => s.Message).FirstOrDefault();
        // Nothing ran: the last check that answered says why (a "no", or a "yes" with nothing connected to it).
        var stoppedBy = done.Count == 0 ? steps.LastOrDefault(static s => s.Outcome is "no" or "yes") : null;
        var summary = failed is not null
            ? $"{triggerDetail} → failed: {failed}"
            : done.Count > 0
                ? $"{triggerDetail} → {(dryRun ? "would run " : string.Empty)}{string.Join(" + ", done)}"
                : stoppedBy is not null
                    ? $"{triggerDetail} → nothing to do: {stoppedBy.Message}"
                    : $"{triggerDetail} → no actions connected";

        return new AutomationRun(now, graph.Id, graph.Name, triggerDetail, dryRun, success, summary, steps);
    }

    /// <summary>
    /// Checks a condition node. Returns the answer and a short reason. Without <paramref name="context"/> (a single
    /// check outside a run) Once a day only looks and a group cannot find its checks.
    /// </summary>
    public static (bool Pass, string Why) Evaluate(
        AutomationNode node, RoomEvent roomEvent, IAutomationEffects effects, DateTimeOffset now, AutomationCheckContext? context = null)
    {
        switch (node.Type)
        {
            case AutomationNodeTypes.ConditionPlugin:
                return EvaluatePlugin(node, effects);

            case AutomationNodeTypes.ConditionOncePerDay:
            {
                var day = OncePerDayDay(node, now);
                var key = $"{context?.Graph.Id ?? string.Empty}/{node.Id}";
                var use = context is { DryRun: false };
                return effects.TryUseOncePerDay(key, day, use)
                    ? (true, use ? $"Yes: the first time on {day:yyyy-MM-dd}." : $"Yes: not used yet on {day:yyyy-MM-dd} (a dry run does not use it).")
                    : (false, $"No: it already said yes on {day:yyyy-MM-dd}.");
            }

            case AutomationNodeTypes.ConditionGroup:
                return EvaluateGroup(node, roomEvent, effects, now, context);

            case AutomationNodeTypes.ConditionEvent:
            {
                var filter = node.Get("filter");
                var pass = AutomationTriggers.FilterMatches(roomEvent, AutomationTriggers.ParseFilter(filter));
                return (pass, pass ? $"The event data matches {filter}." : $"The event data does not match {filter}.");
            }

            case AutomationNodeTypes.ConditionRecentEvent:
            {
                var names = node.Get("event");
                if (names.Length == 0 ||
                    !int.TryParse(node.Get("seconds"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds) || seconds < 1)
                {
                    return (false, "The recent event check is not set.");
                }

                var since = now - TimeSpan.FromSeconds(seconds);
                var terms = AutomationTriggers.ParseFilter(node.Get("filter"));
                var hit = effects.GetRecentEvents().FirstOrDefault(e =>
                    e.Timestamp >= since &&
                    !ReferenceEquals(e, roomEvent) &&
                    AutomationTriggers.EventNameMatches(e.Event, names) &&
                    AutomationTriggers.FilterMatches(e, terms));
                if (hit is null)
                {
                    return (false, $"No {names} in the last {seconds} s.");
                }

                var ago = Math.Max(0, (now - hit.Timestamp).TotalSeconds);
                return (true, $"Yes: {hit.Event} from {hit.Device} {ago:0} s ago.");
            }

            case AutomationNodeTypes.ConditionSource:
            {
                var current = effects.GetCurrentSource();
                if (current is null)
                {
                    return (false, "Nothing known plays now (the receiver is in standby, or the TV has not said what plays).");
                }

                var what = $"{current.Label} ({KindLabel(current.Kind)})";
                return SourceMatches(current, node.Get("source"), node.Get("kind"))
                    ? (true, $"Yes: {what} plays now.")
                    : (false, $"No: {what} plays now.");
            }

            case AutomationNodeTypes.ConditionTime:
            {
                var local = now.LocalDateTime;
                if (!AutomationTriggers.MatchesDays(node.Get("days"), local.DayOfWeek))
                {
                    return (false, $"Not on {node.Get("days")}.");
                }

                if (!AutomationGraphValidator.TryParseTime(node.Get("from"), out var from) ||
                    !AutomationGraphValidator.TryParseTime(node.Get("to"), out var to))
                {
                    return (false, "The time window is not set.");
                }

                var time = TimeOnly.FromDateTime(local);
                var inside = from <= to ? time >= from && time < to : time >= from || time < to;
                var window = $"{from:HH\\:mm}–{to:HH\\:mm}";
                return (inside, inside ? $"{time:HH\\:mm} is inside {window}." : $"{time:HH\\:mm} is outside {window}.");
            }

            case AutomationNodeTypes.ConditionReceiver:
            {
                var facts = effects.GetReceiverFacts();
                var reasons = new List<string>();
                var pass = true;

                switch (node.Get("power"))
                {
                    case "on" or "standby" or "idle" when facts.IsOn is null:
                        return (false, "The receiver state is not known yet.");
                    case "on" when facts.IsOn == false:
                        pass = false; reasons.Add("the receiver is in standby");
                        break;
                    case "standby" when facts.IsOn == true:
                        pass = false; reasons.Add("the receiver is on");
                        break;
                    case "idle" when facts.IsOn == true && !IsIdleWhileOn(facts):
                        // On another input a TV or player may be on: the app cannot see that, so it is not idle.
                        pass = false;
                        reasons.Add(!DenonCatalog.InputMatches(facts.Input, "NET")
                            ? $"the receiver is on, on the {facts.Input ?? "unknown"} input"
                            : facts.IsHeosPlaying is null
                                ? "the receiver is on and the HEOS state is not known"
                                : "the receiver is on and HEOS is playing");
                        break;
                }

                var input = node.Get("input");
                if (input.Length > 0 && !DenonCatalog.InputMatches(facts.Input, input))
                {
                    pass = false; reasons.Add($"the input is {facts.Input ?? "unknown"}, not {input}");
                }

                var minText = node.Get("minVolume");
                var maxText = node.Get("maxVolume");
                if (minText.Length > 0 || maxText.Length > 0)
                {
                    var hasMin = double.TryParse(minText, NumberStyles.Float, CultureInfo.InvariantCulture, out var min);
                    var hasMax = double.TryParse(maxText, NumberStyles.Float, CultureInfo.InvariantCulture, out var max);
                    if (facts.Volume is not { } volume)
                    {
                        pass = false; reasons.Add("the volume is not known");
                    }
                    else if ((hasMin && volume < min) || (hasMax && volume > max))
                    {
                        pass = false;
                        reasons.Add($"the volume is {volume:0.#}, not {(hasMin && hasMax ? $"{min:0.#}–{max:0.#}" : hasMin ? $"{min:0.#} or more" : $"{max:0.#} or less")}");
                    }
                }

                switch (node.Get("muted"))
                {
                    case "yes" when facts.IsMuted != true:
                        pass = false; reasons.Add(facts.IsMuted is null ? "the mute state is not known" : "the receiver is not muted");
                        break;
                    case "no" when facts.IsMuted != false:
                        // Unknown (no connection yet) is not "not muted", as unknown is not "muted" above.
                        pass = false; reasons.Add(facts.IsMuted is null ? "the mute state is not known" : "the receiver is muted");
                        break;
                }

                if (pass)
                {
                    // Say what matched, so "nothing to do" after a yes with nothing connected reads well.
                    var matched = new List<string>();
                    if (node.Get("power") is "on" or "standby" or "idle")
                    {
                        matched.Add(facts.IsOn != true ? "the receiver is in standby"
                            : node.Get("power") == "idle" ? "the receiver is on and HEOS plays nothing"
                            : "the receiver is on");
                    }

                    if (input.Length > 0)
                    {
                        matched.Add($"the input is {facts.Input}");
                    }

                    if (node.Get("muted") is "yes" or "no")
                    {
                        matched.Add(facts.IsMuted == true ? "it is muted" : "it is not muted");
                    }

                    if ((minText.Length > 0 || maxText.Length > 0) && facts.Volume is { } heard)
                    {
                        matched.Add($"the volume is {heard:0.#}");
                    }

                    return (true, matched.Count == 0 ? "The receiver matches." : "Yes: " + string.Join(", ", matched) + ".");
                }

                return (false, "No: " + string.Join(", ", reasons) + ".");
            }

            default:
                return (false, $"Unknown condition '{node.Type}'.");
        }
    }

    /// <summary>
    /// True when <paramref name="current"/> is one of <paramref name="names"/> (a|b or a,b; empty for any) and of
    /// <paramref name="kind"/> (empty or "any" for any). Nothing known never matches.
    /// </summary>
    internal static bool SourceMatches(ListeningSource? current, string names, string kind)
    {
        if (current is null)
        {
            return false;
        }

        var wanted = names.Split(['|', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var kindOk = kind.Length == 0 || kind == "any" || string.Equals(kind, current.Kind, StringComparison.OrdinalIgnoreCase);
        var nameOk = wanted.Length == 0 || wanted.Any(n => string.Equals(n, current.Label, StringComparison.OrdinalIgnoreCase));
        return kindOk && nameOk;
    }

    /// <summary>The day Once a day counts in: the local date, moved back by the "day starts at" time.</summary>
    internal static DateOnly OncePerDayDay(AutomationNode node, DateTimeOffset now)
    {
        var local = now.LocalDateTime;
        if (AutomationGraphValidator.TryParseTime(node.Get("resetAt"), out var start))
        {
            local -= start.ToTimeSpan();
        }

        return DateOnly.FromDateTime(local);
    }

    /// <summary>The plugins a check reads: a Plugin state check's, and those of the checks a group asks (groups in groups too).</summary>
    internal static IReadOnlyList<string> PluginIdsChecked(AutomationGraph graph, AutomationNode node)
    {
        var ids = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void Collect(AutomationNode current, int depth)
        {
            if (depth > MaxGroupDepth || !seen.Add(current.Id))
            {
                return;
            }

            if (current.Type == AutomationNodeTypes.ConditionPlugin && current.Get("pluginId") is { Length: > 0 } pluginId &&
                !ids.Contains(pluginId, StringComparer.OrdinalIgnoreCase))
            {
                ids.Add(pluginId);
            }
            else if (current.Type == AutomationNodeTypes.ConditionGroup)
            {
                foreach (var id in GroupCheckIds(current))
                {
                    if (graph.FindNode(id) is { } inner)
                    {
                        Collect(inner, depth + 1);
                    }
                }
            }
        }

        Collect(node, 0);
        return ids;
    }

    /// <summary>The node ids a group asks, in order: comma-separated, blanks and repeats left out.</summary>
    public static IReadOnlyList<string> GroupCheckIds(AutomationNode node) =>
        node.Get("checks").Split([',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.Ordinal)
            .ToList();

    /// <summary>The deepest a group may ask groups that ask groups (the validator refuses a loop of groups).</summary>
    private const int MaxGroupDepth = 8;

    private static (bool Pass, string Why) EvaluateGroup(
        AutomationNode node, RoomEvent roomEvent, IAutomationEffects effects, DateTimeOffset now, AutomationCheckContext? context)
    {
        var ids = GroupCheckIds(node);
        if (context is null || ids.Count == 0)
        {
            return (false, context is null ? "A group is checked only in a run." : "The group names no checks.");
        }

        if (context.Depth >= MaxGroupDepth)
        {
            return (false, "Groups inside groups go too deep.");
        }

        var any = node.Get("mode") == "any";
        context.Depth++;
        try
        {
            foreach (var id in ids)
            {
                if (context.Graph.FindNode(id) is not { } check || !AutomationNodeTypes.IsCondition(check.Type))
                {
                    return (false, $"No: the check '{id}' is not on the canvas.");
                }

                var (pass, why) = Evaluate(check, roomEvent, effects, now, context);
                context.SubSteps.Add(new(check.Id, pass ? "yes" : "no", why));
                if (any && pass)
                {
                    return (true, $"Yes: one check says yes ({Bare(why)}).");
                }

                if (!any && !pass)
                {
                    return (false, $"No: one check says no ({Bare(why)}).");
                }
            }
        }
        finally
        {
            context.Depth--;
        }

        return any
            ? (false, ids.Count == 1 ? "No: the check says no." : $"No: none of the {ids.Count} checks says yes.")
            : (true, ids.Count == 1 ? "Yes: the check says yes." : $"Yes: all {ids.Count} checks say yes.");

        // "No: the receiver is on." → "the receiver is on"
        static string Bare(string why)
        {
            var text = why.StartsWith("Yes: ", StringComparison.Ordinal) ? why[5..] : why.StartsWith("No: ", StringComparison.Ordinal) ? why[4..] : why;
            return text.TrimEnd('.');
        }
    }

    private static (bool Pass, string Why) EvaluatePlugin(AutomationNode node, IAutomationEffects effects)
    {
        var id = node.Get("pluginId");
        if (effects.GetPluginState(id) is not { } plugin)
        {
            return (false, $"No: there is no plugin '{id}'.");
        }

        if (!plugin.IsRunning)
        {
            return (false, $"No: {plugin.Name} is not running.");
        }

        var state = node.Get("state");
        var connected = plugin.Health == "connected";
        if ((state == "connected" && !connected) || (state == "not_connected" && connected))
        {
            return (false, $"No: {plugin.Name} is {plugin.Health}.");
        }

        var filter = node.Get("filter");
        var terms = AutomationTriggers.ParseFilter(filter);
        if (terms.Count > 0)
        {
            var data = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            foreach (var (key, value) in plugin.Details)
            {
                data[key] = value;
            }

            data["health"] = plugin.Health;
            data["status"] = plugin.StatusText;
            var details = new RoomEvent(DateTimeOffset.Now, "plugin", plugin.Id, "plugin.state", "plugin", data);
            if (!AutomationTriggers.FilterMatches(details, terms))
            {
                // Say what the plugin reports for the keys the filter tests, so a wrong key or value shows.
                var seen = terms.Select(static t => t.Key).Distinct(StringComparer.OrdinalIgnoreCase)
                    .Select(k => $"{k}={(data.TryGetValue(k, out var v) && v is not null ? v : "(none)")}");
                return (false, $"No: {plugin.Name} reports {string.Join(", ", seen)}, not {filter}.");
            }
        }

        return (true, $"Yes: {plugin.Name} is {plugin.Health}{(terms.Count > 0 ? $" and matches {filter}" : string.Empty)}.");
    }

    /// <summary>
    /// The longest a run from <paramref name="startId"/> waits in all, in seconds. Branches that leave one port run one
    /// after the other, so their waits add up; only a condition's yes and no exclude each other, so the longer of the
    /// two counts. A webhook that answers before the run is done says this ("it waits up to 5 min").
    /// </summary>
    public static int LongestWaitSeconds(AutomationGraph graph, string startId)
    {
        var memo = new Dictionary<string, int>(StringComparer.Ordinal);

        int From(string id, int depth)
        {
            if (depth > MaxSteps || graph.FindNode(id) is not { } node)
            {
                return 0;
            }

            if (memo.TryGetValue(id, out var known))
            {
                return known;
            }

            var own = node.Type switch
            {
                AutomationNodeTypes.ActionDelay or AutomationNodeTypes.ActionVolumeFade
                    when int.TryParse(node.Get("seconds"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var s) => Math.Clamp(s, 1, 600),
                AutomationNodeTypes.ActionWaitEvent => WaitEventSeconds(node),
                _ => 0,
            };
            var next = graph.Edges
                .Where(e => e.From == id)
                .GroupBy(static e => e.Port)
                .Select(port => port.Sum(e => From(e.To, depth + 1)))
                .DefaultIfEmpty(0)
                .Max();
            return memo[id] = own + next;
        }

        return From(startId, 0);
    }

    /// <summary>Steps that only wait (Wait, Wait for an event): they do not act on the room and are not "done" in a summary.</summary>
    public static bool IsWaitStep(string? type) => type is AutomationNodeTypes.ActionDelay or AutomationNodeTypes.ActionWaitEvent;

    /// <summary>How long Wait for an event waits at most, 1–3600 s.</summary>
    internal static int WaitEventSeconds(AutomationNode node) =>
        Math.Clamp(int.TryParse(node.Get("seconds"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var s) ? s : 60, 1, 3600);

    /// <summary>A plugin action node's parameters (the "p:" config keys that have a value), as a run passes them.</summary>
    public static IReadOnlyDictionary<string, string> PluginParameters(AutomationNode node) =>
        node.Config
            .Where(static kv => kv.Key.StartsWith(AutomationNodeTypes.ParameterPrefix, StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(kv.Value))
            .ToDictionary(static kv => kv.Key[AutomationNodeTypes.ParameterPrefix.Length..], static kv => kv.Value.Trim(), StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// A dry run of a plugin action: what it would run, or a failure when the plugin says the parameters are wrong
    /// (a misspelt device shows here, not only in a real run).
    /// </summary>
    private static string DescribePlugin(AutomationNode node, IAutomationEffects effects)
    {
        var label = effects.DescribePluginAction(node.Get("pluginId"), node.Get("actionId"));
        var problems = effects.CheckPluginAction(node.Get("pluginId"), node.Get("actionId"), PluginParameters(node));
        return problems is { Count: > 0 } ? throw new InvalidOperationException($"{label}: {string.Join(" ", problems)}") : label;
    }

    /// <summary>A dry run of a fade: from where to where, with the safe-volume cap.</summary>
    private static string DescribeFade(AutomationNode node, IAutomationEffects effects)
    {
        var (target, note) = FadeTarget(node, effects.GetSafeVolume());
        var from = effects.GetReceiverFacts().Volume is { } volume ? $" from {volume:0.#}" : string.Empty;
        return $"Fade the volume{from} to {target}{note} over {FadeSeconds(node)} s";
    }

    /// <summary>The fade's level, capped at the safe volume, and a note when it was capped.</summary>
    internal static (int Target, string Note) FadeTarget(AutomationNode node, int safe)
    {
        var requested = Math.Clamp(int.TryParse(node.Get("to"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var to) ? to : 0, 0, 98);
        return requested > safe ? (safe, $" (capped from {requested} at the safe volume)") : (requested, string.Empty);
    }

    internal static int FadeSeconds(AutomationNode node) =>
        Math.Clamp(int.TryParse(node.Get("seconds"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var s) ? s : 1, 1, 600);

    /// <summary>The words for a source kind: "TV channel", "cast app".</summary>
    internal static string KindLabel(string kind) => kind switch
    {
        "tv_channel" => "TV channel",
        "tv_app" => "TV app",
        "tv_input" => "TV input",
        "cast" => "cast app",
        "appletv" => "Apple TV app",
        "input" => "receiver input",
        _ => kind,
    };

    /// <summary>The pin of a Learned volume node (0–98), or null for none.</summary>
    internal static int? PinOf(AutomationNode node) =>
        int.TryParse(node.Get("pin"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var pin) ? Math.Clamp(pin, 0, 98) : null;

    /// <summary>A dry run of Learned volume: which source and which level, read now.</summary>
    private static string DescribeLearnedVolume(AutomationNode node, IAutomationEffects effects)
    {
        // The same cap as a real run: a pin of 90 pins and sets the safe volume (65 by default).
        var safe = effects.GetSafeVolume();
        string Capped(double level)
        {
            var whole = (int)Math.Round(level);
            return whole > safe ? $"{safe} (capped from {whole} at the safe volume)" : $"{whole}";
        }

        var pin = PinOf(node);
        if (effects.GetCurrentSource() is not { } source)
        {
            return pin is { } p ? $"Pin what plays at {Capped(p)} (nothing known plays now)" : "Set the learned volume (nothing known plays now)";
        }

        if (pin is { } level)
        {
            return $"Pin {source.Label} at {Capped(level)}";
        }

        return effects.GetLearnedLevel(source.Key) is { } learned
            ? $"Set {source.Label} to its {(learned.Pinned ? "pinned" : "learned")} volume {Capped(learned.Level)}"
            : $"Set the learned volume of {source.Label} (none learned yet)";
    }

    /// <summary>On, but nothing plays: the HEOS input with HEOS stopped or paused.</summary>
    private static bool IsIdleWhileOn(ReceiverFacts facts) =>
        DenonCatalog.InputMatches(facts.Input, "NET") && facts.IsHeosPlaying == false;

    private static string Describe(AutomationNode node, IAutomationEffects effects) =>
        node.Type switch
        {
            AutomationNodeTypes.ActionScene => $"Scene '{effects.DescribeScene(node.Get("sceneId"))}'",
            AutomationNodeTypes.ActionPlugin => DescribePlugin(node, effects),
            AutomationNodeTypes.ActionVolumeFade => DescribeFade(node, effects),
            AutomationNodeTypes.ActionUndo => effects.DescribeUndo(),
            AutomationNodeTypes.ActionReceiver => DescribeReceiverCommand(node.Get("command"), node.Get("value")),
            AutomationNodeTypes.ActionDelay => $"Wait {node.Get("seconds")} s",
            AutomationNodeTypes.ActionLearnedVolume => DescribeLearnedVolume(node, effects),
            _ => node.Type,
        };

    /// <summary>The words for a receiver node in a dry run and the run log: "Zone 2 volume 30", "HEOS group with Kitchen".</summary>
    internal static string DescribeReceiverCommand(string command, string value)
    {
        var title = command switch
        {
            "zone2_on" => "Zone 2 on",
            "zone2_off" => "Zone 2 off",
            "zone2_volume" => "Zone 2 volume",
            "zone2_source" => "Zone 2 source",
            "zone2_mute" => "Zone 2 mute",
            "zone2_unmute" => "Zone 2 unmute",
            "group_with" => "HEOS group with",
            "ungroup" => "Leave HEOS group",
            "group_volume" => "HEOS group volume",
            "sleep_timer" => "Sleep timer",
            "dynamic_volume" => "Dynamic Volume",
            "dynamic_eq" => "Dynamic EQ",
            _ => $"Receiver {command.Replace('_', ' ')}",
        };
        return $"{title} {value}".TrimEnd();
    }

    private static async Task<string> ExecuteAsync(AutomationNode node, IAutomationEffects effects, CancellationToken ct)
    {
        switch (node.Type)
        {
            case AutomationNodeTypes.ActionScene:
                await effects.RunSceneAsync(node.Get("sceneId"), ct);
                return $"Scene '{effects.DescribeScene(node.Get("sceneId"))}'";

            case AutomationNodeTypes.ActionPlugin:
            {
                var parameters = PluginParameters(node);
                var (ok, message) = await effects.RunPluginActionAsync(node.Get("pluginId"), node.Get("actionId"), parameters.Count > 0 ? parameters : null, ct);
                var label = effects.DescribePluginAction(node.Get("pluginId"), node.Get("actionId"));
                return ok ? label : throw new InvalidOperationException($"{label}: {message}");
            }

            case AutomationNodeTypes.ActionReceiver:
                return await effects.RunReceiverCommandAsync(node.Get("command"), node.Get("value"), ct);

            case AutomationNodeTypes.ActionLearnedVolume:
                return await effects.SetLearnedVolumeAsync(PinOf(node), ct);

            case AutomationNodeTypes.ActionVolumeFade:
            {
                // The cap is the effects' job too (as for every receiver volume); asking for the capped level here
                // keeps the log honest.
                var (target, _) = FadeTarget(node, effects.GetSafeVolume());
                return await effects.FadeVolumeAsync(target, TimeSpan.FromSeconds(FadeSeconds(node)), ct);
            }

            case AutomationNodeTypes.ActionUndo:
                return await effects.UndoLastChangeAsync(ct);

            case AutomationNodeTypes.ActionDelay:
            {
                var seconds = Math.Clamp(int.TryParse(node.Get("seconds"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var s) ? s : 1, 1, 600);
                await effects.DelayAsync(TimeSpan.FromSeconds(seconds), ct);
                return $"Waited {seconds} s";
            }

            default:
                throw new InvalidOperationException($"Unknown action '{node.Type}'.");
        }
    }
}
