namespace Denon.App.Core.Heos;

/// <summary>
/// The optional status queries (MS?, ECO?, SLP?, Z2?, Z2MU?) that the receiver on one link did not answer. A query
/// with no answer waits the whole read window (550 ms), so a model that does not know ECO? made every status read
/// 550 ms slower. Each link has its own memory: a new connection (another receiver, a firmware update, the receiver
/// restarted) starts empty.
/// </summary>
/// <remarks>
/// <para>A miss counts only while the receiver is on with the main zone on: some models do not answer these in
/// standby, and that says nothing about the model.</para>
/// <para>Two misses in a row are needed, so one answer lost in a burst of pushed lines does not hide a setting.</para>
/// <para>A skipped query is sent again after <see cref="RetryAfter"/>; a miss then skips it again at once. An answer,
/// or a line with the query's prefix that the receiver pushes by itself, forgets the miss.</para>
/// </remarks>
internal sealed class UnansweredQueryMemory
{
    /// <summary>Misses in a row (while the receiver is on) before a query is skipped.</summary>
    internal const int MissesToSkip = 2;

    /// <summary>
    /// How long a skipped query stays skipped. The full read runs every 30–60 s while the push link is held, and every
    /// poll (a few seconds) when it is not: ten minutes is 10 to 100+ reads, so one retry (one 550 ms wait) costs
    /// little, and a setting the model does answer after all (for example after a firmware update) shows within ten
    /// minutes even when the receiver never pushes it.
    /// </summary>
    internal static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(10);

    private readonly object _sync = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>True while <paramref name="command"/> is skipped: the receiver missed it and the retry time is not here yet.</summary>
    public bool ShouldSkip(string command, DateTimeOffset now)
    {
        lock (_sync)
        {
            return _entries.TryGetValue(command, out var entry) && entry.SkipUntil is { } until && now < until;
        }
    }

    public void Answered(string command)
    {
        lock (_sync)
        {
            _entries.Remove(command);
        }
    }

    /// <param name="receiverOn">The receiver and its main zone were on: only then does a miss say something about the model.</param>
    public void Missed(string command, string expectedPrefix, bool receiverOn, DateTimeOffset now)
    {
        if (!receiverOn)
        {
            return;
        }

        lock (_sync)
        {
            if (!_entries.TryGetValue(command, out var entry))
            {
                entry = new Entry(expectedPrefix);
                _entries[command] = entry;
            }

            entry.Misses++;
            entry.SkipUntil = entry.Misses >= MissesToSkip ? now + RetryAfter : null;
        }
    }

    /// <summary>Lines the receiver sent (answers and pushes). A line with a remembered query's prefix forgets that query.</summary>
    public void Heard(IReadOnlyList<string> lines)
    {
        lock (_sync)
        {
            if (_entries.Count == 0)
            {
                return;
            }

            foreach (var (command, entry) in _entries.ToList())
            {
                if (lines.Any(line => line.StartsWith(entry.Prefix, StringComparison.OrdinalIgnoreCase)))
                {
                    _entries.Remove(command);
                }
            }
        }
    }

    private sealed class Entry(string prefix)
    {
        public string Prefix { get; } = prefix;

        public int Misses { get; set; }

        public DateTimeOffset? SkipUntil { get; set; }
    }
}
