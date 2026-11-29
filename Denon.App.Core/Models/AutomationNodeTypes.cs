namespace Denon.App.Core.Models;

public sealed record AutomationFieldOption(string Value, string Label);

/// <summary>One config field of a node type, as the editor shows it. <see cref="Kind"/> is listed in docs/automation-graphs.md.</summary>
public sealed record AutomationField(
    string Key,
    string Label,
    string Kind,
    bool Required = false,
    string? Placeholder = null,
    string? Help = null,
    IReadOnlyList<AutomationFieldOption>? Options = null);

public sealed record AutomationNodeTypeInfo(
    string Type,
    string Group,
    string Title,
    string Description,
    IReadOnlyList<string> Ports,
    bool HasInput,
    IReadOnlyList<AutomationField> Fields);

/// <summary>The node types of an automation graph: names, ports and fields. The validator, runner and editor use them.</summary>
public static class AutomationNodeTypes
{
    public const string GroupTrigger = "trigger";
    public const string GroupCondition = "condition";
    public const string GroupAction = "action";

    public const string PortOut = "out";
    public const string PortYes = "yes";
    public const string PortNo = "no";

    public const string TriggerEvent = "trigger.event";
    public const string TriggerWebhook = "trigger.webhook";
    public const string TriggerSchedule = "trigger.schedule";
    public const string TriggerAppLaunch = "trigger.app_launch";
    public const string TriggerSource = "trigger.source";
    public const string TriggerSun = "trigger.sun";
    public const string TriggerVolumeAbove = "trigger.volume_above";
    public const string TriggerIdle = "trigger.idle";
    public const string TriggerLongSession = "trigger.long_session";
    public const string ConditionEvent = "condition.event";
    public const string ConditionTime = "condition.time";
    public const string ConditionReceiver = "condition.receiver";
    public const string ConditionRecentEvent = "condition.recent_event";
    public const string ConditionSource = "condition.source";
    public const string ConditionPlugin = "condition.plugin";
    public const string ConditionOncePerDay = "condition.once_per_day";
    public const string ConditionGroup = "condition.group";
    public const string ActionScene = "action.scene";
    public const string ActionPlugin = "action.plugin";
    public const string ActionReceiver = "action.receiver";
    public const string ActionDelay = "action.delay";
    public const string ActionLearnedVolume = "action.learned_volume";
    public const string ActionVolumeFade = "action.volume_fade";
    public const string ActionWaitEvent = "action.wait_event";
    public const string ActionUndo = "action.undo";

    /// <summary>Plugin action parameters are config keys with this prefix, e.g. "p:roomId".</summary>
    public const string ParameterPrefix = "p:";

    private static readonly IReadOnlyList<string> OutPort = [PortOut];
    private static readonly IReadOnlyList<string> YesNoPorts = [PortYes, PortNo];

    private static readonly IReadOnlyList<AutomationFieldOption> Days =
        [new("Daily", "Every day"), new("Weekdays", "Monday to Friday"), new("Weekends", "Saturday and Sunday")];

    /// <summary>The kinds of "what plays now" (Volume memory's names).</summary>
    public static IReadOnlyList<string> SourceKindValues { get; } = ["any", "tv_channel", "tv_app", "tv_input", "cast", "appletv", "input"];

    private static readonly IReadOnlyList<AutomationFieldOption> SourceKinds =
    [
        new("any", "Any"), new("tv_channel", "TV channel"), new("tv_app", "TV app"), new("tv_input", "TV input (HDMI)"),
        new("cast", "Cast app"), new("appletv", "Apple TV app"), new("input", "Receiver input"),
    ];

