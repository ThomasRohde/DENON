using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using Denon.App.PluginSdk;

namespace Denon.Plugin.SmartTv;

public sealed partial class SmartTvPlugin : IDenonPlugin, IPluginViewProvider
{
    private static readonly JsonSerializerOptions ComputerJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
    };

    private readonly LgWebOsClient _client = new();
    private IPluginContext? _context;
    private SmartTvConfig _config = new();
    private SmartTvDashboardViewModel? _viewModel;
    private LgTvLiveState? _lastTelemetryState;

    // The app starting (or the plugin restarting) is not the TV changing. A connection soon after start is the TV as
    // it already was: for a short while after it, the first app, channel and sound output are taken as they are,
    // without events. A connection later is a real power-on.
    private static readonly TimeSpan StartConnectWindow = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan BaselineSettle = TimeSpan.FromSeconds(20);
    private DateTimeOffset _startedAt = DateTimeOffset.MinValue;
    private DateTimeOffset _baselineUntil = DateTimeOffset.MinValue;
    private bool _baselineTaken;
    private bool _isStarted;
    private ChannelLogoCache? _logoCache;
    private CancellationTokenSource? _logoCts;
    private IReadOnlyList<LgTvChannel> _channels = [];
    private string? _lastLoggedProgramKey;

    public SmartTvPlugin()
    {
        _client.StateChanged += OnTvStateChanged;
        _client.ClientKeyUpdated += OnClientKeyUpdated;
        _client.ChannelListLoaded += OnChannelListLoaded;
        _client.DiagnosticLog += msg => _context?.Logger.Info($"[LG webOS] {msg}");
    }

    public PluginManifest Manifest { get; } = new(
        Id: "smart-tv",
        Name: "Smart TV Control (LG webOS)",
        Version: typeof(SmartTvPlugin).Assembly.GetName().Version!.ToString(3),
        Author: "Denon Desktop",
        Description: "Full persistent LG webOS SSAP (wss://:3001) controller: live TV state subscriptions, auto-discovered apps & HDMI inputs, Magic Remote D-Pad & keyboard, OLED Screen Off, eARC Audio Output switching, YouTube deep-link casting, SSDP/ARP auto-discovery, Wake-on-LAN, and Denon AVR coordination.",
        Category: "Home Theater TV",
        AccentHex: "#38BDF8",
        IconGlyph: "TV",
        Capabilities: PluginCapabilities.DashboardUi
                      | PluginCapabilities.ReceiverEvents
                      | PluginCapabilities.SceneAutomation
                      | PluginCapabilities.ReceiverControl
                      | PluginCapabilities.Actions
                      | PluginCapabilities.LocalNetwork);

    internal SmartTvConfig Config => _config;

    internal LgWebOsClient Client => _client;

    public async Task InitializeAsync(IPluginContext context, CancellationToken cancellationToken = default)
    {
        _context = context;
        _config = await context.Storage.LoadConfigAsync(static () => new SmartTvConfig(), cancellationToken);
        _logoCache = new ChannelLogoCache(
            context.Storage.PluginDataDirectory,
            () => context.CreateHttpClient(timeout: TimeSpan.FromSeconds(20)),
            context.Logger.Info,
            context.Logger.Warning);
        InitializeGuide(context);
        _client.Configure(_config.TvIp, _config.ClientKey, _config.DemoMode, _config.LastModelName, _config.LastWebOsVersion);
        _viewModel = new SmartTvDashboardViewModel(this);
        _viewModel.SyncFromConfig(_config);
        _viewModel.ApplyLiveState(_client.CurrentState);
    }

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        _isStarted = true;
        _startedAt = DateTimeOffset.UtcNow;
        _baselineTaken = false;
        _baselineUntil = DateTimeOffset.MinValue;
        _lastTelemetryState = null;
        _client.Configure(_config.TvIp, _config.ClientKey, _config.DemoMode, _config.LastModelName, _config.LastWebOsVersion);
        _client.StartBackgroundMonitor();
        StartGuideRefresh();
        StartReminderLoop();
        UpdateHealthStatus();
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        _isStarted = false; // EmitTvTelemetryDeltas writes nothing from here: the plugin stopping is not the TV turning off.
        _logoCts?.Cancel();
        StopGuideRefresh();
        StopReminderLoop();
        await _client.StopBackgroundMonitorAsync();
        _context?.ReportStatus("Stopped", PluginHealthState.Disabled);
    }

    public object? CreateDashboardView()
    {
        _viewModel ??= new SmartTvDashboardViewModel(this);
        _viewModel.SyncFromConfig(_config);
        _viewModel.ApplyLiveState(_client.CurrentState);
        return new SmartTvDashboardView { DataContext = _viewModel };
    }

    public IReadOnlyList<PluginActionDescriptor> GetActions() =>
    [
        // Parameters and hints give MCP clients a typed schema. Destructive stays unset (null) where the
        // host's id guess already applies (power_off, close_app), so permission tiers do not change.
        new("tv.power_on", "TV Power On", "Turns the LG TV on: Wake-on-LAN every second for up to 15 s, then HDMI-CEC through the Chromecast (the TV then goes to Live TV). Waits until the TV answers, up to about 35 s.", "Power") { Parameters = [], IsDestructive = false },
        new("tv.power_off", "TV Power Off", "Put the LG webOS TV into standby.", "Power") { Parameters = [] },
        new("tv.screen_off", "Screen Off (Audio Only)", "Blank the TV screen while keeping HDMI eARC / music audio playing.", "Display") { Parameters = [], IsDestructive = false },
        new("tv.screen_on", "Screen On", "Wake the TV screen back on from Audio-Only Screen Off mode.", "Display") { Parameters = [], IsDestructive = false },
        new("tv.audio_earc", "TV Audio → HDMI ARC / eARC", "Switch LG TV audio output to HDMI ARC / eARC (Denon AVR).", "Audio") { Parameters = [], IsDestructive = false },
        new("tv.audio_speakers", "TV Audio → Internal Speakers", "Switch LG TV audio output to internal TV speakers.", "Audio") { Parameters = [], IsDestructive = false },
        new("tv.audio_optical", "TV Audio → Optical Out", "Switch LG TV audio output to Digital Optical.", "Audio") { Parameters = [], IsDestructive = false },
        new("tv.audio_bluetooth", "TV Audio → Bluetooth", "Switch LG TV audio output to Bluetooth device.", "Audio") { Parameters = [], IsDestructive = false },
        new("tv.mute", "TV Mute Audio", "Mute internal TV speakers (great when using Denon AVR).", "Audio") { Parameters = [], IsDestructive = false },
        new("tv.unmute", "TV Unmute Audio", "Unmute TV speakers.", "Audio") { Parameters = [], IsDestructive = false },
        new("tv.hdmi1", "TV → HDMI 1", "Switch TV input to HDMI 1.", "Inputs") { Parameters = [], IsDestructive = false },
        new("tv.hdmi2", "TV → HDMI 2 (eARC)", "Switch TV input to HDMI 2.", "Inputs") { Parameters = [], IsDestructive = false },
        new("tv.hdmi3", "TV → HDMI 3", "Switch TV input to HDMI 3.", "Inputs") { Parameters = [], IsDestructive = false },
        new("tv.hdmi4", "TV → HDMI 4", "Switch TV input to HDMI 4.", "Inputs") { Parameters = [], IsDestructive = false },
        new("tv.livetv", "TV → Live TV", "Switch to the Live TV tuner. Does not turn the TV on; waits up to 15 s for a TV that is still starting.", "Inputs") { Parameters = [], IsDestructive = false },
        new("tv.watch_livetv", "Watch Live TV", "Turns the TV on if it is off (as TV Power On), then switches to Live TV.", "Inputs") { Parameters = [], IsDestructive = false },
        new("tv.whats_on", "What's On TV", "Read-only: what the TV's top channels (by the user's watch time) show now and next, tonight, and the next airings of series the user watched, from public TV schedules. With 'channel', that channel's whole day.", "Guide")
        {
            Parameters =
            [
                new("channel", "string", "Optional channel name as the TV lists it (for example DR1). Without it, the top channels."),
                new("day", "string", "Optional day: 0–6 (days from today) or yyyy-MM-dd. Default: today."),
            ],
            IsReadOnly = true,
            IsDestructive = false,
        },
        new("tv.remind", "Remind Me", "Sets a Guide reminder: 5 minutes before the program, a message on the TV (when it is on) and a notification on the PC. Changes nothing on the TV now.", "Guide")
        {
            Parameters =
            [
                new("channel", "string", "The channel: its number or name as the TV lists it.", Required: true),
                new("start", "string", "Optional start time of the program (ISO 8601). Default: the next program on the channel."),
                new("series", "boolean", "Optional: true for every episode of that series on the channel."),
            ],
            IsReadOnly = false,
            IsDestructive = false,
        },
        new("tv.reminders", "TV Reminders", "Read-only: the Guide reminders that are set.", "Guide") { Parameters = [], IsReadOnly = true, IsDestructive = false },
        new("tv.remind_cancel", "Cancel TV Reminder", "Removes a Guide reminder by its id (from TV Reminders).", "Guide")
        {
            Parameters = [new("id", "string", "The reminder's id.", Required: true)],
            IsDestructive = false,
        },
        new("tv.watch_channel", "Watch Channel", "Switches the TV to a channel (Live TV first when an app shows). Does not turn the TV on.", "Guide")
        {
            Parameters = [new("channel", "string", "The channel's number or name as the TV lists it (for example 1 or DR1).", Required: true)],
            IsDestructive = false,
        },
        new("tv.youtube", "TV → Launch YouTube", "Open YouTube app on the Smart TV (or cast a video via 'contentId').", "Apps")
        {
            Parameters = [new("contentId", "string", "Optional YouTube video URL or id to play. Without it, YouTube opens.")],
            IsDestructive = false,
        },
        new("tv.netflix", "TV → Launch Netflix", "Open Netflix app on the Smart TV.", "Apps") { Parameters = [], IsDestructive = false },
        new("tv.plex", "TV → Launch Plex", "Open Plex app on the Smart TV.", "Apps") { Parameters = [], IsDestructive = false },
        new("tv.spotify", "TV → Launch Spotify", "Open Spotify app on the Smart TV.", "Apps") { Parameters = [], IsDestructive = false },
        new("tv.disney", "TV → Launch Disney+", "Open Disney+ app on the Smart TV.", "Apps") { Parameters = [], IsDestructive = false },
        new("tv.launch_app", "TV → Launch App", "Opens an app installed on the TV by its id or its name as the TV lists it (for example netflix, youtube or 'DR TV'), optionally with a content id the app understands. Does not turn the TV on.", "Apps")
        {
            Parameters =
            [
                new("appId", "string", "The app's id or its name as the TV lists it.", Required: true),
                new("contentId", "string", "Optional content id or deep link for the app (a YouTube video URL or id for YouTube)."),
            ],
            IsDestructive = false,
        },
        new("tv.open_url", "TV → Open Web Page", "Opens a web address in the TV's browser (https:// is added when it is missing).", "Apps")
        {
            Parameters = [new("url", "string", "The web address, for example https://www.dr.dk.", Required: true)],
            IsDestructive = false,
        },
        new("tv.close_app", "TV Close Current App", "Close the currently active foreground app on the TV.", "Apps") { Parameters = [] },
        new("tv.play", "TV Media Play", "Send Play transport command to the TV.", "Remote") { Parameters = [], IsDestructive = false },
        new("tv.pause", "TV Media Pause", "Send Pause transport command to the TV.", "Remote") { Parameters = [], IsDestructive = false },
        new("tv.button", "TV Remote Button", "Presses one button of the TV's remote: HOME, BACK, ENTER, UP, DOWN, LEFT, RIGHT, a digit, CHANNELUP, CHANNELDOWN, INFO, GUIDE, a colour key and more.", "Remote")
        {
            Parameters = [new("button", "string", "The button's name, for example HOME, ENTER or CHANNELUP.", Required: true)],
            IsDestructive = false,
        },
        new("tv.type_text", "TV Type Text", "Types text into the field that has focus on the TV (a search box), then presses Enter unless 'enter' is false.", "Remote")
        {
            Parameters =
            [
                new("text", "string", "The text to type.", Required: true),
                new("enter", "boolean", "Press Enter after the text. Default true."),
                new("replace", "boolean", "Replace what the field holds instead of adding to it. Default false."),
            ],
            IsDestructive = false,
        },
        new("tv.toast", "TV Test Toast Alert", "Display a Denon Desktop notification banner on the TV screen.", "OSD")
        {
            Parameters = [new("message", "string", "Text for the banner. Default: a Denon Desktop test message.")],
            IsDestructive = false,
        },
    ];

    public async Task<PluginActionResult> ExecuteActionAsync(
        string actionId,
        IReadOnlyDictionary<string, string>? parameters = null,
        CancellationToken cancellationToken = default)
    {
        if (!_isStarted)
        {
            return PluginActionResult.Fail("Smart TV plugin is disabled.");
        }

        if (!_config.DemoMode && string.IsNullOrWhiteSpace(_config.TvIp) && !actionId.Equals("tv.power_on", StringComparison.OrdinalIgnoreCase))
        {
            return PluginActionResult.Fail("Configure your TV IP address (or click Auto-Discover / Try Demo Mode).");
        }

        try
        {
            switch (actionId.ToLowerInvariant())
            {
                case "tv.whats_on":
                    return WhatsOn(parameters);

                case "tv.remind":
                    return RemindAction(parameters);

                case "tv.reminders":
                    return RemindersAction();

                case "tv.remind_cancel":
                    return CancelReminderAction(parameters);

                case "tv.watch_channel":
                    var wanted = parameters?.GetValueOrDefault("channel")?.Trim();
                    if (string.IsNullOrEmpty(wanted))
                    {
                        return PluginActionResult.Fail("Name the channel: its number or its name as the TV lists it.");
                    }

                    if (FindChannel(Channels, wanted) is not { } channel)
                    {
                        return PluginActionResult.Fail(Channels.Count == 0
                            ? "The TV has not sent its channel list yet. Turn the TV on first."
                            : $"The TV has no channel \"{wanted}\".");
                    }

                    return await WatchChannelAsync(channel, cancellationToken);

                case "tv.power_on":
                    if (_config.DemoMode)
                    {
                        return ReportAction("Demo mode: the simulated TV is on (no packets sent).");
                    }

                    return await PowerOnAsync(cancellationToken);

                case "tv.power_off":
                    await _client.PowerOffAsync(cancellationToken);
                    return ReportAction("Sent Power Off command to TV.");

                case "tv.screen_off":
                    await _client.TurnOffScreenAsync(cancellationToken);
                    return ReportAction("Turned TV screen OFF (Audio-Only Mode).");

                case "tv.screen_on":
                    await _client.TurnOnScreenAsync(cancellationToken);
                    return ReportAction("Woke TV screen ON.");

                case "tv.audio_earc":
                    await _client.SetSoundOutputAsync("external_arc", cancellationToken);
                    return ReportAction("Switched TV audio output to HDMI ARC / eARC.");

                case "tv.audio_speakers":
                    await _client.SetSoundOutputAsync("tv_speaker", cancellationToken);
                    return ReportAction("Switched TV audio output to Internal Speakers.");

                case "tv.audio_optical":
                    await _client.SetSoundOutputAsync("external_optical", cancellationToken);
                    return ReportAction("Switched TV audio output to Digital Optical.");

                case "tv.audio_bluetooth":
                    await _client.SetSoundOutputAsync("bt_soundbar", cancellationToken);
                    return ReportAction("Switched TV audio output to Bluetooth.");

                case "tv.mute":
                    await _client.SetMuteAsync(true, cancellationToken);
                    return ReportAction("Muted TV audio.");

                case "tv.unmute":
                    await _client.SetMuteAsync(false, cancellationToken);
                    return ReportAction("Unmuted TV audio.");

                case "tv.hdmi1":
                    await _client.SwitchInputAsync("com.webos.app.hdmi1", cancellationToken);
                    return ReportAction("Switched TV to HDMI 1.");

                case "tv.hdmi2":
                    await _client.SwitchInputAsync("com.webos.app.hdmi2", cancellationToken);
                    return ReportAction("Switched TV to HDMI 2.");

                case "tv.hdmi3":
                    await _client.SwitchInputAsync("com.webos.app.hdmi3", cancellationToken);
                    return ReportAction("Switched TV to HDMI 3.");

                case "tv.hdmi4":
                    await _client.SwitchInputAsync("com.webos.app.hdmi4", cancellationToken);
                    return ReportAction("Switched TV to HDMI 4.");

                case "tv.livetv":
                    // No wake here: automations run this action after a power-on, and only Power On (or Watch Live
                    // TV) may turn the TV on. A TV that is still starting ("Suspend" right after a wake) gets time.
                    if (!_config.DemoMode)
                    {
                        if (!await TryConnectAsync(cancellationToken))
                        {
                            return PluginActionResult.Fail("The TV is off. Press Power On or Watch Live TV.");
                        }

                        if (!await WaitForTvOnAsync(TvStartWait, cancellationToken))
                        {
                            return PluginActionResult.Fail("The TV is in standby. Press Power On or Watch Live TV.");
                        }
                    }

                    await _client.LaunchAppAsync("com.webos.app.livetv", null, cancellationToken);
                    return ReportAction("Switched TV to Live TV.");

                case "tv.watch_livetv":
                    if (!_config.DemoMode)
                    {
                        var power = await PowerOnAsync(cancellationToken);
                        if (!power.Success)
                        {
                            return power;
                        }

                        // Power On pressed just before: that wake still runs ("already waking"). Wait for it to end,
                        // then connect, before deciding.
                        await _powerOnGate.WaitAsync(cancellationToken);
                        _powerOnGate.Release();

                        if (!await TryConnectAsync(cancellationToken) || !await WaitForTvOnAsync(TvStartWait, cancellationToken))
                        {
                            return PluginActionResult.Fail("The TV woke but did not finish starting. Try Live TV again.");
                        }
                    }

                    await _client.LaunchAppAsync("com.webos.app.livetv", null, cancellationToken);
                    return ReportAction("Switched TV to Live TV.");

                case "tv.youtube":
                {
                    var contentId = parameters is not null && parameters.TryGetValue("contentId", out var cid) ? cid : null;
                    var title = await _client.LaunchAppAsync("youtube", contentId, cancellationToken);
                    return ReportAction(string.IsNullOrWhiteSpace(contentId)
                        ? $"Launched {title} on TV."
                        : $"Cast YouTube video ({LgWebOsClient.ExtractYouTubeVideoId(contentId)}) to TV.");
                }

                case "tv.netflix":
                    await _client.LaunchAppAsync("netflix", null, cancellationToken);
                    return ReportAction("Launched Netflix on TV.");

                case "tv.plex":
                    await _client.LaunchAppAsync("plex", null, cancellationToken);
                    return ReportAction("Launched Plex on TV.");

                case "tv.spotify":
                    await _client.LaunchAppAsync("spotify", null, cancellationToken);
                    return ReportAction("Launched Spotify on TV.");

                case "tv.disney":
                    await _client.LaunchAppAsync("disney", null, cancellationToken);
                    return ReportAction("Launched Disney+ on TV.");

                case "tv.launch_app":
                {
                    var appId = parameters is not null && parameters.TryGetValue("appId", out var aid) ? aid : string.Empty;
                    if (string.IsNullOrWhiteSpace(appId))
                    {
                        return PluginActionResult.Fail("Missing 'appId' parameter.");
                    }

                    var contentId = parameters is not null && parameters.TryGetValue("contentId", out var cid) ? cid : null;
                    var title = await _client.LaunchAppAsync(appId, contentId, cancellationToken);
                    return ReportAction($"Launched {title} on TV.");
                }

                case "tv.close_app":
                    await _client.CloseCurrentAppAsync(cancellationToken);
                    return ReportAction("Closed current foreground TV app.");

                case "tv.play":
                    await _client.SendMediaControlAsync("play", cancellationToken);
                    return ReportAction("Sent Play to TV.");

                case "tv.pause":
                    await _client.SendMediaControlAsync("pause", cancellationToken);
                    return ReportAction("Sent Pause to TV.");

                case "tv.button":
                {
                    var btn = parameters is not null && parameters.TryGetValue("button", out var b) ? b : string.Empty;
                    if (string.IsNullOrWhiteSpace(btn))
                    {
                        return PluginActionResult.Fail("Missing 'button' parameter.");
                    }

                    await _client.SendButtonAsync(btn, cancellationToken);
                    return ReportAction($"Sent remote button '{btn.ToUpperInvariant()}' to TV.");
                }

                case "tv.type_text":
                {
                    var text = parameters is not null && parameters.TryGetValue("text", out var t) ? t : string.Empty;
                    var pressEnter = parameters is null || !parameters.TryGetValue("enter", out var e) || !e.Equals("false", StringComparison.OrdinalIgnoreCase);
                    var replace = parameters is not null && parameters.TryGetValue("replace", out var r) && r.Equals("true", StringComparison.OrdinalIgnoreCase);
                    await _client.SendKeyboardTextAsync(text, pressEnter, replace, cancellationToken);
                    return ReportAction($"Typed \"{text}\" on TV keyboard.");
                }

                case "tv.open_url":
                {
                    var url = parameters is not null && parameters.TryGetValue("url", out var u) ? u : string.Empty;
                    if (string.IsNullOrWhiteSpace(url))
                    {
                        return PluginActionResult.Fail("Missing 'url' parameter.");
                    }

                    var opened = await _client.OpenBrowserUrlAsync(url, cancellationToken);
                    return ReportAction($"Opened {opened} in LG webOS Web Browser.");
                }

                case "tv.computer":
                {
                    var payloadJson = parameters is not null && parameters.TryGetValue("payloadJson", out var pj) ? pj : "{}";
                    return await ExecuteTvComputerAsync(payloadJson, cancellationToken);
                }

                case "tv.toast":
                {
                    var text = parameters is not null && parameters.TryGetValue("message", out var msg) && !string.IsNullOrWhiteSpace(msg)
                        ? msg
                        : "Denon Desktop connected to LG webOS TV";
                    await _client.SendToastAsync(text, cancellationToken);
                    return ReportAction($"Displayed TV toast: \"{text}\".");
                }

                default:
                    return PluginActionResult.Fail($"Unknown Smart TV action '{actionId}'.");
            }
        }
        catch (Exception ex)
        {
            _context?.Logger.Warning($"Smart TV action '{actionId}' failed: {ex.Message}");
            return PluginActionResult.Fail(ex.Message);
        }
    }

    /// <summary>
    /// Runs an action a Denon setting asks for. Nobody sees its result on screen, so a failure goes to the log (a
    /// Denon-triggered wake that failed used to leave no trace).
    /// </summary>
    private async Task RunForDenonAsync(string actionId, string setting, CancellationToken ct)
    {
        var result = await ExecuteActionAsync(actionId, null, ct);
        if (!result.Success)
        {
            _context?.Logger.Warning($"'{setting}': {result.Message}");
        }
    }

    public async Task OnReceiverEventAsync(PluginReceiverEvent receiverEvent, CancellationToken cancellationToken = default)
    {
        if (!_isStarted || (!_config.DemoMode && string.IsNullOrWhiteSpace(_config.TvIp)))
        {
            return;
        }

        try
        {
            // The TV follows the Denon's main zone, the zone that plays it: with Zone 2 on (the tuner in another
            // room) the receiver stays on while the main zone goes on and off.
            if (receiverEvent.EventType == PluginReceiverEventType.MainZoneChanged)
            {
                if (receiverEvent.Snapshot.IsMainZoneOn)
                {
                    // No MAC is needed: without one, PowerOnAsync wakes the TV through HDMI-CEC (a Cast device).
                    if (_config.WakeWithDenonPowerOn)
                    {
                        await RunForDenonAsync("tv.power_on", "Wake TV when Denon's main zone turns ON", cancellationToken);
                    }

                    if (_client.IsConnected)
                    {
                        if (_config.SwitchToArcOnDenonPowerOn)
                        {
                            await RunForDenonAsync("tv.audio_earc", "Switch TV audio to HDMI ARC on Denon ON", cancellationToken);
                        }

                        if (_config.MuteTvSpeakersOnDenonPowerOn)
                        {
                            await RunForDenonAsync("tv.mute", "Mute TV speakers on Denon ON", cancellationToken);
                        }
                    }
                }
                else if (_config.TurnOffWithDenonStandby && IsTvOn(_client.CurrentState))
                {
                    await RunForDenonAsync("tv.power_off", "Power off TV when Denon's main zone turns OFF", cancellationToken);
                }
            }
            else if (receiverEvent.EventType == PluginReceiverEventType.SceneActivated && _client.IsConnected)
            {
                var sceneLabel = receiverEvent.SceneName ?? receiverEvent.SceneId ?? "Scene";
                if (_config.ShowSceneToastOnTv)
                {
                    await ExecuteActionAsync("tv.toast", new Dictionary<string, string>
                    {
                        ["message"] = $"Denon AVR • {sceneLabel}",
                    }, cancellationToken);
                }

                if (_config.ScreenOffOnMusicScene &&
                    (sceneLabel.Contains("Music", StringComparison.OrdinalIgnoreCase) ||
                     sceneLabel.Contains("Audio", StringComparison.OrdinalIgnoreCase) ||
                     sceneLabel.Contains("Stereo", StringComparison.OrdinalIgnoreCase) ||
                     sceneLabel.Contains("Direct", StringComparison.OrdinalIgnoreCase) ||
                     sceneLabel.Contains("Late Night", StringComparison.OrdinalIgnoreCase)))
                {
                    await ExecuteActionAsync("tv.screen_off", null, cancellationToken);
                }
            }
        }
        catch (Exception ex)
        {
            _context?.Logger.Warning($"Smart TV automation warning: {ex.Message}");
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _client.DisposeAsync();
    }

    internal async Task<IReadOnlyList<LgTvDiscoveredDevice>> DiscoverTvsAsync(CancellationToken ct = default)
    {
        using var http = _context?.CreateHttpClient(allowLocalSelfSignedTls: true, timeout: TimeSpan.FromSeconds(3))
                         ?? new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
        return await LgTvDiscoveryService.DiscoverAsync(http, TimeSpan.FromSeconds(2.8), ct);
    }

    internal async Task<string> PairTvAsync(string tvIp, bool forcePairing = false)
    {
        var cleanIp = tvIp.Trim();
        var key = await _client.PairAsync(cleanIp, _config.ClientKey, forcePairing);
        _config.TvIp = cleanIp;
        _config.ClientKey = key;
        _config.DemoMode = false;

        if (string.IsNullOrWhiteSpace(_config.MacAddress))
        {
            var autoMac = await LgTvDiscoveryService.ResolveMacAddressAsync(cleanIp);
            if (!string.IsNullOrWhiteSpace(autoMac))
            {
                _config.MacAddress = autoMac;
            }
        }

        if (!string.IsNullOrWhiteSpace(_client.CurrentState.ModelName))
        {
            _config.LastModelName = _client.CurrentState.ModelName;
            if (string.IsNullOrWhiteSpace(_config.TvName) || _config.TvName is "TV" or "Living Room OLED TV")
            {
                _config.TvName = _client.CurrentState.ModelName;
            }
        }

        if (!string.IsNullOrWhiteSpace(_client.CurrentState.WebOsVersion))
        {
            _config.LastWebOsVersion = _client.CurrentState.WebOsVersion;
        }

        await SaveConfigAsync();
        UpdateHealthStatus();

        var appsCount = _client.CurrentState.Apps.Count;
        var inputsCount = _client.CurrentState.Inputs.Count;
        return $"Paired & LIVE ({_client.CurrentState.TransportLabel})! Discovered {inputsCount} inputs & {appsCount} installed apps. Client key saved.";
    }

    /// <summary>
    /// Keeps the page's tab and the Remote tab's panel for the next visit. Only the stored file changes: no reconnect.
    /// </summary>
    internal async Task SavePageChoiceAsync(string? tab = null, string? remotePanel = null)
    {
        var changed = false;
        if (tab is not null && _config.DashboardTab != tab)
        {
            _config.DashboardTab = tab;
            changed = true;
        }

        if (remotePanel is not null && _config.RemotePanel != remotePanel)
        {
            _config.RemotePanel = remotePanel;
            changed = true;
        }

        if (!changed || _context is null)
        {
            return;
        }

        try
        {
            await _context.Storage.SaveConfigAsync(_config);
        }
        catch (Exception ex)
        {
            _context.Logger.Warning($"Could not keep the Smart TV page choice: {ex.Message}");
        }
    }

    internal async Task SaveConfigAsync(SmartTvConfig? updated = null)
    {
        if (updated is not null)
        {
            _config = updated;
        }

        if (_context is not null)
        {
            await _context.Storage.SaveConfigAsync(_config);
        }

        _client.Configure(_config.TvIp, _config.ClientKey, _config.DemoMode, _config.LastModelName, _config.LastWebOsVersion);
        ConfigureGuideSources();
        UpdateHealthStatus();
    }

    private void OnClientKeyUpdated(string newKey)
    {
        if (string.IsNullOrWhiteSpace(newKey) || string.Equals(_config.ClientKey, newKey, StringComparison.Ordinal))
        {
            return;
        }

        _config.ClientKey = newKey;
        _ = Task.Run(async () =>
        {
            try
            {
                if (_context is not null)
                {
                    await _context.Storage.SaveConfigAsync(_config);
                    _context.Logger.Info("Persisted LG webOS client-key to plugin config.");
                }
            }
            catch (Exception ex)
            {
                _context?.Logger.Warning($"Failed to persist LG client-key: {ex.Message}");
            }
        });
    }

    private void OnTvStateChanged(LgTvLiveState state)
    {
        var changedMeta = false;
        if (!state.IsDemo && !string.IsNullOrWhiteSpace(state.ModelName) &&
            !string.Equals(_config.LastModelName, state.ModelName, StringComparison.Ordinal))
        {
            _config.LastModelName = state.ModelName;
            changedMeta = true;
        }

        if (!state.IsDemo && !string.IsNullOrWhiteSpace(state.WebOsVersion) &&
            !string.Equals(_config.LastWebOsVersion, state.WebOsVersion, StringComparison.Ordinal))
        {
            _config.LastWebOsVersion = state.WebOsVersion;
            changedMeta = true;
        }

        if (changedMeta && _context is not null)
        {
            _ = _context.Storage.SaveConfigAsync(_config);
        }

        _viewModel?.ApplyLiveState(state);
        lock (_telemetrySync)
        {
            EmitTvTelemetryDeltas(state);
            LogProgramChange(state);
        }

        UpdateHealthStatus();
    }

    /// <summary>The TV client raises state changes from several threads: the telemetry deltas run one at a time.</summary>
    private readonly object _telemetrySync = new();

    /// <summary>Fetches the logos of the TV's channel list (once per list; see <see cref="ChannelLogoCache"/>).</summary>
    private void OnChannelListLoaded(IReadOnlyList<LgTvChannel> channels)
    {
        _channels = channels;
        _scheduleCache?.SetTvChannels(channels);
        if (_context is { } context)
        {
            TvChannelListFile.Save(context.Storage.PluginDataDirectory, channels, context.Logger.Warning);
        }
        RefreshChannelLogos();
    }

    internal void RefreshChannelLogos()
    {
        if (!_isStarted || !_config.ChannelLogos || _logoCache is not { } cache || _channels.Count == 0)
        {
            return;
        }

        var cts = new CancellationTokenSource();
        Interlocked.Exchange(ref _logoCts, cts)?.Cancel();
        var token = cts.Token;
        var names = _channels.Select(c => c.Name).ToList();
        var overrides = new Dictionary<string, string>(_config.ChannelLogoOverrides, StringComparer.OrdinalIgnoreCase);
        _ = Task.Run(async () =>
        {
            try
            {
                await cache.EnsureAsync(names, overrides, token);
                UpdateHealthStatus();
            }
            catch (OperationCanceledException)
            {
            }
        }, token);
    }

    /// <summary>Logs the channel and program once per program (Live TV only).</summary>
    private void LogProgramChange(LgTvLiveState state)
    {
        if (state.IsDemo || !state.IsLiveTv || string.IsNullOrWhiteSpace(state.CurrentChannelName))
        {
            return;
        }

        var key = $"{state.CurrentChannelId}|{state.CurrentChannelName}|{state.CurrentProgram?.Name}|{state.CurrentProgram?.Start:O}";
        if (key == _lastLoggedProgramKey)
        {
            return;
        }

        _lastLoggedProgramKey = key;
        var dvb = DvbIds(state.SignalChannelId) is { } ids ? $", DVB {ids}" : string.Empty;
        var type = string.IsNullOrWhiteSpace(state.ChannelTypeName) ? string.Empty : $", {state.ChannelTypeName}";
        var channel = $"{state.CurrentChannelName} (Ch {state.CurrentChannelNumber}{dvb}{type})";
        var program = state.CurrentProgram is { } p
            ? $"{p.Name} {p.Start.LocalDateTime:HH:mm}–{p.End.LocalDateTime:HH:mm}" +
              (state.NextProgram is { } n ? $"; next {n.Start.LocalDateTime:HH:mm} {n.Name}" : string.Empty)
            : "no guide data yet";
        var logo = _config.ChannelLogos && _logoCache?.TryGetLogoPath(state.CurrentChannelName) is { } path
            ? $"; logo {System.IO.Path.GetFileName(path)}"
            : string.Empty;
        _context?.Logger.Info($"Live TV: {channel}: {program}{logo}.");
    }

    /// <summary>"2190_101_65024" (TSID_SID_ONID, as the TV writes it) as "ONID 65024 / TSID 2190 / SID 101".</summary>
    internal static string? DvbIds(string? signalChannelId)
    {
        var parts = (signalChannelId ?? string.Empty).Split('_');
        return parts.Length == 3 && parts.All(p => p.Length > 0 && p.All(char.IsDigit))
            ? $"ONID {parts[2]} / TSID {parts[0]} / SID {parts[1]}"
            : null;
    }

    /// <summary>
    /// Structured now-showing details for the host (hero, watch log, Insights): the channel, its DVB IDs, the current
    /// and next program and the cached logo while Live TV shows a channel; the app otherwise.
    /// </summary>
    internal Dictionary<string, string> BuildStatusDetails(LgTvLiveState live)
    {
        var details = new Dictionary<string, string>(StringComparer.Ordinal);
        if (live.IsLiveTv && (!string.IsNullOrWhiteSpace(live.CurrentChannelName) || !string.IsNullOrWhiteSpace(live.CurrentChannelNumber)))
        {
            details["kind"] = "live_tv";
            Add(details, "channelName", live.CurrentChannelName);
            Add(details, "channelNumber", live.CurrentChannelNumber);
            Add(details, "channelId", live.CurrentChannelId);
            Add(details, "signalChannelId", live.SignalChannelId);
            Add(details, "channelType", live.ChannelTypeName);
            if (live.CurrentProgram is { } p)
            {
                details["programName"] = p.Name;
                details["programStart"] = p.Start.ToString("O", CultureInfo.InvariantCulture);
                details["programEnd"] = p.End.ToString("O", CultureInfo.InvariantCulture);
            }

            if (live.NextProgram is { } n)
            {
                details["nextProgramName"] = n.Name;
                details["nextProgramStart"] = n.Start.ToString("O", CultureInfo.InvariantCulture);
                details["nextProgramEnd"] = n.End.ToString("O", CultureInfo.InvariantCulture);
            }

            if (_config.ChannelLogos && _logoCache?.TryGetLogoPath(live.CurrentChannelName) is { } logo)
            {
                details["channelLogo"] = logo;
            }
        }
        else if (!string.IsNullOrWhiteSpace(live.ForegroundAppId))
        {
            details["kind"] = "app";
            details["appId"] = live.ForegroundAppId;
            Add(details, "appTitle", live.ForegroundAppTitle);
        }

        return details;

        static void Add(Dictionary<string, string> d, string key, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                d[key] = value.Trim();
            }
        }
    }

    /// <summary>A reconnect after at least this long offline counts as a power-on; a shorter one as a network drop.</summary>
    internal static readonly TimeSpan PowerOnGap = TimeSpan.FromSeconds(20);

    private string? _appBeforeDisconnect;
    private DateTimeOffset _disconnectedAt;
    private bool _standbyBeforeDisconnect;
    private readonly TvPowerTracker _power = new();

    /// <summary>webOS power states of a TV going to standby ("Suspend", "Active Standby", "Power Off").</summary>
    internal static bool IsStandbyPowerState(string? powerState) =>
        powerState is not null &&
        (powerState.Contains("Standby", StringComparison.OrdinalIgnoreCase) ||
         powerState.Contains("Suspend", StringComparison.OrdinalIgnoreCase) ||
         powerState.Contains("Power Off", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The TV is on: connected and not in a standby power state. With Quick Start+ ("Always Ready") webOS keeps its
    /// network link in "Active Standby" and still answers, so a connection alone does not mean the TV is on.
    /// "Screen Off" (audio only) is on.
    /// </summary>
    internal static bool IsTvOn(LgTvLiveState state) =>
        state.IsConnected && !IsStandbyPowerState(state.PowerState);

    private void EmitTvTelemetryDeltas(LgTvLiveState state)
    {
        if (state.IsDemo || _context is null || !_isStarted)
        {
            return;
        }

        var prev = _lastTelemetryState;
        _lastTelemetryState = state;
        if (prev is null)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        if (prev.IsConnected && !state.IsConnected)
        {
            // The client forgets the foreground app on a disconnect. Keep it here, so a reconnect after a short
            // network drop (the TV stayed on) is not taken for a power-on.
            _appBeforeDisconnect = prev.ForegroundAppId;
            _disconnectedAt = now;
            _standbyBeforeDisconnect = IsStandbyPowerState(prev.PowerState);
        }

        if (!_baselineTaken && state.IsConnected)
        {
            _baselineTaken = true;
            if (now - _startedAt <= StartConnectWindow)
            {
                _baselineUntil = now + BaselineSettle; // The TV was already on when the app started.
            }
        }

        // On and standby follow the power state (TvPowerTracker): with Quick Start+ the TV stays connected in
        // "Active Standby", and the remote's power button then changes only the power state.
        var (powerChangedTo, wokeOnSameConnection) = _power.Step(prev, state, now);

        if (now < _baselineUntil)
        {
            return;
        }

        // Only a real power-on: a reconnect after a short network drop (the TV stayed on) must not wake a Denon
        // left in standby or change the TV's sound output.
        if (powerChangedTo is true && _config.WakeDenonWithTvPowerOn && _power.WasPowerOn(now, PowerOnGap))
        {
            _arcGuardUntil = now + ArcGuardWindow;
            Interlocked.Exchange(ref _arcGuardFixes, 0);
            _ = WakeDenonForTvAsync();
        }

        if (powerChangedTo is { } isOn)
        {
            _context.Events.RecordEvent(
                "power.changed",
                new Dictionary<string, object?>
                {
                    ["from"] = isOn ? "standby" : "on",
                    ["to"] = isOn ? "on" : "standby",
                    ["powerState"] = state.PowerState,
                    ["model"] = state.ModelName,
                },
                origin: "auto");
        }

        if (!state.IsConnected)
        {
            return;
        }

        if (prev.IsScreenOff != state.IsScreenOff)
        {
            _context.Events.RecordEvent(
                "screen.changed",
                new Dictionary<string, object?>
                {
                    ["screenOff"] = state.IsScreenOff,
                    ["model"] = state.ModelName,
                },
                origin: "auto");
        }

        var fromAppId = prev.ForegroundAppId;
        if (wokeOnSameConnection)
        {
            // Woke from standby on the same connection: a power-on, like a reconnect after standby.
            fromAppId = string.Empty;
        }
        else if (string.IsNullOrWhiteSpace(fromAppId) && _appBeforeDisconnect is { } before &&
            !string.IsNullOrWhiteSpace(state.ForegroundAppId))
        {
            // The first app after a reconnect. A power-on reports fromAppId "" ("TV on → Live TV" keys on it); a
            // short drop reports the app from before, and nothing when it is the same app.
            _appBeforeDisconnect = null;
            var wasPowerOn = _standbyBeforeDisconnect || now - _disconnectedAt >= PowerOnGap;
            fromAppId = wasPowerOn ? string.Empty : before;
        }

        if (!string.Equals(fromAppId, state.ForegroundAppId, StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(state.ForegroundAppId))
        {
            if (fromAppId.Length == 0)
            {
                _power.MarkPowerOnReported();
            }

            _context.Events.RecordEvent(
                "app.changed",
                new Dictionary<string, object?>
                {
                    ["fromAppId"] = fromAppId,
                    ["toAppId"] = state.ForegroundAppId,
                    ["appTitle"] = state.ForegroundAppTitle,
                    ["model"] = state.ModelName,
                },
                origin: "auto");
        }

        var prevChan = $"{prev.CurrentChannelNumber}|{prev.CurrentChannelName}";
        var curChan = $"{state.CurrentChannelNumber}|{state.CurrentChannelName}";
        if (!string.Equals(prevChan, curChan, StringComparison.OrdinalIgnoreCase) &&
            (!string.IsNullOrWhiteSpace(state.CurrentChannelNumber) || !string.IsNullOrWhiteSpace(state.CurrentChannelName)))
        {
            _context.Events.RecordEvent(
                "channel.changed",
                new Dictionary<string, object?>
                {
                    ["channelNumber"] = state.CurrentChannelNumber,
                    ["channelName"] = state.CurrentChannelName,
                    ["channelId"] = state.CurrentChannelId,
                    ["signalChannelId"] = state.SignalChannelId,
                    ["channelType"] = state.ChannelTypeName,
                    ["channelLogo"] = _config.ChannelLogos && _logoCache?.TryGetLogoPath(state.CurrentChannelName) is { } logoPath
                        ? System.IO.Path.GetFileName(logoPath)
                        : null,
                    ["model"] = state.ModelName,
                },
                origin: "auto");
        }

        if (now < _arcGuardUntil && IsTvSpeakerFallback(prev.SoundOutput, state.SoundOutput))
        {
            _ = KeepArcAsync();
        }

        if (!string.Equals(prev.SoundOutput, state.SoundOutput, StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(state.SoundOutput))
        {
            _context.Events.RecordEvent(
                "audio_output.changed",
                new Dictionary<string, object?>
                {
                    ["from"] = prev.SoundOutput,
                    ["to"] = state.SoundOutput,
                    ["label"] = state.SoundOutputLabel,
                },
                origin: "auto");
        }
    }

    private async Task<PluginActionResult> ExecuteTvComputerAsync(string payloadJson, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(payloadJson) ? "{}" : payloadJson);
        var root = doc.RootElement;
        var action = GetJsonString(root, "action", "screenshot").ToLowerInvariant();
        var screenshotAfter = GetJsonBool(root, "screenshot_after") ?? false;
        var showCursor = GetJsonBool(root, "show_cursor") ?? true;
        var width = Math.Clamp(GetJsonInt(root, "width") ?? 960, 320, 1920);
        var height = Math.Clamp(GetJsonInt(root, "height") ?? 540, 180, 1080);
        var settleMs = Math.Clamp(GetJsonInt(root, "settle_ms") ?? 350, 0, 5000);

        var executed = new List<string>();
        LgTvScreenshotResult? shot = null;
        object? systemSettingsResult = null;

        if (action == "batch")
        {
            if (!root.TryGetProperty("steps", out var stepsEl) || stepsEl.ValueKind != JsonValueKind.Array)
            {
                return PluginActionResult.Fail("Action 'batch' requires a 'steps' array of sub-actions.");
            }

            var stepCount = 0;
            foreach (var step in stepsEl.EnumerateArray())
            {
                if (++stepCount > 25)
                {
                    executed.Add("Stopped after max 25 batch steps.");
                    break;
                }

                if (step.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var subAction = GetJsonString(step, "action").ToLowerInvariant();
                if (subAction == "screenshot")
                {
                    var sw = Math.Clamp(GetJsonInt(step, "width") ?? width, 320, 1920);
                    var sh = Math.Clamp(GetJsonInt(step, "height") ?? height, 180, 1080);
                    var sc = GetJsonBool(step, "show_cursor") ?? showCursor;
                    shot = await _client.CaptureScreenshotAsync(sw, sh, sc, ct);
                    executed.Add(shot.Success ? $"Captured screenshot ({shot.Width}x{shot.Height}, {shot.ByteLength} bytes)" : $"Screenshot failed: {shot.ErrorMessage}");
                }
                else if (subAction == "get_settings")
                {
                    (systemSettingsResult, var msg) = await ExecuteGetSystemSettingsAsync(step, ct);
                    executed.Add(msg);
                }
                else if (subAction == "set_settings")
                {
                    (systemSettingsResult, var msg) = await ExecuteSetSystemSettingsAsync(step, ct);
                    executed.Add(msg);
                }
                else
                {
                    var summary = await ExecuteSingleComputerStepAsync(subAction, step, ct);
                    executed.Add(summary);
                }
            }
        }
        else if (action == "screenshot")
        {
            shot = await _client.CaptureScreenshotAsync(width, height, showCursor, ct);
            executed.Add(shot.Success
                ? $"Captured TV screenshot ({shot.Width}x{shot.Height}, {shot.ByteLength} bytes)."
                : $"Screenshot failed: {shot.ErrorMessage}");
        }
        else if (action == "get_state")
        {
            executed.Add("Read live LG webOS TV state.");
        }
        else if (action == "get_settings")
        {
            (systemSettingsResult, var msg) = await ExecuteGetSystemSettingsAsync(root, ct);
            executed.Add(msg);
        }
        else if (action == "set_settings")
        {
            (systemSettingsResult, var msg) = await ExecuteSetSystemSettingsAsync(root, ct);
            executed.Add(msg);
        }
        else
        {
            var summary = await ExecuteSingleComputerStepAsync(action, root, ct);
            executed.Add(summary);
        }

        if (screenshotAfter && shot is null)
        {
            if (settleMs > 0)
            {
                await Task.Delay(settleMs, ct);
            }

            shot = await _client.CaptureScreenshotAsync(width, height, showCursor, ct);
            executed.Add(shot.Success
                ? $"Captured post-action screenshot ({shot.Width}x{shot.Height}, {shot.ByteLength} bytes)."
                : $"Post-action screenshot failed: {shot.ErrorMessage}");
        }

        var live = _client.CurrentState;
        var (cx, cy, calibrated) = _client.GetNormalizedCursor();

        var dataObj = new
        {
            action,
            stepsExecuted = executed,
            tv = new
            {
                connected = live.IsConnected,
                model = live.ModelName,
                webOsVersion = live.WebOsVersion,
                powerState = live.PowerState,
                isScreenOff = live.IsScreenOff,
                foregroundAppId = live.ForegroundAppId,
                foregroundAppTitle = live.ForegroundAppTitle,
                nowShowing = live.NowShowingSummary,
                soundOutput = live.SoundOutput,
                soundOutputLabel = live.SoundOutputLabel,
                pointerConnected = live.IsPointerConnected,
            },
            cursor = new
            {
                x = cx,
                y = cy,
                coordinateSpace = "0..1000 x 0..1000",
                calibrated,
            },
            screenshot = shot is null
                ? null
                : new
                {
                    captured = shot.Success,
                    mimeType = shot.MimeType,
                    width = shot.Width,
                    height = shot.Height,
                    byteLength = shot.ByteLength,
                    error = shot.ErrorMessage,
                },
            systemSettings = systemSettingsResult,
            installedApps = live.Apps.Take(20).Select(a => new { id = a.Id, title = a.Title, active = a.IsActive }).ToArray(),
            inputs = live.Inputs.Select(i => new { id = i.Id, appId = i.AppId, label = i.Label, connected = i.IsConnected, active = i.IsActive }).ToArray(),
        };

        var summaryText = string.Join(" → ", executed);
        _context?.Logger.Info($"[TV Computer] {summaryText}");
        _viewModel?.SetLastActivity(summaryText);

        var dataJson = JsonSerializer.Serialize(dataObj, ComputerJsonOptions);
        return PluginActionResult.OkWithData(
            summaryText,
            dataJson: dataJson,
            imageBase64: shot?.Success == true ? shot.ImageBase64 : null,
            imageMimeType: shot?.Success == true ? shot.MimeType : null);
    }

    private async Task<string> ExecuteSingleComputerStepAsync(string action, JsonElement el, CancellationToken ct)
    {
        switch (action)
        {
            case "open_url":
            {
                var url = GetJsonString(el, "url");
                if (string.IsNullOrWhiteSpace(url))
                {
                    throw new ArgumentException("Action 'open_url' requires 'url'.");
                }

                var opened = await _client.OpenBrowserUrlAsync(url, ct);
                return $"Opened browser URL {opened}";
            }

            case "launch_app":
            {
                var app = GetJsonString(el, "app");
                if (string.IsNullOrWhiteSpace(app))
                {
                    app = GetJsonString(el, "app_id");
                }

                if (string.IsNullOrWhiteSpace(app))
                {
                    throw new ArgumentException("Action 'launch_app' requires 'app' (app name, alias, or webOS appId).");
                }

                var contentId = GetJsonString(el, "content_id");
                var title = await _client.LaunchAppAsync(app, string.IsNullOrWhiteSpace(contentId) ? null : contentId, ct);
                return string.IsNullOrWhiteSpace(contentId)
                    ? $"Launched app '{title}'"
                    : $"Launched '{title}' with content '{contentId}'";
            }

            case "close_app":
                await _client.CloseCurrentAppAsync(ct);
                return "Closed foreground app";

            case "move":
            {
                var dx = GetJsonInt(el, "dx") ?? 0;
                var dy = GetJsonInt(el, "dy") ?? 0;
                var drag = GetJsonBool(el, "drag") ?? false;
                await _client.MovePointerRelativeAsync(dx, dy, drag, ct);
                return drag ? $"Dragged pointer by ({dx}, {dy})" : $"Moved pointer by ({dx}, {dy})";
            }

            case "move_to":
            {
                var x = GetJsonInt(el, "x") ?? throw new ArgumentException("Action 'move_to' requires integer 'x' (0..1000).");
                var y = GetJsonInt(el, "y") ?? throw new ArgumentException("Action 'move_to' requires integer 'y' (0..1000).");
                var recal = GetJsonBool(el, "recalibrate") ?? false;
                await _client.MovePointerToNormalizedAsync(x, y, recal, ct);
                return $"Moved pointer to ({Math.Clamp(x, 0, 1000)}, {Math.Clamp(y, 0, 1000)})";
            }

            case "click":
            {
                var x = GetJsonInt(el, "x");
                var y = GetJsonInt(el, "y");
                if (x.HasValue && y.HasValue)
                {
                    var recal = GetJsonBool(el, "recalibrate") ?? false;
                    await _client.MovePointerToNormalizedAsync(x.Value, y.Value, recal, ct);
                    await Task.Delay(70, ct);
                    await _client.ClickPointerAsync(ct);
                    return $"Clicked at ({Math.Clamp(x.Value, 0, 1000)}, {Math.Clamp(y.Value, 0, 1000)})";
                }

                await _client.ClickPointerAsync(ct);
                return "Clicked at current pointer position";
            }

            case "scroll":
            {
                var dx = GetJsonInt(el, "dx") ?? 0;
                var dy = GetJsonInt(el, "dy") ?? -3;
                var repeat = Math.Clamp(GetJsonInt(el, "repeat") ?? 1, 1, 15);
                for (var i = 0; i < repeat; i++)
                {
                    await _client.ScrollPointerAsync(dx, dy, ct);
                    if (i + 1 < repeat)
                    {
                        await Task.Delay(90, ct);
                    }
                }

                return repeat == 1 ? $"Scrolled ({dx}, {dy})" : $"Scrolled ({dx}, {dy}) x{repeat}";
            }

            case "button":
            {
                var btn = GetJsonString(el, "button");
                if (string.IsNullOrWhiteSpace(btn))
                {
                    throw new ArgumentException("Action 'button' requires 'button' (e.g. HOME, BACK, ENTER, UP, DOWN, LEFT, RIGHT).");
                }

                var repeat = Math.Clamp(GetJsonInt(el, "repeat") ?? 1, 1, 15);
                for (var i = 0; i < repeat; i++)
                {
                    await _client.SendButtonAsync(btn, ct);
                    if (i + 1 < repeat)
                    {
                        await Task.Delay(130, ct);
                    }
                }

                return repeat == 1 ? $"Pressed {btn.ToUpperInvariant()}" : $"Pressed {btn.ToUpperInvariant()} x{repeat}";
            }

            case "type":
            {
                var text = GetJsonString(el, "text");
                if (string.IsNullOrEmpty(text))
                {
                    throw new ArgumentException("Action 'type' requires 'text'.");
                }

                var pressEnter = GetJsonBool(el, "press_enter") ?? true;
                var replace = GetJsonBool(el, "replace") ?? false;
                await _client.SendKeyboardTextAsync(text, pressEnter, replace, ct);
                return pressEnter ? $"Typed \"{text}\" + Enter" : $"Typed \"{text}\"";
            }

            case "backspace":
            {
                var count = Math.Clamp(GetJsonInt(el, "count") ?? 1, 1, 50);
                await _client.DeleteKeyboardCharactersAsync(count, ct);
                return $"Deleted {count} character(s)";
            }

            case "wait":
            {
                var ms = Math.Clamp(GetJsonInt(el, "ms") ?? 1000, 50, 10000);
                await Task.Delay(ms, ct);
                return $"Waited {ms}ms";
            }

            default:
                throw new ArgumentException($"Unknown tv_computer action '{action}'. Use screenshot, get_state, get_settings, set_settings, open_url, launch_app, close_app, move, move_to, click, scroll, button, type, backspace, wait, or batch.");
        }
    }

    private async Task<(object Data, string Summary)> ExecuteGetSystemSettingsAsync(JsonElement el, CancellationToken ct)
    {
        var category = GetJsonString(el, "category", "picture").Trim().ToLowerInvariant();
        var keys = new List<string>();
        if (el.ValueKind == JsonValueKind.Object && el.TryGetProperty("keys", out var keysEl) && keysEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in keysEl.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                {
                    keys.Add(item.GetString()!.Trim());
                }
            }
        }

        if (category == "all")
        {
            var results = new Dictionary<string, object?>();
            var errors = new Dictionary<string, string>();
            foreach (var cat in new[] { "picture", "sound" })
            {
                try
                {
                    var res = await _client.GetSystemSettingsAsync(cat, null, ct);
                    results[cat] = ExtractSettingsBody(res);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    errors[cat] = ex.Message;
                }
            }

            var data = new
            {
                category = "all",
                categories = results,
                errors = errors.Count > 0 ? errors : null,
            };
            var msg = errors.Count == 0
                ? "Read LG webOS picture & sound system settings."
                : $"Read LG webOS settings ({results.Count} category ok, {errors.Count} restricted).";
            return (data, msg);
        }

        try
        {
            var raw = await _client.GetSystemSettingsAsync(category, keys.Count > 0 ? keys : null, ct);
            var data = new
            {
                category,
                supported = true,
                settings = ExtractSettingsBody(raw),
            };
            return (data, $"Read LG webOS '{category}' system settings.");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            var data = new
            {
                category,
                supported = false,
                error = ex.Message,
                fallbackHint = "Use action='launch_app', app='settings' + D-pad navigation with screenshot_after=true to inspect this setting visually.",
            };
            return (data, $"Direct SSAP get_settings('{category}') was restricted by TV firmware; use on-screen Settings fallback.");
        }
    }

    private async Task<(object Data, string Summary)> ExecuteSetSystemSettingsAsync(JsonElement el, CancellationToken ct)
    {
        var category = GetJsonString(el, "category", "picture").Trim().ToLowerInvariant();
        if (el.ValueKind != JsonValueKind.Object ||
            !el.TryGetProperty("settings", out var settingsEl) ||
            settingsEl.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException("Action 'set_settings' requires a 'settings' JSON object (e.g. {\"backlight\": 70, \"pictureMode\": \"expert2\"}).");
        }

        var map = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var prop in settingsEl.EnumerateObject())
        {
            map[prop.Name] = ConvertJsonValue(prop.Value);
        }

        if (map.Count == 0)
        {
            throw new ArgumentException("Action 'set_settings' requires at least one key/value entry inside 'settings'.");
        }

        var raw = await _client.SetSystemSettingsAsync(category, map, ct);
        var data = new
        {
            category,
            applied = true,
            requested = map,
            response = raw.ValueKind == JsonValueKind.Undefined ? (object?)null : raw,
        };
        return (data, $"Updated LG webOS '{category}' settings ({string.Join(", ", map.Keys)}).");
    }

    private static object? ExtractSettingsBody(JsonElement raw)
    {
        if (raw.ValueKind == JsonValueKind.Object && raw.TryGetProperty("settings", out var sEl))
        {
            return sEl.Clone();
        }

        return raw.ValueKind == JsonValueKind.Undefined ? null : raw.Clone();
    }

    private static object? ConvertJsonValue(JsonElement el) => el.ValueKind switch
    {
        JsonValueKind.String => el.GetString(),
        JsonValueKind.Number => el.TryGetInt32(out var i) ? i : (el.TryGetInt64(out var l) ? l : el.GetDouble()),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Null => null,
        _ => el.Clone(),
    };

    private static string GetJsonString(JsonElement el, string name, string fallback = "")
    {
        if (el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var prop) && prop.ValueKind != JsonValueKind.Null)
        {
            return prop.ValueKind == JsonValueKind.String ? (prop.GetString() ?? fallback) : prop.ToString();
        }

        return fallback;
    }

    private static int? GetJsonInt(JsonElement el, string name)
    {
        if (el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var prop))
        {
            if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out var i)) return i;
            if (prop.ValueKind == JsonValueKind.String && int.TryParse(prop.GetString(), out var i2)) return i2;
        }

        return null;
    }

    private static bool? GetJsonBool(JsonElement el, string name)
    {
        if (el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var prop))
        {
            if (prop.ValueKind is JsonValueKind.True or JsonValueKind.False) return prop.GetBoolean();
            if (prop.ValueKind == JsonValueKind.String && bool.TryParse(prop.GetString(), out var b)) return b;
        }

        return null;
    }

    /// <summary>How long Wake-on-LAN packets go out before the HDMI-CEC fallback.</summary>
    internal static readonly TimeSpan WakeOnLanWindow = TimeSpan.FromSeconds(15);

    /// <summary>
    /// How long Wake-on-LAN gets when the TV did not answer it the last time (its network sleeps in deep standby):
    /// a few packets in case it does now, then the Chromecast.
    /// </summary>
    internal static readonly TimeSpan ShortWakeOnLanWindow = TimeSpan.FromSeconds(4);

    /// <summary>
    /// How long Wake-on-LAN packets go out: the short window when the last wake showed the TV does not answer them,
    /// unless the TV answers on the network now (it is starting up, so Wake-on-LAN works and gets its full time).
    /// </summary>
    internal static TimeSpan WakeOnLanWait(bool? wakeOnLanAnswers, bool tvAnswered) =>
        wakeOnLanAnswers == false && !tvAnswered ? ShortWakeOnLanWindow : WakeOnLanWindow;

    /// <summary>How long the TV gets to answer after the Chromecast woke it over HDMI-CEC.</summary>
    internal static readonly TimeSpan CecWakeWindow = TimeSpan.FromSeconds(20);

    private readonly SemaphoreSlim _powerOnGate = new(1, 1);

    /// <summary>
    /// Turns the TV on. Wake-on-LAN over Wi-Fi often misses one packet (the TV's radio sleeps between beacons), so
    /// packets go out every second for up to 15 s, to the broadcast address and straight to the TV, until the TV
    /// answers. If it does not, the Chromecast wakes it over HDMI-CEC; then the TV goes to Live TV (CEC selected the
    /// Chromecast's input) and the Chromecast app closes. A TV that did not answer Wake-on-LAN last time gets only
    /// <see cref="ShortWakeOnLanWindow"/> before the Chromecast (see <see cref="WakeOnLanWait"/>). One wake at a time:
    /// more taps while it runs do nothing.
    /// </summary>
    private async Task<PluginActionResult> PowerOnAsync(CancellationToken ct)
    {
        if (_client.IsConnected)
        {
            await _client.QueryPowerStateAsync(ct); // A push can be missed: ask before deciding.
        }

        var live = _client.CurrentState;
        if (IsTvOn(live))
        {
            if (live.IsScreenOff)
            {
                await _client.TurnOnScreenAsync(ct);
                return ReportAction("The TV was on with the screen off; turned the screen on.");
            }

            return ReportAction("The TV is already on.");
        }

        if (!await _powerOnGate.WaitAsync(0, ct))
        {
            return PluginActionResult.Ok("The TV is already waking.");
        }

        try
        {
            var hasMac = new string(_config.MacAddress.Where(Uri.IsHexDigit).ToArray()).Length == 12;
            var canConnect = !string.IsNullOrWhiteSpace(_config.TvIp) && !string.IsNullOrWhiteSpace(_config.ClientKey);
            if (!hasMac && !canConnect)
            {
                return PluginActionResult.Fail("Enter the TV's MAC address (or click Auto-MAC) so Wake-on-LAN can reach it.");
            }

            var clock = System.Diagnostics.Stopwatch.StartNew();
            var tvAnswered = false;
            if (hasMac)
            {
                while (clock.Elapsed < WakeOnLanWait(_config.WakeOnLanAnswers, tvAnswered))
                {
                    await _client.SendWakeOnLanAsync(_config.MacAddress, _config.TvIp, ct);
                    if (!canConnect)
                    {
                        return ReportAction("Sent Wake-on-LAN magic packets to TV.");
                    }

                    if (await IsAwakeAsync(ct))
                    {
                        await NoteWakeOnLanAsync(true);
                        return ReportAction($"The TV woke on Wake-on-LAN after {clock.Elapsed.TotalSeconds:0} s.");
                    }

                    tvAnswered |= _client.IsConnected;
                    await Task.Delay(TimeSpan.FromSeconds(1), ct);
                }
            }

            var wolWait = clock.Elapsed;

            if (!canConnect || _context is null)
            {
                return PluginActionResult.Fail("The TV did not answer Wake-on-LAN.");
            }

            // The Chromecast on this TV: the one chosen on the Smart TV page, else the only one known or the only one
            // online. Never "the one that plays" (Cast picks that without a device), which may sit on another TV.
            var (castDevice, noDevice) = PickCecCastDevice(
                _config.CecWakeCastDevice,
                string.IsNullOrWhiteSpace(_config.CecWakeCastDevice) ? await GetCastDevicesAsync(ct) : null);
            if (castDevice is null)
            {
                return PluginActionResult.Fail($"{WolOutcome(hasMac, wolWait)}, and no Chromecast can wake it: {noDevice}");
            }

            var wakeParameters = new Dictionary<string, string> { ["device"] = castDevice };
            if (MayTakeOverCast(_context.Receiver.CurrentSnapshot))
            {
                // The TV does not answer and the Denon is in standby: an app still running on the Chromecast (seen:
                // a cast left "playing" overnight) reaches nobody, and an app that runs sends no HDMI-CEC wake.
                wakeParameters["takeOver"] = "true";
            }

            var wake = await _context.RunPluginActionAsync("chromecast", "wake-tv", wakeParameters, ct);
            if (!wake.Success)
            {
                return PluginActionResult.Fail($"{WolOutcome(hasMac, wolWait)}, and the Chromecast could not wake it: {wake.Message}");
            }

            _context.Logger.Info($"{WolOutcome(hasMac, wolWait)}. {wake.Message}");
            // Only the session the wake started is ours to close. A cast the user already runs stays, and so does
            // its input: no Live TV then.
            var (launched, wakeSession) = ReadWakeResult(wake.DataJson);
            var closeWakeSession = launched && wakeSession is not null
                ? new Dictionary<string, string> { ["sessionId"] = wakeSession, ["device"] = castDevice }
                : null;
            var cec = System.Diagnostics.Stopwatch.StartNew();
            while (cec.Elapsed < CecWakeWindow)
            {
                if (await IsAwakeAsync(ct))
                {
                    if (hasMac && !tvAnswered)
                    {
                        // Wake-on-LAN got no answer at all and the Chromecast woke the TV: next time it goes first.
                        await NoteWakeOnLanAsync(false);
                    }

                    if (!launched)
                    {
                        return ReportAction("The TV is on (the Chromecast already casts).");
                    }

                    // CEC switched the TV to the Chromecast's input. Close the empty wake app first: only when it still
                    // owned the Chromecast go to Live TV. A cast the user started meanwhile keeps its input.
                    if (closeWakeSession is null)
                    {
                        return ReportAction("The Chromecast woke the TV over HDMI-CEC; it stays on the Chromecast input (the wake session is not known).");
                    }

                    // The Chromecast's input, so a later jump back to it can be told from a choice of another input.
                    var inputNow = _client.CurrentState.ForegroundAppId;
                    var castInput = IsHdmiInput(inputNow) ? inputNow : null;
                    var quit = await _context.RunPluginActionAsync("chromecast", "quit-app", closeWakeSession, ct);
                    if (!ReadClosed(quit))
                    {
                        return ReportAction("The Chromecast woke the TV over HDMI-CEC. A cast started meanwhile, so the TV stays on it.");
                    }

                    // The closed session leaves the Chromecast on its idle screen, which claims the TV's input again
                    // over HDMI-CEC (seen: back on HDMI 1 ten seconds after Live TV). Let it settle, switch, and hold
                    // Live TV for a while in the background.
                    await Task.Delay(CecSettle, ct);
                    if (await IsCastingAsync(castDevice))
                    {
                        return ReportAction("The Chromecast woke the TV over HDMI-CEC. A cast started meanwhile, so the TV stays on it.");
                    }

                    await LaunchLiveTvAfterWakeAsync(ct);
                    _ = HoldLiveTvAsync(castInput, castDevice);

                    return ReportAction(hasMac
                        ? "The Chromecast woke the TV over HDMI-CEC (Wake-on-LAN did not answer). Switched to Live TV."
                        : "The Chromecast woke the TV over HDMI-CEC (no MAC address for Wake-on-LAN). Switched to Live TV.");
                }

                await Task.Delay(TimeSpan.FromSeconds(1), ct);
            }

            if (closeWakeSession is not null)
            {
                await _context.RunPluginActionAsync("chromecast", "quit-app", closeWakeSession, ct);
            }

            return PluginActionResult.Fail(
                "The TV did not answer Wake-on-LAN or HDMI-CEC. On the TV, turn on SimpLink (HDMI-CEC) and \"Turn on via Wi-Fi\".");
        }
        finally
        {
            _powerOnGate.Release();
        }
    }

    /// <summary>
    /// The HDMI-CEC wake may replace an app running on the Chromecast only when nothing can show or play it: the TV did
    /// not answer (the caller's state) and the Denon's main zone is known to be off. Zone 2 alone (seen: the tuner in
    /// another room overnight) cannot play the cast. A main zone that is on, or a Denon that is not connected, may play
    /// it (music to the speakers with the TV off), so its cast stays.
    /// </summary>
    internal static bool MayTakeOverCast(PluginReceiverSnapshot receiver) => receiver is { IsConnected: true, IsMainZoneOn: false };

    /// <summary>How long the Chromecast gets after its wake session closes, before Live TV.</summary>
    internal static readonly TimeSpan CecSettle = TimeSpan.FromSeconds(3);

    /// <summary>How long after an HDMI-CEC wake a jump back to the Chromecast's input is undone.</summary>
    internal static readonly TimeSpan LiveTvHoldWindow = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How often the hold switches back to Live TV. The idle Chromecast claims the input more than once while the TV
    /// and the Denon start (seen: twice in 16 s); the cap keeps the two from switching back and forth for long.
    /// </summary>
    internal const int MaxLiveTvCorrections = 4;

    /// <summary>An LG app id for an HDMI input ("com.webos.app.hdmi1").</summary>
    internal static bool IsHdmiInput(string? appId) =>
        appId is not null && appId.StartsWith("com.webos.app.hdmi", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether a jump to <paramref name="appId"/> after the wake is the Chromecast taking the input back: its own input
    /// when known, else any HDMI input. Another input the user picks stays.
    /// </summary>
    internal static bool IsCastInputReclaim(string? appId, string? castInput) =>
        IsHdmiInput(appId) && (castInput is null || string.Equals(appId, castInput, StringComparison.OrdinalIgnoreCase));

    private async Task LaunchLiveTvAfterWakeAsync(CancellationToken ct)
    {
        try
        {
            await _client.LaunchAppAsync("com.webos.app.livetv", null, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _context?.Logger.Warning($"Live TV after the HDMI-CEC wake failed: {ex.Message}");
        }
    }

    /// <summary>
    /// For <see cref="LiveTvHoldWindow"/> after the wake, when the TV goes back to the Chromecast's input, switches to
    /// Live TV again (at most <see cref="MaxLiveTvCorrections"/> times).
    /// </summary>
    private async Task HoldLiveTvAsync(string? castInput, string castDevice)
    {
        try
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var corrections = 0;
            while (clock.Elapsed < LiveTvHoldWindow && corrections < MaxLiveTvCorrections)
            {
                await Task.Delay(TimeSpan.FromSeconds(1));
                if (!IsTvOn(_client.CurrentState))
                {
                    return;
                }

                if (IsCastInputReclaim(_client.CurrentState.ForegroundAppId, castInput))
                {
                    // A cast the user starts now selects the same input on purpose: then the hold ends.
                    if (await IsCastingAsync(castDevice))
                    {
                        return;
                    }

                    corrections++;
                    await LaunchLiveTvAfterWakeAsync(CancellationToken.None);
                    _context?.Logger.Info("The Chromecast took the TV's input back after the wake; switched to Live TV again.");
                }
            }
        }
        catch (Exception ex)
        {
            _context?.Logger.Warning($"Holding Live TV after the HDMI-CEC wake failed: {ex.Message}");
        }
    }

    /// <summary>What happened before the HDMI-CEC wake: Wake-on-LAN was tried, or there is no MAC address for it.</summary>
    private static string WolOutcome(bool hasMac, TimeSpan waited) =>
        hasMac
            ? $"The TV did not answer Wake-on-LAN in {waited.TotalSeconds:0} s"
            : "No MAC address for Wake-on-LAN";

    /// <summary>Keeps whether the TV answered Wake-on-LAN, so the next wake knows how long to try it.</summary>
    private async Task NoteWakeOnLanAsync(bool answers)
    {
        if (_config.WakeOnLanAnswers == answers || _context is null)
        {
            return;
        }

        _config.WakeOnLanAnswers = answers;
        _context.Logger.Info(answers
            ? "The TV answers Wake-on-LAN: the next wake gives it the full 15 s."
            : $"The TV does not answer Wake-on-LAN: the next wake asks the Chromecast after {ShortWakeOnLanWindow.TotalSeconds:0} s.");
        try
        {
            await _context.Storage.SaveConfigAsync(_config);
        }
        catch (Exception ex)
        {
            _context.Logger.Warning($"Could not keep the Wake-on-LAN result: {ex.Message}");
        }
    }

    /// <summary>The Cast devices the Chromecast plugin knows (enabled ones only), or null when it does not run.</summary>
    internal async Task<IReadOnlyList<CastDeviceChoice>?> GetCastDevicesAsync(CancellationToken ct = default)
    {
        if (_context is null)
        {
            return null;
        }

        var list = await _context.RunPluginActionAsync("chromecast", "list-devices", null, ct);
        return list.Success ? ReadCastDevices(list.DataJson) : null;
    }

    /// <summary>Reads the Chromecast plugin's list-devices data. Disabled devices are left out.</summary>
    /// <summary>
    /// True when the Chromecast runs an app other than its idle screen (a cast), or when that cannot be read (then the
    /// input is left alone).
    /// </summary>
    private async Task<bool> IsCastingAsync(string castDevice)
    {
        if (_context is null)
        {
            return true;
        }

        var list = await _context.RunPluginActionAsync("chromecast", "list-devices", null, CancellationToken.None);
        return !list.Success || ReadIsCasting(list.DataJson, castDevice) != false;
    }

    /// <summary>
    /// From the Chromecast plugin's list-devices data: whether the device (by id or name) runs an app that is not its
    /// idle screen; null when the device is not in the list or the data cannot be read.
    /// </summary>
    internal static bool? ReadIsCasting(string? dataJson, string castDevice)
    {
        if (string.IsNullOrWhiteSpace(dataJson))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(dataJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            foreach (var d in doc.RootElement.EnumerateArray())
            {
                var id = d.TryGetProperty("id", out var i) && i.ValueKind == JsonValueKind.String ? i.GetString() : null;
                var name = d.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
                if (!string.Equals(id, castDevice, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(name, castDevice, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                // A device that is not connected reports no app: that says nothing about a cast.
                if (d.TryGetProperty("connection", out var c) && c.ValueKind == JsonValueKind.String &&
                    !string.Equals(c.GetString(), "Connected", StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }

                var app = d.TryGetProperty("app", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString() : null;
                var idle = d.TryGetProperty("isIdleScreen", out var s) && s.ValueKind == JsonValueKind.True;
                return !string.IsNullOrWhiteSpace(app) && !idle;
            }

            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static IReadOnlyList<CastDeviceChoice> ReadCastDevices(string? dataJson)
    {
        if (string.IsNullOrWhiteSpace(dataJson))
        {
            return [];
        }

        try
        {
            using var doc = JsonDocument.Parse(dataJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            var devices = new List<CastDeviceChoice>();
            foreach (var d in doc.RootElement.EnumerateArray())
            {
                var id = d.TryGetProperty("id", out var i) && i.ValueKind == JsonValueKind.String ? i.GetString() : null;
                if (string.IsNullOrWhiteSpace(id) ||
                    (d.TryGetProperty("enabled", out var e) && e.ValueKind == JsonValueKind.False))
                {
                    continue;
                }

                var name = d.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
                var connected = d.TryGetProperty("connection", out var c) && c.ValueKind == JsonValueKind.String &&
                                string.Equals(c.GetString(), "Connected", StringComparison.OrdinalIgnoreCase);
                devices.Add(new CastDeviceChoice(id, string.IsNullOrWhiteSpace(name) ? id : name, connected));
            }

            return devices;
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>
    /// The Chromecast that wakes this TV over HDMI-CEC: the one chosen on the Smart TV page; else the only one known;
    /// else the only one online. With several online, none: the person chooses (another one may sit on another TV).
    /// Returns the device (id, name or IP) or the reason there is none.
    /// </summary>
    internal static (string? Device, string? Reason) PickCecCastDevice(
        string? chosen, IReadOnlyList<CastDeviceChoice>? devices)
    {
        if (!string.IsNullOrWhiteSpace(chosen))
        {
            return (chosen.Trim(), null);
        }

        if (devices is null)
        {
            return (null, "the Chromecast plugin does not run.");
        }

        if (devices.Count == 0)
        {
            return (null, "the Chromecast plugin knows no Cast device.");
        }

        if (devices.Count == 1)
        {
            return (devices[0].Id, null);
        }

        var online = devices.Where(d => d.IsConnected).ToList();
        if (online.Count == 1)
        {
            return (online[0].Id, null);
        }

        return online.Count == 0
            ? (null, $"no Chromecast is online ({string.Join(", ", devices.Select(d => d.Name))}).")
            : (null, $"several Chromecasts are online ({string.Join(", ", online.Select(d => d.Name))}). " +
                     "Choose the Chromecast on this TV on the Smart TV page.");
    }

    /// <summary>True when the Chromecast's quit-app closed the session (its data says "closed": true).</summary>
    internal static bool ReadClosed(PluginActionResult quit)
    {
        if (!quit.Success || string.IsNullOrWhiteSpace(quit.DataJson))
        {
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(quit.DataJson);
            return doc.RootElement.TryGetProperty("closed", out var c) && c.ValueKind == JsonValueKind.True;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>Reads the Chromecast's wake-tv data: did it start a session, and which one.</summary>
    internal static (bool Launched, string? SessionId) ReadWakeResult(string? dataJson)
    {
        if (string.IsNullOrWhiteSpace(dataJson))
        {
            return (false, null);
        }

        try
        {
            using var doc = JsonDocument.Parse(dataJson);
            var root = doc.RootElement;
            var launched = root.TryGetProperty("launched", out var l) && l.ValueKind == JsonValueKind.True;
            var session = root.TryGetProperty("sessionId", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
            return (launched, string.IsNullOrWhiteSpace(session) ? null : session);
        }
        catch (JsonException)
        {
            return (false, null);
        }
    }

    /// <summary>True when the TV accepts a TCP connection on its SSAP port (3001, or 3000) within the timeout.</summary>
    internal static async Task<bool> IsTvPortOpenAsync(string host, TimeSpan timeout, CancellationToken ct)
    {
        foreach (var port in new[] { 3001, 3000 })
        {
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
            attempt.CancelAfter(timeout);
            try
            {
                using var tcp = new System.Net.Sockets.TcpClient();
                await tcp.ConnectAsync(host.Trim(), port, attempt.Token);
                return true;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // No answer in time on this port: try the other one (a TV may drop 3001 but serve 3000).
            }
            catch (System.Net.Sockets.SocketException)
            {
                // Refused or unreachable: try the other port.
            }
        }

        return false;
    }

    /// <summary>How long after a power-on the TV's sound is kept on HDMI ARC while its link to the Denon starts.</summary>
    internal static readonly TimeSpan ArcGuardWindow = TimeSpan.FromSeconds(60);

    /// <summary>How long a fallback to the speakers may last before it is undone (the TV often goes back by itself).</summary>
    internal static readonly TimeSpan ArcSettle = TimeSpan.FromSeconds(3);

    private DateTimeOffset _arcGuardUntil = DateTimeOffset.MinValue;
    private int _arcGuardFixes;
    private int _arcCheckPending;

    /// <summary>
    /// The LG drops HDMI ARC to its own speakers while the audio link to a waking Denon starts (seen: ARC → speakers →
    /// ARC → speakers within 4 s after an HDMI-CEC wake). That is a fallback, not a choice.
    /// </summary>
    internal static bool IsTvSpeakerFallback(string? from, string? to) =>
        from is not null && from.StartsWith("external_arc", StringComparison.OrdinalIgnoreCase) &&
        string.Equals(to, "tv_speaker", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// After a power-on with "Wake Denon and use HDMI ARC": when the TV falls back to its speakers and stays there for
    /// <see cref="ArcSettle"/> while the Denon is on, send the sound to HDMI ARC again. One check waits at a time, and
    /// only corrections sent count toward the three allowed (a fallback the TV undoes by itself costs nothing).
    /// </summary>
    private async Task KeepArcAsync()
    {
        if (Interlocked.Exchange(ref _arcCheckPending, 1) == 1)
        {
            return; // A check already waits; it reads the state after the settle.
        }

        try
        {
            await Task.Delay(ArcSettle);

            // The Denon may still be starting: wait for it within the window (no correction used while waiting).
            // Stop when the TV leaves its speakers or turns off.
            while (true)
            {
                var live = _client.CurrentState;
                if (!IsTvOn(live) || !string.Equals(live.SoundOutput, "tv_speaker", StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                if (DateTimeOffset.UtcNow >= _arcGuardUntil)
                {
                    return; // Only inside the window, also when the settle ends after it.
                }

                if (_context?.Receiver.CurrentSnapshot is { IsConnected: true, IsPoweredOn: true })
                {
                    break;
                }

                await Task.Delay(TimeSpan.FromSeconds(1));
            }

            if (Interlocked.Increment(ref _arcGuardFixes) > 3)
            {
                return;
            }

            await _client.SetSoundOutputAsync("external_arc");
            ReportAction("The TV fell back to its speakers while the Denon started; sent its sound to HDMI ARC again.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _context?.Logger.Warning($"Could not send the TV's sound back to HDMI ARC: {ex.Message}");
        }
        finally
        {
            Volatile.Write(ref _arcCheckPending, 0);
        }
    }

    /// <summary>The Denon's input for the TV's sound: HDMI ARC/eARC arrives on "TV Audio".</summary>
    internal const string DenonTvInput = "TV";

    /// <summary>
    /// What "Wake Denon and use HDMI ARC when the TV turns ON" does for this receiver and TV: a Denon in standby comes
    /// on and selects TV; one already on keeps its input (it may play something else on purpose). The TV's sound goes
    /// to HDMI ARC unless it is there already.
    /// </summary>
    internal static (bool PowerOn, bool SelectTv, bool Arc) PlanDenonWake(PluginReceiverSnapshot receiver, string? tvSoundOutput) =>
        (!receiver.IsMainZoneOn, // Zone 2 alone leaves the main zone (the TV's sound) off: power on turns it on.
         !receiver.IsMainZoneOn && !string.Equals(receiver.InputSource, DenonTvInput, StringComparison.OrdinalIgnoreCase),
         !string.Equals(tvSoundOutput, "external_arc", StringComparison.OrdinalIgnoreCase));

    private async Task WakeDenonForTvAsync()
    {
        if (_context?.ReceiverControl is not { } receiver)
        {
            return;
        }

        try
        {
            var snapshot = _context.Receiver.CurrentSnapshot;
            if (!snapshot.IsConnected)
            {
                _context.Logger.Info("The TV turned on; the Denon is not connected, so it stays as it is.");
                return;
            }

            var (powerOn, selectTv, arc) = PlanDenonWake(snapshot, _client.CurrentState.SoundOutput);
            var done = new List<string>();
            if (powerOn)
            {
                await receiver.SetPowerAsync(true);
                done.Add("turned the Denon on");
            }

            if (selectTv)
            {
                await receiver.SetInputSourceAsync(DenonTvInput);
                done.Add("selected TV");
            }

            if (arc)
            {
                await _client.SetSoundOutputAsync("external_arc");
                done.Add("sent the TV's sound to HDMI ARC");
            }

            if (done.Count > 0)
            {
                ReportAction($"The TV turned on: {string.Join(", ", done)}.");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _context.Logger.Warning($"The TV turned on, but waking the Denon failed: {ex.Message}");
        }
    }

    /// <summary>How long Live TV waits for a TV that is still starting (it reports "Suspend" for a few seconds).</summary>
    internal static readonly TimeSpan TvStartWait = TimeSpan.FromSeconds(15);

    /// <summary>Waits until the TV is on (connected and out of standby), asking its power state every 2 s.</summary>
    private async Task<bool> WaitForTvOnAsync(TimeSpan timeout, CancellationToken ct)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var asked = TimeSpan.MinValue;
        while (true)
        {
            if (IsTvOn(_client.CurrentState))
            {
                return true;
            }

            if (clock.Elapsed >= timeout || !_client.IsConnected)
            {
                return false;
            }

            if (asked == TimeSpan.MinValue || clock.Elapsed - asked >= TimeSpan.FromSeconds(2))
            {
                asked = clock.Elapsed;
                await _client.QueryPowerStateAsync(ct);
                continue;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(500), ct);
        }
    }

    /// <summary>One try: true when the TV answers and is out of standby (it can answer in "Active Standby").</summary>
    private async Task<bool> IsAwakeAsync(CancellationToken ct)
    {
        if (!await TryConnectAsync(ct))
        {
            return false;
        }

        if (IsTvOn(_client.CurrentState))
        {
            return true;
        }

        await _client.QueryPowerStateAsync(ct);
        return IsTvOn(_client.CurrentState);
    }

    /// <summary>One connect try. True when the TV answers.</summary>
    private async Task<bool> TryConnectAsync(CancellationToken ct)
    {
        if (_client.IsConnected)
        {
            return true;
        }

        // A short TCP probe tells whether the TV is up. Only then connect, with no short timeout: cancelling the
        // connect mid-way would also cancel the state hydration and leave the session without push subscriptions.
        if (!await IsTvPortOpenAsync(_config.TvIp, TimeSpan.FromMilliseconds(1500), ct))
        {
            return false;
        }

        try
        {
            await _client.RefreshStateAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Up but not ready yet: the next try or the background monitor connects.
        }

        return _client.IsConnected;
    }

    private PluginActionResult ReportAction(string message)
    {
        _context?.Logger.Info(message);
        _viewModel?.SetLastActivity(message);
        return PluginActionResult.Ok(message);
    }

    private void UpdateHealthStatus()
    {
        var live = _client.CurrentState;
        if (_config.DemoMode)
        {
            _context?.ReportStatus($"Demo • {live.NowShowingSummary} • {live.SoundOutputLabel}", PluginHealthState.Connected);
            return;
        }

        if (live.IsConnected && IsStandbyPowerState(live.PowerState))
        {
            var standbyLabel = string.IsNullOrWhiteSpace(live.ModelName) ? _config.TvName : live.ModelName;
            _context?.ReportStatus($"Standby • {standbyLabel} • answers on the network (Quick Start+)", PluginHealthState.Idle, BuildStatusDetails(live));
        }
        else if (live.IsConnected)
        {
            var label = string.IsNullOrWhiteSpace(live.ModelName) ? _config.TvName : live.ModelName;
            var screenTag = live.IsScreenOff ? " • Screen Off" : string.Empty;
            _context?.ReportStatus($"LIVE • {label} • {live.NowShowingSummary}{screenTag}", PluginHealthState.Connected, BuildStatusDetails(live));
        }
        else if (_client.NeedsRePairing)
        {
            _context?.ReportStatus($"The TV asks to pair again • open the LG TV page and click Pair ({_config.TvIp})", PluginHealthState.Warning);
        }
        else if (!string.IsNullOrWhiteSpace(_config.TvIp) && !string.IsNullOrWhiteSpace(_config.ClientKey))
        {
            _context?.ReportStatus($"Paired (Standby) • {_config.TvName} ({_config.TvIp})", PluginHealthState.Idle);
        }
        else if (!string.IsNullOrWhiteSpace(_config.TvIp))
        {
            _context?.ReportStatus($"TV IP set ({_config.TvIp}) — click Pair", PluginHealthState.Warning);
        }
        else
        {
            _context?.ReportStatus("Click Auto-Discover TV or enter IP", PluginHealthState.Idle);
        }
    }
}
