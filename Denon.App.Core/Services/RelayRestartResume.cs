using Denon.App.Core.Models;

namespace Denon.App.Core.Services;

/// <summary>
/// The entry a relay queue (YouTube, Jukebox) was casting when the last run closed (an update, a crash). The relay
/// stream died with that run, but HEOS may still report it as playing: then the queue casts the entry again, so the
/// music goes on with its title, cover and synced meters. The rule is the same for both queues: once per run, only
/// within <see cref="WindowMs"/> of the start, only while the receiver still reports the relay's placeholder stream,
/// and only for one queue (<see cref="ReceiverController.TryClaimRestartResume"/>). Anything cast or started in this
/// run first cancels it (<see cref="Cancel"/>).
/// </summary>
internal sealed class RelayRestartResume
{
    /// <summary>How long after the app starts an entry from the last run may be cast again.</summary>
    internal const long WindowMs = 30_000;

    private readonly object _sync = new();
    private string? _entryId;
    private long _deadlineMs;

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

    public void Cancel()
    {
        lock (_sync)
        {
            _entryId = null;
        }
    }

    /// <summary>
    /// The entry to cast again now, or null. A partial read (the first states after the start) leaves the entry
    /// waiting; a closed window, or the other queue resuming first, drops it.
    /// </summary>
    public string? TryTake(ReceiverStateSnapshot snapshot, ReceiverController controller, long nowMs)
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
            return controller.TryClaimRestartResume() ? entryId : null;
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
