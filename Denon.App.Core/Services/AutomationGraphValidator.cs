using System.Globalization;
using System.Text.RegularExpressions;
using Denon.App.Core.Models;

namespace Denon.App.Core.Services;

public sealed record AutomationProblem(string? NodeId, string Message);

/// <summary>
/// What the validator needs to know about the app: whether a location is set (the sun trigger needs one), and what
/// the plugins say about a plugin action's parameters (<see cref="CheckPluginAction"/> returns null when it cannot
/// tell, for a plugin that is not running).
/// </summary>
public sealed record AutomationValidationContext(
    bool HasLocation,
    Func<string, string, IReadOnlyDictionary<string, string>, IReadOnlyList<string>?>? CheckPluginAction = null)
{
    /// <summary>Nothing known: no location, no plugins.</summary>
    public static AutomationValidationContext None { get; } = new(false);

    public static AutomationValidationContext For(AppSettings settings, Plugins.PluginHostService? plugins = null) =>
        new(settings.Location.IsSet, plugins is null ? null : plugins.CheckActionParameters);
}

/// <summary>Checks an automation graph before it is saved. See docs/automation-graphs.md.</summary>
public static partial class AutomationGraphValidator
{
    public const int MaxNodes = 60;

    /// <summary>
    /// Trims and normalizes <paramref name="graph"/> in place (name, hook names, cooldown) and returns what is wrong
    /// with it. An empty list means it can be saved. Without <paramref name="context"/> no location is known.
    /// </summary>
    public static IReadOnlyList<AutomationProblem> Validate(AutomationGraph graph, AutomationValidationContext? context = null)
    {
        context ??= AutomationValidationContext.None;
        var problems = new List<AutomationProblem>();
        graph.Name = graph.Name?.Trim() ?? string.Empty;
        graph.Nodes ??= [];
        graph.Edges ??= [];
        graph.CooldownSeconds = Math.Clamp(graph.CooldownSeconds, 0, 86400);

        if (!IdPattern().IsMatch(graph.Id ?? string.Empty))
        {
            problems.Add(new(null, "The automation id must be 1–64 letters, digits, '-' or '_'."));
        }

        if (graph.Name.Length == 0)
        {
            problems.Add(new(null, "Give the automation a name."));
        }

        if (graph.Nodes.Count > MaxNodes)
        {
            problems.Add(new(null, $"An automation can have at most {MaxNodes} nodes."));
        }

        if (!graph.Nodes.Any(static n => AutomationNodeTypes.IsTrigger(n.Type)))
        {
            problems.Add(new(null, "Add a trigger: a room event, a webhook, a schedule, sunset or an app start."));
        }

        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in graph.Nodes)
        {
            node.Config ??= [];
            if (!IdPattern().IsMatch(node.Id ?? string.Empty) || !ids.Add(node.Id!))
            {
                problems.Add(new(node.Id, "Each node needs its own id (letters, digits, '-' or '_')."));
                continue;
            }

            var info = AutomationNodeTypes.Find(node.Type);
            if (info is null)
            {
                problems.Add(new(node.Id, $"Unknown node type '{node.Type}'."));
                continue;
            }

            CheckFields(node, info, context, problems);
        }

