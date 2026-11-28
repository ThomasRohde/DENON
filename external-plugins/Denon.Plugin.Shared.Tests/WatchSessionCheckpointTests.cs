using System.IO;
using Denon.Plugin.Shared.Sessions;
using Xunit;

namespace Denon.Plugin.Shared.Tests;

/// <summary>
/// The crash checkpoint of the external plugins' sessions: what is open is saved every minute (and right after a
/// session starts or ends), a clean stop deletes it, and the next start closes what a crash left open, at the time it
/// was last seen, with <c>reason: "app_crashed"</c>.
/// </summary>
public sealed class WatchSessionCheckpointTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 28, 20, 0, 0, TimeSpan.Zero);
    private static readonly WatchDevice Device = new("dev-1", "Living Room", "Model X");

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "denon-checkpoint-" + Guid.NewGuid().ToString("N"));
    private readonly List<(string Name, Dictionary<string, object?> Data)> _events = [];
    private readonly List<(string Name, Dictionary<string, object?> Data, DateTimeOffset At)> _recovered = [];
    private bool _loggingEnabled = true;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private string FilePath => Path.Combine(_dir, WatchSessionCheckpoint.FileName);

    private (WatchSessionLog Log, WatchSessionCheckpoint Checkpoint) NewRun(string? appEnded = null, TimeSpan grace = default)
    {
        var log = new WatchSessionLog((name, data) => _events.Add((name, data)), new WatchSessionKind("test", "testDevice", "testModel", appEnded, grace));
        return (log, new WatchSessionCheckpoint(_dir, log, () => _loggingEnabled));
    }

    private (string Name, Dictionary<string, object?> Data, DateTimeOffset At)? CloseLeftOpen(WatchSessionCheckpoint checkpoint)
    {
        _recovered.Clear();
        checkpoint.CloseLeftOpen((name, data, at) => _recovered.Add((name, data, at)));
        return _recovered.Count > 0 ? _recovered[0] : null;
    }

    private static WatchItem Item(string title) => new("app.Music", "Music", "id.Music") { Title = title };

    private static WatchState Playing(WatchItem? item, string? appRun = null) =>
        new(true, item, "app_closed", AppRunKey: appRun, AppRunName: appRun, AppRunId: appRun);

    /// <summary>The plugin's tick loop: the log's tick, then the checkpoint's, every 5 s.</summary>
    private static void Run(WatchSessionLog log, WatchSessionCheckpoint checkpoint, DateTimeOffset from, int seconds)
    {
        for (var s = 5; s <= seconds; s += 5)
        {
            log.Tick(from.AddSeconds(s));
            checkpoint.Tick(from.AddSeconds(s));
        }
    }

    [Fact]
    public void A_crash_leaves_the_open_session_and_the_next_start_closes_it_when_it_was_last_seen()
    {
        var (log, checkpoint) = NewRun();
        checkpoint.CloseLeftOpen((_, _, _) => { });
        log.Update(Device, Playing(Item("Song")), T0);
        Run(log, checkpoint, T0, 150); // started at 15 s (saved at once), saved again at 75 s and 135 s
        Assert.Single(_events, e => e.Name == "session.started");
        Assert.True(File.Exists(FilePath));

        // The app crashes here: no StopAsync, no session.ended. The next start:
        var (_, next) = NewRun();
        var ended = CloseLeftOpen(next);

        Assert.NotNull(ended);
        Assert.Equal("session.ended", ended.Value.Name);
        Assert.Equal(T0.AddSeconds(135), ended.Value.At);
        Assert.Equal(WatchSessionCheckpoint.CrashReason, ended.Value.Data["reason"]);
        Assert.Equal("Song", ended.Value.Data["title"]);
        Assert.Equal("Living Room", ended.Value.Data["testDevice"]);
        Assert.Equal(135L, ended.Value.Data["durationSec"]);
        Assert.Equal(135L, ended.Value.Data["watchedSec"]);
        Assert.Equal(true, ended.Value.Data["hasTitle"]);
        Assert.Single(_recovered);
        Assert.False(File.Exists(FilePath));
        Assert.Null(CloseLeftOpen(next)); // Once only.
    }

    [Fact]
    public void A_clean_stop_leaves_nothing_to_close()
    {
        var (log, checkpoint) = NewRun();
        checkpoint.CloseLeftOpen((_, _, _) => { });
        log.Update(Device, Playing(Item("Song")), T0);
        Run(log, checkpoint, T0, 90);
        Assert.True(File.Exists(FilePath));

        log.EndAll(T0.AddSeconds(91), "plugin_stopped");
        checkpoint.Clear();
        checkpoint.Tick(T0.AddSeconds(95)); // A tick that runs late does not bring it back.

        Assert.False(File.Exists(FilePath));
        Assert.Null(CloseLeftOpen(NewRun().Checkpoint));
    }

    [Fact]
    public void A_session_that_ended_before_the_crash_is_not_closed_again()
    {
        var (log, checkpoint) = NewRun();
        checkpoint.CloseLeftOpen((_, _, _) => { });
        log.Update(Device, Playing(Item("Song")), T0);
        Run(log, checkpoint, T0, 60);
        log.Update(Device, Playing(null), T0.AddSeconds(62)); // The app closed: session.ended. A crash comes now.

        Assert.Single(_events, e => e.Name == "session.ended");
        Assert.False(File.Exists(FilePath)); // Saved at once, not at the next tick: nothing open, nothing kept.
        Assert.Null(CloseLeftOpen(NewRun().Checkpoint));
    }

    [Fact]
    public void The_file_no_longer_holds_a_session_when_its_end_is_written()
    {
        var fileHadIt = new List<bool>();
        WatchSessionCheckpoint? checkpoint = null;
        var log = new WatchSessionLog((name, _) =>
        {
            if (name == "session.ended")
            {
                fileHadIt.Add(File.Exists(FilePath)); // A crash right after this write must not replay it.
            }
        }, new WatchSessionKind("test", "testDevice", "testModel", null));
        checkpoint = new WatchSessionCheckpoint(_dir, log, () => true);

        log.Update(Device, Playing(Item("Song")), T0);
        Run(log, checkpoint, T0, 30);
        Assert.True(File.Exists(FilePath));
        log.Update(Device, Playing(Item("Next song")), T0.AddSeconds(32)); // switched

        Assert.Equal([false], fileHadIt);
    }

    [Fact]
    public void A_late_tick_does_not_bring_back_a_session_that_ended_meanwhile()
    {
        var (log, checkpoint) = NewRun();
        log.Update(Device, Playing(Item("Song")), T0);
        Run(log, checkpoint, T0, 30);
        var stale = log.OpenEnds(T0.AddSeconds(31), WatchSessionCheckpoint.CrashReason, out var staleVersion);
        Assert.Single(stale);

        log.Update(Device, Playing(null), T0.AddSeconds(32)); // ended and saved at once
        checkpoint.Tick(T0.AddSeconds(200)); // a minute later: builds the list again, from the newer state

        Assert.True(log.Version > staleVersion);
        Assert.False(File.Exists(FilePath));
    }

    [Fact]
    public void An_item_within_its_dwell_is_not_a_session_yet()
    {
        var (log, checkpoint) = NewRun();
        log.Update(Device, Playing(Item("Song")), T0);
        log.Tick(T0.AddSeconds(5));
        checkpoint.Tick(T0.AddSeconds(5));

        Assert.False(File.Exists(FilePath));
    }

    [Fact]
    public void While_event_logging_is_off_nothing_stays_on_disk()
    {
        var (log, checkpoint) = NewRun();
        log.Update(Device, Playing(Item("Song")), T0);
        Run(log, checkpoint, T0, 30);
        Assert.True(File.Exists(FilePath));

        _loggingEnabled = false;
        Run(log, checkpoint, T0.AddSeconds(30), 120);

        Assert.False(File.Exists(FilePath));
    }

    [Fact]
    public void The_app_run_summary_is_closed_too_with_its_titles()
    {
        var (log, checkpoint) = NewRun(appEnded: "test.app_ended");
        log.Update(Device, Playing(Item("Song"), appRun: "Music"), T0);
        Run(log, checkpoint, T0, 80); // saved at 15 s (started) and 75 s

        CloseLeftOpen(NewRun(appEnded: "test.app_ended").Checkpoint);

        Assert.Equal(["session.ended", "test.app_ended"], _recovered.Select(r => r.Name));
        var run = _recovered[1];
        Assert.Equal(T0.AddSeconds(75), run.At);
        Assert.Equal(WatchSessionCheckpoint.CrashReason, run.Data["reason"]);
        Assert.Equal("Music", run.Data["app"]);
        Assert.Equal(["Song"], Assert.IsType<List<object?>>(run.Data["titles"]));
    }

    [Fact]
    public void A_deferred_end_keeps_its_own_time_and_reason()
    {
        // The Apple TV waits up to 35 s after an app closes to tell "standby" from "app_closed".
        var (log, checkpoint) = NewRun(grace: TimeSpan.FromSeconds(35));
        log.Update(Device, Playing(Item("Show")), T0);
        Run(log, checkpoint, T0, 60);
        log.Update(Device, Playing(null), T0.AddSeconds(62)); // The deferral changed what is open: saved at once.

        var ended = CloseLeftOpen(NewRun(grace: TimeSpan.FromSeconds(35)).Checkpoint);

        Assert.NotNull(ended);
        Assert.Equal(T0.AddSeconds(62), ended.Value.At);
        Assert.Equal("app_closed", ended.Value.Data["reason"]);
        Assert.Equal(62L, ended.Value.Data["durationSec"]);
        Assert.Single(_recovered);
    }

    [Fact]
    public void A_damaged_file_is_dropped()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(FilePath, "{ not json");

        Assert.Null(CloseLeftOpen(NewRun().Checkpoint));
        Assert.False(File.Exists(FilePath));
    }
}
