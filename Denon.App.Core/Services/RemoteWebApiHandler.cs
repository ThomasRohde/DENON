using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Denon.App.Core.Models;
using Denon.App.Core.Plugins;

namespace Denon.App.Core.Services;

public interface IRemoteWebApiHandler
{
    Task<RemoteWebResponse> HandleAsync(string method, string path, string? query, string body, string? authToken, CancellationToken cancellationToken);
}

/// <summary>
/// One answer of the phone remote. <see cref="BinaryBody"/> replaces <see cref="Body"/> for a file (an icon);
/// <see cref="EventStream"/> makes it a live stream (Server-Sent Events) that the server keeps open and writes to.
/// </summary>
public sealed record RemoteWebResponse(int StatusCode, string ContentType, string Body)
{
    public byte[]? BinaryBody { get; init; }

    /// <summary>The Cache-Control header: JSON is never stored; the page is checked each time; icons are kept a day.</summary>
    public string CacheControl { get; init; } = "no-store";

    public RemoteEventStream? EventStream { get; init; }
}

/// <summary>Writes a live stream: <paramref name="write"/> sends one block of Server-Sent Events text.</summary>
public delegate Task RemoteEventStream(Func<string, CancellationToken, Task> write, CancellationToken cancellationToken);

public sealed class RemoteWebApiHandler : IRemoteWebApiHandler
{
    private const string HooksPrefix = "/api/hooks/";

    /// <summary>The role of the webhook token: it may only call POST /api/hooks/{name}.</summary>
    private const string WebhookRole = "webhook";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly ReceiverController _receiverController;
    private readonly ReceiverStateStore _stateStore;
    private readonly AppSettingsStore _settingsStore;
    private readonly YouTubeMediaService _youtubeService;
    private readonly YouTubeQueueService _youtubeQueueService;
    private readonly LocalMediaJukeboxService _localJukeboxService;
    private readonly PluginHostService _pluginHost;
    private readonly EventTelemetryLog _telemetry;
    private readonly AutomationEngineService _automations;
    private readonly AppLogStore _logStore;
    private readonly StationLogoService? _stationLogos;

    /// <summary>How long a webhook call waits for its automations before it answers "still running".</summary>
    internal static TimeSpan WebhookReplyWait { get; set; } = TimeSpan.FromSeconds(4);

    private static readonly TimeSpan WebhookRepeatWindow = TimeSpan.FromSeconds(5);
    private readonly Lock _webhookGate = new();
    private string? _lastWebhookKey;
    private DateTimeOffset _lastWebhookAt;

    public RemoteWebApiHandler(
        ReceiverController receiverController,
        ReceiverStateStore stateStore,
        AppSettingsStore settingsStore,
        YouTubeMediaService youtubeService,
        YouTubeQueueService youtubeQueueService,
        LocalMediaJukeboxService localJukeboxService,
        PluginHostService pluginHost,
        EventTelemetryLog telemetry,
        AutomationEngineService automations,
        AppLogStore logStore,
        StationLogoService? stationLogos = null)
    {
        _stationLogos = stationLogos;
        _receiverController = receiverController;
        _stateStore = stateStore;
        _settingsStore = settingsStore;
        _youtubeService = youtubeService;
        _youtubeQueueService = youtubeQueueService;
        _localJukeboxService = localJukeboxService;
        _pluginHost = pluginHost;
        _telemetry = telemetry;
        _automations = automations;
        _logStore = logStore;
    }

