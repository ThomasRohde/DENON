using System.Runtime.InteropServices;
using Denon.App.Desktop.Infrastructure;
using Xunit;

namespace Denon.App.Core.Tests;

/// <summary>Windows are redrawn when the screen comes back on; a UI thread that stops answering is logged.</summary>
public sealed class DisplayWakeTests
{
    private static readonly Guid ConsoleDisplayState = new("6FE69556-704A-47A0-8F24-C28D936FDA47");

    [Theory]
    [InlineData(0, 1, true)]   // off, then on: the screen came back
    [InlineData(null, 1, false)] // the state Windows sends on registering
    [InlineData(1, 1, false)]
    [InlineData(2, 1, false)]  // dimmed, then on: the surface was never dropped
    [InlineData(1, 0, false)]
    [InlineData(0, 2, false)]
    public void Only_the_screen_coming_back_on_is_a_wake(int? previous, int current, bool wake) =>
        Assert.Equal(wake, DisplayWakeRedraw.IsWake(previous, current));

    [Fact]
    public void The_display_state_is_read_from_the_power_setting()
    {
        Assert.Equal(1, WithSetting(ConsoleDisplayState, 4, 1, DisplayWakeRedraw.DisplayStateOf));
        Assert.Equal(0, WithSetting(ConsoleDisplayState, 4, 0, DisplayWakeRedraw.DisplayStateOf));
        Assert.Null(WithSetting(Guid.NewGuid(), 4, 1, DisplayWakeRedraw.DisplayStateOf));
        Assert.Null(WithSetting(ConsoleDisplayState, 0, 1, DisplayWakeRedraw.DisplayStateOf));
        Assert.Null(DisplayWakeRedraw.DisplayStateOf(IntPtr.Zero));
    }

    [Fact]
    public void A_short_wait_logs_nothing_and_a_long_one_logs_once_it_answers()
    {
        var tracker = new StallTracker();
        Assert.Null(tracker.Waiting(TimeSpan.FromSeconds(3)));
        Assert.Null(tracker.Answered(TimeSpan.FromSeconds(3)));

        Assert.Null(tracker.Waiting(TimeSpan.FromSeconds(8)));
        Assert.Equal("[UI] The window did not answer for 8.0 s (the UI thread was busy).", tracker.Answered(TimeSpan.FromSeconds(8)));
    }

    [Fact]
    public void A_stuck_ui_thread_logs_at_once_and_again_when_it_answers()
    {
        var tracker = new StallTracker();
        Assert.Equal("[UI] The window has not answered for 30 s (the UI thread is stuck).", tracker.Waiting(TimeSpan.FromSeconds(30)));
        Assert.Null(tracker.Waiting(TimeSpan.FromSeconds(300)));
        Assert.Equal("[UI] The window answers again, after 312 s.", tracker.Answered(TimeSpan.FromSeconds(312)));

        // The next stall is logged on its own.
        Assert.Null(tracker.Answered(TimeSpan.FromSeconds(1)));
        Assert.NotNull(tracker.Waiting(TimeSpan.FromSeconds(31)));
    }

    private static int? WithSetting(Guid setting, uint dataLength, int data, Func<IntPtr, int?> read)
    {
        // POWERBROADCAST_SETTING: the setting's GUID, the data length, then the data.
        var ptr = Marshal.AllocHGlobal(16 + 4 + 4);
        try
        {
            Marshal.Copy(setting.ToByteArray(), 0, ptr, 16);
            Marshal.WriteInt32(ptr, 16, (int)dataLength);
            Marshal.WriteInt32(ptr, 20, data);
            return read(ptr);
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }
}
