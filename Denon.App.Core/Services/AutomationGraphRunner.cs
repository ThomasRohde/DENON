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
/// is true when HEOS plays (play state "play"), false when it is stopped or paused.
/// </summary>
public sealed record ReceiverFacts(bool? IsOn, string? Input, bool? IsMuted, bool? IsHeosPlaying = null, double? Volume = null);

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
                var (pass, why) = Evaluate(node, eventForConditions, effects, now + elapsed());
                steps.Add(new(node.Id, pass ? "yes" : "no", why));
                await FollowAsync(node, pass ? AutomationNodeTypes.PortYes : AutomationNodeTypes.PortNo);
                return;
            }

            if (AutomationNodeTypes.Find(node.Type)?.Group != AutomationNodeTypes.GroupAction)
            {
                steps.Add(new(node.Id, "skipped", "Not an action or a condition."));
                return;
            }

            try
            {
                var message = dryRun ? Describe(node, effects) : await ExecuteAsync(node, effects, ct);
                steps.Add(new(node.Id, dryRun ? "would-run" : "ran", message));
                if (node.Type != AutomationNodeTypes.ActionDelay)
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

    /// <summary>Checks a condition node. Returns the answer and a short reason.</summary>
    public static (bool Pass, string Why) Evaluate(AutomationNode node, RoomEvent roomEvent, IAutomationEffects effects, DateTimeOffset now)
    {
        switch (node.Type)
        {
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

                var kind = node.Get("kind");
                var names = node.Get("source").Split(['|', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                var kindOk = kind.Length == 0 || kind == "any" || string.Equals(kind, current.Kind, StringComparison.OrdinalIgnoreCase);
                var nameOk = names.Length == 0 || names.Any(n => string.Equals(n, current.Label, StringComparison.OrdinalIgnoreCase));
                var what = $"{current.Label} ({KindLabel(current.Kind)})";
                return kindOk && nameOk ? (true, $"Yes: {what} plays now.") : (false, $"No: {what} plays now.");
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

            var own = node.Type == AutomationNodeTypes.ActionDelay &&
                      int.TryParse(node.Get("seconds"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var s)
                ? Math.Clamp(s, 1, 600)
                : 0;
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

    /// <summary>The words for a source kind: "TV channel", "cast app".</summary>
    internal static string KindLabel(string kind) => kind switch
    {
        "tv_channel" => "TV channel",
        "tv_app" => "TV app or input",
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
            AutomationNodeTypes.ActionPlugin => effects.DescribePluginAction(node.Get("pluginId"), node.Get("actionId")),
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
                var parameters = node.Config
                    .Where(static kv => kv.Key.StartsWith(AutomationNodeTypes.ParameterPrefix, StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(kv.Value))
                    .ToDictionary(static kv => kv.Key[AutomationNodeTypes.ParameterPrefix.Length..], static kv => kv.Value.Trim(), StringComparer.OrdinalIgnoreCase);
                var (ok, message) = await effects.RunPluginActionAsync(node.Get("pluginId"), node.Get("actionId"), parameters.Count > 0 ? parameters : null, ct);
                var label = effects.DescribePluginAction(node.Get("pluginId"), node.Get("actionId"));
                return ok ? label : throw new InvalidOperationException($"{label}: {message}");
            }

            case AutomationNodeTypes.ActionReceiver:
                return await effects.RunReceiverCommandAsync(node.Get("command"), node.Get("value"), ct);

            case AutomationNodeTypes.ActionLearnedVolume:
                return await effects.SetLearnedVolumeAsync(PinOf(node), ct);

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
