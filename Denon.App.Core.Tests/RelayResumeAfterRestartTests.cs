using Denon.App.Core.Heos;
using Denon.App.Core.Infrastructure;
using Denon.App.Core.Media;
using Denon.App.Core.Models;
using Denon.App.Core.Services;
using Denon.App.Desktop.Services;
using Xunit;

namespace Denon.App.Core.Tests;

/// <summary>
/// A YouTube or Jukebox track that was casting when the app closed (an update, a crash) is cast again after the
/// restart when the receiver still reports the app's relay stream, so the title, cover and synced meters come back.
/// Both queues share one rule (<see cref="RelayRestartResume"/>), and only one of them ever resumes.
/// </summary>
public sealed class RelayResumeAfterRestartTests : IDisposable
{
    private static readonly ReceiverPlayerInfo Player = new("Denon AVR-X2400H", 101, "Denon AVR-X2400H", "3.1", "192.168.1.3", "wired", 1, "SER");

    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "denon-relay-resume-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly List<IDisposable> _disposables = [];

    private string QueueDir => Path.Combine(_tempDir, "queues");

    private static ReceiverStatus Status(
        bool on = true, string input = "NET", string playState = "play", string song = "Url Stream", bool avrConfirmed = true) =>
        new(
            Player, playState, 40, false,
            new NowPlayingMedia("song", song, "Url Stream", song == "Url Stream" ? "Url Stream" : "Artist", "", "1", "1", 1, 1024),
            DateTimeOffset.Now,
            IsPoweredOn: on, IsMainZoneOn: on, InputSource: input, SoundMode: "STEREO", IsAvrConfirmed: avrConfirmed);

    private static ReceiverStateSnapshot Snapshot(
        bool connected = true, bool on = true, string input = "NET", string playState = "play",
        string song = "Url Stream", bool avrConfirmed = true) => new()
    {
        IsConnected = connected,
        Status = Status(on, input, playState, song, avrConfirmed),
    };

    // ---- The shared rule ----

    [Fact]
    public void The_relay_stream_still_playing_after_a_restart_resumes_the_track() =>
        Assert.True(RelayRestartResume.ShouldResume(Snapshot(), lastSourceWasStation: false));

    [Fact]
    public void A_HEOS_speaker_without_the_AVR_protocol_resumes_too() =>
        Assert.True(RelayRestartResume.ShouldResume(Snapshot(on: false, input: "", avrConfirmed: false), false));

    [Theory]
    [InlineData(false, true, "NET", "play", "Url Stream")] // not connected
    [InlineData(true, false, "NET", "play", "Url Stream")] // standby
    [InlineData(true, true, "TV", "play", "Url Stream")] // another input
    [InlineData(true, true, "NET", "stop", "Url Stream")] // HEOS gave up on the dead stream
    [InlineData(true, true, "NET", "pause", "Url Stream")]
    [InlineData(true, true, "NET", "play", "Money")] // a real title: another app or service plays
    public void Anything_else_does_not_resume(bool connected, bool on, string input, string playState, string song) =>
        Assert.False(RelayRestartResume.ShouldResume(Snapshot(connected, on, input, playState, song), false));

    [Fact]
    public void A_station_the_app_started_last_resumes_as_radio_not_as_a_relay_track() =>
        Assert.False(RelayRestartResume.ShouldResume(Snapshot(), lastSourceWasStation: true));

    [Fact]
    public void A_partial_state_keeps_the_entry_waiting_and_the_window_drops_it()
    {
        var controller = CreateController(out _, out _);
        var resume = new RelayRestartResume();
        resume.Arm("e1", nowMs: 1_000);

        Assert.Null(resume.TryTake(Snapshot(playState: "stop"), controller, nowMs: 2_000));
        Assert.Equal("e1", resume.PendingEntryId); // the first reads can be partial

        Assert.Null(resume.TryTake(Snapshot(), controller, nowMs: 1_000 + RelayRestartResume.WindowMs + 1));
        Assert.Null(resume.PendingEntryId); // too late: the stream the user hears is not the app's any more
    }

