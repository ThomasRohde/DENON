using System.Globalization;
using System.Text.RegularExpressions;
using Denon.App.PluginSdk;

namespace Denon.Plugin.SmartTv;

/// <summary>A TV channel in the Guide, with the Live TV time the user watched it (from the host's event log).</summary>
public sealed record GuideChannel(LgTvChannel Channel, int WatchSeconds);

/// <summary>A channel's program on air now and the one after it.</summary>
public sealed record GuideNow(GuideChannel Channel, TvScheduleProgram Program, TvScheduleProgram? Next, double Progress);

/// <summary>A channel's programs tonight.</summary>
public sealed record GuideTonight(GuideChannel Channel, IReadOnlyList<TvScheduleProgram> Programs);

/// <summary>The next airing of a series the user watched before.</summary>
public sealed record GuideHighlight(GuideChannel Channel, TvScheduleProgram Program, int WatchedSeconds);

/// <summary>What the Guide tab shows for one day.</summary>
public sealed record TvGuide(
    DateOnly Day,
    IReadOnlyList<GuideChannel> Channels,
    IReadOnlyList<GuideNow> OnNow,
    IReadOnlyList<GuideTonight> Tonight,
    IReadOnlyList<GuideHighlight> Highlights)
{
    public static readonly TvGuide Empty = new(default, [], [], [], []);
}

/// <summary>
/// Builds the Guide from the public schedule and the user's viewing: channels ranked by Live TV time, "On now" and
/// "Tonight" for the top channels, and the next airing of each series watched before.
/// </summary>
public static partial class TvGuideBuilder
{
    public const int OnNowChannels = 8;
    public const int TonightChannels = 6;
    public const int TonightPrograms = 5;
    public const int HighlightCount = 10;

    /// <summary>A series counts as "watched before" after this much Live TV time.</summary>
    public const int HighlightMinSeconds = 10 * 60;

    /// <summary>Tonight starts at 18:00 local.</summary>
    public static readonly TimeSpan TonightFrom = TimeSpan.FromHours(18);