        CheckEdges(graph, problems);
        CheckGroups(graph, problems);
        return problems;
    }

    /// <summary>
    /// A group names checks on the canvas that have no connections (the group asks them; a yes/no edge of theirs
    /// would never be followed). Groups must not ask each other in a loop.
    /// </summary>
    private static void CheckGroups(AutomationGraph graph, List<AutomationProblem> problems)
    {
        var groups = graph.Nodes.Where(static n => n.Type == AutomationNodeTypes.ConditionGroup).ToList();
        foreach (var group in groups)
        {
            foreach (var id in AutomationGraphRunner.GroupCheckIds(group))
            {
                var check = graph.FindNode(id);
                if (check is null)
                {
                    problems.Add(new(group.Id, $"All or any of: there is no check '{id}'."));
                }
                else if (!AutomationNodeTypes.IsCondition(check.Type))
                {
                    problems.Add(new(group.Id, $"All or any of: '{id}' is not a check."));
                }
                else if (check.Id == group.Id)
                {
                    problems.Add(new(group.Id, "All or any of: a group cannot ask itself."));
                }
                else if (graph.Edges.Any(e => e.From == check.Id || e.To == check.Id))
                {
                    problems.Add(new(check.Id, "This check is in a group, so it must have no connections: the group asks it."));
                }
            }
        }

        // A loop of groups (A asks B, B asks A) would never answer.
        // Duplicate ids are reported already; the first node with an id counts here.
        var asks = groups
            .Where(static g => g.Id is not null)
            .GroupBy(static g => g.Id, StringComparer.Ordinal)
            .ToDictionary(static g => g.Key, static g => AutomationGraphRunner.GroupCheckIds(g.First()), StringComparer.Ordinal);
        var state = new Dictionary<string, int>(StringComparer.Ordinal);
        bool Loops(string id)
        {
            state[id] = 1;
            foreach (var next in asks.GetValueOrDefault(id) ?? [])
            {
                if (!asks.ContainsKey(next) || next == id)
                {
                    continue;
                }

                if (state.GetValueOrDefault(next) == 1 || (state.GetValueOrDefault(next) == 0 && Loops(next)))
                {
                    return true;
                }
            }

            state[id] = 2;
            return false;
        }

        if (groups.FirstOrDefault(g => state.GetValueOrDefault(g.Id) == 0 && Loops(g.Id)) is { } looping)
        {
            problems.Add(new(looping.Id, "All or any of: these groups ask each other in a loop."));
        }
    }

    private static void CheckFields(AutomationNode node, AutomationNodeTypeInfo info, AutomationValidationContext context, List<AutomationProblem> problems)
    {
        foreach (var field in info.Fields.Where(static f => f.Required))
        {
            var missing = field.Kind == "pluginAction"
                ? node.Get("pluginId").Length == 0 || node.Get("actionId").Length == 0
                : node.Get(field.Key).Length == 0;
            if (missing)
            {
                problems.Add(new(node.Id, $"{info.Title}: fill in {field.Label}."));
            }
        }

        foreach (var field in info.Fields.Where(static f => f.Kind == "time"))
        {
            var value = node.Get(field.Key);
            if (value.Length > 0 && !TryParseTime(value, out _))
            {
                problems.Add(new(node.Id, $"{info.Title}: {field.Label} must be a time like 22:00."));
            }
        }

        switch (node.Type)
        {
            case AutomationNodeTypes.TriggerSun:
            {
                if (node.Get("event") is var sun && sun.Length > 0 && sun is not ("sunset" or "sunrise"))
                {
                    problems.Add(new(node.Id, "Sunset or sunrise: choose sunset or sunrise."));
                }

                var offset = node.Get("offset");
                if (offset.Length > 0 && (!int.TryParse(offset, NumberStyles.Integer, CultureInfo.InvariantCulture, out var minutes) || minutes is < -240 or > 240))
                {
                    problems.Add(new(node.Id, "Sunset or sunrise: the offset must be whole minutes from -240 to 240."));
                }

                if (!context.HasLocation)
                {
                    problems.Add(new(node.Id, "Sunset or sunrise: set your location first (latitude and longitude), so the app can compute the sun times."));
                }

                break;
            }

            case AutomationNodeTypes.TriggerVolumeAbove:
                CheckWholeNumber(node, "level", 0, 98, "Volume stays high: the level must be a whole number from 0 to 98.", problems);
                CheckWholeNumber(node, "seconds", 1, 3600, "Volume stays high: seconds must be a whole number from 1 to 3600.", problems);
                break;

            case AutomationNodeTypes.TriggerIdle:
                CheckWholeNumber(node, "minutes", 1, 1440, "Nothing plays: minutes must be a whole number from 1 to 1440.", problems);
                if (node.Get("power") is var power && power.Length > 0 && power is not ("on" or "any"))
                {
                    problems.Add(new(node.Id, $"Nothing plays: unknown choice '{power}'."));
                }

                break;

            case AutomationNodeTypes.TriggerLongSession:
                CheckWholeNumber(node, "minutes", 1, 1440, "Long session: minutes must be a whole number from 1 to 1440.", problems);
                CheckSourceKind(node, "Long session", problems);
                break;

            case AutomationNodeTypes.ActionPlugin:
            {
                var pluginId = node.Get("pluginId");
                var actionId = node.Get("actionId");
                if (pluginId.Length > 0 && actionId.Length > 0 &&
                    context.CheckPluginAction?.Invoke(pluginId, actionId, AutomationGraphRunner.PluginParameters(node)) is { Count: > 0 } wrong)
                {
                    foreach (var problem in wrong)
                    {
                        problems.Add(new(node.Id, $"Plugin action: {problem}"));
                    }
                }

                break;
            }

            case AutomationNodeTypes.ActionVolumeFade:
                CheckWholeNumber(node, "to", 0, 98, "Volume fade: the level must be a whole number from 0 to 98.", problems);
                CheckWholeNumber(node, "seconds", 1, 600, "Volume fade: seconds must be a whole number from 1 to 600.", problems);
                break;

            case AutomationNodeTypes.ActionWaitEvent:
                CheckWholeNumber(node, "seconds", 1, 3600, "Wait for an event: seconds must be a whole number from 1 to 3600.", problems);
                break;

            case AutomationNodeTypes.ConditionPlugin:
                if (node.Get("state") is var pluginState && pluginState.Length > 0 && pluginState is not ("any" or "connected" or "not_connected"))
                {
                    problems.Add(new(node.Id, $"Plugin state: unknown state '{pluginState}'."));
                }

                break;

            case AutomationNodeTypes.ConditionGroup:
                if (node.Get("mode") is var mode && mode.Length > 0 && mode is not ("all" or "any"))
                {
                    problems.Add(new(node.Id, $"All or any of: unknown choice '{mode}' (all or any)."));
                }

                break;

            case AutomationNodeTypes.ConditionReceiver:
            {
                foreach (var (key, label) in new[] { ("minVolume", "at least"), ("maxVolume", "at most") })
                {
                    var text = node.Get(key);
                    if (text.Length > 0 && (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var level) || level is < 0 or > 98))
                    {
                        problems.Add(new(node.Id, $"Receiver state: volume {label} must be a number from 0 to 98."));
                    }
                }

                break;
            }

            case AutomationNodeTypes.ConditionSource:
                CheckSourceKind(node, "What plays now", problems);
                break;

            case AutomationNodeTypes.ActionLearnedVolume:
            {
                var pin = node.Get("pin");
                if (pin.Length > 0 && (!int.TryParse(pin, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var level) || level is < 0 or > 98))
                {
                    problems.Add(new(node.Id, "Learned volume: the pin must be a whole number from 0 to 98."));
                }

                break;
            }

            case AutomationNodeTypes.TriggerWebhook:
            {
                var raw = node.Get("hook");
                if (raw.Length > 0)
                {
                    var hook = AutomationTriggers.NormalizeHookName(raw);
                    if (hook is null)
                    {
                        problems.Add(new(node.Id, "Webhook: the hook name may only have letters, digits, '-' or '_' (at most 64)."));
                    }
                    else
                    {
                        node.Config["hook"] = hook;
                    }
                }

                break;
            }

            case AutomationNodeTypes.ConditionRecentEvent:
                if (!int.TryParse(node.Get("seconds"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var window) || window is < 1 or > 3600)
                {
                    problems.Add(new(node.Id, "Recent event: seconds must be a whole number from 1 to 3600."));
                }

                break;

            case AutomationNodeTypes.ActionDelay:
                if (!int.TryParse(node.Get("seconds"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds) || seconds is < 1 or > 600)
                {
                    problems.Add(new(node.Id, "Wait: seconds must be a whole number from 1 to 600."));
                }

                break;

            case AutomationNodeTypes.ActionReceiver:
            {
                var command = node.Get("command");
                var value = node.Get("value");
                switch (command)
                {
                    case "volume" or "zone2_volume" or "group_volume"
                        when !int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var volume) || volume is < 0 or > 98:
                        problems.Add(new(node.Id, "Receiver: the volume must be a whole number from 0 to 98."));
                        break;
                    case "input" or "sound_mode" when value.Length == 0:
                        problems.Add(new(node.Id, $"Receiver: fill in the {(command == "input" ? "input code" : "sound mode")}."));
                        break;
                    case "zone2_source" when !DenonCatalog.IsZone2SourceCode(value):
                        problems.Add(new(node.Id, value.Length == 0
                            ? "Receiver: choose the Zone 2 source."
                            : $"Receiver: '{value}' is not a Zone 2 source."));
                        break;
                    case "group_with" when !value.Split(',').Any(static v => v.Trim().Length > 0):
                        problems.Add(new(node.Id, "Receiver: name the HEOS players to group with, comma-separated."));
                        break;
                    case "sleep_timer" when !IsSleepValue(value):
                        problems.Add(new(node.Id, "Receiver: the sleep timer takes minutes from 1 to 120, or off."));
                        break;
                    case "dynamic_volume" when DynamicVolumeMode(value) is null:
                        problems.Add(new(node.Id, "Receiver: Dynamic Volume takes off, light, medium or heavy."));
                        break;
                    case "dynamic_eq" when OnOff(value) is null:
                        problems.Add(new(node.Id, "Receiver: Dynamic EQ takes on or off."));
                        break;
                    case "" or "power_on" or "power_off" or "mute" or "unmute" or "volume" or "input" or "sound_mode" or
                         "zone2_on" or "zone2_off" or "zone2_volume" or "zone2_source" or "zone2_mute" or "zone2_unmute" or
                         "group_with" or "ungroup" or "group_volume" or "sleep_timer" or "dynamic_volume" or "dynamic_eq":
                        break;
                    default:
                        problems.Add(new(node.Id, $"Receiver: unknown command '{command}'."));
                        break;
                }

                break;
            }
        }
    }

    /// <summary>A required whole number in a range (an empty one is reported as "fill in" already).</summary>
    private static void CheckWholeNumber(AutomationNode node, string key, int min, int max, string message, List<AutomationProblem> problems)
    {
        var text = node.Get(key);
        if (text.Length > 0 && (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) || value < min || value > max))
        {
            problems.Add(new(node.Id, message));
        }
    }

    private static void CheckSourceKind(AutomationNode node, string title, List<AutomationProblem> problems)
    {
        var kind = node.Get("kind");
        if (kind.Length > 0 && !AutomationNodeTypes.SourceKindValues.Contains(kind))
        {
            problems.Add(new(node.Id, $"{title}: unknown kind '{kind}'."));
        }
    }

    private static void CheckEdges(AutomationGraph graph, List<AutomationProblem> problems)
    {
        var seen = new HashSet<(string, string, string)>();
        foreach (var edge in graph.Edges)
        {
            var from = graph.FindNode(edge.From);
            var to = graph.FindNode(edge.To);
            if (from is null || to is null)
            {
                problems.Add(new(from?.Id ?? to?.Id, "A connection points to a node that does not exist."));
                continue;
            }

            var fromInfo = AutomationNodeTypes.Find(from.Type);
            var toInfo = AutomationNodeTypes.Find(to.Type);
            if (fromInfo is null || toInfo is null)
            {
                continue; // Reported as an unknown type.
            }

            if (!fromInfo.Ports.Contains(edge.Port))
            {
                problems.Add(new(from.Id, $"{fromInfo.Title} has no '{edge.Port}' output."));
            }

            if (!toInfo.HasInput)
            {
                problems.Add(new(to.Id, $"Nothing can connect into a trigger ({toInfo.Title})."));
            }

            if (from.Id == to.Id)
            {
                problems.Add(new(from.Id, "A node cannot connect to itself."));
            }

            if (!seen.Add((edge.From, edge.Port, edge.To)))
            {
                problems.Add(new(from.Id, "The same connection is there twice."));
            }
        }

        if (FindCycle(graph) is { } nodeInCycle)
        {
            problems.Add(new(nodeInCycle, "The connections make a loop. An automation must not lead back to an earlier step."));
        }
    }

    /// <summary>A node on a cycle, or null when the graph has none.</summary>
    /// <summary>The sleep timer value: minutes 1–120, or null for off ("off", "0").</summary>
    public static int? SleepMinutes(string value) =>
        int.TryParse(value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var minutes) && minutes > 0 ? Math.Clamp(minutes, 1, 120) : null;

    private static bool IsSleepValue(string value)
    {
        var text = value.Trim();
        return text.Equals("off", StringComparison.OrdinalIgnoreCase) ||
               (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var minutes) && minutes is >= 0 and <= 120);
    }

    /// <summary>The receiver's Dynamic Volume code for a value (off, light, medium, heavy, or the codes OFF, LIT, MED, HEV).</summary>
    public static string? DynamicVolumeMode(string value) => value.Trim().ToLowerInvariant() switch
    {
        "off" => "OFF",
        "light" or "lit" => "LIT",
        "medium" or "med" => "MED",
        "heavy" or "hev" => "HEV",
        _ => null,
    };

    /// <summary>On or off from "on", "off", "true", "false", "1", "0".</summary>
    public static bool? OnOff(string value) => value.Trim().ToLowerInvariant() switch
    {
        "on" or "true" or "1" => true,
        "off" or "false" or "0" => false,
        _ => null,
    };

    public static string? FindCycle(AutomationGraph graph)
    {
        var next = graph.Edges
            .GroupBy(static e => e.From, StringComparer.Ordinal)
            .ToDictionary(static g => g.Key, static g => g.Select(static e => e.To).ToList(), StringComparer.Ordinal);
        var state = new Dictionary<string, int>(StringComparer.Ordinal); // 1 = on the path, 2 = done

        string? Visit(string id)
        {
            state[id] = 1;
            foreach (var to in next.GetValueOrDefault(id) ?? [])
            {
                if (state.GetValueOrDefault(to) == 1)
                {
                    return to;
                }

                if (state.GetValueOrDefault(to) == 0 && Visit(to) is { } found)
                {
                    return found;
                }
            }

            state[id] = 2;
            return null;
        }

        foreach (var node in graph.Nodes)
        {
            if (state.GetValueOrDefault(node.Id) == 0 && Visit(node.Id) is { } cycleNode)
            {
                return cycleNode;
            }
        }

        return null;
    }

    public static bool TryParseTime(string? text, out TimeOnly time) =>
        TimeOnly.TryParseExact(text?.Trim(), ["HH:mm", "H:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out time);

    [GeneratedRegex("^[A-Za-z0-9_-]{1,64}$")]
    private static partial Regex IdPattern();
}
