using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Denon.App.Core.Heos;
using Denon.App.Core.Plugins;
using Denon.App.Core.Services;
using Denon.App.PluginSdk;
using Denon.Plugin.SmartTv;
using Xunit;

namespace Denon.App.Core.Tests;

/// <summary>
/// The phone remote as an iPhone web app: its manifest and icons, the live status stream, the TV guide and Watch,
/// sound modes, and that a guest still only queues YouTube tracks.
/// </summary>
public sealed class PhoneRemotePwaTests : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "denon-pwa-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly List<IAsyncDisposable> _async = [];
    private readonly List<IDisposable> _sync = [];

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_dir);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        foreach (var d in _sync)
        {
            d.Dispose();
        }

        foreach (var d in _async)
        {
            await d.DisposeAsync();
        }

        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    // ---------- Manifest, icons, page ----------

    [Fact]
    public void The_manifest_is_standalone_and_keeps_the_pairing_address()
    {
        Assert.True(RemoteWebUi.TryGetAsset("/manifest.webmanifest", out var type, out var bytes));
        Assert.StartsWith("application/manifest+json", type);
        using var doc = JsonDocument.Parse(bytes);
        var root = doc.RootElement;
        Assert.Equal("standalone", root.GetProperty("display").GetString());
        // No start address: the home-screen icon opens the address it was added from, which holds ?pair=.
        Assert.False(root.TryGetProperty("start_url", out _));

        foreach (var icon in root.GetProperty("icons").EnumerateArray())
        {
            var src = icon.GetProperty("src").GetString()!;
            var size = int.Parse(icon.GetProperty("sizes").GetString()!.Split('x')[0]);
            Assert.True(RemoteWebUi.TryGetAsset(src, out var iconType, out var png), src);
            Assert.Equal("image/png", iconType);
            Assert.Equal(size, PngWidth(png));
        }
    }

    [Theory]
    [InlineData("/icons/icon-180.png", 180)]
    [InlineData("/apple-touch-icon.png", 180)]
    [InlineData("/apple-touch-icon-precomposed.png", 180)]
    [InlineData("/icons/icon-512.png", 512)]
    public void The_home_screen_icons_are_pngs_of_their_size(string path, int size)
    {
        Assert.True(RemoteWebUi.IsRemotePath(path));
        Assert.True(RemoteWebUi.TryGetAsset(path, out _, out var png));
        Assert.Equal(size, PngWidth(png));
    }

    [Fact]
    public void Only_the_page_its_files_and_the_api_are_phone_remote_paths()
    {
        Assert.True(RemoteWebUi.IsRemotePath("/"));
        Assert.True(RemoteWebUi.IsRemotePath("/api/events"));
        Assert.False(RemoteWebUi.IsRemotePath("/icons/../settings.json"));
        Assert.False(RemoteWebUi.IsRemotePath("/local/abc.flac"));
        Assert.False(RemoteWebUi.TryGetAsset("/index.html", out _, out _));
    }

    [Fact]
    public void The_page_is_an_ios_web_app_that_follows_the_status_live()
    {
        var html = RemoteWebUi.PageHtml;
        Assert.Contains("<link rel=\"manifest\" href=\"/manifest.webmanifest\" />", html);
        Assert.Contains("<link rel=\"apple-touch-icon\" href=\"/icons/icon-180.png\" />", html);
        Assert.Contains("viewport-fit=cover", html);
        Assert.Contains("env(safe-area-inset-bottom)", html);
        Assert.Contains("name=\"apple-mobile-web-app-capable\" content=\"yes\"", html);
        Assert.Contains("prefers-color-scheme: light", html);
        Assert.Contains("font: -apple-system-body", html); // Dynamic Type
        Assert.Contains("new EventSource('/api/events'", html);
        Assert.Contains("visibilitychange", html);
        // Holding + sends steps while held (a throttle keeps a planned send), not one jump after the release.
        Assert.Contains("if (volTimer) return;", html);
        Assert.DoesNotContain("clearTimeout(volTimer); volTimer = setTimeout(flushVolume", html);
        // A guide answer is filed under the day it was asked for.
        Assert.Contains("const day = guideDay;", html);
        Assert.Contains("if (!j || day !== guideDay) return;", html);
        // The open guide reloads by itself (each minute, when an on-now program ends, back from the background) and on a
        // pull down at the top of the TV tab.
        Assert.Contains("(age > 10000 && onNowEnded())", html);
        Assert.Contains("document.addEventListener('visibilitychange', guideBack);", html);
        Assert.Contains("<div id=\"ptr\" class=\"ptr\" aria-hidden=\"true\">", html);
        Assert.Contains("window.addEventListener('touchmove', e => {", html);
        // A channel's day fills only the sheet it was asked for.
        Assert.Contains("const gen = sheetGen;", html);
        Assert.Contains("if (!j || gen !== sheetGen) return;", html);
        // No inline handlers: every value rides in data-* attributes.
        Assert.DoesNotContain("onclick=", html);
        Assert.DoesNotContain("oninput=", html);
        Assert.DoesNotContain("onkeydown=", html);
    }

    // ---------- TV guide ----------

    [Fact]
    public async Task The_tv_guide_is_for_the_owner_and_passes_the_plugins_guide_through()
    {
        var guidePlugin = new FakeGuidePlugin();
        var h = await CreateAsync(guidePlugin);

        var guest = await h.Handler.HandleAsync("GET", "/api/tv", null, string.Empty, h.Guest, CancellationToken.None);
        Assert.Equal(403, guest.StatusCode);

        var owner = await h.Handler.HandleAsync("GET", "/api/tv", "day=1", string.Empty, h.Owner, CancellationToken.None);
        Assert.Equal(200, owner.StatusCode);
        using var doc = JsonDocument.Parse(owner.Body);
        var root = doc.RootElement;
        Assert.True(root.GetProperty("available").GetBoolean());
        Assert.True(root.GetProperty("ok").GetBoolean());
        Assert.True(root.GetProperty("canWatch").GetBoolean());
        Assert.Equal("fake-tv", root.GetProperty("pluginId").GetString());
        Assert.Equal("Rain", root.GetProperty("guide").GetProperty("onNow")[0].GetProperty("program").GetProperty("title").GetString());
        Assert.Equal("1", guidePlugin.LastParameters!["day"]);

        Assert.Equal(400, (await h.Handler.HandleAsync("GET", "/api/tv", "day=9", string.Empty, h.Owner, CancellationToken.None)).StatusCode);
        Assert.Equal(400, (await h.Handler.HandleAsync("GET", "/api/tv", "day=-1", string.Empty, h.Owner, CancellationToken.None)).StatusCode);
        Assert.Equal(400, (await h.Handler.HandleAsync("GET", "/api/tv", "channel=" + new string('x', 65), string.Empty, h.Owner, CancellationToken.None)).StatusCode);

        var channel = await h.Handler.HandleAsync("GET", "/api/tv", "channel=DR%201", string.Empty, h.Owner, CancellationToken.None);
        Assert.Equal(200, channel.StatusCode);
        Assert.Equal("DR 1", guidePlugin.LastParameters!["channel"]);
    }

    [Fact]
    public async Task Without_a_guide_plugin_the_tv_tab_stays_hidden()
    {
        var h = await CreateAsync();

        var tv = await h.Handler.HandleAsync("GET", "/api/tv", null, string.Empty, h.Owner, CancellationToken.None);
        using var doc = JsonDocument.Parse(tv.Body);
        Assert.False(doc.RootElement.GetProperty("available").GetBoolean());

        using var status = JsonDocument.Parse((await h.Handler.HandleAsync("GET", "/api/status", null, string.Empty, h.Owner, CancellationToken.None)).Body);
        Assert.False(status.RootElement.GetProperty("hasTvGuide").GetBoolean());
    }

    [Fact]
    public async Task The_status_offers_the_guide_to_the_owner_only_and_hides_actions_that_need_a_value()
    {
        var h = await CreateAsync(new FakeGuidePlugin());

        using var owner = JsonDocument.Parse((await h.Handler.HandleAsync("GET", "/api/status", null, string.Empty, h.Owner, CancellationToken.None)).Body);
        Assert.True(owner.RootElement.GetProperty("hasTvGuide").GetBoolean());
        var actions = owner.RootElement.GetProperty("plugins")[0].GetProperty("actions").EnumerateArray().Select(a => a.GetProperty("actionId").GetString()).ToList();
        Assert.Contains("tv.whats_on", actions);
        Assert.DoesNotContain("tv.watch_channel", actions); // needs a channel: no plain button
        Assert.NotEmpty(owner.RootElement.GetProperty("soundModes").EnumerateArray());
        Assert.False(owner.RootElement.TryGetProperty("lastUpdatedUtc", out _));

        using var guest = JsonDocument.Parse((await h.Handler.HandleAsync("GET", "/api/status", null, string.Empty, h.Guest, CancellationToken.None)).Body);
        Assert.False(guest.RootElement.GetProperty("hasTvGuide").GetBoolean());
        Assert.Empty(guest.RootElement.GetProperty("plugins").EnumerateArray());
        Assert.Empty(guest.RootElement.GetProperty("soundModes").EnumerateArray());
    }

    [Fact]
    public async Task Watch_goes_through_the_plugin_action_with_the_channel_and_is_owner_only()
    {
        var guidePlugin = new FakeGuidePlugin();
        var h = await CreateAsync(guidePlugin);
        var body = """{"pluginId":"fake-tv","actionId":"tv.watch_channel","parameters":{"channel":"3"}}""";

        var guest = await h.Handler.HandleAsync("POST", "/api/plugins/action", null, body, h.Guest, CancellationToken.None);
        Assert.Equal(403, guest.StatusCode);
        Assert.Null(guidePlugin.Watched);

        var owner = await h.Handler.HandleAsync("POST", "/api/plugins/action", null, body, h.Owner, CancellationToken.None);
        Assert.Equal(200, owner.StatusCode);
        Assert.Equal("3", guidePlugin.Watched);
    }

    [Fact]
    public async Task A_sound_mode_must_be_one_the_receiver_knows_and_is_owner_only()
    {
        var h = await CreateAsync();

        var unknown = await h.Handler.HandleAsync("POST", "/api/soundmode", null, """{"mode":"PARTY"}""", h.Owner, CancellationToken.None);
        Assert.Equal(400, unknown.StatusCode);

        var guest = await h.Handler.HandleAsync("POST", "/api/soundmode", null, """{"mode":"STEREO"}""", h.Guest, CancellationToken.None);
        Assert.Equal(403, guest.StatusCode);
    }

    // ---------- Channel logos ----------

    [Fact]
    public async Task A_channel_logo_is_served_by_file_name_from_the_logo_folder_only()
    {
        var h = await CreateAsync();
        var logos = Path.Combine(_dir, "channel-logos");
        Directory.CreateDirectory(logos);
        Assert.True(RemoteWebUi.TryGetAsset("/icons/icon-180.png", out _, out var png));
        await File.WriteAllBytesAsync(Path.Combine(logos, "dr1-dk.png"), png);
        await File.WriteAllTextAsync(Path.Combine(_dir, "secret.png"), "not for the phone");
        await File.WriteAllTextAsync(Path.Combine(logos, "index.json"), "{}");
        h.Handler.ChannelLogoFolder = logos;

        var owner = await h.Handler.HandleAsync("GET", "/api/channel-logo", "name=dr1-dk.png", string.Empty, h.Owner, CancellationToken.None);
        Assert.Equal(200, owner.StatusCode);
        Assert.Equal("image/png", owner.ContentType);
        Assert.Equal(png, owner.BinaryBody);
        Assert.Equal("private, max-age=86400", owner.CacheControl);

        // A guest sees the logo too; an <img> sends the code in its address.
        var guest = await h.Handler.HandleAsync("GET", "/api/channel-logo", "name=dr1-dk.png&pair=" + Uri.EscapeDataString(h.Guest), string.Empty, null, CancellationToken.None);
        Assert.Equal(200, guest.StatusCode);

        Assert.Equal(401, (await h.Handler.HandleAsync("GET", "/api/channel-logo", "name=dr1-dk.png", string.Empty, null, CancellationToken.None)).StatusCode);
        Assert.Equal(403, (await h.Handler.HandleAsync("GET", "/api/channel-logo", "name=dr1-dk.png", string.Empty, h.Webhook, CancellationToken.None)).StatusCode);

        foreach (var name in new[] { "..%2Fsecret.png", "..%5Csecret.png", Uri.EscapeDataString(Path.Combine(_dir, "secret.png")), "index.json", "DR1-DK.png", "missing.png", "" })
        {
            var refused = await h.Handler.HandleAsync("GET", "/api/channel-logo", "name=" + name, string.Empty, h.Owner, CancellationToken.None);
            Assert.True(refused.StatusCode == 404, name);
            Assert.Null(refused.BinaryBody);
        }
    }

    [Fact]
    public void The_page_shows_channel_logos_on_a_light_plate()
    {
        var html = RemoteWebUi.PageHtml;
        Assert.Contains("if (s.channelLogo) {", html);
        Assert.Contains("setArt(url, true)", html);
        Assert.Contains(".art-wrap.plate { background: #eef1f5;", html);
        Assert.Contains("chBadge(n.number, n.channel, n.logo)", html);
        Assert.Contains("'/api/channel-logo?name=' + encodeURIComponent(file)", html);
    }

    [Fact]
    public void Channel_logo_names_are_plain_file_names()
    {
        var dir = Path.Combine(_dir, "logos");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "tv2-dk.png"), "x");

        Assert.Equal(Path.Combine(dir, "tv2-dk.png"), ChannelLogoFiles.PathOf(dir, "tv2-dk.png"));
        Assert.Null(ChannelLogoFiles.PathOf(dir, "../tv2-dk.png"));
        Assert.Null(ChannelLogoFiles.PathOf(dir, "sub/tv2-dk.png"));
        Assert.Null(ChannelLogoFiles.PathOf(dir, "tv2-dk.exe"));
        Assert.Null(ChannelLogoFiles.PathOf(dir, null));
        Assert.Equal("image/jpeg", ChannelLogoFiles.ContentType("a.JPG"));
        Assert.Equal("image/png", ChannelLogoFiles.ContentType("a.png"));
    }

    // ---------- Live status stream ----------

    [Fact]
    public async Task The_stream_needs_a_phone_pairing()
    {
        var h = await CreateAsync();

        Assert.Equal(401, (await h.Handler.HandleAsync("GET", "/api/events", null, string.Empty, null, CancellationToken.None)).StatusCode);
        Assert.Equal(401, (await h.Handler.HandleAsync("GET", "/api/events", "pair=own_wrong", string.Empty, null, CancellationToken.None)).StatusCode);
        Assert.Equal(403, (await h.Handler.HandleAsync("GET", "/api/events", null, string.Empty, h.Webhook, CancellationToken.None)).StatusCode);

        // EventSource cannot send a header: the code in the address is enough.
        var byAddress = await h.Handler.HandleAsync("GET", "/api/events", "pair=" + Uri.EscapeDataString(h.Guest), string.Empty, null, CancellationToken.None);
        Assert.Equal(200, byAddress.StatusCode);
        Assert.NotNull(byAddress.EventStream);
        Assert.Equal(1, h.Handler.OpenEventStreams);
    }

    [Fact]
    public async Task The_stream_sends_the_status_and_closes_when_the_pairing_is_revoked()
    {
        var h = await CreateAsync();
        var resp = await h.Handler.HandleAsync("GET", "/api/events", null, string.Empty, h.Owner, CancellationToken.None);
        var stream = Assert.IsType<RemoteEventStream>(resp.EventStream);

        var blocks = new List<string>();
        var gotStatus = new TaskCompletionSource();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var run = stream((text, _) =>
        {
            lock (blocks)
            {
                blocks.Add(text);
            }

            if (text.StartsWith("event: status", StringComparison.Ordinal))
            {
                gotStatus.TrySetResult();
            }

            return Task.CompletedTask;
        }, cts.Token);

        await gotStatus.Task.WaitAsync(cts.Token);
        string first;
        lock (blocks)
        {
            Assert.Equal("retry: 2000\n\n", blocks[0]);
            first = blocks.First(b => b.StartsWith("event: status", StringComparison.Ordinal));
        }

        using (var doc = JsonDocument.Parse(first["event: status\ndata: ".Length..].TrimEnd('\n')))
        {
            Assert.Equal("owner", doc.RootElement.GetProperty("role").GetString());
        }

        // "Revoke all pairings" in the app: the open stream ends with "closed", and its slot is free again.
        await h.Settings.UpdateAsync(s => s.Remote.OwnerToken = Models.RemoteAccessSettings.GeneratePairingToken());
        await run.WaitAsync(cts.Token);
        lock (blocks)
        {
            Assert.Equal("event: closed\ndata: {}\n\n", blocks[^1]);
            Assert.Single(blocks, b => b.StartsWith("event: status", StringComparison.Ordinal)); // nothing changed: one status
        }

        Assert.Equal(0, h.Handler.OpenEventStreams);
    }

    [Fact]
    public async Task Too_many_streams_get_503_and_a_slot_frees_when_one_ends()
    {
        var h = await CreateAsync();
        var open = new List<RemoteWebResponse>();
        for (var i = 0; i < RemoteWebApiHandler.MaxEventStreams; i++)
        {
            open.Add(await h.Handler.HandleAsync("GET", "/api/events", null, string.Empty, h.Owner, CancellationToken.None));
        }

        Assert.All(open, r => Assert.Equal(200, r.StatusCode));
        Assert.Equal(503, (await h.Handler.HandleAsync("GET", "/api/events", null, string.Empty, h.Owner, CancellationToken.None)).StatusCode);

        // A phone that went away: its stream ends (cancelled) and gives back its slot.
        using var gone = new CancellationTokenSource();
        await gone.CancelAsync();
        await open[0].EventStream!((_, _) => Task.CompletedTask, gone.Token);
        Assert.Equal(RemoteWebApiHandler.MaxEventStreams - 1, h.Handler.OpenEventStreams);
        Assert.Equal(200, (await h.Handler.HandleAsync("GET", "/api/events", null, string.Empty, h.Owner, CancellationToken.None)).StatusCode);
    }

    [Fact]
    public async Task A_phone_gone_before_the_headers_gives_back_its_stream_slot()
    {
        var h = await CreateAsync();
        var resp = await h.Handler.HandleAsync("GET", "/api/events", null, string.Empty, h.Owner, CancellationToken.None);
        Assert.Equal(1, h.Handler.OpenEventStreams);

        await LocalAudioRelayServer.WriteEventStreamAsync(new BrokenStream(), resp.EventStream!, CancellationToken.None);

        Assert.Equal(0, h.Handler.OpenEventStreams);
    }

    [Fact]
    public void The_page_clears_a_station_logo_when_nothing_plays()
    {
        var html = RemoteWebUi.PageHtml;
        Assert.Contains("if ($('artImg').hasAttribute('src') || !$('artImg').classList.contains('hidden')) setArt(null);", html);
        Assert.DoesNotContain("if (artKey !== null) { artKey = null; setArt(null); }", html);
    }

    /// <summary>A connection the phone already closed: every write fails.</summary>
    private sealed class BrokenStream : MemoryStream
    {
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromException(new IOException("The phone closed the connection."));

        public override Task FlushAsync(CancellationToken cancellationToken) =>
            Task.FromException(new IOException("The phone closed the connection."));
    }

    [Fact]
    public async Task The_server_serves_the_icons_with_a_cache_and_streams_events()
    {
        var h = await CreateAsync(startServer: true);
        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{h.Relay.BoundPort}"), Timeout = TimeSpan.FromSeconds(15) };

        using var icon = await http.GetAsync("/apple-touch-icon.png");
        Assert.Equal(HttpStatusCode.OK, icon.StatusCode);
        Assert.Equal("image/png", icon.Content.Headers.ContentType?.MediaType);
        Assert.Contains("max-age=86400", icon.Headers.CacheControl?.ToString());
        Assert.Equal(180, PngWidth(await icon.Content.ReadAsByteArrayAsync()));

        using var page = await http.GetAsync("/");
        Assert.True(page.Headers.CacheControl?.NoCache);

        using var status = await http.GetAsync("/api/status?pair=" + Uri.EscapeDataString(h.Owner));
        Assert.True(status.Headers.CacheControl?.NoStore);

        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/events?pair=" + Uri.EscapeDataString(h.Owner));
        using var events = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal("text/event-stream", events.Content.Headers.ContentType?.MediaType);
        using var reader = new StreamReader(await events.Content.ReadAsStreamAsync());
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        string? line;
        do
        {
            line = await reader.ReadLineAsync(cts.Token);
        }
        while (line is not null && !line.StartsWith("event: status", StringComparison.Ordinal));

        Assert.Equal("event: status", line);
        Assert.StartsWith("data: {", await reader.ReadLineAsync(cts.Token));
    }

    // ---------- Smart TV: the channel a Watch names ----------

    [Fact]
    public void Watch_finds_the_channel_by_number_then_by_name()
    {
        LgTvChannel[] channels =
        [
            new("r1", "1", "DR P1", IsRadio: true),
            new("t1", "1", "DR1", IsRadio: false),
            new("t2", "2", "TV 2 Danmark", IsRadio: false),
            new("t3", "13", "Kanal 5", IsRadio: false),
        ];

        Assert.Equal("t1", SmartTvPlugin.FindChannel(channels, "1")?.Id); // TV before radio
        Assert.Equal("t3", SmartTvPlugin.FindChannel(channels, " 13 ")?.Id);
        Assert.Equal("t3", SmartTvPlugin.FindChannel(channels, "kanal 5")?.Id);
        Assert.Equal("t1", SmartTvPlugin.FindChannel(channels, "DR1 HD")?.Id);
        Assert.Null(SmartTvPlugin.FindChannel(channels, "99"));
        Assert.Null(SmartTvPlugin.FindChannel(channels, ""));
        Assert.Null(SmartTvPlugin.FindChannel([], "1"));
    }

    [Fact]
    public void Watch_channel_needs_a_channel_and_is_not_destructive()
    {
        var watch = new SmartTvPlugin().GetActions().Single(a => a.ActionId == "tv.watch_channel");
        Assert.Contains(watch.Parameters!, p => p.Name == "channel" && p.Required);
        Assert.False(watch.IsDestructive);
        Assert.NotEqual(true, watch.IsReadOnly);
    }

    // ---------- Helpers ----------

    private sealed record Harness(RemoteWebApiHandler Handler, AppSettingsStore Settings, LocalAudioRelayServer Relay, string Owner, string Guest, string Webhook);

    private async Task<Harness> CreateAsync(IDenonPlugin? plugin = null, bool startServer = false)
    {
        var log = new AppLogStore(Path.Combine(_dir, $"app-{Guid.NewGuid():N}.log"));
        var store = new AppSettingsStore(log, Path.Combine(_dir, $"settings-{Guid.NewGuid():N}.json"));
        await store.InitializeAsync();
        await store.UpdateAsync(s =>
        {
            s.Remote.WebhookToken = Models.RemoteAccessSettings.GeneratePairingToken("hook");
            s.Media.RelayPort = FreePort();
        });

        var bus = new RoomEventBus(log);
        var telemetry = new EventTelemetryLog(store, log, bus, Path.Combine(_dir, $"events-{Guid.NewGuid():N}"));
        _async.Add(telemetry);
        var state = new ReceiverStateStore();
        var controller = new ReceiverController(new HeosClient(), new DenonAvrClient(), store, state, telemetry, log);
        var ytMedia = new YouTubeMediaService(store, log);
        var relay = new LocalAudioRelayServer(ytMedia, store, log);
        var ytQueue = new YouTubeQueueService(relay, controller, state, log);
        var jukebox = new LocalMediaJukeboxService(relay, controller, state, log);
        var plugins = new PluginHostService(plugin is null ? [] : [plugin], store, state, controller, telemetry, log);
        _async.Add(plugins);
        if (plugin is not null)
        {
            await plugins.InitializeAndStartAsync();
        }

        var automations = new AutomationEngineService(store, controller, state, plugins, telemetry, bus, log);
        _sync.Add(automations);
        _sync.Add(jukebox);
        _sync.Add(ytQueue);
        _sync.Add(relay);
        var handler = new RemoteWebApiHandler(controller, state, store, ytMedia, ytQueue, jukebox, plugins, telemetry, automations, log);
        if (startServer)
        {
            relay.AttachWebApiHandler(handler);
            await relay.EnsureStartedAsync();
        }

        var cfg = store.Current.Remote;
        return new Harness(handler, store, relay, cfg.OwnerToken, cfg.GuestToken, cfg.WebhookToken);
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static int PngWidth(byte[] png)
    {
        Assert.True(png.AsSpan(0, 8).SequenceEqual(new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A }));
        Assert.Equal("IHDR", Encoding.ASCII.GetString(png, 12, 4));
        return BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16, 4));
    }

    /// <summary>A plugin with the TV guide's two actions, as the Smart TV plugin declares them.</summary>
    private sealed class FakeGuidePlugin : IDenonPlugin
    {
        public PluginManifest Manifest { get; } = new("fake-tv", "Fake TV", "1.0", "test", "", "TV", "#3b82f6", "TV", PluginCapabilities.Actions);

        public IReadOnlyDictionary<string, string>? LastParameters { get; private set; }

        public string? Watched { get; private set; }

        public Task InitializeAsync(IPluginContext context, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public IReadOnlyList<PluginActionDescriptor> GetActions() =>
        [
            new("tv.whats_on", "What's On", "Reads the guide.", "Guide") { Parameters = [new("channel", "string", "Channel"), new("day", "string", "Day")], IsReadOnly = true },
            new("tv.watch_channel", "Watch Channel", "Switches channel.", "Guide") { Parameters = [new("channel", "string", "Channel", Required: true)] },
        ];

        public Task<PluginActionResult> ExecuteActionAsync(string actionId, IReadOnlyDictionary<string, string>? parameters = null, CancellationToken cancellationToken = default)
        {
            if (actionId == "tv.watch_channel")
            {
                Watched = parameters?.GetValueOrDefault("channel");
                return Task.FromResult(PluginActionResult.Ok($"Switched the TV to {Watched}."));
            }

            LastParameters = parameters;
            var now = DateTimeOffset.Now;
            var data = new
            {
                day = now.ToString("yyyy-MM-dd"),
                onNow = new[] { new { channel = "DR1", number = "1", program = new { title = "Rain", start = now.AddMinutes(-10), end = now.AddMinutes(20) } } },
                tonight = Array.Empty<object>(),
                forYou = Array.Empty<object>(),
                source = "test",
            };
            return Task.FromResult(PluginActionResult.OkWithData("On now: DR1: Rain.", JsonSerializer.Serialize(data)));
        }

        public Task OnReceiverEventAsync(PluginReceiverEvent receiverEvent, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