    public static IReadOnlyList<AutomationNodeTypeInfo> All { get; } =
    [
        new(TriggerEvent, GroupTrigger, "Room event",
            "Starts when something happens in the room: the receiver turns on, the input changes, a cast starts.",
            OutPort, false,
            [
                new("event", "Event", "event", Required: true, Placeholder: "power.changed",
                    Help: "An event name, or a prefix with * such as cast.*. Changes made by an automation never start it."),
                new("filter", "Only when", "filter", Placeholder: "stream=avr, to=on",
                    Help: "key=value terms, comma-separated; key!=value for 'not'; a|b for either; key>50, >=, <, <= compare numbers. stream, device and origin test the event itself."),
            ]),
        new(TriggerWebhook, GroupTrigger, "Webhook",
            "Starts when an iPhone Shortcut or another device calls POST /api/hooks/{name} with the webhook token (Cast & Remote page).",
            OutPort, false,
            [
                new("hook", "Hook name", "hook", Required: true, Placeholder: "arrive-home",
                    Help: "Letters, digits, '-' or '_'. The JSON body fields become event data."),
                new("filter", "Only when", "filter", Placeholder: "focus=Sleep"),
            ]),
        new(TriggerSchedule, GroupTrigger, "Schedule", "Starts at a time of day.",
            OutPort, false,
            [
                new("time", "Time", "time", Required: true, Placeholder: "22:00"),
                new("days", "Days", "days", Options: Days),
            ]),
        new(TriggerSource, GroupTrigger, "Source changes",
            "Starts when what plays through the receiver changes and holds for 5 s: a TV channel, a TV or streaming app, an input.",
            OutPort, false,
            [
                new("source", "Only for", "text", Placeholder: "DR1",
                    Help: "A source name as Volume memory shows it (DR1, Netflix, Media Player). Leave empty for any source."),
                new("filter", "Only when", "filter", Placeholder: "kind=tv_channel",
                    Help: "kind is tv_channel, tv_app, cast, appletv or input; from is the source before. a|b for either: source=DR1|TV 2."),
            ]),
        new(TriggerSun, GroupTrigger, "Sunset or sunrise",
            "Starts at sunset or sunrise where you live, with an offset. The app computes the times from your location (no web call).",
            OutPort, false,
            [
                new("event", "When", "select", Required: true, Options: [new("sunset", "Sunset"), new("sunrise", "Sunrise")]),
                new("offset", "Offset (minutes)", "number", Placeholder: "-30",
                    Help: "Minutes before (−) or after the sun time, −240 to 240. Leave empty for the sun time itself."),
                new("days", "Days", "days", Options: Days),
            ]),
        new(TriggerVolumeAbove, GroupTrigger, "Volume stays high",
            "Starts when the receiver volume stays above a level for some seconds. It starts again only after the volume came down.",
            OutPort, false,
            [
                new("level", "Above", "number", Required: true, Placeholder: "60", Help: "0–98, the number on the receiver's display."),
                new("seconds", "For seconds", "number", Required: true, Placeholder: "30", Help: "1 to 3600."),
            ]),
        new(TriggerIdle, GroupTrigger, "Nothing plays",
            "Starts when nothing has played for some minutes. It starts again only after something played.",
            OutPort, false,
            [
                new("minutes", "For minutes", "number", Required: true, Placeholder: "30", Help: "1 to 1440."),
                new("power", "Counts", "select",
                    Options: [new("on", "Only while the receiver is on"), new("any", "Standby counts too")],
                    Help: "Nothing plays: HEOS or a cast app is stopped or paused. Another input (TV, HDMI) always counts as playing while the receiver is on."),
            ]),
        new(TriggerLongSession, GroupTrigger, "Long session",
            "Starts when something has played for some minutes without a break (a gap under a minute does not end it). Once per session.",
            OutPort, false,
            [
                new("minutes", "Longer than minutes", "number", Required: true, Placeholder: "120", Help: "1 to 1440."),
                new("source", "Only for", "text", Placeholder: "DR1|TV 2",
                    Help: "Source names as Volume memory shows them, a|b for either. Leave empty for any source: then a source change does not end the session."),
                new("kind", "Kind", "select", Options: SourceKinds),
            ]),
        new(TriggerAppLaunch, GroupTrigger, "App starts", "Starts when a program starts on this PC.",
            OutPort, false,
            [
                new("processes", "Programs", "text", Required: true, Placeholder: "vlc, mpv, Plex",
                    Help: "Process names without .exe, comma-separated."),
            ]),
        new(ConditionEvent, GroupCondition, "Event data", "Checks the data of the event that started the run.",
            YesNoPorts, true,
            [new("filter", "Data must match", "filter", Required: true, Placeholder: "source=DR1|TV 2",
                Help: "key=value terms, comma-separated; key!=value for 'not'; a|b for either; key>50, >=, <, <= compare numbers.")]),
        new(ConditionTime, GroupCondition, "Time window", "Checks the time of day. The window may pass midnight.",
            YesNoPorts, true,
            [
                new("from", "From", "time", Required: true, Placeholder: "17:00"),
                new("to", "To", "time", Required: true, Placeholder: "01:00"),
                new("days", "Days", "days", Options: Days),
            ]),
        new(ConditionReceiver, GroupCondition, "Receiver state", "Checks the receiver right now: power, input, mute.",
            YesNoPorts, true,
            [
                new("power", "Power", "select",
                    Options: [new("any", "Any"), new("on", "On"), new("standby", "Standby"), new("idle", "Standby or idle")],
                    Help: "Standby or idle: in standby, or on with HEOS stopped or paused. Another input is never idle."),
                new("input", "Input", "input", Help: "Leave empty for any input."),
                new("muted", "Mute", "select",
                    Options: [new("any", "Any"), new("yes", "Muted"), new("no", "Not muted")]),
                new("minVolume", "Volume at least", "number", Placeholder: "45",
                    Help: "Optional, 0–98: yes only when the volume is this or louder."),
                new("maxVolume", "Volume at most", "number", Placeholder: "60",
                    Help: "Optional, 0–98: yes only when the volume is this or quieter."),
            ]),
        new(ConditionRecentEvent, GroupCondition, "Recent event",
            "Yes when a matching event happened in the last seconds, for example a cast that just started.",
            YesNoPorts, true,
            [
                new("event", "Events", "event", Required: true, Placeholder: "cast.app_started, appletv.woke",
                    Help: "One or more event names, comma-separated. A name ending in * matches all that start so."),
                new("seconds", "Within seconds", "number", Required: true, Placeholder: "30", Help: "1 to 3600."),
                new("filter", "Only when", "filter", Placeholder: "origin=external",
                    Help: "origin=external counts only what the app did not do itself."),
            ]),
        new(ConditionSource, GroupCondition, "What plays now",
            "Checks what plays through the receiver right now, as Volume memory names it: a TV channel, an app, an input.",
            YesNoPorts, true,
            [
                new("source", "Source", "text", Placeholder: "DR1|TV 2",
                    Help: "Source names as Volume memory shows them, a|b for either. Leave empty for any source."),
                new("kind", "Kind", "select", Options: SourceKinds),
            ]),
        new(ConditionPlugin, GroupCondition, "Plugin state",
            "Checks what a plugin reports now: the TV is on, Hue lights are on, a HomePod plays.",
            YesNoPorts, true,
            [
                new("pluginId", "Plugin", "plugin", Required: true),
                new("state", "State", "select",
                    Options: [new("any", "Any"), new("connected", "Connected (a TV: on)"), new("not_connected", "Not connected (a TV: standby)")],
                    Help: "The plugin's health: a TV plugin is connected only while the TV is on."),
                new("filter", "Details must match", "filter", Placeholder: "lightsOn>0",
                    Help: "Tests the details the plugin reports (shown below the plugin), e.g. lightsOn>0 or playbackState=Playing. health and status test the health and the status text."),
            ]),
        new(ConditionOncePerDay, GroupCondition, "Once a day",
            "Yes the first time a run gets here each day, no after that. A dry run does not use up the day.",
            YesNoPorts, true,
            [
                new("resetAt", "The day starts at", "time", Placeholder: "04:00",
                    Help: "Optional: a new day starts at this time (04:00 keeps an evening that passes midnight as one day). Empty: midnight."),
            ]),
        new(ConditionGroup, GroupCondition, "All or any of",
            "Asks other checks and says yes when all of them say yes, or any one. The checks it asks stay on the canvas without connections.",
            YesNoPorts, true,
            [
                new("mode", "Yes when", "select", Options: [new("all", "All say yes (AND)"), new("any", "Any says yes (OR)")]),
                new("checks", "Checks", "checks", Required: true,
                    Help: "Checks on this canvas that have no connections. They are asked in this order, and the group stops when the answer is known."),
            ]),
        new(ActionScene, GroupAction, "Smart Scene", "Runs a Smart Scene: receiver settings and its plugin steps.",
            OutPort, true,
            [new("sceneId", "Scene", "scene", Required: true)]),
        new(ActionPlugin, GroupAction, "Plugin action", "Runs an action of a plugin: Hue, LG TV, Home Assistant and more.",
            OutPort, true,
            [new("action", "Action", "pluginAction", Required: true)]),
        new(ActionReceiver, GroupAction, "Receiver", "Sends one command to the receiver.",
            OutPort, true,
            [
                new("command", "Command", "select", Required: true,
                    Options:
                    [
                        new("power_on", "Power on"), new("power_off", "Standby"), new("mute", "Mute"), new("unmute", "Unmute"),
                        new("volume", "Volume"), new("input", "Input"), new("sound_mode", "Sound mode"),
                        new("zone2_on", "Zone 2 on"), new("zone2_off", "Zone 2 off"), new("zone2_volume", "Zone 2 volume"),
                        new("zone2_source", "Zone 2 source"), new("zone2_mute", "Zone 2 mute"), new("zone2_unmute", "Zone 2 unmute"),
                        new("group_with", "HEOS group with"), new("ungroup", "Leave HEOS group"), new("group_volume", "HEOS group volume"),
                        new("sleep_timer", "Sleep timer"), new("dynamic_volume", "Dynamic Volume"), new("dynamic_eq", "Dynamic EQ"),
                    ]),
                new("value", "Value", "text", Placeholder: "45, TV or MOVIE",
                    Help: "Volume 0–98 (capped at the safe volume), an input code, a sound mode, a Zone 2 source, " +
                          "HEOS player names (comma-separated) to group with this receiver, sleep minutes 1–120 or off, " +
                          "Dynamic Volume off/light/medium/heavy, or Dynamic EQ on/off."),
            ]),
        new(ActionLearnedVolume, GroupAction, "Learned volume",
            "Sets the volume Volume memory learned for what plays now, capped at the safe volume. With a pin it keeps that source at a fixed volume.",
            OutPort, true,
            [
                new("pin", "Pin at", "number", Placeholder: "38",
                    Help: "Optional, 0–98 (capped at the safe volume): Volume memory keeps what plays now at this volume and stops learning it. Forget on the Volume memory page undoes it."),
            ]),
        new(ActionDelay, GroupAction, "Wait", "Waits before the next step.",
            OutPort, true,
            [new("seconds", "Seconds", "number", Required: true, Placeholder: "5", Help: "1 to 600.")]),
        new(ActionVolumeFade, GroupAction, "Volume fade",
            "Moves the receiver volume step by step to a level over some seconds, capped at the safe volume. It stops when someone turns the volume by hand.",
            OutPort, true,
            [
                new("to", "To", "number", Required: true, Placeholder: "30", Help: "0–98, the number on the receiver's display (capped at the safe volume)."),
                new("seconds", "Over seconds", "number", Required: true, Placeholder: "20", Help: "1 to 600."),
            ]),
        new(ActionWaitEvent, GroupAction, "Wait for an event",
            "Waits until a matching event happens (yes) or the time runs out (no). A dry run does not wait: it shows both branches.",
            YesNoPorts, true,
            [
                new("event", "Events", "event", Required: true, Placeholder: "power.changed, cast.*",
                    Help: "One or more event names, comma-separated. A name ending in * matches all that start so. Only events from now on count."),
                new("filter", "Only when", "filter", Placeholder: "stream=tv, to=on",
                    Help: "origin=external counts only what the app did not do itself."),
                new("seconds", "Up to seconds", "number", Required: true, Placeholder: "60", Help: "1 to 3600."),
            ]),
        new(ActionUndo, GroupAction, "Undo last change",
            "Puts the receiver back as it was before the last change that saved an undo point: an automation's first receiver step, an AI agent or a Room Doctor fix. Power, volume (capped at the safe volume), mute, input, sound mode and Zone 2.",
            OutPort, true,
            []),
    ];

    /// <summary>Event names a room event trigger can use (any other name works too).</summary>
    public static IReadOnlyList<string> KnownEventNames { get; } =
    [
        "power.changed", "input.changed", "sound_mode.changed", "mute.changed", "volume.settled", "zone2.changed",
        "sleep_timer.changed", "connection.changed", "session.started", "session.ended", "app.changed",
        "scene.activated", "lighting.state_changed", "appletv.woke", "appletv.slept", "appletv.playback_changed",
        "cast.app_started", "cast.playback_changed", "cast.app_ended", "homepod.connected", "homepod.disconnected",
        "source.changed",
    ];

    private static readonly Dictionary<string, AutomationNodeTypeInfo> ByType =
        All.ToDictionary(static t => t.Type, StringComparer.Ordinal);

    public static AutomationNodeTypeInfo? Find(string? type) =>
        type is not null && ByType.TryGetValue(type, out var info) ? info : null;

    public static bool IsTrigger(string? type) => Find(type)?.Group == GroupTrigger;

    public static bool IsCondition(string? type) => Find(type)?.Group == GroupCondition;
}
