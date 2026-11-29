using System.Collections.Concurrent;
using System.Diagnostics;
using Denon.App.Core.Heos;
using Denon.App.Core.Models;
using Xunit;

namespace Denon.App.Core.Tests;

/// <summary>
/// The receiver's own input names (SSFUN ?) and hidden inputs (SSSOD ?), read once per link through the client and
/// the controller, against the fake receiver. The names are made-up test data.
/// </summary>
public sealed partial class ReceiverTransportTests
{
    private static void AnswerInputNames(FakeAvr avr)
    {
        avr.Replies["SSFUN ?"] = "SSFUNTV Telly\rSSFUNMPLAY Apple TV\rSSFUNSAT/CBL Cable Box\rSSFUN END\r";
        avr.Replies["SSSOD ?"] = "SSSODTV USE\rSSSODCD DEL\rSSSOD END\r";
    }

    [Fact]
    public async Task The_client_reads_the_names_and_the_hidden_inputs_and_stops_at_END()
    {
        using var avr = new FakeAvr();
        AnswerInputNames(avr);
        var client = new DenonAvrClient(avr.Port);
        await client.GetStatusAsync(Loopback(), CancellationToken.None); // the link is open

        var watch = Stopwatch.StartNew();
        var names = await client.TryGetInputNamesAsync(Loopback(), CancellationToken.None);
        watch.Stop();

        Assert.NotNull(names);
        Assert.Equal("Telly", names.NameFor("TV"));
        Assert.Equal("Apple TV", names.NameFor("MPLAY"));
        Assert.Equal("Cable Box", names.NameFor("SAT/CBL"));
        Assert.True(names.IsDeleted("CD"));
        Assert.Contains("SSFUN ?", avr.Commands);
        Assert.Contains("SSSOD ?", avr.Commands);
        // The END lines end both reads at once: no 550 ms read windows.
        Assert.True(watch.ElapsedMilliseconds < 500, $"The names took {watch.ElapsedMilliseconds} ms");
    }

    [Fact]
    public async Task A_model_without_the_answers_gives_no_names()
    {
        using var avr = new FakeAvr(); // answers neither SSFUN ? nor SSSOD ?
        var client = new DenonAvrClient(avr.Port);

        Assert.Null(await client.TryGetInputNamesAsync(Loopback(), CancellationToken.None));
    }

    [Fact]
    public async Task The_controller_reads_the_names_once_per_link_and_says_so()
    {
        using var avr = new FakeAvr();
        using var heos = new FakeHeos();
        AnswerInputNames(avr);
        var (controller, _, telemetry, _, _) = await CreateRigAsync(avr, heos);
        var seen = new ConcurrentQueue<ReceiverInputNames>();
        controller.InputNamesChanged += seen.Enqueue;

        await controller.RefreshAsync();
        // The answer lines come in as lines on the link (an event per burst): that path sets the names.
        await WaitUntilAsync(() => controller.InputNames.IsDeleted("CD"), "the names from the answer lines");
        await Task.Delay(150);
        var afterFirst = seen.Count;
        await controller.RefreshAsync();
        await Task.Delay(150);

        Assert.Equal("Apple TV", controller.InputNames.NameFor("MPLAY"));
        Assert.True(controller.InputNames.IsDeleted("CD"));
        Assert.Equal(1, Sent(avr, "SSFUN ?"));
        Assert.Equal(1, Sent(avr, "SSSOD ?"));
        Assert.InRange(afterFirst, 1, 2);
        Assert.Equal(afterFirst, seen.Count); // the second read sent nothing and changed nothing
        Assert.Equal(controller.InputNames, seen.Last());

        await telemetry.DisposeAsync();
    }

    [Fact]
    public async Task A_name_the_receiver_pushes_updates_the_names()
    {
        using var avr = new FakeAvr();
        using var heos = new FakeHeos();
        AnswerInputNames(avr);
        var (controller, _, telemetry, _, _) = await CreateRigAsync(avr, heos);
        await controller.RefreshAsync();
        await WaitUntilAsync(() => controller.InputNames.IsDeleted("CD"), "the names from the answer lines");

        await avr.PushAsync("SSFUNMPLAY Shield\rSSSODCD USE\r"); // renamed and shown again in the setup menu

        await WaitUntilAsync(() => controller.InputNames.NameFor("MPLAY") == "Shield", "the pushed name");
        await WaitUntilAsync(() => !controller.InputNames.IsDeleted("CD"), "the pushed Source Delete");
        Assert.Equal("Telly", controller.InputNames.NameFor("TV")); // the rest stays

        await telemetry.DisposeAsync();
    }

    [Fact]
    public async Task A_rename_pushed_between_the_two_answers_is_not_undone_by_the_read()
    {
        using var avr = new FakeAvr();
        using var heos = new FakeHeos();
        AnswerInputNames(avr);
        // The receiver sends a rename after its SSFUN answer, while the app waits for the SSSOD answer.
        avr.Replies["SSSOD ?"] = "SSFUNMPLAY Shield\rSSSODTV USE\rSSSODCD DEL\rSSSOD END\r";
        var (controller, _, telemetry, _, _) = await CreateRigAsync(avr, heos);

        await controller.RefreshAsync();
        await WaitUntilAsync(() => controller.InputNames.IsDeleted("CD"), "the names from the answer lines");
        await Task.Delay(150);

        Assert.Equal("Shield", controller.InputNames.NameFor("MPLAY")); // not the older "Apple TV" from the SSFUN answer

        await telemetry.DisposeAsync();
    }

    [Fact]
    public async Task A_read_in_standby_with_no_answer_is_tried_again_after_power_on()
    {
        using var avr = new FakeAvr();
        using var heos = new FakeHeos();
        avr.Replies["PW?"] = "PWSTANDBY\r";
        avr.Replies["ZM?"] = "ZMOFF\r";
        var (controller, _, telemetry, _, _) = await CreateRigAsync(avr, heos);

        await controller.RefreshAsync();
        await controller.RefreshAsync(); // still standby: not asked again on this link
        Assert.Equal(1, Sent(avr, "SSFUN ?"));
        Assert.False(controller.InputNames.HasAny);

        avr.Replies["PW?"] = "PWON\r";
        avr.Replies["ZM?"] = "ZMON\r";
        AnswerInputNames(avr);
        await controller.RefreshAsync();
        await controller.RefreshAsync();

        Assert.Equal(2, Sent(avr, "SSFUN ?"));
        await WaitUntilAsync(() => controller.InputNames.NameFor("TV") == "Telly", "the names after power on");

        await telemetry.DisposeAsync();
    }

    [Fact]
    public async Task Another_receiver_in_the_settings_drops_the_old_names_at_once()
    {
        using var avr = new FakeAvr();
        using var heos = new FakeHeos();
        AnswerInputNames(avr);
        var (controller, _, telemetry, store, _) = await CreateRigAsync(avr, heos);
        await controller.RefreshAsync();
        await WaitUntilAsync(() => controller.InputNames.IsDeleted("CD"), "the names from the answer lines");

        var seen = new ConcurrentQueue<ReceiverInputNames>();
        controller.InputNamesChanged += seen.Enqueue;
        avr.Replies.TryRemove("SSFUN ?", out _); // the "other" receiver reports no names
        avr.Replies.TryRemove("SSSOD ?", out _);
        await store.UpdateAsync(s => s.Receiver.Host = "localhost");
        await controller.RefreshAsync();

        Assert.False(controller.InputNames.HasAny);
        Assert.False(Assert.Single(seen).HasAny);

        await telemetry.DisposeAsync();
    }
}