    public static TvGuide Build(
        IReadOnlyList<LgTvChannel> tvChannels,
        Func<string, DateTimeOffset, DateTimeOffset, IReadOnlyList<TvScheduleProgram>> programsFor,
        IReadOnlyList<PluginWatchSession> sessions,
        DateTimeOffset now,
        DateOnly day,
        TimeZoneInfo zone)
    {
        var today = TvScheduleTime.DayOf(now, zone);
        var weekEnd = TvScheduleTime.StartOfDay(today.AddDays(TvScheduleCache.DayCount), zone);
        var dayStart = TvScheduleTime.StartOfDay(day, zone);
        var dayEnd = TvScheduleTime.StartOfDay(day.AddDays(1), zone);
        var watched = WatchTimeByChannel(sessions);

        // The TV's channels that a schedule has, by watch time, then the TV's own order.
        var week = new Dictionary<string, IReadOnlyList<TvScheduleProgram>>(StringComparer.OrdinalIgnoreCase);
        var channels = new List<GuideChannel>();
        foreach (var channel in tvChannels.Where(c => !c.IsRadio && !string.IsNullOrWhiteSpace(c.Name)))
        {
            var name = channel.Name.Trim();
            if (week.ContainsKey(name))
            {
                continue;
            }

            var programs = programsFor(name, now.AddHours(-12), weekEnd);
            if (programs.Count == 0)
            {
                continue;
            }

            week[name] = programs;
            channels.Add(new GuideChannel(channel, watched.GetValueOrDefault(name)));
        }

        channels = channels
            .OrderByDescending(c => c.WatchSeconds)
            .ThenBy(c => SortNumber(c.Channel.Number))
            .ThenBy(c => c.Channel.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var onNow = new List<GuideNow>();
        if (day == today)
        {
            foreach (var channel in channels)
            {
                var list = week[channel.Channel.Name.Trim()];
                if (list.FirstOrDefault(p => p.IsOnAir(now)) is { } program)
                {
                    var next = list.FirstOrDefault(p => p.Start >= program.End - TimeSpan.FromMinutes(1) && p.Start > program.Start);
                    var length = (program.End - program.Start).TotalSeconds;
                    onNow.Add(new GuideNow(channel, program, next, length > 0 ? Math.Clamp((now - program.Start).TotalSeconds / length, 0, 1) : 0));
                    if (onNow.Count == OnNowChannels)
                    {
                        break;
                    }
                }
            }
        }

        var tonightFrom = TvScheduleTime.LocalTime(day, TimeOnly.FromTimeSpan(TonightFrom), zone);
        var tonight = new List<GuideTonight>();
        foreach (var channel in channels)
        {
            var programs = week[channel.Channel.Name.Trim()]
                .Where(p => p.Start >= tonightFrom && p.Start < dayEnd && p.End > now)
                .Take(TonightPrograms)
                .ToList();
            if (programs.Count > 0)
            {
                tonight.Add(new GuideTonight(channel, programs));
                if (tonight.Count == TonightChannels)
                {
                    break;
                }
            }
        }

        // Highlights: from the start of the day shown (or now, today), the next airing of each watched series.
        var series = WatchedSeries(sessions);
        var from = day == today ? now : dayStart;
        var highlights = new List<GuideHighlight>();
        if (series.Count > 0)
        {
            var best = new Dictionary<string, GuideHighlight>(StringComparer.Ordinal);
            foreach (var channel in channels)
            {
                foreach (var program in week[channel.Channel.Name.Trim()].Where(p => p.End > from))
                {
                    var key = SeriesKey(program.Title);
                    if (key.Length == 0 || !series.TryGetValue(key, out var seconds) ||
                        (best.TryGetValue(key, out var seen) && seen.Program.Start <= program.Start))
                    {
                        continue;
                    }

                    best[key] = new GuideHighlight(channel, program, seconds);
                }
            }

            highlights = best.Values
                .OrderByDescending(h => h.WatchedSeconds)
                .Take(HighlightCount)
                .OrderBy(h => h.Program.Start)
                .ToList();
        }

        return new TvGuide(day, channels, onNow, tonight, highlights);
    }

    /// <summary>Live TV seconds per channel name, from the <c>tv_channel</c> sessions.</summary>
    public static IReadOnlyDictionary<string, int> WatchTimeByChannel(IEnumerable<PluginWatchSession> sessions) =>
        sessions
            .Where(s => s.Kind == "tv_channel" && s.Details.TryGetValue("channelName", out var n) && !string.IsNullOrWhiteSpace(n))
            .GroupBy(s => s.Details["channelName"].Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Sum(s => s.Seconds), StringComparer.OrdinalIgnoreCase);

    /// <summary>Live TV seconds per series (<see cref="SeriesKey"/>) for those watched at least <see cref="HighlightMinSeconds"/>.</summary>
    public static IReadOnlyDictionary<string, int> WatchedSeries(IEnumerable<PluginWatchSession> sessions) =>
        sessions
            .Where(s => s.Kind == "tv_channel")
            .Select(s => (Key: SeriesKey(s.Details.GetValueOrDefault("programName") ?? s.Title), s.Seconds))
            .Where(s => s.Key.Length > 0)
            .GroupBy(s => s.Key, StringComparer.Ordinal)
            .Select(g => (g.Key, Seconds: g.Sum(s => s.Seconds)))
            .Where(g => g.Seconds >= HighlightMinSeconds)
            .ToDictionary(g => g.Key, g => g.Seconds, StringComparer.Ordinal);

    /// <summary>
    /// A series as one key, the same for every episode and season: "Kriminalkommissær Barnaby XVII (3) (3)" and
    /// "Kriminalkommissær Barnaby XVI (5): Mordene i København" are both "kriminalkommissaer barnaby". The guides put the
    /// episode in brackets ("(5)", "(2:8)"), an episode title after it, and the season as a Roman number.
    /// </summary>
    public static string SeriesKey(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return string.Empty;
        }

        var t = title.Trim();
        if (EpisodeMark().Match(t) is { Success: true, Index: > 0 } mark)
        {
            t = t[..mark.Index];
        }

        var words = ChannelLogoMatcher.Words(t);
        while (words.Count > 1 && RomanNumeral().IsMatch(words[^1]))
        {
            words.RemoveAt(words.Count - 1);
        }

        return string.Join(' ', words);
    }

    /// <summary>The first "(5)", "(2:8)" or "(2/8)": the episode; what follows is the episode's own title.</summary>
    [GeneratedRegex(@"\s*\(\d{1,5}(?:[:/]\d{1,5})?\)")]
    private static partial Regex EpisodeMark();

    /// <summary>A season as a Roman number of two letters or more ("ii", "xvii"; a lone "x" or "v" is left).</summary>
    [GeneratedRegex(@"^(?=[mdclxvi]{2,}$)m*(c[md]|d?c{0,3})(x[cl]|l?x{0,3})(i[xv]|v?i{0,3})$")]
    private static partial Regex RomanNumeral();

    private static int SortNumber(string number) =>
        int.TryParse(number, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : int.MaxValue;
}