    [Fact]
    public void Only_one_queue_resumes_once_per_run()
    {
        var controller = CreateController(out _, out _);
        var jukebox = new RelayRestartResume();
        var youTube = new RelayRestartResume();
        jukebox.Arm("t1", 0);
        youTube.Arm("e1", 0);

        Assert.Equal("t1", jukebox.TryTake(Snapshot(), controller, 10)?.EntryId);
        Assert.Null(youTube.TryTake(Snapshot(), controller, 10));
        Assert.Null(youTube.PendingEntryId);

        jukebox.Arm("t2", 20); // even a second entry in the same run never resumes
        Assert.Null(jukebox.TryTake(Snapshot(), controller, 30));
    }

    [Fact]
    public void Another_cast_station_or_source_cancels_a_resume_cast_on_its_way()
    {
        var controller = CreateController(out _, out _);
        var resume = new RelayRestartResume();
        resume.Arm("t1", 0);
        var (_, token) = resume.TryTake(Snapshot(), controller, 10)!.Value;

        // The resume's own cast raises RelayStreamStarting: that must not stop it.
        resume.CancelPending();
        Assert.False(token.IsCancellationRequested);

        // The other queue's StopSession, a station (NonRelaySourceActivated) or a play on this queue.
        resume.Cancel();
        Assert.True(token.IsCancellationRequested);
    }

    [Fact]
    public void A_finished_resume_cast_is_not_cancelled_later()
    {
        var controller = CreateController(out _, out _);
        var resume = new RelayRestartResume();
        resume.Arm("t1", 0);
        var (_, token) = resume.TryTake(Snapshot(), controller, 10)!.Value;

        resume.Finish(token);
        resume.Cancel();

        Assert.False(token.IsCancellationRequested);
    }

    [Fact]
    public async Task Stopping_the_Jukebox_as_its_resume_starts_casts_nothing()
    {
        SaveJukebox(PlayingTrackId: "t1");
        var controller = CreateController(out var stateStore, out var log);
        var done = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        log.EntryAdded += e =>
        {
            if (e.Message.StartsWith("'One' is not cast again", StringComparison.Ordinal) ||
                e.Message.StartsWith("Could not cast 'One' again", StringComparison.Ordinal))
            {
                done.TrySetResult(e.Message);
            }
        };
        var jukebox = CreateJukebox(controller, stateStore, log);

        // The state change takes the resume and starts its cast in the background; YouTube or PC Cast then stops the
        // Jukebox (here at once, in the same state change) before the cast registers its relay stream.
        stateStore.StateChanged += _ => jukebox.StopSession();
        stateStore.UpdateStatus(Status());

        var message = await done.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.StartsWith("'One' is not cast again: another cast, station or source started first.", message);
        Assert.False(jukebox.IsLocalPlaybackActive);
    }

    // ---- YouTube ----

    [Fact]
    public void The_saved_playing_entry_waits_to_be_cast_again_after_a_restart()
    {
        SaveYouTube(PlayingEntryId: "e2", tracks: [SavedVideo("abcdefghijk", "One", "e1"), SavedVideo("ABCDEFGHIJK", "Two", "e2")]);

        var queue = CreateYouTube(CreateController(out var stateStore, out var log), stateStore, log);

        Assert.Equal("e2", queue.PendingResumeEntryId);
        Assert.Equal(1, queue.Snapshot.CurrentIndex);
        Assert.False(queue.IsYouTubePlaybackActive); // nothing plays until the receiver confirms its stream
    }

    [Fact]
    public void Another_cast_started_first_cancels_the_YouTube_resume()
    {
        SaveYouTube(PlayingEntryId: "e1");
        var queue = CreateYouTube(CreateController(out var stateStore, out var log), stateStore, log);
        Assert.Equal("e1", queue.PendingResumeEntryId);

        // The Jukebox and PC Cast stop the YouTube session before they cast their own relay stream.
        queue.StopSession();

        Assert.Null(queue.PendingResumeEntryId);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("gone")] // the entry is not in the queue
    public void No_playing_entry_means_no_YouTube_resume(string? playingEntryId)
    {
        SaveYouTube(playingEntryId);

        Assert.Null(CreateYouTube(CreateController(out var stateStore, out var log), stateStore, log).PendingResumeEntryId);
    }

