using Denon.App.Core.Heos;
using Denon.App.Core.Models;
using Denon.App.Core.Plugins;
using Denon.App.Core.Services;
using Denon.App.PluginSdk;
using Xunit;

namespace Denon.App.Core.Tests;

/// <summary>
/// The actions from the "Evening Conductor" stress test (volume fade, wait for an event, undo) and the dry-run check of
/// plugin action parameters.
/// </summary>
public sealed partial class AutomationEventTests
{
    private static AutomationGraph ActionGraph(params AutomationNode[] actions)
    {
        var graph = new AutomationGraph
        {
            Id = "act", Name = "act", Enabled = true, CooldownSeconds = 0,
            Nodes = [Node("t", AutomationNodeTypes.TriggerWebhook, ("hook", "x")), .. actions],
            Edges = [Edge("t", actions[0].Id)],
        };
        for (var i = 1; i < actions.Length; i++)
        {
            graph.Edges.Add(Edge(actions[i - 1].Id, actions[i].Id));
        }

        return graph;
    }

    private static Task<AutomationRun> RunAsync(AutomationGraph graph, FakeEffects effects, bool dryRun = false) =>
        AutomationGraphRunner.RunAsync(graph, graph.FindNode("t")!, null, "test", effects, dryRun, DateTimeOffset.Now, default);

    // ---- Wait for an event ---------------------------------------------------------------------------------

    private static AutomationGraph WaitGraph() => new()
    {
        Id = "wait", Name = "wait", Enabled = true,
        Nodes =
        [
            Node("t", AutomationNodeTypes.TriggerWebhook, ("hook", "x")),
            Node("w", AutomationNodeTypes.ActionWaitEvent, ("event", "power.changed"), ("filter", "stream=tv, to=on"), ("seconds", "90")),
            Node("ok", AutomationNodeTypes.ActionScene, ("sceneId", "movie-night")),
            Node("undo", AutomationNodeTypes.ActionUndo),
        ],
        Edges = [Edge("t", "w"), Edge("w", "ok", AutomationNodeTypes.PortYes), Edge("w", "undo", AutomationNodeTypes.PortNo)],
    };

    [Fact]
    public async Task WaitForEvent_FollowsYesWhenItCame_AndNoWhenTimeRanOut()
    {
        var graph = WaitGraph();
        Assert.Empty(AutomationGraphValidator.Validate(graph));

        var effects = new FakeEffects { NextEvent = Event("power.changed", stream: "tv", device: "lg-tv", data: ("to", "on")) };
        var run = await RunAsync(graph, effects);
        Assert.Equal(["wait-event:power.changed:90", "scene:movie-night"], effects.Calls);
        Assert.Equal("yes", run.Steps.Single(s => s.NodeId == "w").Outcome);

        effects = new FakeEffects { NextEvent = Event("power.changed", stream: "tv", device: "lg-tv", data: ("to", "standby")) };
        run = await RunAsync(graph, effects);
        Assert.Equal(["wait-event:power.changed:90", "undo"], effects.Calls);
        Assert.Equal("No power.changed (stream=tv, to=on) within 90 s.", run.Steps.Single(s => s.NodeId == "w").Message);
    }

    [Fact]
    public async Task WaitForEvent_DryRun_DoesNotWait_AndShowsBothBranches()
    {
        var effects = new FakeEffects();
        var run = await RunAsync(WaitGraph(), effects, dryRun: true);

        Assert.Empty(effects.Calls);
        Assert.Equal(["t", "w", "ok", "undo"], run.Steps.Select(static s => s.NodeId));
        Assert.All(run.Steps, static s => Assert.Equal("would-run", s.Outcome));
    }

