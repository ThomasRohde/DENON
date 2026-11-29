using System.Net;
using System.Text.Json;
using Denon.App.Core.Heos;
using Denon.App.Core.Models;
using Denon.App.Core.Plugins;
using Denon.App.Core.Services;
using Xunit;

namespace Denon.App.Core.Tests;

/// <summary>Logos for the saved stations: the TuneIn search, the match, the file on this PC and the hero.</summary>
public sealed class StationLogoTests : IDisposable
{
    private const string SearchAnswer = """
        { "head": { "status": "200" }, "body": [
          { "element": "outline", "type": "audio", "text": "DR P4 København", "item": "station", "guide_id": "s37309",
            "image": "http://cdn-profiles.tunein.com/s37309/images/logoq.png" },
          { "element": "outline", "type": "audio", "text": "DR P4 Fyn", "item": "station", "guide_id": "s8330",
            "image": "http://cdn-profiles.tunein.com/s8330/images/logoq.png" },
          { "element": "outline", "type": "link", "text": "More stations", "item": "show" },
          { "element": "outline", "text": "Group", "children": [
            { "element": "outline", "type": "audio", "text": "Groove Salad", "item": "station", "guide_id": "s2591",
              "image": "http://cdn-radiotime-logos.tunein.com/s2591q.png" } ] }
        ] }
        """;

