using Denon.App.PluginSdk;
using Denon.Plugin.Shared.Sessions;
using Xunit;

namespace Denon.Plugin.Shared.Tests;

/// <summary>The shared watch/listen session log (#78), used by the Apple TV, HomePod and Chromecast plugins.</summary>
public sealed class WatchSessionLogTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 28, 20, 0, 0, TimeSpan.Zero);
    private static readonly WatchDevice Device = new("dev-1", "Living Room", "Model X");

    private readonly List<(string Name, Dictionary<string, object?> Data)> _events = [];

    private WatchSessionLog NewLog(string? appEnded = null, TimeSpan grace = default, bool keepWhenTitleGoes = false) =>
        new((name, data) => _events.Add((name, data)), new WatchSessionKind("test", "testDevice", "testModel", appEnded, grace, keepWhenTitleGoes));

    private static WatchItem Item(string? title, string app = "Music", params (string Key, object? Value)[] details)
    {
        var item = new WatchItem("app." + app, app, "id." + app) { Title = title };
        foreach (var (key, value) in details)
        {
            item.Details.Add(new(key, value));
        }

        return item;
    }

    private static WatchState Playing(WatchItem? item, string? appRun = null) =>
        new(true, item, "app_closed", AppRunKey: appRun, AppRunName: appRun, AppRunId: appRun);

    private static WatchState Paused(WatchItem? item, string? appRun = null) =>
        new(false, item, "app_closed", AppRunKey: appRun, AppRunName: appRun, AppRunId: appRun);

    private static void TickEvery5s(WatchSessionLog log, DateTimeOffset from, int seconds, Func<string, PluginReceiverSnapshot>? receiver = null)
    {
        for (var s = 5; s <= seconds; s += 5)
        {
            log.Tick(from.AddSeconds(s), receiver);
        }
    }

    private IEnumerable<Dictionary<string, object?>> Events(string name) => _events.Where(e => e.Name == name).Select(e => e.Data);

    [Fact]
    public void A_session_starts_after_the_dwell_and_ends_with_its_times()
    {
        var log = NewLog();
        log.Update(Device, Playing(Item("Song", details: ("artist", "Band"))), T0);
        TickEvery5s(log, T0, 10);
        Assert.Empty(_events);

        TickEvery5s(log, T0, 60);
        var started = Assert.Single(Events("session.started"));
        Assert.Equal("test", started["kind"]);
        Assert.Equal("Song", started["title"]);
        Assert.Equal("Music", started["source"]);
        Assert.Equal("id.Music", started["appId"]);
        Assert.Equal("Living Room", started["testDevice"]);
        Assert.Equal("Model X", started["testModel"]);
        Assert.Equal("Band", started["artist"]);
        Assert.Equal(15, started["dwellConfirmedSec"]);

        log.Update(Device, Playing(null), T0.AddSeconds(90));
        var ended = Assert.Single(Events("session.ended"));
        Assert.Equal(90, ended["durationSec"]);
        Assert.Equal(90, ended["watchedSec"]);
        Assert.Equal("app_closed", ended["reason"]);
        Assert.False(ended.ContainsKey("avgVolume"));
    }

    [Fact]
    public void An_item_that_never_plays_or_plays_too_briefly_is_not_logged()
    {
        var log = NewLog();
        log.Update(Device, Paused(Item("Show")), T0);
        TickEvery5s(log, T0, 120);
        log.Update(Device, Playing(Item("Show")), T0.AddSeconds(120));
        log.Update(Device, Paused(Item("Show")), T0.AddSeconds(122));
        TickEvery5s(log, T0.AddSeconds(122), 120);

        Assert.Empty(_events);
    }

    [Fact]
    public void A_late_title_joins_the_open_session_and_a_new_title_switches()
    {
        var log = NewLog();
        log.Update(Device, Playing(Item(null)), T0);
        TickEvery5s(log, T0, 20);
        log.Update(Device, Playing(Item("Episode 1", details: ("subtitle", "Series"))), T0.AddSeconds(20));
        log.Update(Device, Playing(Item("Episode 2")), T0.AddSeconds(40));

        var started = Assert.Single(Events("session.started"));
        Assert.Equal("Music", started["title"]);
        var ended = Assert.Single(Events("session.ended"));
        Assert.Equal("Episode 1", ended["title"]);
        Assert.Equal("Series", ended["subtitle"]);
        Assert.Equal("switched", ended["reason"]);
    }

    [Fact]
    public void An_item_without_a_title_keeps_the_session_only_when_the_plugin_says_so()
    {
        var strict = NewLog();
        strict.Update(Device, Playing(Item("A")), T0);
        TickEvery5s(strict, T0, 20);
        strict.Update(Device, Playing(Item(null)), T0.AddSeconds(25));
        Assert.Equal("switched", Assert.Single(Events("session.ended"))["reason"]);

        _events.Clear();
        var keep = NewLog(keepWhenTitleGoes: true);
        keep.Update(Device, Playing(Item("A")), T0);
        TickEvery5s(keep, T0, 20);
        keep.Update(Device, Playing(Item(null)), T0.AddSeconds(25));
        Assert.Empty(Events("session.ended"));
    }

    [Fact]
    public void Missing_details_of_the_same_item_are_added()
    {
        var log = NewLog();
        log.Update(Device, Playing(Item("Song")), T0);
        log.Update(Device, Playing(Item("Song", details: ("album", "Album"))), T0.AddSeconds(2));
        TickEvery5s(log, T0, 20);

        Assert.Equal("Album", Assert.Single(Events("session.started"))["album"]);
    }

    [Fact]
    public void A_null_detail_takes_the_value_that_arrives_later()
    {
        var log = NewLog();
        log.Update(Device, Playing(Item("Episode", details: [("season", 2), ("episode", null)])), T0);
        log.Update(Device, Playing(Item("Episode", details: [("season", 2), ("episode", 5)])), T0.AddSeconds(2));
        log.Update(Device, Playing(Item("Episode", details: [("season", 2), ("episode", null)])), T0.AddSeconds(4));
        TickEvery5s(log, T0, 20);

        var started = Assert.Single(Events("session.started"));
        Assert.Equal(2, started["season"]);
        Assert.Equal(5, started["episode"]);
    }

    [Fact]
    public void A_long_pause_ends_the_session_and_playing_again_starts_a_new_one()
    {
        var log = NewLog();
        log.Update(Device, Playing(Item("Film")), T0);
        TickEvery5s(log, T0, 60);
        log.Update(Device, Paused(Item("Film")), T0.AddSeconds(60));
        TickEvery5s(log, T0.AddSeconds(60), (int)WatchSessionLog.PauseTimeout.TotalSeconds - 5);
        Assert.Empty(Events("session.ended"));

        log.Tick(T0.AddSeconds(60) + WatchSessionLog.PauseTimeout);
        var ended = Assert.Single(Events("session.ended"));
        Assert.Equal("paused", ended["reason"]);
        Assert.Equal(60, ended["watchedSec"]);

        var resume = T0.AddSeconds(60) + WatchSessionLog.PauseTimeout + TimeSpan.FromMinutes(1);
        log.Update(Device, Playing(Item("Film")), resume);
        TickEvery5s(log, resume, 20);
        Assert.Equal(2, Events("session.started").Count());
    }

    [Fact]
    public void One_step_adds_at_most_two_minutes_of_play()
    {
        var log = NewLog();
        log.Update(Device, Playing(Item("Radio")), T0);
        TickEvery5s(log, T0, 20);
        log.Tick(T0.AddHours(3)); // the PC slept
        log.EndAll(T0.AddHours(3), "plugin_stopped");

        var ended = Assert.Single(Events("session.ended"));
        Assert.Equal(20 + (int)WatchSessionLog.MaxStepSeconds, ended["watchedSec"]);
        Assert.Equal("plugin_stopped", ended["reason"]);
    }

    [Fact]
    public void The_receiver_is_filled_in_at_the_dwell_and_its_volume_averaged()
    {
        var log = NewLog();
        var volume = 30;
        PluginReceiverSnapshot Receiver(string id)
        {
            Assert.Equal("dev-1", id);
            return PluginReceiverSnapshot.Empty with { IsConnected = true, IsPoweredOn = true, Volume = volume, InputSource = "TV", SoundMode = "MOVIE" };
        }

        log.Update(Device, Playing(Item("Show")), T0);
        TickEvery5s(log, T0, 15, Receiver);
        volume = 40;
        TickEvery5s(log, T0.AddSeconds(15), 10, Receiver);
        log.Update(Device, Playing(null), T0.AddSeconds(30));

        var started = Assert.Single(Events("session.started"));
        Assert.Equal("TV", started["receiverInput"]);
        Assert.Equal("MOVIE", started["receiverSoundMode"]);
        var ended = Assert.Single(Events("session.ended"));
        Assert.Equal(36.7, ended["avgVolume"]);
    }

    [Fact]
    public void An_app_run_gives_one_summary_with_the_titles_seen()
    {
        var log = NewLog(appEnded: "test.app_ended");
        log.Update(Device, Playing(Item("A"), "music"), T0);
        TickEvery5s(log, T0, 20);
        log.Update(Device, Playing(Item("B"), "music"), T0.AddSeconds(20));
        TickEvery5s(log, T0.AddSeconds(20), 20);
        log.Update(Device, Playing(null), T0.AddSeconds(40));

        var run = Assert.Single(Events("test.app_ended"));
        Assert.Equal("music", run["app"]);
        Assert.Equal(40, run["durationSec"]);
        Assert.Equal(new[] { "A", "B" }, (List<string>)run["titles"]!);
        Assert.Equal("app_closed", run["reason"]);
        Assert.Equal("Living Room", run["testDevice"]);
    }

    [Fact]
    public void With_a_grace_period_a_close_then_sleep_ends_as_standby_with_the_real_end_time()
    {
        var log = NewLog(appEnded: "test.app_ended", grace: TimeSpan.FromSeconds(35));
        log.Update(Device, Playing(Item("Film"), "tv"), T0);
        TickEvery5s(log, T0, 60);
        log.Update(Device, Playing(null), T0.AddSeconds(60));
        Assert.Empty(Events("session.ended"));

        log.Update(Device, new WatchState(false, null, "standby", IsAsleep: true), T0.AddSeconds(80));

        var ended = Assert.Single(Events("session.ended"));
        Assert.Equal("standby", ended["reason"]);
        Assert.Equal(60, ended["durationSec"]);
        Assert.Equal(T0.AddSeconds(60).ToString("o", System.Globalization.CultureInfo.InvariantCulture), ended["endedAt"]);
        Assert.Equal("standby", Assert.Single(Events("test.app_ended"))["reason"]);
    }

    [Fact]
    public void With_a_grace_period_no_sleep_in_time_ends_as_app_closed()
    {
        var log = NewLog(appEnded: "test.app_ended", grace: TimeSpan.FromSeconds(35));
        log.Update(Device, Playing(Item("Film"), "tv"), T0);
        TickEvery5s(log, T0, 60);
        log.Update(Device, Playing(null), T0.AddSeconds(60));
        TickEvery5s(log, T0.AddSeconds(60), 30);
        Assert.Empty(Events("session.ended"));

        log.Tick(T0.AddSeconds(95));
        Assert.Equal("app_closed", Assert.Single(Events("session.ended"))["reason"]);
        Assert.Equal("app_closed", Assert.Single(Events("test.app_ended"))["reason"]);
    }

    [Fact]
    public void Device_fields_go_into_the_payload_and_end_all_can_end_one_device()
    {
        var log = NewLog();
        var pair = new WatchDevice("pair", "Pair", "HomePod", [new("speakers", "Left, Right")]);
        log.Update(pair, Playing(Item("Song")), T0);
        log.Update(Device, Playing(Item("Other")), T0);
        TickEvery5s(log, T0, 20);

        log.EndAll(T0.AddSeconds(20), "device_disabled", "PAIR");

        var ended = Assert.Single(Events("session.ended"));
        Assert.Equal("Left, Right", ended["speakers"]);
        Assert.Equal("device_disabled", ended["reason"]);
        Assert.Equal(2, Events("session.started").Count());
    }
}
