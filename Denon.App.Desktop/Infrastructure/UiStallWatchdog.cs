using System.Diagnostics;
using System.Globalization;
using System.Windows.Threading;
using Denon.App.Core.Services;

namespace Denon.App.Desktop.Infrastructure;

/// <summary>
/// Logs when the UI thread stops answering. A background thread asks it to run an empty step every
/// <see cref="Interval"/>, at input priority; see <see cref="StallTracker"/> for what is logged. A pause of the whole
/// PC (sleep) is not a stall: when the watchdog's own one-second beat is late, the wait starts again.
/// </summary>
internal sealed class UiStallWatchdog : IDisposable
{
    internal static readonly TimeSpan Interval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan Beat = TimeSpan.FromSeconds(1);

    /// <summary>A beat this late means the PC itself was paused, not the UI thread.</summary>
    private static readonly TimeSpan PausedBeat = TimeSpan.FromSeconds(5);

    private readonly AppLogStore _log;
    private readonly Dispatcher _dispatcher;
    private readonly CancellationTokenSource _cts = new();

    // Taken before the thread starts: an exit right after the start may dispose the source before the thread runs.
    private readonly CancellationToken _token;
    private readonly Thread _thread;

    public UiStallWatchdog(AppLogStore log, Dispatcher dispatcher)
    {
        _log = log;
        _dispatcher = dispatcher;
        _token = _cts.Token;
        _thread = new Thread(Run) { IsBackground = true, Name = "UI stall watchdog" };
        _thread.Start();
    }

    private void Run()
    {
        var token = _token;
        var tracker = new StallTracker();
        try
        {
            while (!token.IsCancellationRequested && !_dispatcher.HasShutdownStarted)
            {
                var start = Stopwatch.GetTimestamp();
                var lastBeat = start;
                var op = _dispatcher.BeginInvoke(DispatcherPriority.Input, static () => { });
                while (!op.Task.Wait(Beat))
                {
                    if (token.IsCancellationRequested || _dispatcher.HasShutdownStarted)
                    {
                        return;
                    }

                    var now = Stopwatch.GetTimestamp();
                    if (Stopwatch.GetElapsedTime(lastBeat, now) > PausedBeat)
                    {
                        start = now;
                    }

                    lastBeat = now;
                    if (tracker.Waiting(Stopwatch.GetElapsedTime(start, now)) is { } stuck)
                    {
                        _log.Warning(stuck);
                    }
                }

                var end = Stopwatch.GetTimestamp();
                if (Stopwatch.GetElapsedTime(lastBeat, end) > PausedBeat)
                {
                    start = end;
                }

                if (tracker.Answered(Stopwatch.GetElapsedTime(start, end)) is { } answered)
                {
                    _log.Warning(answered);
                }

                token.WaitHandle.WaitOne(Interval);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or AggregateException or InvalidOperationException)
        {
            // Shutting down (the dispatcher refuses new work once its shutdown has started).
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _cts.Dispose();
    }
}

/// <summary>
/// What the UI stall watchdog logs: an answer that took at least <see cref="BusyAfter"/> logs once it comes, and one
/// still missing after <see cref="StuckAfter"/> logs at once (so an app stuck for good still leaves a line), and then
/// how long it took when it does come.
/// </summary>
internal sealed class StallTracker
{
    internal static readonly TimeSpan BusyAfter = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan StuckAfter = TimeSpan.FromSeconds(30);

    private bool _reportedStuck;

    /// <summary>Still waiting after <paramref name="waited"/>: a line the first time it passes <see cref="StuckAfter"/>.</summary>
    public string? Waiting(TimeSpan waited)
    {
        if (_reportedStuck || waited < StuckAfter)
        {
            return null;
        }

        _reportedStuck = true;
        return $"[UI] The window has not answered for {waited.TotalSeconds:0} s (the UI thread is stuck).";
    }

    /// <summary>The answer came after <paramref name="took"/>: a line when that was a stall.</summary>
    public string? Answered(TimeSpan took)
    {
        var wasStuck = _reportedStuck;
        _reportedStuck = false;
        if (wasStuck)
        {
            return $"[UI] The window answers again, after {took.TotalSeconds:0} s.";
        }

        return took >= BusyAfter
            ? string.Create(CultureInfo.InvariantCulture, $"[UI] The window did not answer for {took.TotalSeconds:0.0} s (the UI thread was busy).")
            : null;
    }
}
