using Denon.App.Core.Models;

namespace Denon.App.Core.Services;

/// <summary>
/// The entry a relay queue (YouTube, Jukebox) was casting when the last run closed (an update, a crash). The relay
/// stream died with that run, but HEOS may still report it as playing: then the queue casts the entry again, so the
/// music goes on with its title, cover and synced meters. The rule is the same for both queues: once per run, only
/// within <see cref="WindowMs"/> of the start, only while the receiver still reports the relay's placeholder stream,
/// and only for one queue (<see cref="ReceiverController.TryClaimRestartResume"/>). Anything cast or started in this
/// run first cancels it (<see cref="Cancel"/>), also while the resume's own cast is on its way (the token from
/// <see cref="TryTake"/>).
/// </summary>
internal sealed class RelayRestartResume
{
    /// <summary>How long after the app starts an entry from the last run may be cast again.</summary>
    internal const long WindowMs = 30_000;

    private readonly object _sync = new();
    private string? _entryId;
    private long _deadlineMs;
    private CancellationTokenSource? _inFlight;

    /// <summary>The entry that waits for the receiver's state, or null.</summary>
    public string? PendingEntryId
    {
        get
        {
            lock (_sync)
            {
                return _entryId;
            }
        }
    }

    /// <summary>The last run was casting this entry: it may be cast again until the window closes.</summary>
    public void Arm(string entryId, long nowMs)
    {
        lock (_sync)
        {
            _entryId = entryId;
            _deadlineMs = nowMs + WindowMs;
        }
    }

    /// <summary>
    /// Another cast, a station or another source started (the other queue's StopSession, NonRelaySourceActivated, a
    /// play on this queue): the waiting entry is dropped, and a resume cast on its way is cancelled.
    /// </summary>
    public void Cancel()
    {
        CancellationTokenSource? inFlight;
        lock (_sync)
        {
            _entryId = null;
            inFlight = _inFlight;
            _inFlight = null;
        }

        // Outside the lock: a cancel can run the cast's continuations on this thread.
        inFlight?.Cancel();
    }

    /// <summary>
    /// A relay stream is about to be cast (RelayStreamStarting): the waiting entry is dropped. A resume cast on its way
    /// is not cancelled, because its own cast raises this too; the other casts stop this queue first (StopSession).
    /// </summary>
    public void CancelPending()
    {
        lock (_sync)
        {
            _entryId = null;
        }
    }

    /// <summary>The resume cast is done (cast, failed or cancelled).</summary>
    public void Finish(CancellationToken token)
    {
        lock (_sync)
        {
            if (_inFlight is { } inFlight && inFlight.Token == token)
            {
                _inFlight = null;
            }
        }
    }

    /// <summary>
    /// The entry to cast again now, with the token that <see cref="Cancel"/> cancels until <see cref="Finish"/>, or
    /// null. A partial read (the first states after the start) leaves the entry waiting; a closed window, or the other
    /// queue resuming first, drops it.
    /// </summary>
    public (string EntryId, CancellationToken Token)? TryTake(ReceiverStateSnapshot snapshot, ReceiverController controller, long nowMs)
    {
        lock (_sync)
        {
            if (_entryId is not { } entryId)
            {
                return null;
            }

            if (nowMs > _deadlineMs)
            {
                _entryId = null;
                return null;
            }

            if (!ShouldResume(snapshot, controller.LastStartedStation is not null))
            {
                return null; // wait for the next state until the window closes
            }

            _entryId = null;
            if (!controller.TryClaimRestartResume())
            {
                return null;
            }

            _inFlight = new CancellationTokenSource();
            return (entryId, _inFlight.Token);
        }
    }

    /// <summary>
    /// True when the receiver still plays a URL stream that only this app's relay can explain: on, on the NET input,
    /// playing, with HEOS's "Url Stream" placeholder (the relay gives HEOS no title), and no saved station that the
    /// app started last (that one resumes as radio).
    /// </summary>
    internal static bool ShouldResume(ReceiverStateSnapshot snapshot, bool lastSourceWasStation) =>
        !lastSourceWasStation &&
        snapshot.IsConnected &&
        snapshot.Status is { } status &&
        (!status.IsAvrConfirmed ||
         (status.IsPoweredOn && status.IsMainZoneOn && DenonCatalog.InputMatches(status.InputSource, "NET"))) &&
        string.Equals(status.PlayState, "play", StringComparison.OrdinalIgnoreCase) &&
        status.NowPlaying.IsPlaceholderUrlStream;
}
