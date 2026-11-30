using Denon.App.Core.Models;
using Denon.App.Core.Services;
using Xunit;

namespace Denon.App.Core.Tests;

/// <summary>
/// The building blocks from the "Evening Conductor" stress test: sun, held-state and session triggers, the plugin
/// state, once-a-day and group checks, and the location setting.
/// </summary>
public sealed partial class AutomationEventTests
{
    private static readonly LocationSettings Copenhagen = new() { Latitude = 55.68, Longitude = 12.57 };

    private static readonly AutomationValidationContext WithLocation = new(HasLocation: true);

    private static RoomEvent Manual() => new(DateTimeOffset.Now, "control", "automation", "manual", "desktop_ui", null);

    // ---- Sun times -----------------------------------------------------------------------------------------

    [Theory]
    // Place, date, sunrise and sunset in UTC (from published tables; the method is good to a minute or two).
    [InlineData(55.68, 12.57, "2026-06-21", "2026-06-21T02:25Z", "2026-06-21T19:57Z")]   // Copenhagen, midsummer
    [InlineData(55.68, 12.57, "2026-12-21", "2026-12-21T07:37Z", "2026-12-21T14:38Z")]   // Copenhagen, midwinter
    [InlineData(40.71, -74.01, "2026-06-21", "2026-06-21T09:25Z", "2026-06-22T00:31Z")]  // New York: sunset is the next UTC day
    [InlineData(35.68, 139.69, "2026-06-21", "2026-06-20T19:25Z", "2026-06-21T10:00Z")]  // Tokyo: sunrise is the UTC day before
    [InlineData(-33.87, 151.21, "2026-12-21", "2026-12-20T18:41Z", "2026-12-21T09:05Z")] // Sydney, southern summer
    public void SunTimes_MatchTheTables(double latitude, double longitude, string date, string sunrise, string sunset)
    {
        var (rise, set) = SunTimes.For(DateOnly.Parse(date), latitude, longitude);

        Assert.NotNull(rise);
        Assert.NotNull(set);
        Assert.InRange((rise!.Value - DateTimeOffset.Parse(sunrise)).Duration().TotalMinutes, 0, 4);
        Assert.InRange((set!.Value - DateTimeOffset.Parse(sunset)).Duration().TotalMinutes, 0, 4);
    }

    [Fact]
    public void SunTimes_PolarNightAndMidnightSun_HaveNoTime()
    {
        // Tromsø: no sunrise at midwinter, no sunset at midsummer.
        Assert.Equal((null, null), SunTimes.For(new DateOnly(2026, 12, 21), 69.65, 18.96));
        Assert.Equal((null, null), SunTimes.For(new DateOnly(2026, 6, 21), 69.65, 18.96));
    }

    [Fact]
    public void SunTrigger_AddsTheOffset()
    {
        var day = new DateOnly(2026, 12, 21);
        var before = Node("s", AutomationNodeTypes.TriggerSun, ("event", "sunset"), ("offset", "-30"));
        var sunrise = Node("r", AutomationNodeTypes.TriggerSun, ("event", "sunrise"));

        var hit = AutomationTriggers.SunTriggerTime(before, Copenhagen, day)!.Value;
        Assert.Equal(TimeSpan.FromMinutes(-30), hit.At - hit.Sun);
        Assert.Equal(SunTimes.For(day, 55.68, 12.57).Sunset, hit.Sun);
        Assert.Equal(SunTimes.For(day, 55.68, 12.57).Sunrise, AutomationTriggers.SunTriggerTime(sunrise, Copenhagen, day)!.Value.At);
        Assert.Null(AutomationTriggers.SunTriggerTime(before, new LocationSettings(), day));
        Assert.StartsWith("Sunset ", AutomationTriggers.DescribeSun(before, hit.Sun));
        Assert.EndsWith(" − 30 min", AutomationTriggers.DescribeSun(before, hit.Sun));
    }

    // ---- Validation ----------------------------------------------------------------------------------------

    private static AutomationGraph Graph(params AutomationNode[] nodes) =>
        new() { Id = "g", Name = "g", Nodes = [.. nodes], Edges = [] };

