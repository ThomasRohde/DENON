using System.Text.Json;

namespace Denon.App.Core.Services;

/// <summary>
/// Joins a media session that ended only because the app stopped ("app_shutdown") with the same session when it starts
/// again within <see cref="Window"/>: a restart is not a new session. Insights and <see cref="WatchTimeReport"/>
/// (MCP <c>get_watch_time</c>) both use it, so they count the same sessions.
/// </summary>
public static class RestartSplitJoiner
{
    /// <summary>The longest restart gap that still joins two parts.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(5);

    /// <summary>What the joiner reads from one session.</summary>
    /// <param name="Device">The device and the player ("chromecast/Living Room", see <see cref="PlayerOf"/>).</param>
    /// <param name="Key">What makes two parts the same session (kind, app and title).</param>
    /// <param name="Reason">Why it ended; "app_shutdown" leaves it open for a join.</param>
    public readonly record struct Part(DateTimeOffset Start, int Duration, int Exclusive, string Device, string Key, string? Reason);

    /// <summary>The device a session is on: the device, and the player when one plugin logs several (Cast devices).</summary>
    public static string PlayerOf(string device, JsonElement data)
    {
        string? Str(string name) =>
            data.ValueKind == JsonValueKind.Object && data.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String
                ? el.GetString()
                : null;

        var player = Str("castDevice") ?? Str("appleTvDevice") ?? Str("homepodDevice");
        return string.IsNullOrWhiteSpace(player) ? device : $"{device}/{player}";
    }

    /// <summary>
    /// Returns the sessions in start order, with restart splits joined. The gap counts as watched, since the
    /// programme went on while the app was away: it is added to the duration, and to the exclusive time only when
    /// nothing covered either part.
    /// </summary>
    /// <param name="partOf">Reads a session.</param>
    /// <param name="merge">
    /// Builds the joined session from the earlier and the later part, with the joined duration and exclusive seconds.
    /// The joined session takes the later part's reason.
    /// </param>
    public static List<T> Join<T>(IEnumerable<T> sessions, Func<T, Part> partOf, Func<T, T, int, int, T> merge)
    {
        var ordered = sessions.OrderBy(s => partOf(s).Start).ToList();
        var joined = new List<T>(ordered.Count);
        var openSplits = new Dictionary<string, int>(StringComparer.Ordinal); // device|key → index in joined
        foreach (var session in ordered)
        {
            var part = partOf(session);
            var key = $"{part.Device}|{part.Key}";

            // Something else on the same device after the restart (a minute of Live TV) means the first session did
            // not go on: the gap was not continued viewing.
            foreach (var other in openSplits.Where(o => o.Key != key && partOf(joined[o.Value]).Device == part.Device)
                         .Select(static o => o.Key).ToList())
            {
                openSplits.Remove(other);
            }

            if (openSplits.TryGetValue(key, out var index))
            {
                var before = partOf(joined[index]);
                var gap = part.Start - before.Start.AddSeconds(before.Duration);
                if (gap >= TimeSpan.Zero && gap <= Window)
                {
                    var gapSeconds = (int)Math.Round(gap.TotalSeconds);
                    // The gap counts as this session's own time only when nothing covered either part: a receiver
                    // input under the TV gets the gap in its duration, and the TV (which resumes too) counts it once.
                    var both = before.Exclusive >= before.Duration - 1 && part.Exclusive >= part.Duration - 1 &&
                               before.Exclusive > 0 && part.Exclusive > 0;
                    joined[index] = merge(
                        joined[index],
                        session,
                        before.Duration + gapSeconds + part.Duration,
                        before.Exclusive + part.Exclusive + (both ? gapSeconds : 0));
                    if (part.Reason != "app_shutdown")
                    {
                        openSplits.Remove(key);
                    }

                    continue;
                }

                openSplits.Remove(key);
            }

            joined.Add(session);
            if (part.Reason == "app_shutdown")
            {
                openSplits[key] = joined.Count - 1;
            }
        }

        return joined;
    }
}
