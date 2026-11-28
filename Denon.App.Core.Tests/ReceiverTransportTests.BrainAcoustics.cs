using Denon.App.Core.Heos;
using Denon.App.Core.Mcp;
using Denon.App.Core.Plugins;
using Denon.App.Core.Services;
using Xunit;

namespace Denon.App.Core.Tests;

/// <summary>
/// The Brain keeps its acoustics from the PS/DIM pushes in the kept state, and reads them from the receiver only when
/// <see cref="AcousticsCheckSchedule"/> says (not every 90 s).
/// </summary>
public sealed partial class ReceiverTransportTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 28, 20, 0, 0, TimeSpan.Zero);

    [Fact]
    public void The_acoustics_are_read_first_and_then_only_at_the_slow_check()
    {
        var schedule = new AcousticsCheckSchedule();
        Assert.True(schedule.IsDue(T0, hasAcoustics: false, linkGeneration: 3, input: "TV"));
        schedule.Started(T0);
        schedule.Read(3, "TV");

        // Same link, same input: the pushes keep the acoustics current.
        var later = T0 + TimeSpan.FromMinutes(5);
        Assert.False(schedule.IsDue(later, hasAcoustics: true, linkGeneration: 3, input: "TV"));
        Assert.False(schedule.IsDue(T0 + AcousticsCheckSchedule.SlowCheck - TimeSpan.FromSeconds(1), true, 3, "TV"));
        Assert.True(schedule.IsDue(T0 + AcousticsCheckSchedule.SlowCheck, true, 3, "TV"));
    }

    [Theory]
    [InlineData(4L, "TV")]     // A new link: the pushes of the gap are lost.
    [InlineData(0L, "TV")]     // No link held: no pushes come.
    [InlineData(3L, "GAME")]   // Another input: some settings are kept per input.
    public void A_new_link_no_link_or_another_input_reads_again_after_the_gap(long link, string input)
    {
        var schedule = new AcousticsCheckSchedule();
        schedule.Started(T0);
        schedule.Read(3, "TV");

        Assert.False(schedule.IsDue(T0 + AcousticsCheckSchedule.MinimumGap - TimeSpan.FromSeconds(1), true, link, input));
        Assert.True(schedule.IsDue(T0 + AcousticsCheckSchedule.MinimumGap, true, link, input));
    }

    [Fact]
    public void A_failed_read_waits_the_gap_and_then_tries_again()
    {
        var schedule = new AcousticsCheckSchedule();
        schedule.Started(T0); // Fails: no Read.

        Assert.False(schedule.IsDue(T0 + TimeSpan.FromSeconds(30), hasAcoustics: false, linkGeneration: 3, input: "TV"));
        Assert.True(schedule.IsDue(T0 + AcousticsCheckSchedule.MinimumGap, hasAcoustics: false, linkGeneration: 3, input: "TV"));
    }

    [Fact]
    public async Task The_brain_reads_the_acoustics_once_and_takes_the_pushes()
    {
        using var avr = new FakeAvr();
        using var heos = new FakeHeos();
        avr.Replies["PSMULTEQ: ?"] = "PSMULTEQ:AUDYSSEY\r";
        avr.Replies["PSDYNVOL ?"] = "PSDYNVOL MED\r";
        avr.Replies["DIM ?"] = "DIM BRI\r";
        var (controller, state, telemetry, store, log) = await CreateRigAsync(avr, heos);
        var ytMedia = new YouTubeMediaService(store, log);
        using var relay = new LocalAudioRelayServer(ytMedia, store, log);
        using var queue = new YouTubeQueueService(relay, controller, state, log);
        var plugins = new PluginHostService([], store, state, controller, telemetry, log);
        var heosEvents = new HeosEventListenerService(store, state, controller, log);
        var brain = new RoomIntelligenceService(state, controller, store, plugins, queue, heosEvents, log, Path.Combine(_tempDir, "room-habits.json"));

        await controller.RefreshAsync(); // The receiver is on: the Brain reads the acoustics.
        await WaitUntilAsync(() => state.Snapshot.Acoustics is not null, "the Brain's first acoustic read");
        Assert.Equal("MED", state.Snapshot.Acoustics!.DynamicVolume);

        for (var i = 0; i < 3; i++)
        {
            await controller.RefreshAsync();
        }

        await avr.PushAsync("PSDYNVOL OFF\r"); // Changed on the remote's menu.
        await WaitUntilAsync(() => state.Snapshot.Acoustics?.DynamicVolume == "OFF", "the pushed Dynamic Volume");
        await controller.RefreshAsync();
        await Task.Delay(200); // A read the Brain would start runs on the thread pool.

        Assert.Equal(1, Sent(avr, "PSMULTEQ: ?")); // One read only: the push did the rest.
        // The Brain's room state has the pushed value (it kept its own copy of the last read before).
        var roomState = System.Text.Json.JsonSerializer.Serialize(brain.BuildRoomStatePayload());
        Assert.Contains("\"dynamicVolume\":\"OFF\"", roomState);

        await telemetry.DisposeAsync();
    }
}
