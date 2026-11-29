using Denon.Plugin.SmartTv;
using Xunit;

namespace Denon.App.Core.Tests;

/// <summary>
/// With Quick Start+ an LG TV stays connected in "Active Standby", so "connected" is not "on": Power On must still
/// wake it, and the remote's power button changes only the power state.
/// </summary>
public sealed class TvStandbyTests
{
    [Theory]
    [InlineData(true, "Active", true)]
    [InlineData(true, "Screen Off", true)]        // audio only: the TV is on
    [InlineData(true, "Unknown", true)]           // not read yet (or not supported): connected counts
    [InlineData(true, "Active Standby", false)]   // Quick Start+: answers on the network, screen dark
    [InlineData(true, "Suspend", false)]
    [InlineData(true, "Request Power Off", false)]
    [InlineData(false, "Active", false)]
    public void On_means_connected_and_out_of_standby(bool connected, string powerState, bool on) =>
        Assert.Equal(on, SmartTvPlugin.IsTvOn(new LgTvLiveState { IsConnected = connected, PowerState = powerState }));

    [Theory]
    [InlineData("Active", null, "Active")]
    [InlineData("Active", "Request Power Off", "Request Power Off")]   // on its way down
    [InlineData("Active", "Prepare Suspend", "Prepare Suspend")]
    [InlineData("Active", "Request Active Standby", "Request Active Standby")]
    [InlineData("Active", "Screen On", "Active")]                      // not a step down
    [InlineData("Active Standby", "", "Active Standby")]
    public void A_power_state_on_its_way_down_counts_as_the_step(string state, string? processing, string expected) =>
        Assert.Equal(expected, LgWebOsClient.ReadPowerState(state, processing));
}