    [Fact]
    public async Task WaitForEvent_OnTheRealBus_IgnoresAnEventFromBeforeTheWait()
    {
        var graph = new AutomationGraph
        {
            Id = "bus-wait", Name = "bus-wait", Enabled = true,
            Nodes =
            [
                Node("t", AutomationNodeTypes.TriggerWebhook, ("hook", "x")),
                Node("w", AutomationNodeTypes.ActionWaitEvent, ("event", "test.ping"), ("seconds", "10")),
            ],
            Edges = [Edge("t", "w")],
        };
        var rig = await CreateRigAsync(graph);
        using var _ = rig.Cleanup;
        rig.Engine.EffectsOverride = null; // the real bus

        var running = rig.Engine.HandleRoomEventAsync(Hook("x"), DateTimeOffset.Now);
        rig.Bus.Publish(new RoomEvent(DateTimeOffset.Now.AddMinutes(-1), "control", "old", "test.ping", "external", null));
        await Task.Delay(300);
        Assert.False(running.IsCompleted);

        rig.Bus.Publish(new RoomEvent(DateTimeOffset.Now, "control", "new", "test.ping", "external", null));
        var run = Assert.Single(await running.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal("test.ping from new came.", run.Steps.Single(s => s.NodeId == "w").Message);
    }

    [Fact]
    public void Waits_CountInTheWebhookEstimate_AndTheValidatorChecksThem()
    {
        var graph = ActionGraph(
            Node("f", AutomationNodeTypes.ActionVolumeFade, ("to", "30"), ("seconds", "20")),
            Node("w", AutomationNodeTypes.ActionWaitEvent, ("event", "volume.settled"), ("seconds", "60")));
        Assert.Equal(80, AutomationGraphRunner.LongestWaitSeconds(graph, "t"));

        graph.FindNode("f")!.Config["to"] = "120";
        graph.FindNode("f")!.Config["seconds"] = "0";
        graph.FindNode("w")!.Config["seconds"] = "4000";
        var problems = AutomationGraphValidator.Validate(graph);
        Assert.Contains(problems, p => p.NodeId == "f" && p.Message.Contains("0 to 98"));
        Assert.Contains(problems, p => p.NodeId == "f" && p.Message.Contains("1 to 600"));
        Assert.Contains(problems, p => p.NodeId == "w" && p.Message.Contains("1 to 3600"));
        Assert.True(AutomationGraphRunner.IsWaitStep(AutomationNodeTypes.ActionWaitEvent));
        Assert.False(AutomationGraphRunner.IsWaitStep(AutomationNodeTypes.ActionVolumeFade));
    }

    // ---- Volume fade and undo ------------------------------------------------------------------------------

    [Fact]
    public async Task Fade_IsCappedAtTheSafeVolume_InARunAndADryRun()
    {
        var graph = ActionGraph(Node("f", AutomationNodeTypes.ActionVolumeFade, ("to", "90"), ("seconds", "20")));
        var effects = new FakeEffects { SafeVolume = 65, Facts = new ReceiverFacts(true, "TV", false, Volume: 45) };

        var dry = await RunAsync(graph, effects, dryRun: true);
        Assert.Equal("Fade the volume from 45 to 65 (capped from 90 at the safe volume) over 20 s", dry.Steps.Single(s => s.NodeId == "f").Message);
        Assert.Empty(effects.Calls);

        var run = await RunAsync(graph, effects);
        Assert.Equal(["fade:65:20"], effects.Calls);
        Assert.True(run.Success);
    }

    [Fact]
    public void Fade_SeesAVolumeOfZero_AsAHandChange()
    {
        var player = new ReceiverPlayerInfo("Living Room", 101, "AVR-X2400H", "1.0", "192.168.1.50", "wired", 1, "SER-A");
        var media = new NowPlayingMedia("", "", "", "", "", "", "", null, null);
        ReceiverStatus Status(int volume, double exact) =>
            new(player, "stop", volume, false, media, DateTimeOffset.Now, IsPoweredOn: true, IsMainZoneOn: true, InputSource: "TV", SoundMode: "STEREO") { VolumeExact = exact };

        Assert.Equal(0, AutomationEngineService.KnownVolume(Status(0, 0)));
        Assert.Equal(42.5, AutomationEngineService.KnownVolume(Status(42, 42.5)));
        Assert.Null(AutomationEngineService.KnownVolume(null));
    }

    [Fact]
    public async Task Undo_RunsInARun_AndADryRunSaysWhatItWouldRestore()
    {
        var graph = ActionGraph(Node("u", AutomationNodeTypes.ActionUndo));
        var effects = new FakeEffects();

        Assert.Equal("Undo: back to before 'Automation: test'", (await RunAsync(graph, effects, dryRun: true)).Steps.Last().Message);
        Assert.Empty(effects.Calls);
        await RunAsync(graph, effects);
        Assert.Equal(["undo"], effects.Calls);
    }

    [Fact]
    public async Task Engine_SavesOneUndoPointPerRun_BeforeTheFirstReceiverChange()
    {
        var graph = ActionGraph(
            Node("w", AutomationNodeTypes.ActionDelay, ("seconds", "1")),
            Node("v", AutomationNodeTypes.ActionReceiver, ("command", "volume"), ("value", "30")),
            Node("m", AutomationNodeTypes.ActionReceiver, ("command", "mute"), ("value", "")));
        var rig = await CreateRigAsync(graph);
        using var _ = rig.Cleanup;
        var player = new ReceiverPlayerInfo("Living Room", 101, "AVR-X2400H", "1.0", "192.168.1.50", "wired", 1, "SER-A");
        rig.State.UpdateStatus(new ReceiverStatus(
            player, "stop", 42, false, new NowPlayingMedia("", "", "", "", "", "", "", null, null), DateTimeOffset.Now,
            IsPoweredOn: true, IsMainZoneOn: true, InputSource: "TV", SoundMode: "MOVIE", IsAvrConfirmed: true));
        Assert.False(rig.Intelligence.CanUndo);

        Assert.Single(await rig.Engine.HandleRoomEventAsync(Hook("x"), DateTimeOffset.Now));

        var snapshot = rig.Intelligence.LastSnapshot;
        Assert.NotNull(snapshot);
        Assert.Equal("Automation: act", snapshot.Reason);
        Assert.Equal(42, snapshot.Volume);
        Assert.Equal(["wait:1", "receiver:volume:30", "receiver:mute:"], rig.Effects.Calls);

        // A dry run saves none.
        var before = rig.Intelligence.LastSnapshot;
        await rig.Engine.RunGraphNowAsync(graph, null, null, dryRun: true);
        Assert.Same(before, rig.Intelligence.LastSnapshot);
    }

    // ---- Plugin action parameters --------------------------------------------------------------------------

    [Fact]
    public async Task DryRun_FailsAPluginStep_WhenThePluginSaysTheParametersAreWrong()
    {
        var graph = ActionGraph(Node("p", AutomationNodeTypes.ActionPlugin, ("pluginId", "philips-hue"), ("actionId", "hue.movie_dim"), ("p:roomId", "Kitchn")));
        var effects = new FakeEffects
        {
            PluginCheck = (_, _, parameters) => parameters["roomId"] == "Kitchn" ? ["No Hue room with the id 'Kitchn'."] : [],
        };

        var run = await RunAsync(graph, effects, dryRun: true);
        var step = run.Steps.Single(s => s.NodeId == "p");
        Assert.Equal("failed", step.Outcome);
        Assert.Equal("philips-hue:hue.movie_dim: No Hue room with the id 'Kitchn'.", step.Message);
        Assert.False(run.Success);

        // The validator says it too, when it is given the plugins.
        var context = new AutomationValidationContext(false, effects.PluginCheck);
        Assert.Contains(AutomationGraphValidator.Validate(graph, context), p => p.NodeId == "p" && p.Message.Contains("Kitchn"));
        // A plugin that cannot tell (null) passes.
        Assert.Empty(AutomationGraphValidator.Validate(graph, new AutomationValidationContext(false, (_, _, _) => null)));
    }

    [Fact]
    public async Task PluginHost_ChecksNamesRequiredParametersAndAsksThePlugin()
    {
        var log = new AppLogStore(Path.Combine(_tempDir, "check.log"));
        var store = new AppSettingsStore(log, Path.Combine(_tempDir, "check-settings.json"));
        await store.InitializeAsync();
        using var bus = new RoomEventBus(log);
        await using var telemetry = new EventTelemetryLog(store, log, bus, Path.Combine(_tempDir, "check-events"));
        var state = new ReceiverStateStore();
        var controller = new ReceiverController(new HeosClient(), new DenonAvrClient(), store, state, telemetry, log);
        await using var host = new PluginHostService([new CheckingPlugin()], store, state, controller, telemetry, log);
        await host.InitializeAndStartAsync();

        IReadOnlyList<string>? Check(string action, params (string Key, string Value)[] p) =>
            host.CheckActionParameters("checker", action, p.ToDictionary(static x => x.Key, static x => x.Value, StringComparer.OrdinalIgnoreCase));

        Assert.Empty(Check("speak", ("device", "Kitchen"), ("text", "hi"))!);
        Assert.Equal(["Speak has no parameter 'volume' (it takes device, text)."], Check("speak", ("device", "Kitchen"), ("text", "hi"), ("volume", "3")));
        Assert.Equal(["Speak needs the parameter 'text'."], Check("speak", ("device", "Kitchen")));
        Assert.Equal(["No device 'Kitchn'. Devices: Kitchen, Bedroom."], Check("speak", ("device", "Kitchn"), ("text", "hi")));
        Assert.Equal(["Ping takes no parameters, not 'x'."], Check("ping", ("x", "1")));
        Assert.Equal(["Checker has no action 'nope'."], Check("nope"));
        Assert.Null(host.CheckActionParameters("missing-plugin", "speak", new Dictionary<string, string>()));
    }

    [Fact]
    public void HueAndHomeAssistant_SayWhatTheyKnow()
    {
        var rooms = new[]
        {
            new Denon.Plugin.PhilipsHue.Models.HueRoomGroup("1", "Living room", "Room", "Living room", false, false, 0, []),
            new Denon.Plugin.PhilipsHue.Models.HueRoomGroup("2", "Kitchen", "Room", "Kitchen", false, false, 0, []),
        };
        IReadOnlyList<string> Hue(params (string Key, string Value)[] p) =>
            Denon.Plugin.PhilipsHue.PhilipsHuePlugin.CheckRoomParameters(p.ToDictionary(static x => x.Key, static x => x.Value), rooms);

        Assert.Empty(Hue(("roomId", "2")));
        Assert.Empty(Hue(("room", "kitchen")));
        Assert.Empty(Hue(("room", "all")));
        Assert.Contains("No Hue room with the id '7'", Assert.Single(Hue(("roomId", "7"))));
        Assert.Contains("No Hue room 'Kitchn'", Assert.Single(Hue(("room", "Kitchn"))));
        Assert.Empty(Denon.Plugin.PhilipsHue.PhilipsHuePlugin.CheckRoomParameters(new Dictionary<string, string> { ["roomId"] = "7" }, []));

        var ha = new Denon.Plugin.HomeAssistant.HomeAssistantPlugin();
        Assert.Empty(ha.CheckActionParameters("ha.trigger_entity", new Dictionary<string, string> { ["entityId"] = "scene.movie_time" }));
        Assert.Single(ha.CheckActionParameters("ha.trigger_entity", new Dictionary<string, string> { ["entityId"] = "movie_time" }));
    }

    /// <summary>A plugin with two actions that knows its devices.</summary>
    [Fact]
    public async Task Checks_of_one_plugin_share_one_refresh_and_a_slow_refresh_is_not_cancelled()
    {
        var log = new AppLogStore(Path.Combine(_tempDir, "refresh.log"));
        var store = new AppSettingsStore(log, Path.Combine(_tempDir, "refresh-settings.json"));
        await store.InitializeAsync();
        using var bus = new RoomEventBus(log);
        await using var telemetry = new EventTelemetryLog(store, log, bus, Path.Combine(_tempDir, "refresh-events"));
        var state = new ReceiverStateStore();
        var controller = new ReceiverController(new HeosClient(), new DenonAvrClient(), store, state, telemetry, log);
        var plugin = new SlowRefreshPlugin();
        await using var host = new PluginHostService([plugin], store, state, controller, telemetry, log);
        await host.InitializeAndStartAsync();
        using var engine = new AutomationEngineService(store, controller, state, host, telemetry, bus, log) { PluginRefreshWait = TimeSpan.FromMilliseconds(200) };

        var graph = new AutomationGraph
        {
            Id = "lamp", Name = "lamp",
            Nodes = [Node("t", AutomationNodeTypes.TriggerWebhook, ("hook", "x")), Node("c", AutomationNodeTypes.ConditionPlugin, ("pluginId", "slow"), ("state", "connected"))],
            Edges = [Edge("t", "c")],
        };

        // Two checks at once (one event starting two automations): one refresh, both wait for it (at most the limit).
        var runs = await Task.WhenAll(
            engine.RunGraphNowAsync(graph, "t", null, dryRun: true),
            engine.RunGraphNowAsync(graph.Clone(), "t", null, dryRun: true));
        Assert.Equal(1, plugin.Refreshes);
        Assert.All(runs, static run => Assert.Equal("yes", run.Steps.Single(s => s.NodeId == "c").Outcome));

        // The refresh outlived the wait: it was not cancelled, so the plugin is not marked as failed.
        Assert.Equal(PluginHealthState.Connected, host.GetPlugins().Single(static p => p.Id == "slow").Health);
        Assert.False(plugin.Cancelled);

        plugin.Gate.SetResult();
        await plugin.Finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(50);
        await engine.RunGraphNowAsync(graph, "t", null, dryRun: true); // within 30 s of the finished refresh
        Assert.Equal(1, plugin.Refreshes);
    }

    private sealed class SlowRefreshPlugin : IDenonPlugin
    {
        private IPluginContext? _context;
        private int _refreshes;

        public TaskCompletionSource Gate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Refreshes => Volatile.Read(ref _refreshes);

        public bool Cancelled { get; private set; }

        public PluginManifest Manifest { get; } = new("slow", "Slow", "1.0", "test", "", "Test", "#000000", "*", PluginCapabilities.Actions);

        public Task InitializeAsync(IPluginContext context, CancellationToken cancellationToken = default)
        {
            _context = context;
            return Task.CompletedTask;
        }

        public Task StartAsync(CancellationToken cancellationToken = default)
        {
            _context?.ReportStatus("Lamp on", PluginHealthState.Connected);
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public IReadOnlyList<PluginActionDescriptor> GetActions() =>
            [new("slow.refresh", "Refresh", "Reads the device again.", "System") { Parameters = [], IsReadOnly = true }];

        public async Task<PluginActionResult> ExecuteActionAsync(string actionId, IReadOnlyDictionary<string, string>? parameters = null, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _refreshes);
            using var registration = cancellationToken.Register(() => Cancelled = true);
            await Gate.Task;
            Finished.TrySetResult();
            return PluginActionResult.Ok("refreshed");
        }

        public Task OnReceiverEventAsync(PluginReceiverEvent receiverEvent, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class CheckingPlugin : IDenonPlugin, IPluginActionChecker
    {
        public PluginManifest Manifest { get; } = new("checker", "Checker", "1.0", "test", "", "Test", "#000000", "*", PluginCapabilities.Actions);

        public Task InitializeAsync(IPluginContext context, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public IReadOnlyList<PluginActionDescriptor> GetActions() =>
        [
            new("speak", "Speak", "Says a text.", "Test")
            {
                Parameters = [new("device", "string", "Device name."), new("text", "string", "What to say.", Required: true)],
            },
            new("ping", "Ping", "Pings.", "Test") { Parameters = [] },
        ];

        public IReadOnlyList<string> CheckActionParameters(string actionId, IReadOnlyDictionary<string, string> parameters) =>
            parameters.TryGetValue("device", out var device) && device is not ("Kitchen" or "Bedroom")
                ? [$"No device '{device}'. Devices: Kitchen, Bedroom."]
                : [];

        public Task<PluginActionResult> ExecuteActionAsync(string actionId, IReadOnlyDictionary<string, string>? parameters = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(PluginActionResult.Ok("done"));

        public Task OnReceiverEventAsync(PluginReceiverEvent receiverEvent, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