    // ---- Jukebox ----

    [Fact]
    public void The_saved_playing_Jukebox_track_waits_to_be_cast_again_after_a_restart()
    {
        SaveJukebox(PlayingTrackId: "t2");

        var jukebox = CreateJukebox(CreateController(out var stateStore, out var log), stateStore, log);

        Assert.Equal("t2", jukebox.PendingResumeTrackId);
        Assert.Equal(1, jukebox.Snapshot.CurrentIndex);
        Assert.False(jukebox.IsLocalPlaybackActive); // nothing plays until the receiver confirms its stream
    }

    [Theory]
    [InlineData(null)]
    [InlineData("gone")] // the track is not in the queue
    public void No_playing_track_means_no_Jukebox_resume(string? playingTrackId)
    {
        SaveJukebox(playingTrackId);

        var jukebox = CreateJukebox(CreateController(out var stateStore, out var log), stateStore, log);

        Assert.Null(jukebox.PendingResumeTrackId);
        Assert.Equal(-1, jukebox.Snapshot.CurrentIndex);
    }

    [Fact]
    public void The_playing_Jukebox_track_is_saved_and_stays_saved_while_it_waits()
    {
        SaveJukebox(PlayingTrackId: "t1");
        var jukebox = CreateJukebox(CreateController(out var stateStore, out var log), stateStore, log);

        jukebox.ToggleShuffle(); // any change saves the queue
        FlushAllStores();

        Assert.Equal("t1", Track(new MediaQueueStore(QueueDir, log)).LoadJukebox()?.PlayingTrackId);
    }

    [Fact]
    public void Stopping_the_Jukebox_cancels_its_resume_and_saves_no_playing_track()
    {
        SaveJukebox(PlayingTrackId: "t1");
        var jukebox = CreateJukebox(CreateController(out var stateStore, out var log), stateStore, log);

        // YouTube and PC Cast stop the Jukebox session before they cast their own relay stream.
        jukebox.StopSession();
        FlushAllStores();

        Assert.Null(jukebox.PendingResumeTrackId);
        Assert.Null(Track(new MediaQueueStore(QueueDir, log)).LoadJukebox()?.PlayingTrackId);
    }

    [Fact]
    public async Task Any_relay_cast_started_first_cancels_both_resumes()
    {
        SaveJukebox(PlayingTrackId: "t1");
        SaveYouTube(PlayingEntryId: "e1");
        var controller = CreateController(out var stateStore, out var log);
        var jukebox = CreateJukebox(controller, stateStore, log);
        var youTube = CreateYouTube(controller, stateStore, log);

        // A cast raises RelayStreamStarting before it sends anything (the cancelled token stops it there).
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            controller.PlayRelayStreamAsync("http://127.0.0.1:1/x.flac", "PC Cast", false, false, new CancellationToken(canceled: true)));