    private readonly string _folder = Path.Combine(Path.GetTempPath(), "denon-logo-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, 0x49, 0x48, 0x44, 0x52];

    private sealed class FakeDirectory(string answer, HttpStatusCode largeLogoStatus = HttpStatusCode.OK) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add($"{request.Method} {request.RequestUri!.AbsoluteUri}");
            if (request.Method == HttpMethod.Head)
            {
                return Task.FromResult(new HttpResponseMessage(largeLogoStatus));
            }

            // A picture address answers with a PNG; the directory with its search answer.
            return Task.FromResult(request.RequestUri.AbsolutePath.EndsWith(".png", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Png) }
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(answer) });
        }
    }

    private string LogoFile(string name = "own-logo.png", byte[]? bytes = null)
    {
        Directory.CreateDirectory(_folder);
        var path = Path.Combine(_folder, name);
        File.WriteAllBytes(path, bytes ?? Png);
        return path;
    }

    private StationLogoService Service(HttpMessageHandler directory) =>
        new(new AppLogStore(Path.Combine(_folder, "app.log")), directory, Path.Combine(_folder, "station-logos.json"));

    [Theory]
    [InlineData("DR P4 København", "dr p4 kobenhavn")]
    [InlineData("DR P4 Kobenhavn", "dr p4 kobenhavn")]
    [InlineData("Radio Paradise (Main)", "radio paradise")]
    [InlineData("  Café  Zürich – Jazz! ", "cafe zurich jazz")]
    [InlineData("", "")]
    public void A_name_is_compared_without_case_accents_and_brackets(string name, string expected) =>
        Assert.Equal(expected, StationLogoService.Normalize(name));

    [Fact]
    public void The_match_is_the_same_name_then_a_name_whose_words_are_all_shared()
    {
        var results = StationLogoService.ParseSearch(SearchAnswer);
        Assert.Equal(3, results.Count); // the link has no picture; the station in the group counts

        Assert.Equal("s37309", StationLogoService.PickMatch("DR P4 Kobenhavn", results)!.GuideId);
        Assert.Equal("s2591", StationLogoService.PickMatch("SomaFM Groove Salad", results)!.GuideId);
        // One shared word is not enough, and another DR P4 station is not this one.
        Assert.Null(StationLogoService.PickMatch("Salad", results));
        Assert.Null(StationLogoService.PickMatch("DR P4 Bornholm", results));
    }

    [Fact]
    public void The_larger_logo_is_used_when_the_address_has_the_known_form()
    {
        Assert.Equal("http://cdn-profiles.tunein.com/s45455/images/logod.png?t=1",
            StationLogoService.LargerLogo("http://cdn-profiles.tunein.com/s45455/images/logoq.png?t=1"));
        Assert.Equal("http://cdn-radiotime-logos.tunein.com/s2591q.png",
            StationLogoService.LargerLogo("http://cdn-radiotime-logos.tunein.com/s2591q.png"));
    }

    [Fact]
    public async Task A_station_is_searched_once_and_the_logo_is_kept_in_the_file()
    {
        var directory = new FakeDirectory(SearchAnswer);
        var service = Service(directory);
        var found = new List<string>();
        service.LogoFound += found.Add;

        Assert.Null(service.TryGet("DR P4 Kobenhavn"));
        var logo = await service.EnsureAsync("DR P4 Kobenhavn");

        Assert.Equal("https://cdn-profiles.tunein.com/s37309/images/logod.png", logo);
        Assert.Equal(logo, service.TryGet("dr p4 københavn"));
        Assert.Equal(["DR P4 Kobenhavn"], found);
        Assert.Contains("query=DR%20P4%20Kobenhavn", directory.Requests[0]);
        Assert.Equal("HEAD https://cdn-profiles.tunein.com/s37309/images/logod.png", directory.Requests[1]);

        // The same start: no second search. A new start: the file answers, the network is not asked.
        await service.EnsureAsync("DR P4 København");
        var requests = directory.Requests.Count;
        var restarted = Service(new FakeDirectory("{}"));
        Assert.Equal(logo, restarted.TryGet("DR P4 Kobenhavn"));
        Assert.Equal(logo, await restarted.EnsureAsync("DR P4 Kobenhavn"));
        Assert.Equal(requests, directory.Requests.Count);
    }

    [Fact]
    public async Task The_small_logo_stays_when_the_large_one_does_not_load()
    {
        var service = Service(new FakeDirectory(SearchAnswer, HttpStatusCode.NotFound));
        Assert.Equal("https://cdn-profiles.tunein.com/s37309/images/logoq.png", await service.EnsureAsync("DR P4 København"));
    }

    [Fact]
    public async Task A_station_that_the_directory_does_not_know_gets_no_logo_and_one_search()
    {
        var directory = new FakeDirectory(SearchAnswer);
        var service = Service(directory);

        Assert.Null(await service.EnsureAsync("My Own Stream"));
        Assert.Null(await service.EnsureAsync("My Own Stream"));
        Assert.Null(service.TryGet("My Own Stream"));
        Assert.Single(directory.Requests);
    }

    [Fact]
    public void The_hero_shows_the_station_logo_only_for_a_stream_that_this_app_started()
    {
        var player = new ReceiverPlayerInfo("Denon AVR-X2400H", 101, "Denon AVR-X2400H", "3.1", "192.168.1.3", "wired", 1, "SER");
        ReceiverStatus Status(NowPlayingMedia media) => new(
            player, "play", 41, false, media, DateTimeOffset.Now,
            IsPoweredOn: true, IsMainZoneOn: true, InputSource: "NET", SoundMode: "STEREO");
        const string logo = "http://cdn-profiles.tunein.com/s45455/images/logod.png";

        // The app's own stream: HEOS reports the "Url Stream" placeholder with no picture.
        var ownStream = Status(new NowPlayingMedia("song", "Url Stream", "Url Stream", "Url Stream", "", "1", "1", 1, 1024));
        Assert.Equal(logo, NowPlayingResolver.Resolve(ownStream, "DR P6 Beat", [], activeStationLogoUrl: logo).ImageUrl);
        Assert.Equal(string.Empty, NowPlayingResolver.Resolve(ownStream, "DR P6 Beat", []).ImageUrl);
        Assert.Equal(string.Empty, NowPlayingResolver.Resolve(ownStream, null, [], activeStationLogoUrl: logo).ImageUrl);

        // HEOS has its own picture, or another service plays: the station logo stays out.
        var withArt = Status(new NowPlayingMedia("station", "Song", "Album", "Artist", "http://heos/art.jpg", "", "", null, 3, "TuneIn Station"));
        Assert.Equal("http://heos/art.jpg", NowPlayingResolver.Resolve(withArt, "DR P6 Beat", [], activeStationLogoUrl: logo).ImageUrl);
        var spotify = Status(new NowPlayingMedia("song", "Song", "Album", "Artist", "", "", "", null, 4));
        Assert.Equal(string.Empty, NowPlayingResolver.Resolve(spotify, "DR P6 Beat", [], activeStationLogoUrl: logo).ImageUrl);
    }

    // ---------------------------------------------------------------- https rule

    [Theory]
    [InlineData("http://cdn-profiles.tunein.com/s37309/images/logoq.png", "https://cdn-profiles.tunein.com/s37309/images/logoq.png")]
    [InlineData("http://cdn-radiotime-logos.tunein.com/s2591q.png", "https://cdn-radiotime-logos.tunein.com/s2591q.png")]
    [InlineData("http://opml.radiotime.com/a.png", "https://opml.radiotime.com/a.png")]
    [InlineData("https://cdn-profiles.tunein.com/s1/images/logod.png", "https://cdn-profiles.tunein.com/s1/images/logod.png")]
    [InlineData("http://example.com/logo.png", "http://example.com/logo.png")] // Not TuneIn: kept as it is.
    [InlineData("http://tunein.com.example.org/logo.png", "http://tunein.com.example.org/logo.png")]
    public void A_TuneIn_logo_is_always_fetched_over_https(string address, string expected) =>
        Assert.Equal(expected, StationLogoService.SecureTuneInAddress(address));

    [Fact]
    public void The_search_and_the_file_on_this_PC_give_https_addresses()
    {
        Assert.All(StationLogoService.ParseSearch(SearchAnswer), s => Assert.StartsWith("https://", s.ImageUrl));

        // A file written before the https rule still has the plain http address: it is read as https.
        Directory.CreateDirectory(_folder);
        File.WriteAllText(Path.Combine(_folder, "station-logos.json"), """
            { "version": 1, "logos": { "dr p6 beat": { "name": "DR P6 Beat",
              "logoUrl": "http://cdn-profiles.tunein.com/s45455/images/logod.png", "source": "TuneIn s45455" } } }
            """);
        Assert.Equal("https://cdn-profiles.tunein.com/s45455/images/logod.png", Service(new FakeDirectory("{}")).TryGet("DR P6 Beat"));
    }

    // ---------------------------------------------------------------- the station's own logo

    [Fact]
    public void An_own_logo_is_an_https_address_or_an_image_file_on_this_PC()
    {
        var file = LogoFile();
        var fileUri = new Uri(file).AbsoluteUri;

        Assert.Equal("https://example.com/p6.png", StationLogoService.OwnLogoAddress(" https://example.com/p6.png "));
        Assert.Equal(fileUri, StationLogoService.OwnLogoAddress(file));
        Assert.Equal(fileUri, StationLogoService.OwnLogoAddress($"\"{file}\""));
        Assert.Equal(fileUri, StationLogoService.OwnLogoAddress(fileUri));

        Assert.Null(StationLogoService.OwnLogoAddress("http://example.com/p6.png")); // Plain http: no.
        Assert.Null(StationLogoService.OwnLogoAddress("ftp://example.com/p6.png"));
        Assert.Null(StationLogoService.OwnLogoAddress("own-logo.png")); // Not a full path.
        Assert.Null(StationLogoService.OwnLogoAddress(Path.Combine(_folder, "missing.png")));
        Assert.Null(StationLogoService.OwnLogoAddress(LogoFile("notes.txt")));
        Assert.Null(StationLogoService.OwnLogoAddress(@"\\server\share\logo.png")); // A network share is not read.
        Assert.Null(StationLogoService.OwnLogoAddress("file://server/share/logo.png"));
        Assert.Null(StationLogoService.OwnLogoAddress(""));
    }

    [Fact]
    public async Task The_own_logo_wins_and_the_switch_turns_the_TuneIn_lookup_off()
    {
        var directory = new FakeDirectory(SearchAnswer);
        var service = Service(directory);
        var own = new StationPreset("p4", "DR P4 København", "https://live-icy.dr.dk/A/A08H.mp3") { LogoUrl = "https://example.com/p4.png" };

        // Its own logo: no search.
        Assert.Equal("https://example.com/p4.png", service.TryGet(own));
        Assert.Equal("https://example.com/p4.png", await service.EnsureAsync(own));
        Assert.Empty(directory.Requests);

        // An own logo that does not work shows no logo, and still no search (no logo of another station).
        var broken = own.Clone();
        broken.LogoUrl = "http://example.com/p4.png";
        Assert.Null(service.TryGet(broken));
        Assert.Null(await service.EnsureAsync(broken));
        Assert.Empty(directory.Requests);

        // The TuneIn lookup off: no search, no logo.
        var off = new StationPreset("p4", "DR P4 København", "https://live-icy.dr.dk/A/A08H.mp3") { TuneInLogo = false };
        Assert.Null(await service.EnsureAsync(off));
        Assert.Empty(directory.Requests);

        // On (the default): the TuneIn logo, which the switch then hides again.
        var on = off.Clone();
        on.TuneInLogo = true;
        Assert.Equal("https://cdn-profiles.tunein.com/s37309/images/logod.png", await service.EnsureAsync(on));
        Assert.Equal("https://cdn-profiles.tunein.com/s37309/images/logod.png", service.TryGet(on));
        Assert.Null(service.TryGet(off));
    }

    [Fact]
    public void A_saved_station_keeps_its_logo_settings()
    {
        var station = new StationPreset("p6", "DR P6 Beat", "https://live-icy.dr.dk/A/A29H.mp3") { LogoUrl = "https://example.com/p6.png", TuneInLogo = false };
        var clone = station.Clone();
        Assert.Equal("https://example.com/p6.png", clone.LogoUrl);
        Assert.False(clone.TuneInLogo);

        var read = JsonSerializer.Deserialize<StationPreset>(JsonSerializer.Serialize(station))!;
        Assert.Equal(station.LogoUrl, read.LogoUrl);
        Assert.False(read.TuneInLogo);
        Assert.True(JsonSerializer.Deserialize<StationPreset>("""{ "Alias": "a", "DisplayName": "A", "Url": "" }""")!.TuneInLogo);
    }

    [Fact]
    public async Task A_logo_becomes_a_data_address_only_when_it_is_a_small_picture()
    {
        var service = Service(new FakeDirectory(SearchAnswer));
        var expected = "data:image/png;base64," + Convert.ToBase64String(Png);

        Assert.Equal(expected, await service.GetDataUriAsync(new Uri(LogoFile()).AbsoluteUri));
        Assert.Equal(expected, await service.GetDataUriAsync("https://cdn-profiles.tunein.com/s37309/images/logod.png"));
        Assert.Null(await service.GetDataUriAsync(new Uri(LogoFile("fake.png", "not a picture"u8.ToArray())).AbsoluteUri));
        Assert.Null(await service.GetDataUriAsync(new Uri(LogoFile("huge.png", [.. Png, .. new byte[600 * 1024]])).AbsoluteUri));
        Assert.Null(await service.GetDataUriAsync("http://example.com/logo.png")); // Plain http is not fetched.
        Assert.Null(await service.GetDataUriAsync(null));
        Assert.Equal("image/jpeg", StationLogoService.ImageMimeType([0xFF, 0xD8, 0xFF, 0xE0]));
    }

    /// <summary>A body without a length, as a chunked answer sends it.</summary>
    private sealed class UnknownLengthContent(byte[] body) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context) => stream.WriteAsync(body).AsTask();

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private sealed class NoLengthServer(byte[] body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new UnknownLengthContent(body) });
    }

    [Fact]
    public async Task A_logo_without_a_length_is_held_only_up_to_the_limit()
    {
        var small = Service(new NoLengthServer(Png));
        Assert.Equal("data:image/png;base64," + Convert.ToBase64String(Png), await small.GetDataUriAsync("https://example.com/small.png"));

        var large = Service(new NoLengthServer([.. Png, .. new byte[600 * 1024]]));
        Assert.Null(await large.GetDataUriAsync("https://example.com/large.png"));
    }

    /// <summary>Sends the headers and then never the body.</summary>
    private sealed class StalledBodyServer : HttpMessageHandler
    {
        private sealed class Stalled : HttpContent
        {
            protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context) => Task.CompletedTask;

            protected override Task<Stream> CreateContentReadStreamAsync() => Task.FromResult<Stream>(new StalledStream());

            protected override bool TryComputeLength(out long length)
            {
                length = 0;
                return false;
            }
        }

        private sealed class StalledStream : MemoryStream
        {
            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
                return 0;
            }
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new Stalled() });
    }

    [Fact]
    public async Task A_logo_server_that_stalls_in_the_body_gives_up_at_the_deadline()
    {
        var service = new StationLogoService(new AppLogStore(Path.Combine(_folder, "app.log")), new StalledBodyServer(), Path.Combine(_folder, "station-logos.json"))
        {
            DownloadTimeout = TimeSpan.FromMilliseconds(200),
        };

        var download = service.GetDataUriAsync("https://example.com/stalled.png");
        Assert.Same(download, await Task.WhenAny(download, Task.Delay(TimeSpan.FromSeconds(10))));
        Assert.Null(await download);
    }

    [Fact]
    public async Task The_phone_remote_gets_an_own_logo_file_by_its_own_request_and_never_its_path()
    {
        var file = LogoFile();
        var log = new AppLogStore(Path.Combine(_folder, "app.log"));
        var store = new AppSettingsStore(log, Path.Combine(_folder, "settings.json"));
        var cfg = await store.InitializeAsync();
        await store.UpdateAsync(s => s.Receiver.Stations = [new StationPreset("p6", "DR P6 Beat", "https://live-icy.dr.dk/A/A29H.mp3") { LogoUrl = file }]);
        Assert.Equal(file, store.Current.Receiver.Stations[0].LogoUrl); // The store keeps the logo settings.
        var telemetry = new EventTelemetryLog(store, log, new RoomEventBus(log), Path.Combine(_folder, "events"));
        var stateStore = new ReceiverStateStore();
        var controller = new ReceiverController(new HeosClient(), new DenonAvrClient(), store, stateStore, telemetry, log);
        var ytMedia = new YouTubeMediaService(store, log);
        using var relay = new LocalAudioRelayServer(ytMedia, store, log);
        using var ytQueue = new YouTubeQueueService(relay, controller, stateStore, log);
        using var localJukebox = new LocalMediaJukeboxService(relay, controller, stateStore, log);
        var plugins = new PluginHostService([], store, stateStore, controller, telemetry, log);
        using var automations = new AutomationEngineService(store, controller, stateStore, plugins, telemetry, new RoomEventBus(log), log);
        var handler = new RemoteWebApiHandler(controller, stateStore, store, ytMedia, ytQueue, localJukebox, plugins, telemetry, automations, log, Service(new FakeDirectory("{}")));

        var player = new ReceiverPlayerInfo("Denon AVR-X2400H", 101, "Denon AVR-X2400H", "3.1", "192.168.1.3", "wired", 1, "SER");
        stateStore.UpdateStatus(new ReceiverStatus(
            player, "play", 41, false, new NowPlayingMedia("song", "Url Stream", "Url Stream", "Url Stream", "", "1", "1", 1, 1024), DateTimeOffset.Now,
            IsPoweredOn: true, IsMainZoneOn: true, InputSource: "NET", SoundMode: "STEREO", ActiveStationAlias: "p6"));

        var status = await handler.HandleAsync("GET", "/api/status", null, string.Empty, cfg.Remote.OwnerToken, CancellationToken.None);
        Assert.Equal(200, status.StatusCode);
        using var payload = JsonDocument.Parse(status.Body);
        Assert.Equal(string.Empty, payload.RootElement.GetProperty("artworkUrl").GetString());
        Assert.True(payload.RootElement.GetProperty("stationLogoKey").GetString() is { Length: 12 }, status.Body);
        Assert.DoesNotContain("own-logo", status.Body, StringComparison.OrdinalIgnoreCase);

        var logo = await handler.HandleAsync("GET", "/api/station-logo", null, string.Empty, cfg.Remote.OwnerToken, CancellationToken.None);
        using var logoJson = JsonDocument.Parse(logo.Body);
        Assert.Equal("data:image/png;base64," + Convert.ToBase64String(Png), logoJson.RootElement.GetProperty("dataUri").GetString());

        var unpaired = await handler.HandleAsync("GET", "/api/station-logo", null, string.Empty, "wrong", CancellationToken.None);
        Assert.Equal(401, unpaired.StatusCode);
    }
}
