using System.IO;
using System.Net;
using System.Text;
using System.Text.Json;
using Denon.App.Core.Models;
using Denon.App.Core.Services;
using Denon.App.Core.Plugins;

namespace Denon.App.Desktop.Services;

/// <summary>
/// The JSON API of the automation node editor (docs/automation-graphs.md, "Editor API"), served by
/// <see cref="InsightsServer"/> on 127.0.0.1 behind its key cookie. Requests that change something also need the
/// header <c>X-Denon-Request: 1</c>: a page on another site cannot send a custom header to this server without a
/// CORS preflight, which it never answers, and the key cookie is SameSite=Strict anyway.
/// </summary>
public sealed class AutomationEditorApi
{
    private const int MaxBodyBytes = 512 * 1024;

    private static readonly JsonSerializerOptions ReadOptions = new(JsonSerializerDefaults.Web);

    private readonly AppSettingsStore _settingsStore;
    private readonly AutomationEngineService _engine;
    private readonly PluginHostService _pluginHost;
    private readonly LocalAudioRelayServer _relay;
    private readonly ReceiverStateStore _stateStore;
    private readonly PlaceSearchService? _places;

    public AutomationEditorApi(
        AppSettingsStore settingsStore,
        AutomationEngineService engine,
        PluginHostService pluginHost,
        LocalAudioRelayServer relay,
        ReceiverStateStore stateStore,
        PlaceSearchService? places = null)
    {
        _settingsStore = settingsStore;
        _places = places;
        _stateStore = stateStore;
        _engine = engine;
        _pluginHost = pluginHost;
        _relay = relay;
    }

    /// <summary>True for paths this API answers.</summary>
    public static bool Owns(string path) =>
        path == "/api/automations" || path.StartsWith("/api/automations/", StringComparison.Ordinal);

    /// <summary>Handles one request and returns the status and the JSON value to send.</summary>
    public async Task<(int Status, object Body)> HandleAsync(HttpListenerRequest request, string path, CancellationToken ct)
    {
        var method = request.HttpMethod;
        var rest = path == "/api/automations" ? string.Empty : path["/api/automations/".Length..];

        if (method != "GET")
        {
            if (request.Headers["X-Denon-Request"] != "1")
            {
                return (403, new { error = "Send the header X-Denon-Request: 1 with requests that change something." });
            }

            // Browsers (WebView2 too) send Origin on PUT, POST and DELETE: only this server's own pages may change
            // automations, and a request without an Origin is refused.
            var origin = request.Headers["Origin"];
            if (string.IsNullOrEmpty(origin) ||
                !string.Equals(origin.TrimEnd('/'), $"{request.Url!.Scheme}://{request.Url.Authority}", StringComparison.OrdinalIgnoreCase))
            {
                return (403, new { error = "Changes are only accepted from the automation editor page." });
            }
        }

        try
        {
            return await RouteAsync(request, method, rest, ct);
        }
        catch (InvalidDataException ex)
        {
            return (413, new { error = ex.Message });
        }
    }

