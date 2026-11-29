using System.Text.Json;
using Denon.App.Core.Models;
using Denon.App.Core.Plugins;
using Denon.App.Core.Services;
using Xunit;

namespace Denon.App.Core.Tests;

/// <summary>
/// The event monitor writes what really changed: a zone 2 or sound mode flip that goes back at once, and a moment
/// while the app stops, are not changes. Sessions a crash left open are closed at the next start.
/// </summary>
public sealed class EventNoiseTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "denon-noise-" + Guid.NewGuid().ToString("N")[..8]);

    public EventNoiseTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private sealed record Rig(EventTelemetryMonitorService Monitor, ReceiverStateStore State, EventTelemetryLog Telemetry, List<RoomEvent> Seen, IDisposable Cleanup);

    private async Task<Rig> CreateRigAsync()
    {
        var log = new AppLogStore(Path.Combine(_tempDir, "app.log"));
        var store = new AppSettingsStore(log, Path.Combine(_tempDir, "settings.json"));
        await store.InitializeAsync();
        var bus = new RoomEventBus(log);
        var telemetry = new EventTelemetryLog(store, log, bus, Path.Combine(_tempDir, "events"));
        var state = new ReceiverStateStore();
        var controller = new ReceiverController(new Heos.HeosClient(), new Heos.DenonAvrClient(), store, state, telemetry, log);
        var ytMedia = new YouTubeMediaService(store, log);
        var relay = new LocalAudioRelayServer(ytMedia, store, log);
        var ytQueue = new YouTubeQueueService(relay, controller, state, log);
        var plugins = new PluginHostService([], store, state, controller, telemetry, log);
        var monitor = new EventTelemetryMonitorService(telemetry, store, state, ytQueue, plugins, log);
        var seen = new List<RoomEvent>();
        var sub = bus.Subscribe(e => { lock (seen) seen.Add(e); });
        return new Rig(monitor, state, telemetry, seen, new Cleanup(() =>
        {
            sub.Dispose();
            monitor.Dispose();
            ytQueue.Dispose();
            relay.Dispose();
            telemetry.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(3));
            bus.Dispose();
        }));
    }

    private sealed class Cleanup(Action action) : IDisposable
    {
        public void Dispose() => action();
    }

    private static readonly ReceiverPlayerInfo Player = new("Living Room", 1, "Denon AVR-X2400H", "1.0", "192.168.1.3", "wired", 1, "SER");
    private static readonly NowPlayingMedia Media = new("station", "P8 Jazz", "", "", "", "", "", null, null);

    private static void Show(Rig rig, bool zone2 = true, string soundMode = "MCH STEREO", bool muted = false, int volume = 30)
    {
        rig.State.UpdateStatus(new ReceiverStatus(Player, "play", volume, muted, Media, DateTimeOffset.Now,
            IsPoweredOn: true, IsMainZoneOn: true, InputSource: "TV", SoundMode: soundMode, IsZone2On: zone2, VolumeExact: volume));
        rig.Monitor.ProcessReceiverSnapshot(rig.State.Snapshot);
    }

    /// <summary>
    /// The bus delivers on its own task, in order: once a marker written now has arrived, every event before it has too.
    /// </summary>
    private static async Task DeliveredAsync(Rig rig)
    {
        var marker = Guid.NewGuid().ToString("N");
        rig.Telemetry.Record("control", "test", "test.marker", "test", new Dictionary<string, object?> { ["id"] = marker });
        var until = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < until)
        {
            lock (rig.Seen)
            {
                if (rig.Seen.Any(e => e.Event == "test.marker" && e.GetText("id") == marker))
                {
                    return;
                }
            }

            await Task.Delay(20);
        }

        Assert.Fail("The event bus did not deliver within 10 s.");
    }

    private static List<string> Events(Rig rig)
    {
        lock (rig.Seen)
        {
            return rig.Seen.Select(static e => e.Event).ToList();
        }
    }

    [Fact]
    public async Task A_flip_that_goes_back_at_once_is_not_written()
    {
        var rig = await CreateRigAsync();
        using var _ = rig.Cleanup;

        Show(rig);                                    // the first state
        Show(rig, zone2: false, muted: true);         // the receiver switching inputs
        Show(rig, zone2: true, muted: false);         // …and back
        Show(rig, soundMode: "DOLBY D+");             // an ad in Dolby
        Show(rig, soundMode: "MCH STEREO");           // the programme again
        rig.Monitor.EvaluateHeldChanges(DateTimeOffset.UtcNow.AddMinutes(1));
        await DeliveredAsync(rig);

        Assert.DoesNotContain("zone2.changed", Events(rig));
        Assert.DoesNotContain("mute.changed", Events(rig));
        Assert.DoesNotContain("sound_mode.changed", Events(rig));
    }

    [Fact]
    public async Task A_change_that_holds_is_written_once_from_where_it_started()
    {
        var rig = await CreateRigAsync();
        using var _ = rig.Cleanup;

        Show(rig);
        Show(rig, soundMode: "DOLBY D+");
        Show(rig, soundMode: "DOLBY SURROUND");
        rig.Monitor.EvaluateHeldChanges(DateTimeOffset.UtcNow); // not held long enough yet
        await DeliveredAsync(rig);
        Assert.DoesNotContain("sound_mode.changed", Events(rig));

        rig.Monitor.EvaluateHeldChanges(DateTimeOffset.UtcNow + EventTelemetryMonitorService.SoundModeHold + TimeSpan.FromSeconds(1));
        await DeliveredAsync(rig);

        RoomEvent changed;
        lock (rig.Seen)
        {
            changed = Assert.Single(rig.Seen, e => e.Event == "sound_mode.changed");
        }

        Assert.Equal("MCH STEREO", changed.GetText("from"));
        Assert.Equal("DOLBY SURROUND", changed.GetText("to"));
    }

    [Fact]
    public async Task Sessions_a_crash_left_open_are_closed_at_the_last_time_seen()
    {
        var rig = await CreateRigAsync();
        using var _ = rig.Cleanup;
        var lastSeen = DateTimeOffset.UtcNow.AddHours(-2);
        File.WriteAllText(rig.Telemetry.OpenSessionsPath, JsonSerializer.Serialize(new
        {
            lastSeenUtc = lastSeen,
            sessions = new[]
            {
                new
                {
                    device = "avr",
                    origin = "external",
                    startedUtc = lastSeen.AddHours(-3),
                    data = new Dictionary<string, object?> { ["kind"] = "avr_input", ["title"] = "TV Audio", ["input"] = "TV", ["channelNumber"] = 5, ["avgVolume"] = 47.5 },
                },
            },
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

        rig.Monitor.CloseSessionsLeftOpen();
        await DeliveredAsync(rig);

        RoomEvent ended;
        lock (rig.Seen)
        {
            ended = Assert.Single(rig.Seen, e => e.Event == "session.ended");
        }

        Assert.Equal("app_crashed", ended.GetText("reason"));
        Assert.Equal("TV Audio", ended.GetText("title"));
        Assert.Equal("10800", ended.GetText("durationSec"));
        Assert.IsType<long>(ended.Data!["channelNumber"]); // a whole number stays whole (not 5.0)
        Assert.Equal(47.5, Assert.IsType<double>(ended.Data["avgVolume"]));
        Assert.Equal(lastSeen, ended.Timestamp);
        Assert.False(File.Exists(rig.Telemetry.OpenSessionsPath));
    }

    [Fact]
    public async Task A_recovered_receiver_input_does_not_count_programmes_that_already_ended()
    {
        var rig = await CreateRigAsync();
        using var _ = rig.Cleanup;
        var lastSeen = DateTimeOffset.UtcNow.AddHours(-1);

        // TV Audio for 80 min: a 60 min programme that ended, then 20 min of the next one when the app crashed.
        File.WriteAllText(rig.Telemetry.OpenSessionsPath, JsonSerializer.Serialize(new
        {
            lastSeenUtc = lastSeen,
            sessions = new object[]
            {
                new
                {
                    device = "avr", origin = "external", startedUtc = lastSeen.AddMinutes(-80),
                    data = new Dictionary<string, object?> { ["kind"] = "avr_input", ["title"] = "TV Audio", ["input"] = "TV" },
                },
                new
                {
                    device = "lg-tv", origin = "external", startedUtc = lastSeen.AddMinutes(-20),
                    data = new Dictionary<string, object?> { ["kind"] = "tv_channel", ["title"] = "DR1" },
                },
            },
            closed = new[]
            {
                new { label = "tv_channel:lg-tv", kind = "tv_channel", title = "TV 2", input = "", start = lastSeen.AddMinutes(-80), end = (DateTimeOffset?)lastSeen.AddMinutes(-20) },
            },
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

        rig.Monitor.CloseSessionsLeftOpen();
        await DeliveredAsync(rig);

        RoomEvent receiver;
        lock (rig.Seen)
        {
            receiver = Assert.Single(rig.Seen, static e => e.Event == "session.ended" && e.Device == "avr");
        }

        Assert.Equal("4800", receiver.GetText("durationSec"));
        Assert.Equal("0", receiver.GetText("exclusiveSec")); // both programmes covered it
    }

    [Fact]
    public async Task A_recovered_receiver_input_is_covered_by_a_cast_that_a_plugin_closes_later()
    {
        var rig = await CreateRigAsync();
        using var _ = rig.Cleanup;
        var lastSeen = DateTimeOffset.UtcNow.AddHours(-1);

        // A Chromecast on the receiver's MPLAY input played for an hour; the app saved the cast as open (as ended then).
        File.WriteAllText(rig.Telemetry.OpenSessionsPath, JsonSerializer.Serialize(new
        {
            lastSeenUtc = lastSeen,
            sessions = new[]
            {
                new
                {
                    device = "avr", origin = "external", startedUtc = lastSeen.AddHours(-1),
                    data = new Dictionary<string, object?> { ["kind"] = "avr_input", ["title"] = "Media Player", ["input"] = "MPLAY" },
                },
            },
            closed = new[]
            {
                new { label = "cast:Stue", kind = "cast", title = "Show", input = "MPLAY", start = lastSeen.AddHours(-1), end = (DateTimeOffset?)lastSeen },
            },
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

        rig.Monitor.CloseSessionsLeftOpen();

        // Then the Chromecast plugin closes its own session, at the time it last saw it.
        rig.Telemetry.Record(EventTelemetryLog.StreamMedia, "chromecast", "session.ended", "external", new Dictionary<string, object?>
        {
            ["kind"] = "cast", ["title"] = "Show", ["castDevice"] = "Stue", ["receiverInput"] = "MPLAY",
            ["durationSec"] = 3600, ["watchedSec"] = 3600, ["reason"] = "app_crashed",
        }, at: lastSeen);
        await DeliveredAsync(rig);

        List<RoomEvent> ended;
        lock (rig.Seen)
        {
            ended = rig.Seen.Where(static e => e.Event == "session.ended").ToList();
        }

        Assert.Equal("0", Assert.Single(ended, static e => e.Device == "avr").GetText("exclusiveSec")); // the cast covered it
        Assert.Equal("3600", Assert.Single(ended, static e => e.Device == "chromecast").GetText("exclusiveSec"));
    }

    [Fact]
    public async Task The_checkpoint_keeps_a_plugins_open_session_as_ended_at_the_last_save()
    {
        var rig = await CreateRigAsync();
        using var _ = rig.Cleanup;
        var now = DateTimeOffset.UtcNow;
        rig.Telemetry.Record(EventTelemetryLog.StreamMedia, "chromecast", "session.started", "external", new Dictionary<string, object?>
        {
            ["kind"] = "cast", ["title"] = "Show", ["castDevice"] = "Stue", ["receiverInput"] = "MPLAY", ["dwellConfirmedSec"] = 15,
        }, at: now.AddMinutes(-10));

        rig.Monitor.SaveOpenSessions(now);

        using var file = JsonDocument.Parse(File.ReadAllText(rig.Telemetry.OpenSessionsPath));
        var cast = Assert.Single(file.RootElement.GetProperty("closed").EnumerateArray());
        Assert.Equal("cast:Stue", cast.GetProperty("label").GetString());
        Assert.Equal("MPLAY", cast.GetProperty("input").GetString());
        Assert.Equal(now, cast.GetProperty("end").GetDateTimeOffset());
        Assert.Empty(file.RootElement.GetProperty("sessions").EnumerateArray()); // the plugin closes it itself
    }

    [Fact]
    public async Task A_cast_a_plugin_closes_after_a_crash_sees_the_live_tv_the_app_closed_first()
    {
        var rig = await CreateRigAsync();
        using var _ = rig.Cleanup;
        var lastSeen = DateTimeOffset.UtcNow.AddHours(-1);

        // Live TV for an hour while a cast played unseen in the background.
        File.WriteAllText(rig.Telemetry.OpenSessionsPath, JsonSerializer.Serialize(new
        {
            lastSeenUtc = lastSeen,
            sessions = new[]
            {
                new
                {
                    device = "lg-tv", origin = "external", startedUtc = lastSeen.AddHours(-1),
                    data = new Dictionary<string, object?> { ["kind"] = "tv_channel", ["title"] = "DR1" },
                },
            },
            closed = new[]
            {
                new { label = "cast:Stue", kind = "cast", title = "Show", input = "", start = lastSeen.AddHours(-1), end = (DateTimeOffset?)lastSeen },
            },
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

        rig.Monitor.CloseSessionsLeftOpen();
        rig.Telemetry.Record(EventTelemetryLog.StreamMedia, "chromecast", "session.ended", "external", new Dictionary<string, object?>
        {
            ["kind"] = "cast", ["title"] = "Show", ["castDevice"] = "Stue",
            ["durationSec"] = 3600, ["watchedSec"] = 3600, ["reason"] = "app_crashed",
        }, at: lastSeen);
        await DeliveredAsync(rig);

        List<RoomEvent> ended;
        lock (rig.Seen)
        {
            ended = rig.Seen.Where(static e => e.Event == "session.ended").ToList();
        }

        Assert.Equal("3600", Assert.Single(ended, static e => e.Device == "lg-tv").GetText("exclusiveSec"));
        Assert.Equal("0", Assert.Single(ended, static e => e.Device == "chromecast").GetText("exclusiveSec")); // the TV showed DR1
    }

    [Fact]
    public async Task A_recovered_receiver_input_under_the_tv_is_not_counted_twice()
    {
        var rig = await CreateRigAsync();
        using var _ = rig.Cleanup;
        var lastSeen = DateTimeOffset.UtcNow.AddHours(-1);
        object Open(string device, string kind, string title) => new
        {
            device,
            origin = "external",
            startedUtc = lastSeen.AddHours(-2),
            data = new Dictionary<string, object?> { ["kind"] = kind, ["title"] = title, ["input"] = kind == "avr_input" ? "TV" : null },
        };

        // Saved as the monitor saves them: the receiver first.
        File.WriteAllText(rig.Telemetry.OpenSessionsPath, JsonSerializer.Serialize(new
        {
            lastSeenUtc = lastSeen,
            sessions = new[] { Open("avr", "avr_input", "TV Audio"), Open("lg-tv", "tv_channel", "DR1") },
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

        rig.Monitor.CloseSessionsLeftOpen();
        await DeliveredAsync(rig);

        List<RoomEvent> ended;
        lock (rig.Seen)
        {
            ended = rig.Seen.Where(static e => e.Event == "session.ended").ToList();
        }

        Assert.Equal(2, ended.Count);
        Assert.Equal("lg-tv", ended[0].Device);
        Assert.Equal("7200", ended[0].GetText("exclusiveSec"));
        Assert.Equal("avr", ended[1].Device);
        Assert.Equal("0", ended[1].GetText("exclusiveSec")); // the TV covered it
    }
}
