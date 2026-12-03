using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using Denon.App.Core.Services;
using Microsoft.Win32;
using Application = System.Windows.Application;

namespace Denon.App.Desktop.Infrastructure;

/// <summary>
/// Redraws the app's windows when the screen comes back. While the display is off (or the PC sleeps, or the session is
/// locked) the graphics driver can drop WPF's drawing surface; a window then stays black, though it still works, until
/// something builds the surface again. Laptops with two GPUs (Intel and NVIDIA) do this. After the screen comes on, the
/// PC resumes or the session is unlocked, each window draws one frame in software and goes back to the GPU, which
/// builds a new surface. Each redraw is logged, so a black window can be matched to what came before it.
/// </summary>
internal sealed class DisplayWakeRedraw : IDisposable
{
    /// <summary>After a wake the driver needs a moment before a new surface works; triggers within it are one redraw.</summary>
    internal static readonly TimeSpan Settle = TimeSpan.FromSeconds(1.5);

    private static readonly Guid ConsoleDisplayState = new("6FE69556-704A-47A0-8F24-C28D936FDA47");
    private const int WmPowerBroadcast = 0x0218;
    private const int PbtApmResumeSuspend = 0x0007;
    private const int PbtApmResumeAutomatic = 0x0012;
    private const int PbtPowerSettingChange = 0x8013;
    private const int DeviceNotifyWindowHandle = 0;

    private readonly AppLogStore _log;
    private readonly HwndSource _source;
    private readonly IntPtr _notification;
    private readonly DispatcherTimer _timer;
    private int? _displayState;
    private string? _pendingReason;

    public DisplayWakeRedraw(AppLogStore log, Dispatcher dispatcher)
    {
        _log = log;
        _timer = new DispatcherTimer(DispatcherPriority.Normal, dispatcher) { Interval = Settle };
        _timer.Tick += OnTimer;

        const int wsPopup = unchecked((int)0x80000000); // a hidden top-level window: power broadcasts reach those
        _source = new HwndSource(new HwndSourceParameters("DenonDesktopDisplayWatcher") { WindowStyle = wsPopup, Width = 0, Height = 0 });
        _source.AddHook(Hook);
        var guid = ConsoleDisplayState;
        _notification = RegisterPowerSettingNotification(_source.Handle, ref guid, DeviceNotifyWindowHandle);
        if (_notification == IntPtr.Zero)
        {
            log.Warning($"[Display] Could not watch the screen turning on (Win32 error {Marshal.GetLastPInvokeError()}); a resume or an unlock still redraws.");
        }

        SystemEvents.SessionSwitch += OnSessionSwitch;
    }

    /// <summary>Whether a change of the display state is the screen coming back on (0 off, 1 on, 2 dimmed).</summary>
    internal static bool IsWake(int? previous, int current) => current == 1 && previous == 0;

    /// <summary>The display state in a <c>POWERBROADCAST_SETTING</c> for the console display, or null for another setting.</summary>
    internal static int? DisplayStateOf(IntPtr setting)
    {
        if (setting == IntPtr.Zero)
        {
            return null;
        }

        var header = Marshal.PtrToStructure<PowerBroadcastSettingHeader>(setting);
        if (header.PowerSetting != ConsoleDisplayState || header.DataLength < sizeof(int))
        {
            return null;
        }

        return Marshal.ReadInt32(setting, Marshal.SizeOf<PowerBroadcastSettingHeader>());
    }

    private IntPtr Hook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != WmPowerBroadcast)
        {
            return IntPtr.Zero;
        }

        switch (wParam.ToInt32())
        {
            case PbtApmResumeSuspend:
            case PbtApmResumeAutomatic:
                Schedule("PC resumed");
                break;
            case PbtPowerSettingChange when DisplayStateOf(lParam) is { } state:
                // Windows sends the current state when the notification is registered: that one is no wake.
                if (IsWake(_displayState, state))
                {
                    Schedule("screen on");
                }

                _displayState = state;
                break;
        }

        return IntPtr.Zero;
    }

    private void OnSessionSwitch(object? sender, SessionSwitchEventArgs e)
    {
        var reason = e.Reason switch
        {
            SessionSwitchReason.SessionUnlock => "session unlocked",
            SessionSwitchReason.ConsoleConnect => "console connected",
            SessionSwitchReason.RemoteConnect => "remote session connected",
            _ => null,
        };
        if (reason is not null)
        {
            // System events come on their own thread.
            _timer.Dispatcher.BeginInvoke(() => Schedule(reason));
        }
    }

    private void Schedule(string reason)
    {
        _pendingReason = _pendingReason is null || _pendingReason == reason ? reason : $"{_pendingReason}, {reason}";
        _timer.Stop();
        _timer.Start();
    }

    private void OnTimer(object? sender, EventArgs e)
    {
        _timer.Stop();
        var reason = _pendingReason ?? "wake";
        _pendingReason = null;
        if (App.IsExiting || Application.Current is null)
        {
            return;
        }

        var targets = new List<(Window Window, HwndTarget Target)>();
        foreach (Window window in Application.Current.Windows)
        {
            if (window.IsVisible && PresentationSource.FromVisual(window) is HwndSource { CompositionTarget: HwndTarget target })
            {
                targets.Add((window, target));
            }
        }

        if (targets.Count == 0)
        {
            _log.Info($"[Display] {Capitalize(reason)}: no window to redraw.");
            return;
        }

        try
        {
            foreach (var (_, target) in targets)
            {
                target.RenderMode = RenderMode.SoftwareOnly;
            }

            // One software frame first, then back to the GPU with a new surface.
            _timer.Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
            {
                foreach (var (window, target) in targets)
                {
                    try
                    {
                        target.RenderMode = RenderMode.Default;
                        window.InvalidateVisual();
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
                    {
                        // The window closed in between.
                    }
                }
            });
            _log.Info($"[Display] {Capitalize(reason)}: redrew {targets.Count} window(s).");
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            _log.Warning($"[Display] Could not redraw after {reason}: {ex.Message}");
        }
    }

    private static string Capitalize(string text) => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];

    public void Dispose()
    {
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        _timer.Stop();
        if (_notification != IntPtr.Zero)
        {
            UnregisterPowerSettingNotification(_notification);
        }

        _source.RemoveHook(Hook);
        _source.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PowerBroadcastSettingHeader
    {
        public Guid PowerSetting;
        public uint DataLength;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr RegisterPowerSettingNotification(IntPtr hRecipient, ref Guid powerSettingGuid, int flags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterPowerSettingNotification(IntPtr handle);
}