    public async Task<RemoteWebResponse> HandleAsync(
        string method,
        string path,
        string? query,
        string body,
        string? authToken,
        CancellationToken cancellationToken)
    {
        try
        {
            var isGet = method.Equals("GET", StringComparison.OrdinalIgnoreCase);

            // The manifest and the icons hold nothing private: "Add to Home Screen" fetches them without a code.
            if (isGet && RemoteWebUi.TryGetAsset(path, out var assetType, out var assetBytes))
            {
                return new RemoteWebResponse(200, assetType, string.Empty) { BinaryBody = assetBytes, CacheControl = "public, max-age=86400" };
            }

            var remoteCfg = _settingsStore.Current.Remote;
            if (!remoteCfg.Enabled)
            {
                if (isGet && RemoteWebUi.IsPagePath(path))
                {
                    return new RemoteWebResponse(
                        403,
                        "text/html; charset=utf-8",
                        "<!DOCTYPE html><html><body style='background:#0a0c10;color:#e2e8f0;font-family:sans-serif;padding:32px;text-align:center'><h2>Phone Remote Disabled</h2><p style='color:#94a3b8'>Enable Phone Remote in Denon Desktop → Cast &amp; Phone Remote to control this room.</p></body></html>");
                }

                return JsonError(403, "Phone Remote is currently disabled in Denon Desktop.");
            }

            if (isGet && RemoteWebUi.IsPagePath(path))
            {
                // "no-cache": the phone keeps the page but asks each time, so an app update reaches it at once.
                return new RemoteWebResponse(200, "text/html; charset=utf-8", RemoteWebUi.PageHtml) { CacheControl = "no-cache" };
            }

            var effectiveToken = !string.IsNullOrWhiteSpace(authToken)
                ? authToken.Trim()
                : (ExtractQueryParam(query, "token") ?? ExtractQueryParam(query, "pair") ?? string.Empty).Trim();

            var role = ResolveAccessRole(remoteCfg, effectiveToken);
            if (role == "none")
            {
                return new RemoteWebResponse(
                    401,
                    "application/json; charset=utf-8",
                    JsonSerializer.Serialize(new
                    {
                        error = "Pairing required. Scan the QR code in Denon Desktop or enter a valid pairing code.",
                        pairingRequired = true,
                    }, JsonOptions));
            }

            var isWebhookCall = method.Equals("POST", StringComparison.OrdinalIgnoreCase) &&
                                path.StartsWith(HooksPrefix, StringComparison.OrdinalIgnoreCase);
            if (role == WebhookRole && !isWebhookCall)
            {
                return JsonError(403, "The webhook token only works for POST /api/hooks/{name}.");
            }

            if (isGet && path.Equals("/api/status", StringComparison.OrdinalIgnoreCase))
            {
                return JsonOk(BuildStatusPayload(role));
            }

            // Live status (Server-Sent Events): the page gets each change at once instead of asking every few seconds.
            // A browser's EventSource cannot send a header, so the code comes in the address (?pair=), as on the page.
            if (isGet && path.Equals("/api/events", StringComparison.OrdinalIgnoreCase))
            {
                return OpenStatusStream(role, effectiveToken);
            }

            // The TV guide (read-only) and what a Watch button needs. Owner only: a guest only queues YouTube tracks.
            if (isGet && path.Equals("/api/tv", StringComparison.OrdinalIgnoreCase))
            {
                return role == "owner"
                    ? await TvGuideAsync(query, cancellationToken)
                    : JsonError(403, "Owner access required for the TV guide.");
            }

            // A Live TV channel's logo from the Smart TV plugin's cache, by its plain file name (from the status or the
            // guide). Only files in that one folder; a guest may see them too.
            if (isGet && path.Equals("/api/channel-logo", StringComparison.OrdinalIgnoreCase))
            {
                return ChannelLogoFiles.PathOf(ChannelLogoFolder, ExtractQueryParam(query, "name")) is { } logoPath
                    ? new RemoteWebResponse(200, ChannelLogoFiles.ContentType(logoPath), string.Empty)
                    {
                        BinaryBody = await File.ReadAllBytesAsync(logoPath, cancellationToken),
                        CacheControl = "private, max-age=86400",
                    }
                    : JsonError(404, "No such channel logo.");
            }

            // The logo of the playing station as a data: address (its own logo file on this PC, which the phone cannot
            // load by address). Only the playing station's logo: the phone cannot name a file.
            if (method.Equals("GET", StringComparison.OrdinalIgnoreCase) && path.Equals("/api/station-logo", StringComparison.OrdinalIgnoreCase))
            {
                return JsonOk(new { dataUri = await ActiveStationLogoDataUriAsync(cancellationToken) });
            }

            if (method.Equals("GET", StringComparison.OrdinalIgnoreCase) && path.Equals("/api/youtube/search", StringComparison.OrdinalIgnoreCase))
            {
                var q = ExtractQueryParam(query, "q");
                if (string.IsNullOrWhiteSpace(q))
                {
                    return JsonError(400, "Query parameter 'q' is required.");
                }

                var searchResult = await _youtubeService.SearchOrResolveAsync(q, YouTubeSearchMode.Music, maxResults: 12, cancellationToken);
                return JsonOk(new
                {
                    summary = searchResult.SummaryText,
                    tracks = searchResult.Tracks,
                });
            }

            if (!method.Equals("POST", StringComparison.OrdinalIgnoreCase))
            {
                return JsonError(404, "Endpoint not found.");
            }

            var lowerPath = path.ToLowerInvariant();
            if (isWebhookCall && role is "owner" or WebhookRole)
            {
                return await HandleWebhookAsync(path[HooksPrefix.Length..], body, cancellationToken);
            }

            if (role != "owner" && lowerPath != "/api/youtube/queue")
            {
                return JsonError(403, "Owner access required for this control. Guests can search and queue YouTube tracks.");
            }

            using var doc = string.IsNullOrWhiteSpace(body)
                ? JsonDocument.Parse("{}")
                : JsonDocument.Parse(body);
            var root = doc.RootElement;

            _telemetry.MarkOrigin("avr", "phone_remote", "remote.api", new Dictionary<string, object?>
            {
                ["path"] = path,
                ["role"] = role,
            });
            _telemetry.MarkOrigin("tv", "phone_remote");
            _telemetry.MarkOrigin("lighting", "phone_remote");

            switch (lowerPath)
            {
                case "/api/power":
                    // {"on": true|false} sets the power; no body toggles it.
                    if (root.TryGetProperty("on", out var onEl) && onEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    {
                        var on = onEl.GetBoolean();
                        await _receiverController.SetPowerAsync(on, cancellationToken);
                        return JsonOk(new { message = on ? "Receiver on." : "Receiver in standby." });
                    }

                    await _receiverController.TogglePowerAsync(cancellationToken);
                    return JsonOk(new { message = "Power toggled." });

                case "/api/mute":
                    await _receiverController.ToggleMuteAsync(cancellationToken);
                    return JsonOk(new { message = "Mute toggled." });

                case "/api/volume":
                    if (root.TryGetProperty("level", out var lvlEl) && lvlEl.TryGetInt32(out var lvl))
                    {
                        var clamped = Math.Clamp(lvl, 0, 98);
                        await _receiverController.SetVolumeAsync(clamped, cancellationToken);
                        return JsonOk(new { message = $"Volume {clamped}" });
                    }
                    return JsonError(400, "Missing 'level'.");

                case "/api/input":
                    var code = root.TryGetProperty("code", out var codeEl) ? codeEl.GetString() : null;
                    if (string.IsNullOrWhiteSpace(code))
                    {
                        return JsonError(400, "Missing 'code'.");
                    }
                    await _receiverController.SetInputSourceAsync(code, cancellationToken);
                    return JsonOk(new { message = $"Input: {DenonCatalog.GetFriendlyInputName(code)}" });

                case "/api/soundmode":
                    var modeCode = root.TryGetProperty("mode", out var modeEl) && modeEl.ValueKind == JsonValueKind.String ? modeEl.GetString() : null;
                    var mode = DenonCatalog.SoundModes.FirstOrDefault(m => string.Equals(m.Code, modeCode, StringComparison.OrdinalIgnoreCase));
                    if (mode is null)
                    {
                        return JsonError(400, "Unknown sound mode.");
                    }

                    await _receiverController.SetSoundModeAsync(mode.Code, cancellationToken);
                    return JsonOk(new { message = $"Sound mode: {mode.DisplayName}" });

                case "/api/scene":
                    var sceneId = root.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
                    var scene = _settingsStore.Current.Receiver.Scenes.FirstOrDefault(s =>
                        string.Equals(s.Id, sceneId, StringComparison.OrdinalIgnoreCase));
                    if (scene is null)
                    {
                        return JsonError(404, "Scene not found.");
                    }
                    await _receiverController.ApplySceneAsync(scene, cancellationToken);
                    return JsonOk(new { message = $"Scene '{scene.Name}' activated." });

                case "/api/station":
                    var alias = root.TryGetProperty("alias", out var aliasEl) ? aliasEl.GetString() : null;
                    var station = _settingsStore.Current.Receiver.Stations.FirstOrDefault(s =>
                        string.Equals(s.Alias, alias, StringComparison.OrdinalIgnoreCase));
                    if (station is null)
                    {
                        return JsonError(404, "Station not found.");
                    }
                    await _receiverController.PlayPresetAsync(station, useLowVolume: false, unmute: true, cancellationToken);
                    return JsonOk(new { message = $"Tuning {station.DisplayName}" });

                case "/api/transport":
                    var action = root.TryGetProperty("action", out var actEl) ? actEl.GetString()?.ToLowerInvariant() : null;
                    switch (action)
                    {
                        case "play":
                            await _receiverController.SetPlayStateAsync("play", cancellationToken);
                            return JsonOk(new { message = "Playing" });
                        case "pause":
                            await _receiverController.SetPlayStateAsync("pause", cancellationToken);
                            return JsonOk(new { message = "Paused" });
                        case "stop":
                            _youtubeQueueService.StopSession();
                            _localJukeboxService.StopSession();
                            await _receiverController.SetPlayStateAsync("stop", cancellationToken);
                            return JsonOk(new { message = "Stopped" });
                        case "next":
                            if (_youtubeQueueService.IsYouTubePlaybackActive)
                            {
                                await _youtubeQueueService.PlayNextAsync(cancellationToken);
                            }
                            else if (_localJukeboxService.IsLocalPlaybackActive)
                            {
                                await _localJukeboxService.PlayNextAsync(cancellationToken);
                            }
                            else
                            {
                                await _receiverController.PlayNextAsync(cancellationToken);
                            }
                            return JsonOk(new { message = "Next track" });
                        case "prev":
                            if (_youtubeQueueService.IsYouTubePlaybackActive)
                            {
                                await _youtubeQueueService.PlayPreviousAsync(cancellationToken);
                            }
                            else if (_localJukeboxService.IsLocalPlaybackActive)
                            {
                                await _localJukeboxService.PlayPreviousAsync(cancellationToken);
                            }
                            else
                            {
                                await _receiverController.PlayPreviousAsync(cancellationToken);
                            }
                            return JsonOk(new { message = "Previous track" });
                        default:
                            return JsonError(400, "Unknown transport action.");
                    }

                case "/api/youtube/play":
                    var playTrack = BuildRemoteTrack(JsonSerializer.Deserialize<YouTubeTrackItem>(body, JsonOptions));
                    if (playTrack is null)
                    {
                        return JsonError(400, "Invalid track payload.");
                    }
                    _localJukeboxService.StopSession();
                    await _youtubeQueueService.PlayNowAsync(playTrack, useLowVolume: false, unmute: true, cancellationToken);
                    _logStore.Info($"Phone Remote cast YouTube track: {playTrack.Title}");
                    return JsonOk(new { message = $"Casting {playTrack.Title}" });

                case "/api/youtube/queue":
                    var queueTrack = BuildRemoteTrack(JsonSerializer.Deserialize<YouTubeTrackItem>(body, JsonOptions));
                    if (queueTrack is null)
                    {
                        return JsonError(400, "Invalid track payload.");
                    }
                    _youtubeQueueService.Enqueue(queueTrack);
                    _logStore.Info($"Phone Remote queued YouTube track: {queueTrack.Title}");
                    return JsonOk(new { message = $"Queued {queueTrack.Title}" });

                case "/api/plugins/action":
                    var pluginId = root.TryGetProperty("pluginId", out var pidEl) ? pidEl.GetString() : null;
                    var pluginActionId = root.TryGetProperty("actionId", out var aidEl) ? aidEl.GetString() : null;
                    if (string.IsNullOrWhiteSpace(pluginId) || string.IsNullOrWhiteSpace(pluginActionId))
                    {
                        return JsonError(400, "Missing 'pluginId' or 'actionId'.");
                    }

                    Dictionary<string, string>? actionParams = null;
                    if (root.TryGetProperty("parameters", out var paramsEl) && paramsEl.ValueKind == JsonValueKind.Object)
                    {
                        actionParams = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        foreach (var prop in paramsEl.EnumerateObject())
                        {
                            actionParams[prop.Name] = prop.Value.ToString();
                        }
                    }

                    var actionResult = await _pluginHost.ExecuteActionAsync(pluginId, pluginActionId, actionParams, cancellationToken);
                    if (!actionResult.Success)
                    {
                        return JsonError(400, actionResult.Message);
                    }

                    return JsonOk(new { message = actionResult.Message });

                case "/api/plugins/toggle":
                    var togglePluginId = root.TryGetProperty("pluginId", out var tpidEl) ? tpidEl.GetString() : null;
                    var enabledVal = root.TryGetProperty("enabled", out var enEl) && enEl.ValueKind is JsonValueKind.True or JsonValueKind.False
                        ? enEl.GetBoolean()
                        : (bool?)null;
                    if (string.IsNullOrWhiteSpace(togglePluginId) || !enabledVal.HasValue)
                    {
                        return JsonError(400, "Missing 'pluginId' or 'enabled'.");
                    }

                    await _pluginHost.SetPluginEnabledAsync(togglePluginId, enabledVal.Value, cancellationToken);
                    return JsonOk(new { message = enabledVal.Value ? $"Enabled {togglePluginId}" : $"Disabled {togglePluginId}" });

                default:
                    return JsonError(404, "Endpoint not found.");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logStore.Warning($"Phone Remote API error ({method} {path}): {ex.Message}");
            return JsonError(500, ex.Message);
        }
    }

    /// <summary>
    /// POST /api/hooks/{name}: publishes "webhook.received" on the event bus (and the control log) and starts the
    /// automations with a matching Webhook trigger. A JSON object body adds its simple fields to the event data
    /// (at most 20, values up to 500 characters); any other body is kept as "text". The reply waits a few seconds
    /// for the runs and says what each automation did, so an iPhone Shortcut can show it.
    /// </summary>
    private async Task<RemoteWebResponse> HandleWebhookAsync(string rawName, string body, CancellationToken ct)
    {
        var name = AutomationTriggers.NormalizeHookName(WebUtility.UrlDecode(rawName).TrimEnd('/'));
        if (name is null)
        {
            return JsonError(400, "Use a hook name of letters, digits, '-' or '_' (at most 64 characters), as in /api/hooks/arrive-home.");
        }

        var data = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { ["hook"] = name };
        ReadWebhookPayload(body, data);

        // A Shortcut tapped several times sends the same call in a burst: each one runs its automations, but only
        // the first in 5 s is written to the event log and the app log.
        var key = name + "|" + string.Join("&", data.OrderBy(static p => p.Key, StringComparer.OrdinalIgnoreCase).Select(static p => $"{p.Key}={p.Value}"));
        var now = DateTimeOffset.Now;
        bool repeat;
        lock (_webhookGate)
        {
            repeat = key == _lastWebhookKey && now - _lastWebhookAt < WebhookRepeatWindow;
            _lastWebhookKey = key;
            _lastWebhookAt = now;
        }

        var published = repeat
            ? new RoomEvent(now, EventTelemetryLog.StreamControl, AutomationTriggers.WebhookDevice, AutomationTriggers.WebhookEventName, AutomationTriggers.WebhookOrigin, data)
            : _telemetry.Record(EventTelemetryLog.StreamControl, AutomationTriggers.WebhookDevice, AutomationTriggers.WebhookEventName, AutomationTriggers.WebhookOrigin, data);
        IReadOnlyList<TriggerOutcome> outcomes = published is null ? [] : _automations.HandleWebhookCall(published);

        var runs = outcomes.Where(static o => o.Run is not null).Select(static o => (Task)o.Run!).ToList();
        if (runs.Count > 0)
        {
            try
            {
                await Task.WhenAll(runs).WaitAsync(WebhookReplyWait, ct);
            }
            catch (TimeoutException)
            {
                // Answer with what is done; the rest is "still running".
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // A failed run is reported per automation below.
            }
        }

        var results = outcomes.Select(DescribeWebhookOutcome).ToList();
        var listening = results.Select(static r => r.Automation).ToList();
        var message = results.Count == 0
            ? $"Received '{name}', but no enabled automation listens to it."
            : string.Join("\n", results.Select(static r => r.Message));

        if (!repeat)
        {
            _logStore.Info($"[Webhook] '{name}' received; {results.Count} enabled automation(s) listen to it.");
        }

        return JsonOk(new { hook = name, automations = listening, results, message });
    }

    private sealed record WebhookResult(string Automation, string Outcome, string Message);

    /// <summary>"45 s", "5 min", "5 min 5 s".</summary>
    private static string WaitText(int seconds) => seconds < 60
        ? $"{seconds} s"
        : seconds % 60 == 0 ? $"{seconds / 60} min" : $"{seconds / 60} min {seconds % 60} s";

    /// <summary>One automation's line in the webhook reply: ran, nothing, skipped, paused, failed or running.</summary>
    private static WebhookResult DescribeWebhookOutcome(TriggerOutcome outcome)
    {
        var name = outcome.Graph.Name;
        switch (outcome.Kind)
        {
            case TriggerOutcomeKind.Skipped:
                var until = outcome.Until is { } at
                    ? $" until {at.ToLocalTime().ToString("HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture)}"
                    : string.Empty;
                return new(name, "skipped", $"{name}: skipped, in its cooldown{until}.");
            case TriggerOutcomeKind.Paused:
                return new(name, "paused", $"{name}: skipped, event automations are paused after too many runs.");
        }

        var run = outcome.Run!;
        if (!run.IsCompleted)
        {
            // Say how long it can take, so a Shortcut that shows "running" for a 5-minute goodnight is not a puzzle.
            // From the trigger that matched this hook: an automation may listen to several.
            var wait = outcome.Trigger is { } trigger ? AutomationGraphRunner.LongestWaitSeconds(outcome.Graph, trigger.Id) : 0;
            return new(name, "running", wait > 0
                ? $"{name}: running; it waits up to {WaitText(wait)} in all, so it finishes within about {WaitText(wait + 5)}. The activity log shows what it did."
                : $"{name}: still running. The activity log shows what it did.");
        }

        if (!run.IsCompletedSuccessfully)
        {
            return new(name, "failed", $"{name}: failed: {run.Exception?.GetBaseException().Message ?? "cancelled"}");
        }

        var result = run.Result;
        var prefix = result.Trigger + " → ";
        var what = result.Summary.StartsWith(prefix, StringComparison.Ordinal) ? result.Summary[prefix.Length..] : result.Summary;
        var kind = !result.Success ? "failed" : AutomationEngineService.RunActed(outcome.Graph, result) ? "ran" : "nothing";
        return new(name, kind, kind == "ran" ? $"{name}: ran {what}" : $"{name}: {what}");
    }

