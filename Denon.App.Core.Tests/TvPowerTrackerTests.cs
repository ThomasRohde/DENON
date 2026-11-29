using Denon.Plugin.SmartTv;
using Xunit;

namespace Denon.App.Core.Tests;

/// <summary>
/// The TV's on/standby events, replayed from real sequences (2026-11-29): a Wake-on-LAN boot reports "Unknown", then
/// "Suspend", then "Active"; the remote's power button on a Quick Start+ TV changes only the power state.
/// </summary>
public sealed class TvPowerTrackerTests
{
    private static LgTvLiveState Off => new() { IsConnected = false, PowerState = "Request Power Off" };

    private static LgTvLiveState On(string powerState) => new() { IsConnected = true, PowerState = powerState };

    [Fact]
    public void A_wake_on_lan_boot_reports_on_once()
    {
        var tracker = new TvPowerTracker();
        var states = new[] { Off, On("Unknown"), On("Suspend"), On("Active") };
        var changes = new List<bool>();
        var wakes = 0;
        for (var i = 1; i < states.Length; i++)
        {
            if (i == 1)
            {
                tracker.MarkPowerOnReported(); // the reconnect's first app went out as a power-on
            }

            var (changed, woke) = tracker.Step(states[i - 1], states[i]);
            if (changed is { } c)
            {
                changes.Add(c);
            }

            wakes += woke ? 1 : 0;
        }

        Assert.Equal([true], changes);   // no on → standby → on flap through "Unknown" and "Suspend"
        Assert.Equal(0, wakes);           // the reconnect already counted as the power-on
    }

    [Fact]
    public void The_remote_wakes_a_tv_that_stayed_connected()
    {
        var tracker = new TvPowerTracker();
        tracker.Step(Off, On("Active"));
        tracker.MarkPowerOnReported();

        var (down, _) = tracker.Step(On("Active"), On("Active Standby"));
        var (up, woke) = tracker.Step(On("Active Standby"), On("Active"));

        Assert.False(down);
        Assert.True(up);
        Assert.True(woke);                // counts as a power-on: the next app reports fromAppId ""
    }

    [Fact]
    public void Connecting_to_a_tv_in_standby_reports_nothing()
    {
        var tracker = new TvPowerTracker();

        var (first, _) = tracker.Step(Off, On("Unknown"));
        var (second, woke) = tracker.Step(On("Unknown"), On("Active Standby"));

        Assert.Null(first);
        Assert.Null(second);
        Assert.False(woke);
        Assert.False(tracker.ReportedOn);
    }
}