    [Fact]
    public void Validator_SunTriggerNeedsALocation_AndAnOffsetInRange()
    {
        var graph = Graph(Node("s", AutomationNodeTypes.TriggerSun, ("event", "sunset"), ("offset", "15")));
        Assert.Contains(AutomationGraphValidator.Validate(graph), p => p.NodeId == "s" && p.Message.Contains("set your location"));
        Assert.Empty(AutomationGraphValidator.Validate(graph, WithLocation));

        graph.Nodes[0].Config["offset"] = "300";
        Assert.Contains(AutomationGraphValidator.Validate(graph, WithLocation), p => p.Message.Contains("-240 to 240"));
        graph.Nodes[0].Config["offset"] = "15";
        graph.Nodes[0].Config["event"] = "noon";
        Assert.Contains(AutomationGraphValidator.Validate(graph, WithLocation), p => p.Message.Contains("choose sunset or sunrise"));
    }

    [Fact]
    public void Validator_HeldTriggers_CheckTheirNumbers()
    {
        var graph = Graph(
            Node("v", AutomationNodeTypes.TriggerVolumeAbove, ("level", "99"), ("seconds", "0")),
            Node("i", AutomationNodeTypes.TriggerIdle, ("minutes", "30"), ("power", "sometimes")),
            Node("l", AutomationNodeTypes.TriggerLongSession, ("minutes", "2000"), ("kind", "radio")));
        var problems = AutomationGraphValidator.Validate(graph);
        Assert.Equal(2, problems.Count(p => p.NodeId == "v"));
        Assert.Contains(problems, p => p.NodeId == "i" && p.Message.Contains("sometimes"));
        Assert.Contains(problems, p => p.NodeId == "l" && p.Message.Contains("1 to 1440"));
        Assert.Contains(problems, p => p.NodeId == "l" && p.Message.Contains("radio"));

        var good = Graph(
            Node("v", AutomationNodeTypes.TriggerVolumeAbove, ("level", "60"), ("seconds", "30")),
            Node("i", AutomationNodeTypes.TriggerIdle, ("minutes", "30"), ("power", "any")),
            Node("l", AutomationNodeTypes.TriggerLongSession, ("minutes", "120"), ("source", "DR1|TV 2"), ("kind", "tv_channel")));
        Assert.Empty(AutomationGraphValidator.Validate(good));
    }

    [Fact]
    public void Validator_Group_NamesUnconnectedChecks_WithoutALoop()
    {
        AutomationGraph Make() => new()
        {
            Id = "g", Name = "g",
            Nodes =
            [
                Node("t", AutomationNodeTypes.TriggerWebhook, ("hook", "x")),
                Node("grp", AutomationNodeTypes.ConditionGroup, ("mode", "any"), ("checks", "c1, c2")),
                Node("c1", AutomationNodeTypes.ConditionTime, ("from", "17:00"), ("to", "01:00")),
                Node("c2", AutomationNodeTypes.ConditionReceiver, ("power", "on")),
                Node("a", AutomationNodeTypes.ActionScene, ("sceneId", "movie-night")),
            ],
            Edges = [Edge("t", "grp"), Edge("grp", "a", AutomationNodeTypes.PortYes)],
        };

        Assert.Empty(AutomationGraphValidator.Validate(Make()));

        var connected = Make();
        connected.Edges.Add(Edge("c1", "a", AutomationNodeTypes.PortYes));
        Assert.Contains(AutomationGraphValidator.Validate(connected), p => p.NodeId == "c1" && p.Message.Contains("no connections"));

        var missing = Make();
        missing.FindNode("grp")!.Config["checks"] = "c1, nope, a";
        var problems = AutomationGraphValidator.Validate(missing);
        Assert.Contains(problems, p => p.Message.Contains("no check 'nope'"));
        Assert.Contains(problems, p => p.Message.Contains("'a' is not a check"));

        var loop = Make();
        loop.Nodes.Add(Node("grp2", AutomationNodeTypes.ConditionGroup, ("checks", "grp3")));
        loop.Nodes.Add(Node("grp3", AutomationNodeTypes.ConditionGroup, ("checks", "grp2")));
        Assert.Contains(AutomationGraphValidator.Validate(loop), p => p.Message.Contains("in a loop"));

        var empty = Make();
        empty.FindNode("grp")!.Config["checks"] = "";
        Assert.Contains(AutomationGraphValidator.Validate(empty), p => p.NodeId == "grp" && p.Message.Contains("fill in Checks"));
    }