    private async Task<(int Status, object Body)> RouteAsync(HttpListenerRequest request, string method, string rest, CancellationToken ct)
    {
        switch (method, rest)
        {
            case ("GET", ""):
                return (200, new
                {
                    graphs = _settingsStore.Current.AutomationGraphs,
                    runs = _engine.GetLastRuns(),
                    paused = _engine.EventTriggersPaused,
                });

            case ("GET", "catalog"):
                return (200, BuildCatalog());

            case ("PUT", "location"):
                return await SetLocationAsync(await ReadBodyAsync(request, ct), ct);

            case ("GET", "location/search"):
                return await SearchPlacesAsync(request.QueryString["q"], ct);

            case ("GET", "events"):
            {
                var limit = Math.Clamp(int.TryParse(request.QueryString["limit"], out var l) ? l : 30, 1, 200);
                var events = _engine.GetRecentEvents(limit).Select(static e => new
                {
                    ts = e.Timestamp,
                    stream = e.Stream,
                    device = e.Device,
                    @event = e.Event,
                    origin = e.Origin,
                    data = e.Data,
                });
                return (200, new { events });
            }
        }

        var slash = rest.IndexOf('/');
        var id = Uri.UnescapeDataString(slash < 0 ? rest : rest[..slash]);
        var action = slash < 0 ? string.Empty : rest[(slash + 1)..];
        if (id.Length == 0)
        {
            return (404, new { error = "Not found" });
        }

        switch (method, action)
        {
            case ("PUT", ""):
                return await SaveAsync(id, await ReadBodyAsync(request, ct), ct);

            case ("DELETE", ""):
            {
                if (_settingsStore.Current.AutomationGraphs.All(g => g.Id != id))
                {
                    return (404, new { error = $"No automation '{id}'." });
                }

                // Inside the store's lock, against the latest settings: an overlapping save is not undone.
                await _settingsStore.UpdateAsync(s => s.AutomationGraphs.RemoveAll(g => g.Id == id), ct);
                return (200, new { deleted = id });
            }

            case ("POST", "test"):
                return await TestAsync(id, await ReadBodyAsync(request, ct), ct);

            case ("POST", "enabled"):
                return await SetEnabledAsync(id, await ReadBodyAsync(request, ct), ct);

            default:
                return (404, new { error = "Not found" });
        }
    }

    private async Task<(int, object)> SaveAsync(string id, string body, CancellationToken ct)
    {
        AutomationGraph? graph;
        try
        {
            graph = JsonSerializer.Deserialize<AutomationGraph>(body, ReadOptions);
        }
        catch (JsonException ex)
        {
            return (400, new { error = $"Not a valid automation: {ex.Message}", problems = Array.Empty<object>() });
        }

        if (graph is null)
        {
            return (400, new { error = "The body is empty.", problems = Array.Empty<object>() });
        }

        graph.Id = id;
        var problems = AutomationGraphValidator.Validate(graph, AutomationValidationContext.For(_settingsStore.Current, _pluginHost));
        if (problems.Count > 0)
        {
            return (400, new { error = "The automation was not saved.", problems });
        }

        // Inside the store's lock, against the latest settings: two overlapping saves (two graphs, or a switch in
        // the app) both keep their change.
        await _settingsStore.UpdateAsync(s => AutomationGraph.Upsert(s.AutomationGraphs, graph), ct);
        return (200, new { graph });
    }

    /// <summary>
    /// The on/off switch: changes only <c>enabled</c> of the saved graph, inside the store's lock, so it never
    /// resends (and so undoes) nodes that a Save just stored.
    /// </summary>
    private async Task<(int, object)> SetEnabledAsync(string id, string body, CancellationToken ct)
    {
        bool enabled;
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body);
            if (!doc.RootElement.TryGetProperty("enabled", out var value) || value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                return (400, new { error = "Send { \"enabled\": true } or { \"enabled\": false }." });
            }

