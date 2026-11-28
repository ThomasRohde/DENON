using System.Text.Json;
using Denon.App.Core.Services;
using Xunit;

namespace Denon.App.Core.Tests;

public sealed class WatchTimeReportTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 23, 21, 0, 0, TimeSpan.FromHours(1));

    private static JsonElement Ended(DateTimeOffset end, string device, object data) =>
        JsonSerializer.SerializeToElement(new { ts = end.ToString("yyyy-MM-ddTHH:mm:sszzz"), stream = "media", device, @event = "session.ended", data });

    [Fact]
    public void One_viewing_counts_once_and_groups_by_app_and_title()
    {
        var end = Now.AddHours(-1);
        var events = new[]
        {
            // Same 30 minutes seen by three sources (live 1.16 log shape).
            Ended(end, "chromecast", new { kind = "cast", title = "Spionhvalen", source = "DR TV", app = "DR TV", durationSec = 1800, watchedSec = 1700, coveredSec = 0, exclusiveSec = 1700 }),
            Ended(end, "lg-tv", new { kind = "tv_app", title = "DVD Player (HDMI 1)", durationSec = 1800, coveredSec = 1800, exclusiveSec = 0 }),
            Ended(end, "avr", new { kind = "avr_input", title = "TV Audio", input = "TV", durationSec = 1800, coveredSec = 1800, exclusiveSec = 0 }),
            // Live TV earlier the same evening.
            Ended(Now.AddHours(-3), "lg-tv", new { kind = "tv_channel", title = "Live TV (Ch 1 • DR1)", durationSec = 600, coveredSec = 0, exclusiveSec = 600 }),
            // Netflix: title is the app name, so it is not a title entry.
            Ended(Now.AddMinutes(-10), "chromecast", new { kind = "cast", title = "Netflix", app = "Netflix", hasTitle = false, durationSec = 300, watchedSec = 300, exclusiveSec = 300 }),
        };

        var report = WatchTimeReport.Build(events, Now, days: 7);

        Assert.Equal(1700 + 600 + 300, report.TotalSeconds);
        Assert.Equal("DR TV", report.ByApp[0].Key);
        Assert.Equal(1700, report.ByApp[0].Seconds);
        // Live TV counts by channel; the channel of an older entry comes from its text.
        Assert.Contains(report.ByApp, e => e.Key == "DR1" && e.Seconds == 600);
        Assert.DoesNotContain(report.TopTitles, t => t.Key.StartsWith("Live TV", StringComparison.Ordinal));
        Assert.DoesNotContain(report.ByApp, e => e.Key == "TV Audio"); // 0 exclusive seconds: not listed
        Assert.Single(report.TopTitles, t => t.Key == "Spionhvalen" && t.App == "DR TV");
        Assert.DoesNotContain(report.TopTitles, t => t.Key == "Netflix");
        Assert.Equal("43 min", report.TotalText);
    }

    [Fact]
    public void Sessions_without_exclusive_time_are_skipped()
    {
        var events = new[]
        {
            Ended(Now.AddHours(-2), "avr", new { kind = "spotify", title = "Song", source = "Spotify", durationSec = 240 }),
        };

        var report = WatchTimeReport.Build(events, Now, days: 1);

        Assert.Equal(0, report.TotalSeconds);
        Assert.Equal(0, report.Sessions);
    }

    [Fact]
    public void Sessions_count_on_their_start_day_inside_the_window()
    {
        var events = new[]
        {
            Ended(Now.AddDays(-8), "lg-tv", new { kind = "tv_channel", title = "Old", durationSec = 600, exclusiveSec = 600 }), // outside 7 days
            Ended(new DateTimeOffset(2026, 11, 22, 0, 30, 0, TimeSpan.FromHours(1)), "lg-tv",
                new { kind = "tv_channel", title = "Late", durationSec = 3600, exclusiveSec = 3600 }), // started 21 Nov 23:30
            Ended(Now.AddHours(-1), "other", new { note = "not a session" }),
        };

        var report = WatchTimeReport.Build(events, Now, days: 7);

        Assert.Equal(3600, report.TotalSeconds);
        Assert.Equal("2026-11-21", Assert.Single(report.ByDay).Date);
        Assert.Equal("2026-11-17", report.From);
        Assert.Equal("2026-11-23", report.To);
    }

    private static JsonElement Part(DateTimeOffset end, string device, string kind, string title, int seconds, string? reason, string? castDevice = null) =>
        Ended(end, device, new { kind, title, app = kind == "cast" ? title : null, durationSec = seconds, exclusiveSec = seconds, reason, castDevice });

    [Fact]
    public void A_session_the_app_restart_cut_in_two_counts_as_one()
    {
        // 19:00–19:40, the app restarts (2 min gap), 19:42–20:30: one sitting of 1 h 30 min. A later session stays apart.
        var day = Now.AddHours(-2); // 19:00
        var events = new[]
        {
            Part(day.AddMinutes(40), "lg-tv", "tv_app", "Netflix", 40 * 60, "app_shutdown"),
            Part(day.AddMinutes(90), "lg-tv", "tv_app", "Netflix", 48 * 60, "standby"),
            // Too long after the restart to be the same sitting.
            Part(day.AddMinutes(118), "lg-tv", "tv_app", "Netflix", 20 * 60, "standby"),
        };

        var report = WatchTimeReport.Build(events, Now, days: 1);

        Assert.Equal(2, report.Sessions);
        Assert.Equal((90 + 20) * 60, report.TotalSeconds);
        var netflix = Assert.Single(report.ByApp);
        Assert.Equal(2, netflix.Sessions);
    }

    [Fact]
    public void A_gap_longer_than_the_restart_window_keeps_the_parts_apart()
    {
        var day = Now.AddHours(-3);
        var events = new[]
        {
            Part(day.AddMinutes(30), "lg-tv", "tv_app", "Netflix", 30 * 60, "app_shutdown"),
            Part(day.AddMinutes(66), "lg-tv", "tv_app", "Netflix", 30 * 60, "standby"), // 6 min gap
        };

        var report = WatchTimeReport.Build(events, Now, days: 1);

        Assert.Equal(2, report.Sessions);
        Assert.Equal(60 * 60, report.TotalSeconds);
    }

    [Fact]
    public void Something_else_on_the_device_or_another_player_keeps_the_restart_parts_apart()
    {
        var day = Now.AddHours(-3);
        var events = new[]
        {
            // Netflix until the restart, one minute of Live TV, then Netflix again.
            Part(day.AddMinutes(30), "lg-tv", "tv_app", "Netflix", 30 * 60, "app_shutdown"),
            Part(day.AddMinutes(32), "lg-tv", "tv_channel", "Live TV (DR1)", 60, "switched"),
            Part(day.AddMinutes(63), "lg-tv", "tv_app", "Netflix", 30 * 60, "standby"),
            // The same app on two Cast devices of one plugin: two players, two sessions.
            Part(day.AddMinutes(30), "chromecast", "cast", "YouTube", 30 * 60, "app_shutdown", castDevice: "Stuen"),
            Part(day.AddMinutes(62), "chromecast", "cast", "YouTube", 30 * 60, "stopped", castDevice: "Kontor"),
        };

        var report = WatchTimeReport.Build(events, Now, days: 1);

        Assert.Equal(5, report.Sessions);
        Assert.Equal((61 + 60) * 60, report.TotalSeconds);
    }

    [Fact]
    public void Watch_time_and_insights_join_the_same_restart_split()
    {
        var day = Now.AddHours(-2);
        var events = new[]
        {
            Part(day.AddMinutes(40), "lg-tv", "tv_app", "Netflix", 40 * 60, "app_shutdown"),
            Part(day.AddMinutes(90), "lg-tv", "tv_app", "Netflix", 48 * 60, "standby"),
        };

        var watch = WatchTimeReport.Build(events, Now, days: 1);
        var insights = Denon.App.Core.Insights.InsightsReport.Build(events, Now, 1);

        Assert.Equal(1, watch.Sessions);
        Assert.Equal(insights.Watch.Sessions, watch.Sessions);
        Assert.Equal(insights.Watch.TotalSeconds, watch.TotalSeconds);
    }
}