        Assert.Null(jukebox.PendingResumeTrackId);
        Assert.Null(youTube.PendingResumeEntryId);
    }

    [Fact]
    public async Task The_receiver_still_playing_the_relay_stream_resumes_only_the_Jukebox_track()
    {
        SaveJukebox(PlayingTrackId: "t1");
        SaveYouTube(PlayingEntryId: "e1"); // a stale file: only one of the two may ever resume
        var controller = CreateController(out var stateStore, out var log);
        var castTried = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        log.EntryAdded += e =>
        {
            if (e.Message.StartsWith("Could not cast 'One' again", StringComparison.Ordinal))
            {
                castTried.TrySetResult();
            }
        };

        // The Jukebox is made first, so it sees the state first and wins the one resume of this run.
        var jukebox = CreateJukebox(controller, stateStore, log);
        var youTube = CreateYouTube(controller, stateStore, log);

        stateStore.UpdateStatus(Status());

        Assert.Null(jukebox.PendingResumeTrackId);
        Assert.Null(youTube.PendingResumeEntryId);
        var resumes = log.Snapshot().Where(e => e.Message.Contains("is cast again from the start", StringComparison.Ordinal)).ToList();
        Assert.Equal("'One' was casting when the app closed and the receiver still plays its stream: it is cast again from the start.", Assert.Single(resumes).Message);

        // The test has no receiver: the cast fails. Wait for it, so nothing runs after the test.
        await castTried.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }

    // ---- Helpers ----

    private void SaveYouTube(string? PlayingEntryId, IReadOnlyList<SavedYouTubeTrack>? tracks = null)
    {
        var store = Track(new MediaQueueStore(QueueDir, Log()));
        store.SaveYouTube(new SavedYouTubeQueue(
            tracks ?? [SavedVideo("abcdefghijk", "One", "e1")], [], false, YouTubeRepeatMode.Off, PlayingEntryId));
        store.Flush();
    }

    private void SaveJukebox(string? PlayingTrackId)
    {
        var store = Track(new MediaQueueStore(QueueDir, Log()));
        store.SaveJukebox(new SavedJukeboxQueue(
            [SavedFile("t1", "One"), SavedFile("t2", "Two")], false, YouTubeRepeatMode.Off, PlayingTrackId));
        store.Flush();
    }

    private static SavedYouTubeTrack SavedVideo(string videoId, string title, string entryId) =>
        new(videoId, title, "Author", 200, $"https://i.ytimg.com/vi/{videoId}/hqdefault.jpg", entryId);

    // The files do not exist: a restore keeps them, a cast of one fails before it reaches a receiver.
    private SavedLocalTrack SavedFile(string trackId, string title) =>
        new(trackId, Path.Combine(_tempDir, "music", $"{title}.flac"), title, "Artist", 1000, TagsRead: true);

    private void FlushAllStores()
    {
        foreach (var store in _disposables.OfType<MediaQueueStore>())
        {
            store.Flush();
        }
    }

    private AppLogStore Log() => new(Path.Combine(_tempDir, $"app-{Guid.NewGuid():N}.log"));

    private ReceiverController CreateController(out ReceiverStateStore stateStore, out AppLogStore log)
    {
        log = Log();
        var name = Guid.NewGuid().ToString("N")[..6];
        var settings = new AppSettingsStore(log, Path.Combine(_tempDir, $"settings-{name}.json"));
        var telemetry = new EventTelemetryLog(settings, log, new RoomEventBus(log), Path.Combine(_tempDir, $"events-{name}"));
        stateStore = new ReceiverStateStore();
        return new ReceiverController(new HeosClient(), new DenonAvrClient(), settings, stateStore, telemetry, log);
    }

    private LocalAudioRelayServer Relay(AppLogStore log)
    {
        var settings = new AppSettingsStore(log, Path.Combine(_tempDir, $"relay-settings-{Guid.NewGuid():N}.json"));
        return Track(new LocalAudioRelayServer(new YouTubeMediaService(settings, log), settings, log));
    }

    private YouTubeQueueService CreateYouTube(ReceiverController controller, ReceiverStateStore stateStore, AppLogStore log) =>
        Track(new YouTubeQueueService(Relay(log), controller, stateStore, log, Track(new MediaQueueStore(QueueDir, log))));

    private LocalMediaJukeboxService CreateJukebox(ReceiverController controller, ReceiverStateStore stateStore, AppLogStore log) =>
        Track(new LocalMediaJukeboxService(Relay(log), controller, stateStore, log, Track(new MediaQueueStore(QueueDir, log))));

    private T Track<T>(T item)
        where T : IDisposable
    {
        _disposables.Add(item);
        return item;
    }

    public void Dispose()
    {
        foreach (var item in Enumerable.Reverse(_disposables))
        {
            item.Dispose();
        }

        try
        {
            Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
        }
    }
}