    private static void ReadWebhookPayload(string body, Dictionary<string, object?> data)
    {
        const int maxFields = 20, maxValue = 500;
        if (string.IsNullOrWhiteSpace(body))
        {
            return;
        }

        static string Clip(string s) => s.Length <= maxValue ? s : s[..maxValue];

        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    if (data.Count > maxFields || prop.Name.Equals("hook", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    data[prop.Name] = prop.Value.ValueKind switch
                    {
                        JsonValueKind.String => Clip(prop.Value.GetString() ?? string.Empty),
                        JsonValueKind.True => true,
                        JsonValueKind.False => false,
                        JsonValueKind.Number => prop.Value.TryGetInt64(out var l) ? l : prop.Value.GetDouble(),
                        JsonValueKind.Null => null,
                        _ => Clip(prop.Value.GetRawText()),
                    };
                }

                return;
            }
        }
        catch (JsonException)
        {
            // Not JSON: keep it as text.
        }

        data["text"] = Clip(body.Trim());
    }

    private static string ResolveAccessRole(RemoteAccessSettings cfg, string candidateToken)
    {
        if (!cfg.RequirePairing)
        {
            return "owner";
        }

        if (string.IsNullOrWhiteSpace(candidateToken))
        {
            return "none";
        }

        if (SecureEquals(candidateToken, cfg.OwnerToken))
        {
            return "owner";
        }

        if (SecureEquals(candidateToken, cfg.GuestToken))
        {
            return "guest";
        }

        if (SecureEquals(candidateToken, cfg.WebhookToken))
        {
            return WebhookRole;
        }

        return "none";
    }

    private static bool SecureEquals(string a, string b)
    {
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b))
        {
            return false;
        }

        var ab = Encoding.UTF8.GetBytes(a);
        var bb = Encoding.UTF8.GetBytes(b);
        return ab.Length == bb.Length && CryptographicOperations.FixedTimeEquals(ab, bb);
    }

    private object BuildStatusPayload(string role)
    {
        var snapshot = _stateStore.Snapshot;
        var status = snapshot.Status;
        var settings = _settingsStore.Current.Receiver;
        var ytSnap = _youtubeQueueService.Snapshot;
        var localSnap = _localJukeboxService.Snapshot;

        var isAwake = snapshot.IsConnected && status is { IsPoweredOn: true, IsMainZoneOn: true };
        var isPlaying = snapshot.IsConnected && status is not null && string.Equals(status.PlayState, "play", StringComparison.OrdinalIgnoreCase);

        string connectionState;
        string title;
        string detail;
        string artwork = string.Empty;
        string? stationLogoKey = null;
        string? channelLogo = null;

        if (!snapshot.IsConnected && status is null)
        {
            connectionState = string.IsNullOrWhiteSpace(snapshot.LastError) ? "connecting" : "receiver_unreachable";
            title = connectionState == "connecting" ? "Connecting to Receiver..." : "Receiver Unreachable";
            detail = !string.IsNullOrWhiteSpace(snapshot.LastError)
                ? snapshot.LastError
                : "Waiting for Denon Desktop to reach the receiver";
        }
        else if (!snapshot.IsConnected)
        {
            connectionState = "receiver_unreachable";
            title = "Receiver Unreachable";
            detail = !string.IsNullOrWhiteSpace(snapshot.LastError)
                ? snapshot.LastError
                : "Connection lost — showing last known state";
        }
        else if (!isAwake)
        {
            connectionState = "standby";
            title = "Receiver in Standby";
            detail = "Tap Turn on or pick a Scene to wake";
        }
        else if (status is not null)
        {
            connectionState = "connected";
            var activeStation = !string.IsNullOrWhiteSpace(status.ActiveStationAlias)
                ? settings.Stations.FirstOrDefault(s => string.Equals(s.Alias, status.ActiveStationAlias, StringComparison.OrdinalIgnoreCase))
                : null;
            var activeStationName = activeStation?.DisplayName;
            var stationLogo = _stationLogos?.TryGet(activeStation);
            var resolved = NowPlayingResolver.Resolve(
                status,
                activeStationName: activeStationName,
                plugins: _pluginHost.GetPlugins(),
                activeLocalTrack: localSnap.IsActive ? localSnap.CurrentTrack : null,
                activeYouTubeTrack: ytSnap.IsActive ? ytSnap.CurrentTrack : null,
                activeStationLogoUrl: stationLogo);
            title = resolved.Title;
            detail = resolved.Detail;
            // Only a web picture: a phone cannot load a file on this PC, and the path must not leave the PC. A
            // station's own logo file is sent by GET /api/station-logo instead (the address is the key that says when
            // to fetch it again).
            artwork = IsWebAddress(resolved.ImageUrl) ? resolved.ImageUrl : string.Empty;
            if (artwork.Length == 0 && stationLogo is not null && string.Equals(resolved.ImageUrl, stationLogo, StringComparison.Ordinal))
            {
                stationLogoKey = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(stationLogo)))[..12];
            }

            // Live TV: the channel's logo file on this PC, which the phone loads by name from GET /api/channel-logo.
            if (artwork.Length == 0 && resolved.LiveTv?.LogoFileName is { } logoFile && ChannelLogoFiles.PathOf(ChannelLogoFolder, logoFile) is not null)
            {
                channelLogo = logoFile;
            }
        }
        else
        {
            connectionState = "connecting";
            title = "Connecting...";
            detail = string.Empty;
        }

        return new
        {
            role,
            connectionState,
            lastError = snapshot.LastError,
            isAvrControlAvailable = _receiverController.IsAvrProtocolAvailable,
            receiverName = status?.Player.Name ?? settings.PlayerName,
            isConnected = snapshot.IsConnected,
            isAwake,
            isPlaying,
            isMuted = status?.IsMuted ?? false,
            volume = status?.Volume ?? 0,
            maxVolume = status?.MaxVolume ?? 98,
            inputCode = status?.InputSource ?? string.Empty,
            inputDisplay = DenonCatalog.GetFriendlyInputName(status?.InputSource),
            soundMode = string.IsNullOrWhiteSpace(status?.SoundMode) ? "—" : status.SoundMode,
            soundModeDisplay = string.IsNullOrWhiteSpace(status?.SoundMode) ? string.Empty : DenonCatalog.DescribeSoundMode(status.SoundMode),
            soundModes = role == "owner" ? DenonCatalog.SoundModes.Select(static m => new { code = m.Code, name = m.DisplayName }).ToArray() : [],
            playState = status?.PlayState ?? "Stopped",
            nowPlayingTitle = title,
            nowPlayingDetail = detail,
            artworkUrl = artwork,
            stationLogoKey,
            channelLogo,
            hasTvGuide = role == "owner" && FindGuidePlugin() is not null,
            scenes = settings.Scenes.Select(static s => new { id = s.Id, name = s.Name, badge = s.Badge, accentHex = s.AccentHex }),
            inputs = DenonCatalog.InputSources.Select(opt => new
            {
                code = opt.Code,
                displayName = opt.DisplayName,
                isActive = isAwake && DenonCatalog.InputMatches(status?.InputSource, opt.Code),
            }),
            stations = settings.Stations.Select(st => new
            {
                alias = st.Alias,
                displayName = st.DisplayName,
                isPlaying = isAwake && string.Equals(status?.ActiveStationAlias, st.Alias, StringComparison.OrdinalIgnoreCase),
            }),
            youtubeQueue = ytSnap.Queue.Select((t, idx) => new
            {
                videoId = t.VideoId,
                title = t.Title,
                author = t.Author,
                durationDisplay = t.DurationDisplay,
                isCurrent = ytSnap.IsActive && idx == ytSnap.CurrentIndex,
            }),
            plugins = role == "owner"
                ? _pluginHost.GetPlugins().Select(static p => new
                {
                    id = p.Id,
                    name = p.Name,
                    category = p.Category,
                    accentHex = p.AccentHex,
                    iconGlyph = p.IconGlyph,
                    isEnabled = p.IsEnabled,
                    health = p.Health.ToString(),
                    statusText = p.StatusText,
                    // An action that needs a value (a channel, a room) has no button: a tap could not give it one.
                    actions = p.Actions.Where(static a => !(a.Parameters ?? []).Any(static x => x.Required)).Select(static a => new
                    {
                        actionId = a.ActionId,
                        displayName = a.DisplayName,
                        category = a.Category,
                    }),
                }).ToArray()
                : Array.Empty<object>(),
        };
    }

    /// <summary>The action of a plugin that reads the TV guide (read-only), as the Smart TV plugin declares it.</summary>
    internal const string TvGuideActionId = "tv.whats_on";

    /// <summary>The action that switches the TV to a channel (its number or name in "channel").</summary>
    internal const string TvWatchActionId = "tv.watch_channel";

    /// <summary>At most this many live streams at once; more get 503 and the page asks every few seconds instead.</summary>
    internal const int MaxEventStreams = 16;

    /// <summary>How often a stream checks for a change that raised no event (the YouTube queue, a plugin's status).</summary>
    internal static TimeSpan EventCheckEvery { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>A comment line this often keeps the connection open and finds a phone that went away.</summary>
    internal static TimeSpan EventHeartbeat { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// A stream ends after this long and the browser opens a new one (EventSource does that by itself). A phone that
    /// slept without closing its connection so holds a slot for minutes, not for the whole evening.
    /// </summary>
    internal static TimeSpan EventStreamLifetime { get; set; } = TimeSpan.FromMinutes(5);

    private int _openEventStreams;

    /// <summary>Where GET /api/channel-logo reads logos: the Smart TV plugin's cache (a test folder in tests).</summary>
    internal string ChannelLogoFolder { get; set; } = ChannelLogoFiles.DefaultFolder;

    internal int OpenEventStreams => Volatile.Read(ref _openEventStreams);

    private RemoteWebResponse OpenStatusStream(string role, string token)
    {
        if (role is not ("owner" or "guest"))
        {
            return JsonError(403, "Only a paired phone can follow the live status.");
        }

        if (Interlocked.Increment(ref _openEventStreams) > MaxEventStreams)
        {
            Interlocked.Decrement(ref _openEventStreams);
            return JsonError(503, "Too many live connections. The page asks every few seconds instead.");
        }

        var claimed = 1;
        void Release()
        {
            if (Interlocked.Exchange(ref claimed, 0) == 1)
            {
                Interlocked.Decrement(ref _openEventStreams);
            }
        }

        return new RemoteWebResponse(200, "text/event-stream; charset=utf-8", string.Empty)
        {
            EventStream = async (write, ct) =>
            {
                try
                {
                    await StreamStatusAsync(role, token, write, ct);
                }
                finally
                {
                    Release();
                }
            },
        };
    }

    /// <summary>
    /// Sends the status (the same JSON as GET /api/status) at once and again on each change: at once on a receiver
    /// change, within <see cref="EventCheckEvery"/> for the rest. Ends with a "closed" event when the phone's access
    /// ends (Phone Remote turned off, pairings revoked), so a revoked phone does not keep watching.
    /// </summary>
    internal async Task StreamStatusAsync(string role, string token, Func<string, CancellationToken, Task> write, CancellationToken ct)
    {
        using var wake = new SemaphoreSlim(0, 1);
        void Poke()
        {
            try
            {
                if (wake.CurrentCount == 0)
                {
                    wake.Release();
                }
            }
            catch (Exception ex) when (ex is SemaphoreFullException or ObjectDisposedException)
            {
                // Already woken, or the stream ended.
            }
        }

        void OnState(ReceiverStateSnapshot _) => Poke();
        void OnPlugins() => Poke();
        _stateStore.StateChanged += OnState;
        _pluginHost.PluginsChanged += OnPlugins;
        try
        {
            // retry: how soon the browser opens a new stream after this one ends.
            await write("retry: 2000\n\n", ct);
            var endAt = DateTimeOffset.UtcNow + EventStreamLifetime;
            var lastWrite = DateTimeOffset.UtcNow;
            string? lastJson = null;
            while (!ct.IsCancellationRequested)
            {
                var cfg = _settingsStore.Current.Remote;
                if (!cfg.Enabled || ResolveAccessRole(cfg, token) != role)
                {
                    await write("event: closed\ndata: {}\n\n", ct);
                    return;
                }

                var now = DateTimeOffset.UtcNow;
                if (now >= endAt)
                {
                    return;
                }

                var json = JsonSerializer.Serialize(BuildStatusPayload(role), JsonOptions);
                if (!string.Equals(json, lastJson, StringComparison.Ordinal))
                {
                    await write($"event: status\ndata: {json}\n\n", ct);
                    lastJson = json;
                    lastWrite = now;
                }
                else if (now - lastWrite >= EventHeartbeat)
                {
                    await write(": ping\n\n", ct);
                    lastWrite = now;
                }

                if (await wake.WaitAsync(EventCheckEvery, ct))
                {
                    // A burst (a volume drag) is sent as one event.
                    await Task.Delay(40, ct);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The server stopped or the phone went away.
        }
        finally
        {
            _stateStore.StateChanged -= OnState;
            _pluginHost.PluginsChanged -= OnPlugins;
        }
    }

    /// <summary>The first running plugin that offers the read-only TV guide action, or null.</summary>
    private PluginRecordSnapshot? FindGuidePlugin() =>
        _pluginHost.GetPlugins().FirstOrDefault(static p => p is { IsEnabled: true, IsStarted: true } &&
            p.Actions.Any(static a => string.Equals(a.ActionId, TvGuideActionId, StringComparison.OrdinalIgnoreCase)));

    /// <summary>
    /// GET /api/tv[?day=0–6][&amp;channel=name]: the guide from the TV plugin's read-only action, with the plugin's id and
    /// whether it can switch channels (Watch). "available": false when no plugin offers a guide.
    /// </summary>
    private async Task<RemoteWebResponse> TvGuideAsync(string? query, CancellationToken ct)
    {
        if (FindGuidePlugin() is not { } plugin)
        {
            return JsonOk(new { available = false, message = "No TV guide: turn on the Smart TV plugin and its public TV schedules." });
        }

        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (ExtractQueryParam(query, "day")?.Trim() is { Length: > 0 } day)
        {
            if (!int.TryParse(day, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var offset) || offset > 6)
            {
                return JsonError(400, "'day' is 0–6 (days from today).");
            }

            parameters["day"] = offset.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        if (ExtractQueryParam(query, "channel")?.Trim() is { Length: > 0 } channel)
        {
            if (channel.Length > 64 || channel.Any(char.IsControl))
            {
                return JsonError(400, "'channel' is a channel name of at most 64 characters.");
            }

            parameters["channel"] = channel;
        }

        var canWatch = plugin.Actions.Any(static a => string.Equals(a.ActionId, TvWatchActionId, StringComparison.OrdinalIgnoreCase));
        var result = await _pluginHost.ExecuteActionAsync(plugin.Id, TvGuideActionId, parameters, "phone_remote", ct);
        if (!result.Success)
        {
            return JsonOk(new { available = true, ok = false, pluginId = plugin.Id, canWatch, message = result.Message });
        }

        JsonElement? guide = null;
        if (!string.IsNullOrWhiteSpace(result.DataJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(result.DataJson);
                guide = doc.RootElement.Clone();
            }
            catch (JsonException)
            {
                // A plugin that sent no JSON: the message still tells.
            }
        }

        return JsonOk(new { available = true, ok = guide is not null, pluginId = plugin.Id, canWatch, message = result.Message, guide });
    }

    private static string? ExtractQueryParam(string? query, string key)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return null;
        }

        foreach (var part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=');
            if (eq > 0 && part[..eq].Equals(key, StringComparison.OrdinalIgnoreCase))
            {
                return WebUtility.UrlDecode(part[(eq + 1)..]);
            }
        }

        return null;
    }

    private const int MaxRemoteTrackTextLength = 200;

    /// <summary>
    /// Builds a YouTube track from a phone request. The phone sends the whole track, but only the
    /// video id is used to make the addresses: a phone must not set the watch or thumbnail address,
    /// because Cinema opens the watch address and the app loads the thumbnail. Returns null when the
    /// id is not an 11-character YouTube video id.
    /// </summary>
    internal static YouTubeTrackItem? BuildRemoteTrack(YouTubeTrackItem? sent)
    {
        var videoId = sent?.VideoId?.Trim();
        if (sent is null || videoId is null || !IsYouTubeVideoId(videoId))
        {
            return null;
        }

        var duration = sent.Duration is { } d && d > TimeSpan.Zero && d <= TimeSpan.FromHours(24) ? d : (TimeSpan?)null;
        return new YouTubeTrackItem(
            VideoId: videoId,
            Title: CleanRemoteText(sent.Title, "YouTube track"),
            Author: CleanRemoteText(sent.Author, string.Empty),
            Duration: duration,
            ThumbnailUrl: $"https://i.ytimg.com/vi/{videoId}/hqdefault.jpg",
            WatchUrl: $"https://www.youtube.com/watch?v={videoId}");
    }

    private async Task<string?> ActiveStationLogoDataUriAsync(CancellationToken cancellationToken)
    {
        var status = _stateStore.Snapshot.Status;
        if (_stationLogos is null || status is null || string.IsNullOrWhiteSpace(status.ActiveStationAlias))
        {
            return null;
        }

        var station = _settingsStore.Current.Receiver.Stations
            .FirstOrDefault(s => string.Equals(s.Alias, status.ActiveStationAlias, StringComparison.OrdinalIgnoreCase));
        return await _stationLogos.GetDataUriAsync(_stationLogos.TryGet(station), cancellationToken);
    }

    internal static bool IsWebAddress(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    private static bool IsYouTubeVideoId(string id) =>
        id.Length == 11 && id.All(static c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private static string CleanRemoteText(string? text, string fallback)
    {
        var cleaned = new string((text ?? string.Empty).Where(static c => !char.IsControl(c)).ToArray()).Trim();
        if (cleaned.Length > MaxRemoteTrackTextLength)
        {
            cleaned = cleaned[..MaxRemoteTrackTextLength].TrimEnd();
        }

        return cleaned.Length == 0 ? fallback : cleaned;
    }

    private static RemoteWebResponse JsonOk(object payload) =>
        new(200, "application/json; charset=utf-8", JsonSerializer.Serialize(payload, JsonOptions));

    private static RemoteWebResponse JsonError(int code, string message) =>
        new(code, "application/json; charset=utf-8", JsonSerializer.Serialize(new { error = message }, JsonOptions));
}
