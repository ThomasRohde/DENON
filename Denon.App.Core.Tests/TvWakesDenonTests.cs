using Denon.App.PluginSdk;
using Denon.Plugin.SmartTv;
using Xunit;

namespace Denon.App.Core.Tests;

/// <summary>
/// "Wake Denon and use HDMI ARC when the TV turns ON": a Denon in standby comes on with the TV input; one already on
/// keeps its input; the TV's sound goes to HDMI ARC (it falls back to its speakers when the Denon went off first).
/// </summary>
public sealed class TvWakesDenonTests
{
    private static PluginReceiverSnapshot Receiver(bool on, string input) =>
        PluginReceiverSnapshot.Empty with { IsConnected = true, IsPoweredOn = on, IsMainZoneOn = on, InputSource = input };

    [Fact]
    public void A_denon_in_standby_comes_on_with_tv_and_the_tv_goes_to_arc()
    {
        Assert.Equal((true, true, true), SmartTvPlugin.PlanDenonWake(Receiver(false, "NET"), "tv_speaker"));
        Assert.Equal((true, false, false), SmartTvPlugin.PlanDenonWake(Receiver(false, "TV"), "external_arc"));
    }

    [Fact]
    public void Zone_2_alone_counts_as_off_for_the_tv()
    {
        // Seen: the tuner in Zone 2 overnight. The receiver is on, its main zone (the TV's sound) is not.
        var zone2Only = Receiver(false, "TUNER") with { IsPoweredOn = true };
        Assert.Equal((true, true, true), SmartTvPlugin.PlanDenonWake(zone2Only, "tv_speaker"));
    }

    [Fact]
    public void A_denon_already_on_keeps_its_input()
    {
        Assert.Equal((false, false, true), SmartTvPlugin.PlanDenonWake(Receiver(true, "TUNER"), "tv_speaker"));
        Assert.Equal((false, false, false), SmartTvPlugin.PlanDenonWake(Receiver(true, "TV"), "external_arc"));
    }
}