            enabled = value.GetBoolean();
        }
        catch (JsonException ex)
        {
            return (400, new { error = $"Not valid JSON: {ex.Message}" });
        }

        AutomationGraph? updated = null;
        await _settingsStore.UpdateAsync(s =>
        {
            if (s.AutomationGraphs.FirstOrDefault(g => g.Id == id) is { } graph)
            {
                graph.Enabled = enabled;
                updated = graph.Clone();
            }
        }, ct);

        return updated is null ? (404, new { error = $"No automation '{id}'. Save it first." }) : (200, new { graph = updated });
    }

    /// <summary>
    /// Dry run or Run now. The body may carry the editor's unsaved <c>graph</c>; otherwise the saved one runs.
    /// </summary>
    private async Task<(int, object)> TestAsync(string id, string body, CancellationToken ct)
    {
        TestRequest request;
        try
        {
            request = string.IsNullOrWhiteSpace(body) ? new TestRequest() : JsonSerializer.Deserialize<TestRequest>(body, ReadOptions) ?? new TestRequest();
        }
        catch (JsonException ex)
        {
            return (400, new { error = $"Not a valid test request: {ex.Message}" });
        }

        var graph = request.Graph ?? _settingsStore.Current.AutomationGraphs.FirstOrDefault(g => g.Id == id)?.Clone();
        if (graph is null)
        {
            return (404, new { error = $"No automation '{id}'. Save it first." });
        }

        graph.Id = id;
        var problems = AutomationGraphValidator.Validate(graph, AutomationValidationContext.For(_settingsStore.Current, _pluginHost));
        if (problems.Count > 0)
        {
            return (400, new { error = "Fix the automation before you run it.", problems });
        }

        var data = request.Data?.ToDictionary(static kv => kv.Key, static kv => (object?)kv.Value);
        var run = await _engine.RunGraphNowAsync(graph, request.TriggerNodeId, data, request.DryRun, ct);
        return (200, run);
    }

    private object BuildCatalog()
    {
        var settings = _settingsStore.Current;
        var baseUrl = _relay.CurrentStatus.EndpointBaseUrl;
        return new
        {
            nodeTypes = AutomationNodeTypes.All,
            scenes = settings.Receiver.Scenes.Select(static s => new { id = s.Id, name = s.Name }),
            pluginActions = _pluginHost.GetPlugins()
                .Where(static p => p.IsEnabled)
                .SelectMany(static p => p.Actions.Select(a => new
                {
                    pluginId = p.Id,
                    pluginName = p.Name,
                    actionId = a.ActionId,
                    name = a.DisplayName,
                    parameters = (a.Parameters ?? []).Select(static x => new { name = x.Name, type = x.Type, description = x.Description, required = x.Required }),
                })),
            eventNames = AutomationNodeTypes.KnownEventNames,
            inputs = DenonCatalog.InputSources.Select(static i => new { code = i.Code, name = i.DisplayName }),
            soundModes = DenonCatalog.SoundModes.Select(static m => m.Code),
            zone2Sources = DenonCatalog.Zone2Sources.Select(static i => new { code = i.Code, name = i.DisplayName }),
            // The other HEOS players this receiver can group with (by name, as the node stores them).
            heosPlayers = (_stateStore.Snapshot.HeosGroups?.Players ?? [])
                .Where(p => p.PlayerId != _stateStore.Snapshot.Status?.Player.PlayerId)
                .Select(static p => p.Name),
            webhookBaseUrl = string.IsNullOrWhiteSpace(baseUrl) ? string.Empty : baseUrl.TrimEnd('/') + "/api/hooks/",
            maxSafeVolume = settings.Mcp.MaxSafeVolume,
            // The Plugin state check: each plugin with its health and the details it reports now.
            plugins = _pluginHost.GetPlugins().Select(static p => new
            {
                id = p.Id,
                name = p.Name,
                running = p.IsEnabled && p.IsStarted,
                health = p.Health.ToString().ToLowerInvariant(),
                status = p.StatusText,
                details = p.StatusDetails,
            }),
            location = DescribeLocation(settings.Location),
        };
    }

    /// <summary>The location and today's sun times (local "HH:mm"), or nulls when no location is set.</summary>
    private static object DescribeLocation(LocationSettings location)
    {
        if (!location.IsSet)
        {
            return new { latitude = (double?)null, longitude = (double?)null, name = (string?)null, sunrise = (string?)null, sunset = (string?)null };
        }

        var (rise, set) = SunTimes.For(DateOnly.FromDateTime(DateTime.Now), location.Latitude!.Value, location.Longitude!.Value);
        return new
        {
            latitude = location.Latitude,
            longitude = location.Longitude,
            name = location.Name,
            sunrise = rise?.ToLocalTime().ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture),
            sunset = set?.ToLocalTime().ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture),
        };
    }

    /// <summary>
    /// PUT /api/automations/location { latitude, longitude, name? }: both numbers in range, or both null to clear it.
    /// The optional name is the place they came from (kept with them, at most 100 characters). Answers with the
    /// location and today's sun times.
    /// </summary>
    private async Task<(int, object)> SetLocationAsync(string body, CancellationToken ct)
    {
        double? latitude, longitude;
        string? name;
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body);
            latitude = ReadNumber(doc.RootElement, "latitude");
            longitude = ReadNumber(doc.RootElement, "longitude");
            name = doc.RootElement.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString()?.Trim() : null;
        }
        catch (Exception ex) when (ex is JsonException or FormatException)
        {
            return (400, new { error = $"Send {{ \"latitude\": 55.68, \"longitude\": 12.57 }}: {ex.Message}" });
        }

        if ((latitude is null) != (longitude is null) || (latitude is not null && !SunTimes.IsValidLocation(latitude, longitude)))
        {
            return (400, new { error = "Give both: latitude from -90 to 90 and longitude from -180 to 180 (or neither, to clear it)." });
        }

        if (name is { Length: > PlaceSearchService.MaxQueryLength })
        {
            name = name[..PlaceSearchService.MaxQueryLength];
        }

        var place = latitude is null || string.IsNullOrEmpty(name) ? null : name;
        await _settingsStore.UpdateAsync(s => s.Location = new LocationSettings { Latitude = latitude, Longitude = longitude, Name = place }, ct);
        return (200, new { location = DescribeLocation(_settingsStore.Current.Location) });

        static double? ReadNumber(JsonElement root, string name) =>
            !root.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null
                ? null
                : value.ValueKind == JsonValueKind.Number
                    ? value.GetDouble()
                    : throw new FormatException($"{name} must be a number.");
    }

    /// <summary>
    /// GET /api/automations/location/search?q=Copenhagen, Denmark: up to five places with their degrees, from the
    /// Open-Meteo place search (only the typed name leaves this PC). Answers { places: [{ label, latitude, longitude }] }.
    /// </summary>
    private async Task<(int, object)> SearchPlacesAsync(string? query, CancellationToken ct)
    {
        if (PlaceSearchService.SplitQuery(query).Name.Length == 0)
        {
            return (400, new { error = "Type a town or city, like Copenhagen, Denmark." });
        }

        if (_places is null)
        {
            return (503, new { error = "The place search is not available." });
        }

        try
        {
            var places = await _places.SearchAsync(query!, ct);
            return (200, new { places = places.Select(static p => new { label = p.Label, latitude = p.Latitude, longitude = p.Longitude }) });
        }
        catch (Exception ex) when ((ex is System.Net.Http.HttpRequestException || ex is TaskCanceledException) && !ct.IsCancellationRequested)
        {
            return (502, new { error = $"The place search did not answer ({ex.Message}). Check the internet connection, or type the numbers." });
        }
    }

    private static async Task<string> ReadBodyAsync(HttpListenerRequest request, CancellationToken ct)
    {
        if (!request.HasEntityBody)
        {
            return string.Empty;
        }

        if (request.ContentLength64 > MaxBodyBytes)
        {
            throw new InvalidDataException("The request body is too large.");
        }

        // Count bytes, not characters: a chunked body has no Content-Length, and in UTF-8 one character can be
        // up to four bytes.
        var buffer = new byte[MaxBodyBytes + 1];
        var read = 0;
        int n;
        while (read < buffer.Length && (n = await request.InputStream.ReadAsync(buffer.AsMemory(read), ct)) > 0)
        {
            read += n;
        }

        if (read > MaxBodyBytes)
        {
            throw new InvalidDataException("The request body is too large.");
        }

        var body = buffer.AsSpan(0, read);
        return Encoding.UTF8.GetString(body.StartsWith(Encoding.UTF8.Preamble) ? body[Encoding.UTF8.Preamble.Length..] : body);
    }

    private sealed class TestRequest
    {
        public bool DryRun { get; set; } = true;

        public string? TriggerNodeId { get; set; }

        public Dictionary<string, JsonElement>? Data { get; set; }

        public AutomationGraph? Graph { get; set; }
    }
}