    // ---- Plugin state --------------------------------------------------------------------------------------

    private static PluginStateFacts Plugin(string id, string name, string health, bool running = true, params (string Key, string Value)[] details) =>
        new(id, name, running, health, $"{name} status", details.ToDictionary(static d => d.Key, static d => d.Value));

    [Fact]
    public void PluginState_ReadsHealthAndDetails_ForAnyPlugin()
    {
        var effects = new FakeEffects();
        effects.Plugins["smart-tv"] = Plugin("smart-tv", "LG webOS TV", "connected", details: ("kind", "live_tv"));
        effects.Plugins["philips-hue"] = Plugin("philips-hue", "Philips Hue", "connected", details: [("lightsOn", "0"), ("lights", "8")]);
        effects.Plugins["homepod"] = Plugin("homepod", "HomePod", "connected", details: ("playbackState", "Playing"));
        effects.Plugins["off"] = Plugin("off", "Old plugin", "disabled", running: false);

        (bool Pass, string Why) Check(params (string Key, string Value)[] config) =>
            AutomationGraphRunner.Evaluate(Node("c", AutomationNodeTypes.ConditionPlugin, config), Manual(), effects, DateTimeOffset.Now);

        Assert.True(Check(("pluginId", "smart-tv"), ("state", "connected")).Pass);
        Assert.False(Check(("pluginId", "smart-tv"), ("state", "not_connected")).Pass);
        Assert.True(Check(("pluginId", "homepod"), ("filter", "playbackState=Playing")).Pass);

        var lights = Check(("pluginId", "philips-hue"), ("filter", "lightsOn>0"));
        Assert.False(lights.Pass);
        Assert.Equal("No: Philips Hue reports lightsOn=0, not lightsOn>0.", lights.Why);
        effects.Plugins["philips-hue"] = Plugin("philips-hue", "Philips Hue", "connected", details: [("lightsOn", "3"), ("lights", "8")]);
        Assert.True(Check(("pluginId", "philips-hue"), ("filter", "lightsOn>0")).Pass);

        // health and status are keys too; a missing key never matches.
        Assert.True(Check(("pluginId", "smart-tv"), ("filter", "health=connected|idle")).Pass);
        Assert.Contains("nothing=(none)", Check(("pluginId", "smart-tv"), ("filter", "nothing=1")).Why);

        Assert.Equal("No: Old plugin is not running.", Check(("pluginId", "off")).Why);
        Assert.Equal("No: there is no plugin 'ghost'.", Check(("pluginId", "ghost")).Why);
    }

    // ---- Once a day ----------------------------------------------------------------------------------------

