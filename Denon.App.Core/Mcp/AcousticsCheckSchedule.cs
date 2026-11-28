namespace Denon.App.Core.Mcp;

/// <summary>
/// When the Brain reads the acoustics (10 queries on port 23). The receiver pushes its PS and DIM lines when a setting
/// changes (the remote, the menu), and those go into <see cref="Models.ReceiverStateSnapshot.Acoustics"/> at once, so
/// the Brain does not need to ask every 90 s. It reads:
/// <list type="bullet">
/// <item>when no acoustics are kept yet (nothing to patch with the pushes);</item>
/// <item>when the port 23 link is not the one of the last read, or no link is open: the pushes of a closed link and
/// of the gap before a new one are lost, and with no link held no pushes come at all (then this is the old pace);</item>
/// <item>when the input changed: some settings (Audyssey, tone) can be kept per input, and a model may not push all
/// of them when the input changes;</item>
/// <item>every <see cref="SlowCheck"/> as a safety net.</item>
/// </list>
/// Never more often than <see cref="MinimumGap"/>.
/// </summary>
/// <remarks>
/// Why 15 minutes: the slow check only catches a change that came with no push (a line the app does not keep, or a
/// model that pushes less). The read holds the command gate for about 0.8 s (measured on an AVR-X2400H), so a button
/// press can wait that long; every 90 s that was 40 reads an hour, now 4. The insights it feeds (the panel dimmer at
/// night, Dynamic Volume) are not urgent: being 15 minutes late on a change the receiver never pushed is fine.
/// </remarks>
internal sealed class AcousticsCheckSchedule
{
    internal static readonly TimeSpan SlowCheck = TimeSpan.FromMinutes(15);

    /// <summary>The old fixed pace: with no pushes (no link held) the Brain reads as often as before, never more.</summary>
    internal static readonly TimeSpan MinimumGap = TimeSpan.FromSeconds(90);

    private readonly object _sync = new();
    private DateTimeOffset _lastStart = DateTimeOffset.MinValue;
    private DateTimeOffset _lastRead = DateTimeOffset.MinValue;
    private long _linkAtRead;
    private string? _inputAtRead;

    /// <param name="hasAcoustics">The state has acoustics (a full read was kept).</param>
    /// <param name="linkGeneration">The open port 23 link's number, or 0 when none is open.</param>
    /// <param name="input">The input source now.</param>
    public bool IsDue(DateTimeOffset now, bool hasAcoustics, long linkGeneration, string? input)
    {
        lock (_sync)
        {
            if (now - _lastStart < MinimumGap)
            {
                return false;
            }

            return !hasAcoustics ||
                   linkGeneration == 0 ||
                   linkGeneration != _linkAtRead ||
                   !string.Equals(input ?? string.Empty, _inputAtRead ?? string.Empty, StringComparison.OrdinalIgnoreCase) ||
                   now - _lastRead >= SlowCheck;
        }
    }

    /// <summary>A read starts (it may fail: the gap counts from here either way).</summary>
    public void Started(DateTimeOffset now)
    {
        lock (_sync)
        {
            _lastStart = now;
        }
    }

    /// <summary>The read succeeded on link <paramref name="linkGeneration"/> while the input was <paramref name="input"/>.</summary>
    public void Read(long linkGeneration, string? input)
    {
        lock (_sync)
        {
            _lastRead = _lastStart;
            _linkAtRead = linkGeneration;
            _inputAtRead = input;
        }
    }
}
