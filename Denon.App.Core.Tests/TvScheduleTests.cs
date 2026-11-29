using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Denon.App.Core.Plugins;
using Denon.App.PluginSdk;
using Denon.Plugin.SmartTv;
using Xunit;

namespace Denon.App.Core.Tests;

/// <summary>
/// Public TV schedules for the Smart TV plugin: the tvtid, DR and XMLTV parsers (against trimmed real replies), channel
/// matching, the 7-day cache, the Live TV program order and the Guide tab's ranking and highlights.
/// </summary>
public sealed class TvScheduleTests : IDisposable
{
    private static readonly TimeZoneInfo Copenhagen = TimeZoneInfo.FindSystemTimeZoneById("Europe/Copenhagen");
    private static readonly TimeSpan Cet = TimeSpan.FromHours(1);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "denon-tvschedule-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (DirectoryNotFoundException)
        {
        }
    }

    private static byte[] Fixture(string name) =>
        File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "TvSchedule", name));

    // ---------------------------------------------------------------- tvtid.tv2.dk

    [Fact]
    public void TvTid_reads_the_channel_list()
    {
        var channels = TvTidScheduleSource.ParseChannels(Fixture("tvtid-channels.json"));

        Assert.Contains(channels, c => c is { Id: "1", Name: "DR1" });
        Assert.Contains(channels, c => c is { Id: "3", Name: "TV 2 Danmark" });
        Assert.Contains(channels, c => c is { Id: "31", Name: "TV 2 Charlie" });
        Assert.Equal(6, channels.Count);
    }

    [Fact]
    public void TvTid_trims_the_no_break_space_some_titles_end_with()
    {
        var channels = TvTidScheduleSource.ParseChannels(Encoding.UTF8.GetBytes("""{"channels":[{"id":"12","title":"TV 2 News\u00A0","sort":4}]}"""));

        Assert.Equal("TV 2 News", Assert.Single(channels).Name);
    }

    [Fact]
    public void TvTid_reads_a_dayview_with_unix_times_and_the_genre()
    {
        var programs = TvTidScheduleSource.ParseDay(Fixture("tvtid-day.json"));

        Assert.Equal(12, programs.Count);
        var news = Assert.Single(programs, p => p.Title == "TV AVISEN");
        Assert.Equal("1", news.ChannelId);
        Assert.Equal(new DateTimeOffset(2026, 11, 29, 8, 0, 0, Cet), news.Start);
        Assert.Equal(new DateTimeOffset(2026, 11, 29, 8, 15, 0, Cet), news.End);
        Assert.Equal(Cet, TimeZoneInfo.ConvertTime(news.Start, Copenhagen).Offset);
        Assert.Equal("Nyheder", news.Category); // "Programmer" is the kind, not the genre.
        Assert.Null(programs.Single(p => p.Title == "12 News").Category);
    }

    [Fact]
    public void TvTid_reply_in_another_shape_is_a_format_error()
    {
        Assert.Throws<TvScheduleFormatException>(() => TvTidScheduleSource.ParseDay(Encoding.UTF8.GetBytes("""{"error":"moved"}""")));
        Assert.Throws<TvScheduleFormatException>(() => TvTidScheduleSource.ParseChannels(Encoding.UTF8.GetBytes("""[1,2]""")));
        Assert.Throws<TvScheduleFormatException>(() => TvTidScheduleSource.ParseDay(Encoding.UTF8.GetBytes("<html>")));
    }

    [Fact]
    public void TvTid_TV_day_programs_after_midnight_belong_to_the_next_calendar_day()
    {
        // tvtid's day of the 29th runs to about 06:00 on the 30th.
        var channels = new[] { new TvScheduleChannel("1", "DR1") };
        var programs = new[]
        {
            Program("1", "Late film", new DateTimeOffset(2026, 11, 29, 23, 0, 0, Cet), 120),
            Program("1", "Night news", new DateTimeOffset(2026, 11, 30, 1, 0, 0, Cet), 30),
        };

        var days = TvTidScheduleSource.Group(channels, programs, [new DateOnly(2026, 11, 29), new DateOnly(2026, 11, 30)], Copenhagen);

        Assert.Equal("Late film", Assert.Single(days.Single(d => d.Date == new DateOnly(2026, 11, 29)).Programs).Title);
        Assert.Equal("Night news", Assert.Single(days.Single(d => d.Date == new DateOnly(2026, 11, 30)).Programs).Title);
    }

    // ---------------------------------------------------------------- dr.dk

    [Fact]
    public void Dr_reads_only_DRs_own_channels()
    {
        var channels = DrScheduleSource.ParseChannels(Fixture("dr-channels.json"));

        Assert.Equal(["DR1", "DR2"], channels.Select(c => c.Name));
        Assert.Equal("20875", channels[0].Id);
        Assert.Empty(DrScheduleSource.ParseChannels(Encoding.UTF8.GetBytes("""{"items":[{"id":"22463","title":"TV 2","categories":[]}]}""")));
    }

    [Fact]
    public void Dr_reads_the_schedules_with_episode_and_genre()
    {
        var programs = DrScheduleSource.ParseSchedules(Fixture("dr-day.json"));

        var barnaby = Assert.Single(programs, p => p.Title.StartsWith("Kriminalkommissær Barnaby", StringComparison.Ordinal));
        Assert.Equal("20875", barnaby.ChannelId);
        Assert.Equal(new DateTimeOffset(2026, 11, 29, 2, 40, 0, Cet), barnaby.Start);
        Assert.Equal(new DateTimeOffset(2026, 11, 29, 4, 10, 0, Cet), barnaby.End);
        Assert.Equal("S16 E5", barnaby.Episode);
        Assert.Equal("Serier", barnaby.Category);
        Assert.Equal("Film", programs.Single(p => p.Title == "Crisis").Category);

        // A season of 2026 is a year: only the episode.
        Assert.Equal("E20", programs.Single(p => p.Title.StartsWith("Kommissionen", StringComparison.Ordinal)).Episode);
    }

    [Fact]
    public void Dr_asks_for_all_25_hours_of_the_day_the_clocks_go_back()
    {
        // 25 October 2026 in Copenhagen: midnight is 22:00 UTC the day before, and the day has 25 hours.
        Assert.Equal(
            [(new DateTime(2026, 10, 24, 22, 0, 0, DateTimeKind.Utc), 24), (new DateTime(2026, 10, 25, 22, 0, 0, DateTimeKind.Utc), 1)],
            DrScheduleSource.Windows(new DateOnly(2026, 10, 25), Copenhagen));
        Assert.Equal([(new DateTime(2026, 3, 28, 23, 0, 0, DateTimeKind.Utc), 24)], DrScheduleSource.Windows(new DateOnly(2026, 3, 29), Copenhagen));
        Assert.Equal([(new DateTime(2026, 11, 28, 23, 0, 0, DateTimeKind.Utc), 24)], DrScheduleSource.Windows(new DateOnly(2026, 11, 29), Copenhagen));
    }

    [Fact]
    public void Dr_drops_the_same_schedule_from_two_windows()
    {
        const string json = """
            [{"channelId":"20875","schedules":[
              {"id":"a1","channelId":"20875","startDate":"2026-11-29T22:30:00Z","endDate":"2026-11-29T23:30:00Z","item":{"title":"Film"}},
              {"id":"a1","channelId":"20875","startDate":"2026-11-29T22:30:00Z","endDate":"2026-11-29T23:30:00Z","item":{"title":"Film"}},
              {"id":"a2","channelId":"20875","startDate":"2026-11-29T23:30:00Z","endDate":"2026-11-29T23:30:00Z","item":{"title":"Zero length"}}
            ]}]
            """;

        Assert.Single(DrScheduleSource.ParseSchedules(Encoding.UTF8.GetBytes(json)));
        Assert.Throws<TvScheduleFormatException>(() => DrScheduleSource.ParseSchedules(Encoding.UTF8.GetBytes("""{"message":"query.date is required"}""")));
    }

    // ---------------------------------------------------------------- XMLTV

    /// <summary>In the shape of the free Danish XMLTV feeds (ids "DR1.dk", "DK - " names, UTC times, no stop at the end).</summary>
    private const string Xmltv = """
        <?xml version="1.0" encoding="UTF-8"?>
        <!DOCTYPE tv SYSTEM "xmltv.dtd">
        <tv generator-info-name="test">
          <channel id="DR1.dk"><display-name lang="da">DK - DR1</display-name><icon src="https://example.invalid/dr1.png"/></channel>
          <channel id="Rai.1.dk"><display-name>Rai 1</display-name></channel>
          <channel id="HISTORY2.dk"></channel>
          <programme start="20261129195500 +0000" stop="20261129212000 +0000" channel="DR1.dk">
            <title lang="da">Kriminalkommissær Barnaby XVII (3)</title>
            <sub-title lang="da">Mordene i Midsomer</sub-title>
            <desc lang="da">Engelsk krimiserie.</desc>
            <category lang="da">Serier</category>
            <episode-num system="xmltv_ns">16.2.0/1</episode-num>
          </programme>
          <programme start="20261129212000 +0000" channel="DR1.dk"><title>Late News</title></programme>
          <programme start="20261129220000 +0000" channel="DR1.dk"><title>Last one</title></programme>
          <programme start="20261129200000 +0100" stop="20261129213000 +0100" channel="Rai.1.dk">
            <title>Affari tuoi</title><episode-num system="onscreen">S5 E12</episode-num>
          </programme>
          <programme start="20261130080000" stop="20261130090000" channel="HISTORY2.dk"><title>Ancient Aliens</title></programme>
        </tv>
        """;

    [Fact]
    public void Xmltv_reads_channels_programmes_and_episodes()
    {
        var days = XmltvScheduleSource.Parse(Encoding.UTF8.GetBytes(Xmltv), [new DateOnly(2026, 11, 29), new DateOnly(2026, 11, 30)], Copenhagen);

        var today = days.Single(d => d.Date == new DateOnly(2026, 11, 29));
        Assert.Equal(["DR1", "Rai 1", "HISTORY2"], today.Channels.Select(c => c.Name));

        var barnaby = today.Programs.Single(p => p.ChannelId == "DR1.dk" && p.Title.StartsWith("Kriminal", StringComparison.Ordinal));
        Assert.Equal(new DateTimeOffset(2026, 11, 29, 20, 55, 0, Cet), barnaby.Start);
        Assert.Equal("S17 E3", barnaby.Episode);
        Assert.Equal("Serier", barnaby.Category);

        // No stop: it ends where the next one starts; the last one without a stop is left out.
        var news = today.Programs.Single(p => p.Title == "Late News");
        Assert.Equal(new DateTimeOffset(2026, 11, 29, 23, 0, 0, Cet), news.End);
        Assert.DoesNotContain(days.SelectMany(d => d.Programs), p => p.Title == "Last one");

        Assert.Equal("S5 E12", today.Programs.Single(p => p.ChannelId == "Rai.1.dk").Episode);

        // No offset is UTC (08:00 UTC is 09:00 in Copenhagen).
        var aliens = days.Single(d => d.Date == new DateOnly(2026, 11, 30)).Programs.Single();
        Assert.Equal(new DateTimeOffset(2026, 11, 30, 9, 0, 0, Cet), aliens.Start);
    }

    [Fact]
    public void Xmltv_reads_gzip_and_keeps_only_the_days_asked_for()
    {
        using var buffer = new MemoryStream();
        using (var gzip = new GZipStream(buffer, CompressionLevel.Fastest, leaveOpen: true))
        {
            gzip.Write(Encoding.UTF8.GetBytes(Xmltv));
        }

        var days = XmltvScheduleSource.Parse(buffer.ToArray(), [new DateOnly(2026, 11, 30)], Copenhagen);

        Assert.Equal(new DateOnly(2026, 11, 30), Assert.Single(days).Date);
    }

    [Fact]
    public void Xmltv_that_is_not_a_schedule_is_a_format_error()
    {
        Assert.Throws<TvScheduleFormatException>(() => XmltvScheduleSource.Parse(Encoding.UTF8.GetBytes("<tv><programme"), [], Copenhagen));
        Assert.Throws<TvScheduleFormatException>(() => XmltvScheduleSource.Parse(Encoding.UTF8.GetBytes("<html><body>Not found</body></html>"), [], Copenhagen));
    }

    [Theory]
    [InlineData("20261129200000 +0100", "2026-11-29T20:00:00+01:00")]
    [InlineData("20261129200000+0530", "2026-11-29T20:00:00+05:30")]
    [InlineData("20261129200000 -0500", "2026-11-29T20:00:00-05:00")]
    [InlineData("20261129200000", "2026-11-29T20:00:00+00:00")]
    [InlineData("202611292000 UTC", "2026-11-29T20:00:00+00:00")]
    public void Xmltv_times(string text, string expected) =>
        Assert.Equal(DateTimeOffset.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), XmltvScheduleSource.ParseTime(text));

    [Theory]
    [InlineData("")]
    [InlineData("tomorrow")]
    [InlineData("20261329200000 +0100")]
    [InlineData("20261129200000 CET")]
    public void Xmltv_unreadable_times(string text) => Assert.Null(XmltvScheduleSource.ParseTime(text));

    [Theory]
    [InlineData("DK - DR1", "DR1")]
    [InlineData("TV.2.Charlie.dk", "TV 2 Charlie")]
    [InlineData("HISTORY2.dk", "HISTORY2")]
    [InlineData("TV 2", "TV 2")]
    [InlineData("Das Erste", "Das Erste")]
    public void Xmltv_channel_names_lose_country_tags(string name, string expected) =>
        Assert.Equal(expected, XmltvScheduleSource.CleanName(name));

    [Theory]
    [InlineData("https://example.org/guide.xml.gz", true)]
    [InlineData("http://192.168.1.5:8080/xmltv.xml", true)]
    [InlineData(@"C:\EPG\guide.xml", true)]
    [InlineData("file:///C:/EPG/guide.xml", true)]
    [InlineData("guide.xml", false)]
    [InlineData("ftp://example.org/guide.xml", false)]
    [InlineData("", false)]
    public void Xmltv_locations(string location, bool valid) => Assert.Equal(valid, XmltvScheduleSource.IsValidLocation(location));

    // ---------------------------------------------------------------- matching

    [Theory]
    [InlineData("TV 2", "3")]            // tvtid: "TV 2 Danmark"
    [InlineData("TV2", "3")]
    [InlineData("TV 2 Charlie HD", "31")]
    [InlineData("DR1", "1")]
    [InlineData("DR 1", "1")]
    [InlineData("HISTORY", "10159")]
    public void Matches_the_TVs_channel_names_to_a_schedule(string tvName, string expectedId)
    {
        var channels = TvTidScheduleSource.ParseChannels(Fixture("tvtid-channels.json"));

        Assert.Equal(expectedId, ChannelLogoMatcher.MatchName(tvName, channels, c => c.Name, "DK")?.Id);
    }

    [Fact]
    public void Matches_only_the_PCs_own_country_when_a_schedule_adds_one()
    {
        // tvtid lists both; in Denmark "TV 2" is TV 2 Danmark, in Norway TV 2 Norge.
        TvScheduleChannel[] channels = [new("3", "TV 2 Danmark"), new("n", "TV 2 Norge"), new("s", "TV 2 Sport"), new("c", "TV 2 Charlie")];

        Assert.Equal("3", ChannelLogoMatcher.MatchName("TV 2", channels, c => c.Name, "DK")?.Id);
        Assert.Equal("n", ChannelLogoMatcher.MatchName("TV 2", channels, c => c.Name, "NO")?.Id);
        Assert.Null(ChannelLogoMatcher.MatchName("TV 2", channels, c => c.Name, "US"));
    }

    [Theory]
    [InlineData("HISTORY2")]
    [InlineData("CNBC")]
    [InlineData("DR3")]
    [InlineData("")]
    public void Does_not_guess_a_channel_the_schedule_lacks(string tvName)
    {
        var channels = TvTidScheduleSource.ParseChannels(Fixture("tvtid-channels.json"));

        Assert.Null(ChannelLogoMatcher.MatchName(tvName, channels, c => c.Name, "DK"));
    }

    [Fact]
    public void Matches_HISTORY2_to_History_2_by_the_same_rules_as_the_logos()
    {
        TvScheduleChannel[] channels = [new("h", "History"), new("h2", "History 2"), new("r", "Rai 1")];

        Assert.Equal("h2", ChannelLogoMatcher.MatchName("HISTORY2", channels, c => c.Name, "DK")?.Id);
        Assert.Equal("r", ChannelLogoMatcher.MatchName("Rai 1 HD", channels, c => c.Name, "DK")?.Id);
    }

    // ---------------------------------------------------------------- cache

    private sealed class FakeSource(string id, Func<IReadOnlyList<DateOnly>, IReadOnlyList<TvScheduleDay>> fetch) : ITvScheduleSource
    {
        public int Calls { get; private set; }

        public Exception? Fail { get; set; }

        public string Id => id;

        public string Name => $"{id}.example";

        public Task<IReadOnlyList<TvScheduleDay>> FetchAsync(HttpClient http, IReadOnlyList<DateOnly> days, TimeZoneInfo zone, CancellationToken ct)
        {
            Calls++;
            return Fail is { } ex ? Task.FromException<IReadOnlyList<TvScheduleDay>>(ex) : Task.FromResult(fetch(days));
        }
    }

    /// <summary>A source with one channel and an hourly program "Title HH" every day asked for.</summary>
    private static FakeSource Hourly(string id, string channelId, string channelName, string title = "Show") =>
        new(id, days => days.Select(d => new TvScheduleDay(
            d,
            [new TvScheduleChannel(channelId, channelName)],
            Enumerable.Range(0, 24)
                .Select(h => Program(channelId, $"{title} {h:00}", new DateTimeOffset(d.ToDateTime(new TimeOnly(h, 0)), Cet), 60))
                .ToList())).ToList());

    private TvScheduleCache Cache(Func<DateTimeOffset> now, List<string>? warnings = null) =>
        new(_dir, () => new HttpClient(), _ => { }, w => warnings?.Add(w), now, Copenhagen, "DK");

    private static readonly LgTvChannel[] TvChannels =
    [
        new("ch-1", "1", "DR1", false),
        new("ch-2", "2", "TV 2", false),
        new("ch-r", "50", "P1", true),
    ];

    [Fact]
    public async Task Cache_fetches_a_source_once_a_day_and_keeps_7_days()
    {
        var now = new DateTimeOffset(2026, 11, 29, 10, 0, 0, Cet);
        var source = Hourly("a", "x1", "DR1");
        var cache = Cache(() => now);
        cache.Configure([source], TvChannels);

        await cache.RefreshAsync(CancellationToken.None);
        await cache.RefreshAsync(CancellationToken.None);
        Assert.Equal(1, source.Calls);
        Assert.Equal(7, cache.Status.Sources.Single().DaysAhead);
        Assert.Equal(1, cache.Status.MatchedTvChannels); // DR1; TV 2 has no schedule and P1 is radio.
        Assert.Equal(2, cache.Status.TvChannels);

        now = now.AddDays(1);
        await cache.RefreshAsync(CancellationToken.None);
        Assert.Equal(2, source.Calls);
    }

    [Fact]
    public async Task Cache_is_read_from_disk_after_a_restart_and_drops_old_days()
    {
        var now = new DateTimeOffset(2026, 11, 29, 10, 0, 0, Cet);
        var first = Cache(() => now);
        first.Configure([Hourly("a", "x1", "DR1")], TvChannels);
        await first.RefreshAsync(CancellationToken.None);

        // Three days later the source is down: the cached days that are left still answer; the past is gone.
        now = now.AddDays(3);
        var source = Hourly("a", "x1", "DR1");
        source.Fail = new HttpRequestException("HTTP 503");
        var second = Cache(() => now);
        second.Configure([source], TvChannels);
        Assert.Equal("Show 10", second.ProgramsFor("DR1", now, now.AddMinutes(1)).Single().Title);

        await second.RefreshAsync(CancellationToken.None);
        Assert.Empty(second.ProgramsFor("DR1", now.AddDays(-2), now.AddDays(-2).AddHours(1)));
        Assert.Equal(4, second.Status.Sources.Single().DaysAhead); // the 2nd–5th of December are left of the 7.
        Assert.Equal("HTTP 503", second.Status.Sources.Single().LastError);
    }

    [Fact]
    public async Task Cache_logs_a_failing_source_once_and_waits_before_it_tries_again()
    {
        var now = new DateTimeOffset(2026, 11, 29, 10, 0, 0, Cet);
        var warnings = new List<string>();
        var source = Hourly("a", "x1", "DR1");
        source.Fail = new TvScheduleFormatException("a dayview is a Object, not an array");
        var cache = Cache(() => now, warnings);
        cache.Configure([source], TvChannels);

        await cache.RefreshAsync(CancellationToken.None);
        now = now.AddHours(1);
        await cache.RefreshAsync(CancellationToken.None);
        Assert.Equal(1, source.Calls); // No retry loop.

        now = now.AddHours(6);
        await cache.RefreshAsync(CancellationToken.None);
        Assert.Equal(2, source.Calls);
        Assert.Single(warnings); // Logged once.
        Assert.Contains("a.example failed", warnings[0], StringComparison.Ordinal);

        source.Fail = null;
        now = now.AddHours(7);
        await cache.RefreshAsync(CancellationToken.None);
        Assert.Equal(3, source.Calls);
        Assert.NotEmpty(cache.ProgramsFor("DR1", now, now.AddHours(1)));
    }

    /// <summary>A server that sends its headers and then stalls.</summary>
    private sealed class StalledSource : ITvScheduleSource
    {
        public string Id => "stalled";

        public string Name => "stalled.example";

        public async Task<IReadOnlyList<TvScheduleDay>> FetchAsync(HttpClient http, IReadOnlyList<DateOnly> days, TimeZoneInfo zone, CancellationToken ct)
        {
            await Task.Delay(Timeout.Infinite, ct);
            return [];
        }
    }

    [Fact]
    public async Task Cache_a_stalled_source_times_out_and_the_others_still_run()
    {
        var now = new DateTimeOffset(2026, 11, 29, 10, 0, 0, Cet);
        var warnings = new List<string>();
        var cache = new TvScheduleCache(_dir, () => new HttpClient(), _ => { }, warnings.Add, () => now, Copenhagen, "DK", TimeSpan.FromMilliseconds(100));
        cache.Configure([new StalledSource(), Hourly("b", "y1", "DR1", "Fallback")], TvChannels);

        await cache.RefreshAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal("Fallback 10", cache.ProgramsFor("DR1", now, now.AddMinutes(1)).Single().Title);
        Assert.Contains("stalled.example failed (timed out)", Assert.Single(warnings), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Cache_a_failing_source_does_not_stop_the_others()
    {
        var now = new DateTimeOffset(2026, 11, 29, 10, 0, 0, Cet);
        var broken = Hourly("a", "x1", "DR1", "Broken");
        broken.Fail = new HttpRequestException("no network");
        var cache = Cache(() => now);
        cache.Configure([broken, Hourly("b", "y1", "DR1", "Fallback")], TvChannels);

        await cache.RefreshAsync(CancellationToken.None);

        Assert.Equal("Fallback 10", cache.ProgramsFor("DR1", now, now.AddMinutes(1)).Single().Title);
    }

    [Fact]
    public async Task Cache_the_first_source_that_has_a_channel_wins()
    {
        var now = new DateTimeOffset(2026, 11, 29, 10, 0, 0, Cet);
        var cache = Cache(() => now);
        cache.Configure([Hourly("xmltv", "DR1.dk", "DR1", "Xmltv"), Hourly("b", "1", "DR1", "Tvtid"), Hourly("c", "3", "TV 2 Danmark", "Tv2")], TvChannels);

        await cache.RefreshAsync(CancellationToken.None);

        Assert.Equal("Xmltv 10", cache.ProgramsFor("DR1", now, now.AddMinutes(1)).Single().Title);
        Assert.Equal("Tv2 10", cache.ProgramsFor("TV 2", now, now.AddMinutes(1)).Single().Title);
        Assert.Empty(cache.ProgramsFor("CNBC", now, now.AddMinutes(1)));
        Assert.Equal(2, cache.Status.MatchedTvChannels);
    }

    [Fact]
    public async Task Cache_matches_a_channel_list_that_comes_later()
    {
        var now = new DateTimeOffset(2026, 11, 29, 10, 0, 0, Cet);
        var cache = Cache(() => now);
        cache.Configure([Hourly("a", "x1", "DR1")]);
        await cache.RefreshAsync(CancellationToken.None);
        Assert.False(cache.HasChannel("DR1"));

        var updated = 0;
        cache.Updated += () => updated++;
        cache.SetTvChannels(TvChannels);

        Assert.True(cache.HasChannel("DR1"));
        Assert.Equal(1, updated);
    }

    [Fact]
    public async Task Cache_a_new_XMLTV_address_is_fetched_at_once_and_a_damaged_file_again()
    {
        var now = new DateTimeOffset(2026, 11, 29, 10, 0, 0, Cet);
        var cache = Cache(() => now);
        cache.Configure([Hourly("tvtid", "1", "DR1")], TvChannels);
        await cache.RefreshAsync(CancellationToken.None);

        File.WriteAllText(Path.Combine(_dir, TvScheduleCache.FolderName, "tvtid.json"), "{ not json");
        var source = Hourly("tvtid", "1", "DR1");
        var again = Cache(() => now);
        again.Configure([source], TvChannels);
        await again.RefreshAsync(CancellationToken.None);
        Assert.Equal(1, source.Calls);

        // An XMLTV file is cached by its address.
        var xml = Path.Combine(_dir, "guide.xml");
        Directory.CreateDirectory(_dir);
        File.WriteAllText(xml, Xmltv);
        var withXmltv = Cache(() => now);
        withXmltv.Configure([new XmltvScheduleSource(xml)], TvChannels);
        await withXmltv.RefreshAsync(CancellationToken.None);
        Assert.Equal("Kriminalkommissær Barnaby XVII (3)", withXmltv.ProgramsFor("DR1", new DateTimeOffset(2026, 11, 29, 21, 0, 0, Cet), new DateTimeOffset(2026, 11, 29, 21, 1, 0, Cet)).Single().Title);
    }

    // ---------------------------------------------------------------- the Live TV program order

    private static LgTvProgram P(string name, int startHour, int startMinute, int minutes)
    {
        var start = new DateTimeOffset(2026, 11, 29, startHour, startMinute, 0, Cet);
        return new LgTvProgram(name, start, start.AddMinutes(minutes));
    }

    private static readonly DateTimeOffset At1530 = new(2026, 11, 29, 15, 30, 0, Cet);

    [Fact]
    public void Program_on_air_from_the_TV_comes_first()
    {
        var pick = LgTvProgramGuide.PickCurrent(
            [P("Guide", 15, 0, 60)],
            At1530,
            onAir: P("On air", 15, 10, 110),
            schedule: [P("Schedule", 15, 10, 110), P("After", 17, 0, 30)]);

        Assert.Equal("On air", pick.Current?.Name);
        Assert.Equal("After", pick.Next?.Name);
    }

    [Fact]
    public void Program_the_public_schedule_comes_before_the_TVs_guide()
    {
        var pick = LgTvProgramGuide.PickCurrent(
            [P("Guide", 15, 0, 60), P("Guide next", 16, 0, 30)],
            At1530,
            onAir: null,
            schedule: [P("Home Alone", 14, 0, 120), P("Evening news", 16, 0, 30)]);

        Assert.Equal("Home Alone", pick.Current?.Name);
        Assert.Equal("Evening news", pick.Next?.Name);
    }

    [Fact]
    public void Program_the_TVs_guide_only_when_it_covers_now()
    {
        var tomorrow = new LgTvProgram("Motorvejspatruljen (5)", new DateTimeOffset(2026, 11, 30, 15, 10, 0, Cet), new DateTimeOffset(2026, 11, 30, 16, 5, 0, Cet));

        Assert.Null(LgTvProgramGuide.PickCurrent([tomorrow], At1530, null, []).Current);
        Assert.Equal("Guide", LgTvProgramGuide.PickCurrent([P("Guide", 15, 0, 60)], At1530, null, []).Current?.Name);

        // An on-air program that has ended does not win.
        Assert.Equal("Schedule", LgTvProgramGuide.PickCurrent([], At1530, P("Ended", 13, 0, 60), [P("Schedule", 15, 0, 60)]).Current?.Name);
    }

    // ---------------------------------------------------------------- the Guide tab

    private static TvScheduleProgram Program(string channelId, string title, DateTimeOffset start, int minutes) =>
        new(channelId, title, start, start.AddMinutes(minutes));

    private static PluginWatchSession Watched(string channel, string program, int seconds) =>
        new(new DateTimeOffset(2026, 11, 20, 20, 0, 0, Cet), seconds, "tv_channel", program,
            new Dictionary<string, string> { ["channelName"] = channel, ["programName"] = program });

    [Theory]
    [InlineData("Kriminalkommissær Barnaby XVII (3) (3)", "kriminalkommissaer barnaby")]
    [InlineData("Kriminalkommissær Barnaby XVI (5): Mordene i københavn", "kriminalkommissaer barnaby")]
    [InlineData("Hotel Romantik Sverige II (2:8)", "hotel romantik sverige")]
    [InlineData("Motorvejspatruljen (5)", "motorvejspatruljen")]
    [InlineData("TV AVISEN", "tv avisen")]
    [InlineData("Malcolm X", "malcolm x")]
    [InlineData("", "")]
    public void Series_key(string title, string key) => Assert.Equal(key, TvGuideBuilder.SeriesKey(title));

    [Fact]
    public void Guide_ranks_channels_by_watch_time_and_shows_the_next_airing_of_watched_series()
    {
        var now = new DateTimeOffset(2026, 11, 29, 15, 30, 0, Cet);
        LgTvChannel[] channels =
        [
            new("c1", "1", "DR1", false),
            new("c2", "2", "TV 2", false),
            new("c3", "3", "TV 2 Charlie", false),
            new("c9", "9", "No schedule", false),
            new("r1", "50", "P1", true),
        ];
        var schedule = new Dictionary<string, TvScheduleProgram[]>
        {
            ["DR1"] =
            [
                Program("c1", "Kriminalkommissær Barnaby XVI (5)", new DateTimeOffset(2026, 11, 29, 14, 55, 0, Cet), 90),
                Program("c1", "TV AVISEN", new DateTimeOffset(2026, 11, 29, 18, 30, 0, Cet), 30),
                Program("c1", "Kriminalkommissær Barnaby XVI (6)", new DateTimeOffset(2026, 11, 30, 14, 55, 0, Cet), 90),
            ],
            ["TV 2"] =
            [
                Program("c2", "Home Alone", new DateTimeOffset(2026, 11, 29, 14, 0, 0, Cet), 120),
                Program("c2", "Nyhederne", new DateTimeOffset(2026, 11, 29, 19, 0, 0, Cet), 30),
            ],
            ["TV 2 Charlie"] = [Program("c3", "Mordene i Marlow", new DateTimeOffset(2026, 11, 29, 20, 0, 0, Cet), 60)],
        };
        IReadOnlyList<TvScheduleProgram> Lookup(string name, DateTimeOffset from, DateTimeOffset to) =>
            schedule.TryGetValue(name, out var list) ? list.Where(p => p.End > from && p.Start < to).ToList() : [];

        PluginWatchSession[] sessions =
        [
            Watched("TV 2", "Motorvejspatruljen (5)", 600),
            Watched("DR1", "Kriminalkommissær Barnaby XVII (3) (3)", 3 * 3600),
            Watched("DR1", "Kriminalkommissær Barnaby XVII (4)", 1800),
            Watched("TV 2 Charlie", "Something short", 120),
        ];

        var guide = TvGuideBuilder.Build(channels, Lookup, sessions, now, new DateOnly(2026, 11, 29), Copenhagen);

        Assert.Equal(["DR1", "TV 2", "TV 2 Charlie"], guide.Channels.Select(c => c.Channel.Name));
        Assert.Equal(3 * 3600 + 1800, guide.Channels[0].WatchSeconds);

        Assert.Equal(["Kriminalkommissær Barnaby XVI (5)", "Home Alone"], guide.OnNow.Select(n => n.Program.Title));
        Assert.Equal(35.0 / 90, guide.OnNow[0].Progress, 3);

        Assert.Equal(["DR1", "TV 2", "TV 2 Charlie"], guide.Tonight.Select(t => t.Channel.Channel.Name));
        Assert.Equal("TV AVISEN", guide.Tonight[0].Programs.Single().Title);

        // Barnaby (watched 3.5 h) is on now; Motorvejspatruljen (10 min) has no airing this week.
        var highlight = Assert.Single(guide.Highlights);
        Assert.Equal("Kriminalkommissær Barnaby XVI (5)", highlight.Program.Title);

        // Tomorrow: no "On now", and the next Barnaby.
        var tomorrow = TvGuideBuilder.Build(channels, Lookup, sessions, now, new DateOnly(2026, 11, 30), Copenhagen);
        Assert.Empty(tomorrow.OnNow);
        Assert.Equal("Kriminalkommissær Barnaby XVI (6)", Assert.Single(tomorrow.Highlights).Program.Title);
    }

    [Fact]
    public void Guide_tonight_starts_at_18_local_on_a_summer_time_change()
    {
        // 29 March 2026: Copenhagen moves from +01:00 to +02:00 at 02:00, so midnight + 18 h would be 19:00.
        var now = new DateTimeOffset(2026, 3, 29, 12, 0, 0, TimeSpan.FromHours(2));
        LgTvChannel[] channels = [new("c1", "1", "DR1", false)];
        IReadOnlyList<TvScheduleProgram> Lookup(string name, DateTimeOffset from, DateTimeOffset to) =>
        [
            Program("c1", "Afternoon", new DateTimeOffset(2026, 3, 29, 17, 0, 0, TimeSpan.FromHours(2)), 60),
            Program("c1", "Evening", new DateTimeOffset(2026, 3, 29, 18, 0, 0, TimeSpan.FromHours(2)), 60),
        ];

        var guide = TvGuideBuilder.Build(channels, Lookup, [], now, new DateOnly(2026, 3, 29), Copenhagen);

        Assert.Equal("Evening", Assert.Single(guide.Tonight.Single().Programs).Title);
        Assert.Equal(new DateTimeOffset(2026, 3, 29, 18, 0, 0, TimeSpan.FromHours(2)),
            TvScheduleTime.LocalTime(new DateOnly(2026, 3, 29), new TimeOnly(18, 0), Copenhagen));
    }

    [Fact]
    public async Task Cache_asks_for_yesterday_too_for_programs_that_run_past_midnight()
    {
        var now = new DateTimeOffset(2026, 11, 30, 0, 30, 0, Cet);
        IReadOnlyList<DateOnly>? asked = null;
        var source = new FakeSource("a", days =>
        {
            asked = days;
            return [new TvScheduleDay(new DateOnly(2026, 11, 29), [new TvScheduleChannel("x1", "DR1")],
                [Program("x1", "Late film", new DateTimeOffset(2026, 11, 29, 23, 0, 0, Cet), 120)])];
        });
        var cache = Cache(() => now);
        cache.Configure([source], TvChannels);

        await cache.RefreshAsync(CancellationToken.None);

        Assert.Equal(new DateOnly(2026, 11, 29), asked![0]);
        Assert.Equal(8, asked.Count);
        Assert.Equal("Late film", cache.ProgramsFor("DR1", now, now.AddMinutes(1)).Single().Title);
    }

    [Fact]
    public void Guide_without_viewing_ranks_by_channel_number()
    {
        var now = new DateTimeOffset(2026, 11, 29, 15, 30, 0, Cet);
        LgTvChannel[] channels = [new("c10", "10", "Ten", false), new("c2", "2", "Two", false)];
        IReadOnlyList<TvScheduleProgram> Lookup(string name, DateTimeOffset from, DateTimeOffset to) =>
            [Program(name, "Show", new DateTimeOffset(2026, 11, 29, 15, 0, 0, Cet), 60)];

        var guide = TvGuideBuilder.Build(channels, Lookup, [], now, new DateOnly(2026, 11, 29), Copenhagen);

        Assert.Equal(["Two", "Ten"], guide.Channels.Select(c => c.Channel.Name));
        Assert.Empty(guide.Highlights);
    }

    // ---------------------------------------------------------------- the host's watch history for a plugin

    [Fact]
    public void Watch_history_gives_a_plugin_only_its_own_devices_sessions()
    {
        static JsonElement Event(string device, string ts, string data) =>
            JsonDocument.Parse($$"""{"ts":"{{ts}}","stream":"media","device":"{{device}}","event":"session.ended","data":{{data}}}""").RootElement.Clone();

        JsonElement[] events =
        [
            Event("lg-tv", "2026-11-29T15:27:30+01:00", """{"kind":"tv_channel","title":"Motorvejspatruljen (5)","channelName":"TV 2","durationSec":563,"exclusiveSec":563}"""),
            Event("chromecast", "2026-11-29T16:00:00+01:00", """{"kind":"cast","title":"Private video","durationSec":600,"exclusiveSec":600}"""),
            Event("lg-tv", "2026-11-29T17:00:00+01:00", """{"kind":"tv_channel","title":"Covered","channelName":"DR1","durationSec":300,"exclusiveSec":0}"""),
            Event("lg-tv", "2026-11-10T17:00:00+01:00", """{"kind":"tv_channel","title":"Too old","channelName":"DR1","durationSec":300,"exclusiveSec":300}"""),
        ];

        var sessions = PluginHostService.PluginWatchHistoryImpl.ParseSessions(
            events, PluginHostService.PluginWatchHistoryImpl.DevicesOf("smart-tv"), new DateOnly(2026, 11, 20));

        var session = Assert.Single(sessions);
        Assert.Equal("tv_channel", session.Kind);
        Assert.Equal(563, session.Seconds);
        Assert.Equal("TV 2", session.Details["channelName"]);
        Assert.Equal(new DateTimeOffset(2026, 11, 29, 15, 18, 7, Cet), session.Start);
        Assert.DoesNotContain("lg-tv", PluginHostService.PluginWatchHistoryImpl.DevicesOf("chromecast"));
    }
}