    [Fact]
    public void OncePerDay_SaysYesOnce_AndADryRunDoesNotUseIt()
    {
        var effects = new FakeEffects();
        var graph = Graph(Node("once", AutomationNodeTypes.ConditionOncePerDay));
        var node = graph.Nodes[0];
        var evening = new DateTimeOffset(2026, 11, 29, 21, 0, 0, TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 11, 29)));

        Assert.True(AutomationGraphRunner.Evaluate(node, Manual(), effects, evening, new AutomationCheckContext(graph, dryRun: true)).Pass);
        Assert.Empty(effects.OnceDays);
        Assert.True(AutomationGraphRunner.Evaluate(node, Manual(), effects, evening, new AutomationCheckContext(graph, dryRun: false)).Pass);
        Assert.False(AutomationGraphRunner.Evaluate(node, Manual(), effects, evening.AddHours(1), new AutomationCheckContext(graph, dryRun: false)).Pass);
        Assert.True(AutomationGraphRunner.Evaluate(node, Manual(), effects, evening.AddDays(1), new AutomationCheckContext(graph, dryRun: false)).Pass);
    }

    [Fact]
    public void OncePerDay_ADayThatStartsAt4_KeepsTheEveningAsOneDay()
    {
        var effects = new FakeEffects();
        var graph = Graph(Node("once", AutomationNodeTypes.ConditionOncePerDay, ("resetAt", "04:00")));
        var offset = TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 11, 29));
        var evening = new DateTimeOffset(2026, 11, 29, 22, 0, 0, offset);

        Assert.True(AutomationGraphRunner.Evaluate(graph.Nodes[0], Manual(), effects, evening, new AutomationCheckContext(graph, false)).Pass);
        Assert.False(AutomationGraphRunner.Evaluate(graph.Nodes[0], Manual(), effects, evening.AddHours(3), new AutomationCheckContext(graph, false)).Pass);  // 01:00
        Assert.True(AutomationGraphRunner.Evaluate(graph.Nodes[0], Manual(), effects, evening.AddHours(7), new AutomationCheckContext(graph, false)).Pass);   // 05:00
    }

    // ---- Groups --------------------------------------------------------------------------------------------

    private static AutomationGraph GroupGraph(string mode, string checks) => new()
    {
        Id = "grp-graph", Name = "Groups", Enabled = true,
        Nodes =
        [
            Node("t", AutomationNodeTypes.TriggerWebhook, ("hook", "x")),
            Node("grp", AutomationNodeTypes.ConditionGroup, ("mode", mode), ("checks", checks)),
            Node("standby", AutomationNodeTypes.ConditionReceiver, ("power", "standby")),
            Node("dr1", AutomationNodeTypes.ConditionSource, ("source", "DR1")),
            Node("once", AutomationNodeTypes.ConditionOncePerDay),
            Node("a", AutomationNodeTypes.ActionScene, ("sceneId", "movie-night")),
        ],
        Edges = [Edge("t", "grp"), Edge("grp", "a", AutomationNodeTypes.PortYes)],
    };

    [Fact]
    public async Task Group_All_StopsAtTheFirstNo_SoOnceADayIsNotUsedUp()
    {
        var graph = GroupGraph("all", "standby, once");
        Assert.Empty(AutomationGraphValidator.Validate(graph));
        var effects = new FakeEffects { Facts = new ReceiverFacts(true, "TV", false) };

        var run = await AutomationGraphRunner.RunAsync(graph, graph.FindNode("t")!, null, "test", effects, dryRun: false, DateTimeOffset.Now, default);

        Assert.Equal(["t", "standby", "grp"], run.Steps.Select(static s => s.NodeId));
        Assert.Equal("no", run.Steps.Single(s => s.NodeId == "grp").Outcome);
        Assert.Contains("one check says no (the receiver is on)", run.Summary);
        Assert.Empty(effects.OnceDays);
        Assert.Empty(effects.Calls);
    }

    [Fact]
    public async Task Group_Any_SaysYesAtTheFirstYes_AndRunsTheBranch()
    {
        var graph = GroupGraph("any", "standby, dr1, once");
        var effects = new FakeEffects { Facts = new ReceiverFacts(true, "TV", false) };

        var run = await AutomationGraphRunner.RunAsync(graph, graph.FindNode("t")!, null, "test", effects, dryRun: false, DateTimeOffset.Now, default);

        Assert.Equal(["t", "standby", "dr1", "grp", "a"], run.Steps.Select(static s => s.NodeId));
        Assert.Equal("Yes: one check says yes (DR1 (TV channel) plays now).", run.Steps.Single(s => s.NodeId == "grp").Message);
        Assert.Equal(["scene:movie-night"], effects.Calls);
        Assert.Empty(effects.OnceDays); // never asked
    }

    [Fact]
    public async Task Group_InAGroup_AsksTheInnerGroup()
    {
        var graph = GroupGraph("all", "inner");
        graph.Nodes.Add(Node("inner", AutomationNodeTypes.ConditionGroup, ("mode", "any"), ("checks", "standby, dr1")));
        Assert.Empty(AutomationGraphValidator.Validate(graph));
        var effects = new FakeEffects { Facts = new ReceiverFacts(true, "TV", false), Current = ListeningSource.Create("tv_channel", "TV 2") };

        var run = await AutomationGraphRunner.RunAsync(graph, graph.FindNode("t")!, null, "test", effects, dryRun: true, DateTimeOffset.Now, default);

        Assert.Equal(["t", "standby", "dr1", "inner", "grp"], run.Steps.Select(static s => s.NodeId));
        Assert.Equal("No: none of the 2 checks says yes.", run.Steps.Single(s => s.NodeId == "inner").Message);
        Assert.Equal("no", run.Steps.Single(s => s.NodeId == "grp").Outcome);
    }

    // ---- Tick triggers (engine) ----------------------------------------------------------------------------

    /// <summary>Engine ticks every 3 s from <paramref name="from"/> to <paramref name="to"/> seconds after <paramref name="t0"/>, as the app runs them.</summary>
    private static async Task TicksAsync(Rig rig, DateTimeOffset t0, int from, int to)
    {
        for (var s = from; s <= to; s += 3)
        {
            await rig.Engine.EvaluateTickAsync(t0.AddSeconds(s), default);
        }
    }

    private static AutomationGraph TickGraph(AutomationNode trigger) =>
        new()
        {
            Id = "tick", Name = "tick", Enabled = true, CooldownSeconds = 0,
            Nodes = [trigger, Node("a", AutomationNodeTypes.ActionReceiver, ("command", "mute"), ("value", ""))],
            Edges = [Edge(trigger.Id, "a")],
        };

    [Fact]
    public async Task VolumeAbove_FiresOnceAfterTheTime_AndAgainOnlyAfterItCameDown()
    {
        var rig = await CreateRigAsync(TickGraph(Node("t", AutomationNodeTypes.TriggerVolumeAbove, ("level", "60"), ("seconds", "30"))));
        using var _ = rig.Cleanup;
        var t0 = DateTimeOffset.Now;
        var loud = new ReceiverFacts(true, "TV", false, Volume: 64);
        var quiet = new ReceiverFacts(true, "TV", false, Volume: 50);

        rig.Effects.Facts = loud;
        await TicksAsync(rig, t0, 0, 27);
        Assert.Empty(rig.Effects.Calls);
        await TicksAsync(rig, t0, 30, 30);
        Assert.Equal(["receiver:mute:"], rig.Effects.Calls);
        await TicksAsync(rig, t0, 33, 90);
        Assert.Single(rig.Effects.Calls); // still loud: no second run

        rig.Effects.Facts = quiet;
        await TicksAsync(rig, t0, 93, 93);
        rig.Effects.Facts = loud;
        await TicksAsync(rig, t0, 96, 123);
        Assert.Single(rig.Effects.Calls);
        await TicksAsync(rig, t0, 126, 126);
        Assert.Equal(2, rig.Effects.Calls.Count);
        Assert.Contains("Volume 64 above 60 for 30 s", rig.Engine.GetLastRuns()["tick"].Summary);
    }

    [Fact]
    public async Task Idle_FiresWhenNothingPlayed_AndStandbyCountsOnlyWhenAsked()
    {
        var onOnly = TickGraph(Node("t", AutomationNodeTypes.TriggerIdle, ("minutes", "10"), ("power", "on")));
        var any = TickGraph(Node("t", AutomationNodeTypes.TriggerIdle, ("minutes", "10"), ("power", "any")));
        any.Id = any.Name = "any";
        var rig = await CreateRigAsync(onOnly, any);
        using var _ = rig.Cleanup;
        var t0 = DateTimeOffset.Now;

        // Standby for 10 minutes: only "any" counts it. Ticks every few seconds, as the engine does.
        rig.Effects.Facts = new ReceiverFacts(false, null, null, IsPlaying: false);
        await TicksAsync(rig, t0, 0, 600);
        Assert.Single(rig.Effects.Calls);
        Assert.Equal("any", rig.Engine.GetLastRuns().Keys.Single());

        // On and paused for 10 minutes: "on" fires now; "any" already fired for this stretch.
        rig.Effects.Facts = new ReceiverFacts(true, "NET", false, IsHeosPlaying: false, IsPlaying: false);
        var t1 = t0.AddSeconds(603);
        await TicksAsync(rig, t1, 0, 600);
        Assert.Equal(2, rig.Effects.Calls.Count);
        Assert.Contains("Nothing played for 10 min", rig.Engine.GetLastRuns()["tick"].Summary);
    }

    [Fact]
    public async Task LongSession_ShortGapsDoNotEndIt_AndAFilterNeedsThatSource()
    {
        var anything = TickGraph(Node("t", AutomationNodeTypes.TriggerLongSession, ("minutes", "5")));
        var dr1 = TickGraph(Node("t", AutomationNodeTypes.TriggerLongSession, ("minutes", "5"), ("source", "DR1")));
        dr1.Id = dr1.Name = "dr1";
        var rig = await CreateRigAsync(anything, dr1);
        using var _ = rig.Cleanup;
        var playing = new ReceiverFacts(true, "TV", false, IsPlaying: true);
        var t0 = DateTimeOffset.Now;

        rig.Effects.Current = ListeningSource.Create("tv_channel", "TV 2");
        rig.Effects.Facts = playing;
        await TicksAsync(rig, t0, 0, 117);
        // A 30 s gap (the TV reconnects): the session goes on.
        rig.Effects.Facts = new ReceiverFacts(true, "TV", false, IsPlaying: false);
        await TicksAsync(rig, t0, 120, 147);
        rig.Effects.Facts = playing;
        await TicksAsync(rig, t0, 150, 300);

        Assert.Single(rig.Effects.Calls);
        Assert.Equal("tick", rig.Engine.GetLastRuns().Keys.Single()); // TV 2 is not DR1
        Assert.Contains("TV 2 has played for 5 min", rig.Engine.GetLastRuns()["tick"].Summary);
    }

    [Fact]
    public async Task SunTrigger_FiresOnceInItsMinute()
    {
        var trigger = Node("t", AutomationNodeTypes.TriggerSun, ("event", "sunset"), ("offset", "15"), ("days", "Daily"));
        var rig = await CreateRigAsync(TickGraph(trigger));
        using var _ = rig.Cleanup;
        await rig.Store.UpdateAsync(static s => s.Location = new LocationSettings { Latitude = 55.68, Longitude = 12.57 });
        var hit = AutomationTriggers.SunTriggerTime(trigger, Copenhagen, new DateOnly(2026, 12, 21))!.Value;

        await rig.Engine.EvaluateTickAsync(hit.At.AddSeconds(-3), default);
        Assert.Empty(rig.Effects.Calls);
        await rig.Engine.EvaluateTickAsync(hit.At.AddSeconds(1), default);
        await rig.Engine.EvaluateTickAsync(hit.At.AddSeconds(4), default);
        await rig.Engine.EvaluateTickAsync(hit.At.AddSeconds(30), default);
        Assert.Equal(["receiver:mute:"], rig.Effects.Calls);
        Assert.Contains("Sunset ", rig.Engine.GetLastRuns()["tick"].Summary);
        Assert.Contains("+ 15 min", rig.Engine.GetLastRuns()["tick"].Summary);
    }

    [Fact]
    public async Task SunTrigger_ANegativeOffset_CanFireTheDayBefore()
    {
        // Reykjavík at midsummer: sunrise about 02:55; 4 h before is the evening of the day before.
        var trigger = Node("t", AutomationNodeTypes.TriggerSun, ("event", "sunrise"), ("offset", "-240"));
        var reykjavik = new LocationSettings { Latitude = 64.15, Longitude = -21.94 };
        var rig = await CreateRigAsync(TickGraph(trigger));
        using var _ = rig.Cleanup;
        await rig.Store.UpdateAsync(s => s.Location = reykjavik.Clone());
        var hit = AutomationTriggers.SunTriggerTime(trigger, reykjavik, new DateOnly(2026, 6, 21))!.Value;
        Assert.True(hit.At.UtcDateTime.Date < hit.Sun.UtcDateTime.Date);

        await rig.Engine.EvaluateTickAsync(hit.At.AddSeconds(2), default);
        await rig.Engine.EvaluateTickAsync(hit.At.AddSeconds(5), default);
        Assert.Equal(["receiver:mute:"], rig.Effects.Calls);
    }

    [Fact]
    public void Validator_DuplicateGroupIds_AreReported_NotThrown()
    {
        var graph = GroupGraph("all", "standby");
        graph.Nodes.Add(Node("grp", AutomationNodeTypes.ConditionGroup, ("checks", "dr1")));

        var problems = AutomationGraphValidator.Validate(graph);
        Assert.Contains(problems, p => p.NodeId == "grp" && p.Message.Contains("its own id"));
    }

    [Fact]
    public async Task SunTrigger_WithoutALocation_DoesNothing()
    {
        var trigger = Node("t", AutomationNodeTypes.TriggerSun, ("event", "sunset"));
        var rig = await CreateRigAsync(TickGraph(trigger));
        using var _ = rig.Cleanup;
        var hit = AutomationTriggers.SunTriggerTime(trigger, Copenhagen, new DateOnly(2026, 12, 21))!.Value;

        await rig.Engine.EvaluateTickAsync(hit.At.AddSeconds(1), default);
        Assert.Empty(rig.Effects.Calls);
    }

    [Fact]
    public void IsPlayingKnown_IsUnknownWhileTheAvrIsNotConfirmed()
    {
        var player = new ReceiverPlayerInfo("Living Room", 101, "AVR-X2400H", "1.0", "192.168.1.50", "wired", 1, "SER-A");
        var media = new NowPlayingMedia("", "", "", "", "", "", "", null, null);
        ReceiverStatus Status(bool on, string input, string play, bool confirmed) =>
            new(player, play, 40, false, media, DateTimeOffset.Now, IsPoweredOn: on, IsMainZoneOn: on, InputSource: input, SoundMode: "STEREO", IsAvrConfirmed: confirmed);

        // HEOS alone (port 23 down) says "on, NET, stopped" while the receiver may play TV audio: not idle.
        Assert.Null(ListeningSource.IsPlayingKnown(Status(true, "NET", "stop", confirmed: false), []));
        Assert.False(ListeningSource.IsPlayingKnown(Status(true, "NET", "stop", confirmed: true), []));
        Assert.True(ListeningSource.IsPlayingKnown(Status(true, "TV", "stop", confirmed: true), []));
        Assert.False(ListeningSource.IsPlayingKnown(Status(false, "TV", "stop", confirmed: true), []));
    }

    // ---- Hold tracker and settings -------------------------------------------------------------------------

    [Fact]
    public void HoldTracker_StartsAgainAfterNobodyWatched()
    {
        var tracker = new AutomationHoldTracker();
        var t0 = DateTimeOffset.Now;
        var need = TimeSpan.FromMinutes(1);

        Assert.False(tracker.Update("k", true, t0, need, TimeSpan.Zero, out _));
        // The automation was off for an hour: the stretch starts again instead of firing at once.
        Assert.False(tracker.Update("k", true, t0.AddHours(1), need, TimeSpan.Zero, out var held));
        Assert.Equal(TimeSpan.Zero, held);
        for (var s = 3; s < 60; s += 3)
        {
            Assert.False(tracker.Update("k", true, t0.AddHours(1).AddSeconds(s), need, TimeSpan.Zero, out _));
        }

        Assert.True(tracker.Update("k", true, t0.AddHours(1).AddMinutes(1), need, TimeSpan.Zero, out _));
    }

    [Fact]
    public void Location_HalfSetOrOutOfRange_IsCleared_AndCloned()
    {
        var settings = AppSettings.CreateDefault();
        Assert.False(settings.Location.IsSet);

        settings.Location = new LocationSettings { Latitude = 55.68 };
        Assert.False(AppSettingsStore.Normalize(settings).Location.IsSet);
        Assert.Null(AppSettingsStore.Normalize(settings).Location.Latitude);

        settings.Location = new LocationSettings { Latitude = 95, Longitude = 12 };
        Assert.Null(AppSettingsStore.Normalize(settings).Location.Latitude);

        settings.Location = new LocationSettings { Latitude = 55.68, Longitude = 12.57, Name = "  Copenhagen, Denmark " };
        var normalized = AppSettingsStore.Normalize(settings);
        Assert.True(normalized.Location.IsSet);
        Assert.Equal(12.57, normalized.Clone().Location.Longitude);
        Assert.Equal("Copenhagen, Denmark", normalized.Clone().Location.Name);

        settings.Location = new LocationSettings { Latitude = 55.68, Longitude = 12.57, Name = new string('x', 300) };
        Assert.Equal(PlaceSearchService.MaxQueryLength, AppSettingsStore.Normalize(settings).Location.Name!.Length);
        settings.Location = new LocationSettings { Longitude = 12.57, Name = "Copenhagen" };
        Assert.Null(AppSettingsStore.Normalize(settings).Location.Name); // no place without its numbers
        Assert.True(AutomationValidationContext.For(normalized).HasLocation);
    }
}
