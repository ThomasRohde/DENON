using System.Diagnostics;
using Denon.App.Core.Heos;
using Xunit;

namespace Denon.App.Core.Tests;

/// <summary>
/// Optional status queries a model does not answer (ECO?, SLP?, Z2? and so on) are remembered per link, so a status
/// read does not wait 550 ms for each one every time. Against the fake receiver and a test clock.
/// </summary>
public sealed partial class ReceiverTransportTests
{
    private sealed class QueryClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 11, 28, 20, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static int Sent(FakeAvr avr, string command) =>
        avr.Commands.Count(c => c.Equals(command, StringComparison.OrdinalIgnoreCase));

    [Fact]
    public async Task An_optional_query_the_model_never_answers_is_skipped_after_two_misses()
    {
        using var avr = new FakeAvr();
        avr.Replies.TryRemove("ECO?", out _);
        avr.Replies.TryRemove("SLP?", out _);
        var client = new DenonAvrClient(avr.Port, new QueryClock());

        await client.GetStatusAsync(Loopback(), CancellationToken.None);
        await client.GetStatusAsync(Loopback(), CancellationToken.None);
        Assert.Equal(2, Sent(avr, "ECO?"));

        var watch = Stopwatch.StartNew();
        var status = await client.GetStatusAsync(Loopback(), CancellationToken.None);
        watch.Stop();

        Assert.Equal(2, Sent(avr, "ECO?")); // Not sent a third time.
        Assert.Equal(2, Sent(avr, "SLP?"));
        Assert.Equal(3, Sent(avr, "MS?"));  // Answered: always asked.
        Assert.Equal(string.Empty, status.EcoMode);
        Assert.Null(status.SleepTimerMinutes);
        Assert.Equal("STEREO", status.SoundMode);
        // Two misses would be 1.1 s on their own.
        Assert.True(watch.ElapsedMilliseconds < 900, $"Status took {watch.ElapsedMilliseconds} ms");
    }

    [Fact]
    public async Task A_miss_in_standby_is_not_learned()
    {
        using var avr = new FakeAvr();
        avr.Replies["PW?"] = "PWSTANDBY\r";
        avr.Replies["ZM?"] = "ZMOFF\r";
        avr.Replies.TryRemove("ECO?", out _); // Some models do not answer ECO? in standby.
        var client = new DenonAvrClient(avr.Port, new QueryClock());

        for (var i = 0; i < 3; i++)
        {
            await client.GetStatusAsync(Loopback(), CancellationToken.None);
        }

        Assert.Equal(3, Sent(avr, "ECO?"));

        // On again, the model answers.
        avr.Replies["PW?"] = "PWON\r";
        avr.Replies["ZM?"] = "ZMON\r";
        avr.Replies["ECO?"] = "ECOAUTO\r";
        var status = await client.GetStatusAsync(Loopback(), CancellationToken.None);
        Assert.Equal("AUTO", status.EcoMode);
    }

    [Fact]
    public async Task A_skipped_query_is_tried_again_after_the_retry_time()
    {
        using var avr = new FakeAvr();
        avr.Replies.TryRemove("ECO?", out _);
        var clock = new QueryClock();
        var client = new DenonAvrClient(avr.Port, clock);
        await client.GetStatusAsync(Loopback(), CancellationToken.None);
        await client.GetStatusAsync(Loopback(), CancellationToken.None);

        clock.Now += UnansweredQueryMemory.RetryAfter - TimeSpan.FromSeconds(1);
        await client.GetStatusAsync(Loopback(), CancellationToken.None);
        Assert.Equal(2, Sent(avr, "ECO?"));

        clock.Now += TimeSpan.FromSeconds(1);
        await client.GetStatusAsync(Loopback(), CancellationToken.None);
        Assert.Equal(3, Sent(avr, "ECO?")); // The retry.

        // Still no answer: skipped again at once, not after two more misses.
        await client.GetStatusAsync(Loopback(), CancellationToken.None);
        Assert.Equal(3, Sent(avr, "ECO?"));

        // Answered at the next retry (for example after a firmware update): asked every time again.
        avr.Replies["ECO?"] = "ECOON\r";
        clock.Now += UnansweredQueryMemory.RetryAfter;
        var status = await client.GetStatusAsync(Loopback(), CancellationToken.None);
        await client.GetStatusAsync(Loopback(), CancellationToken.None);
        Assert.Equal("ON", status.EcoMode);
        Assert.Equal(5, Sent(avr, "ECO?"));
    }

    [Fact]
    public async Task A_new_link_forgets_the_unanswered_queries()
    {
        using var avr = new FakeAvr();
        avr.Replies.TryRemove("Z2?", out _); // A model with no Zone 2.
        var client = new DenonAvrClient(avr.Port, new QueryClock());
        await client.GetStatusAsync(Loopback(), CancellationToken.None);
        await client.GetStatusAsync(Loopback(), CancellationToken.None);
        await client.GetStatusAsync(Loopback(), CancellationToken.None);
        Assert.Equal(2, Sent(avr, "Z2?"));

        // Another receiver at the address, or the receiver restarted: the link closes and a new one opens.
        avr.Replies["Z2?"] = "Z2ON\rZ2TV\rZ240\r";
        avr.Replies["Z2MU?"] = "Z2MUOFF\r";
        client.Disconnect();
        var status = await client.GetStatusAsync(Loopback(), CancellationToken.None);

        Assert.Equal(3, Sent(avr, "Z2?"));
        Assert.True(status.IsZone2On);
        Assert.Equal(40, status.Zone2Volume);
    }

    [Fact]
    public async Task A_pushed_line_with_the_prefix_forgets_the_miss()
    {
        using var avr = new FakeAvr();
        avr.Replies.TryRemove("SLP?", out _);
        var client = new DenonAvrClient(avr.Port, new QueryClock());
        await client.GetStatusAsync(Loopback(), CancellationToken.None);
        await client.GetStatusAsync(Loopback(), CancellationToken.None);

        // The receiver pushes a sleep line by itself (the timer was set on the remote): it knows SLP after all.
        var heard = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.LinesReceived += received =>
        {
            if (received.Lines.Contains("SLP030"))
            {
                heard.TrySetResult();
            }
        };
        await avr.PushAsync("SLP030\r");
        await heard.Task.WaitAsync(TimeSpan.FromSeconds(5));
        avr.Replies["SLP?"] = "SLP030\r";

        var status = await client.GetStatusAsync(Loopback(), CancellationToken.None);
        Assert.Equal(3, Sent(avr, "SLP?"));
        Assert.Equal(30, status.SleepTimerMinutes);
    }

    [Fact]
    public void One_miss_is_not_enough_and_an_answer_resets_the_count()
    {
        var memory = new UnansweredQueryMemory();
        var now = new DateTimeOffset(2026, 11, 28, 20, 0, 0, TimeSpan.Zero);

        memory.Missed("MS?", "MS", receiverOn: true, now);
        Assert.False(memory.ShouldSkip("MS?", now)); // One answer lost in a burst of pushes hides nothing.

        memory.Answered("MS?");
        memory.Missed("MS?", "MS", receiverOn: true, now);
        Assert.False(memory.ShouldSkip("MS?", now)); // The count started again.

        memory.Missed("MS?", "MS", receiverOn: true, now);
        Assert.True(memory.ShouldSkip("MS?", now));
        Assert.False(memory.ShouldSkip("ECO?", now));

        memory.Heard(["MSSTEREO"]);
        Assert.False(memory.ShouldSkip("MS?", now));
    }
}
