namespace Denon.App.Core.Services;

/// <summary>
/// "True for N seconds" for the tick triggers (volume above a level, nothing plays, a long session): each key fires
/// once when its state has held long enough, and fires again only after the state ended. A gap shorter than the
/// grace (a TV that reconnects) does not end it. Not thread-safe: the engine's tick is its only caller.
/// </summary>
public sealed class AutomationHoldTracker
{
    /// <summary>The tick runs every 3 s; a state not seen for longer than this (plus the grace) starts again.</summary>
    public static readonly TimeSpan MissedTicks = TimeSpan.FromSeconds(15);

    private readonly Dictionary<string, Hold> _holds = new(StringComparer.Ordinal);

    /// <summary>
    /// Records the state of <paramref name="key"/> at <paramref name="now"/>. True once, at the first tick where it
    /// has held for <paramref name="need"/>; <paramref name="heldFor"/> is how long it has held (zero when it does not).
    /// </summary>
    public bool Update(string key, bool holds, DateTimeOffset now, TimeSpan need, TimeSpan grace, out TimeSpan heldFor)
    {
        _holds.TryGetValue(key, out var hold);
        if (hold is not null && now - hold.LastTrue > grace + MissedTicks)
        {
            // Not seen for a while (the automation was off, or the app was busy): start again rather than count
            // the time nobody watched.
            _holds.Remove(key);
            hold = null;
        }

        if (!holds)
        {
            if (hold is not null && now - hold.LastTrue > grace)
            {
                _holds.Remove(key);
            }

            heldFor = TimeSpan.Zero;
            return false;
        }

        if (hold is null)
        {
            hold = new Hold(now);
            _holds[key] = hold;
        }

        hold.LastTrue = now;
        heldFor = now - hold.Since;
        if (hold.Fired || heldFor < need)
        {
            return false;
        }

        hold.Fired = true;
        return true;
    }

    /// <summary>Forgets keys not in <paramref name="keys"/> (a trigger that was removed, changed or switched off).</summary>
    public void Retain(IReadOnlySet<string> keys)
    {
        foreach (var key in _holds.Keys.Where(k => !keys.Contains(k)).ToList())
        {
            _holds.Remove(key);
        }
    }

    private sealed class Hold(DateTimeOffset since)
    {
        public DateTimeOffset Since { get; } = since;

        public DateTimeOffset LastTrue { get; set; } = since;

        public bool Fired { get; set; }
    }
}
