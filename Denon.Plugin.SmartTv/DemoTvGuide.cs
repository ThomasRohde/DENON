using Denon.App.PluginSdk;

namespace Denon.Plugin.SmartTv;

/// <summary>
/// A made-up week of TV for Demo Mode and the README screenshots: invented channels and programs, built from the
/// clock (no download), and a little invented viewing so the ranking and the highlights show.
/// </summary>
internal static class DemoTvGuide
{
    public static readonly IReadOnlyList<LgTvChannel> Channels =
    [
        new("demo-1", "1", "Channel One", false),
        new("demo-2", "2", "Northline", false),
        new("demo-3", "3", "Studio Drama", false),
        new("demo-4", "4", "Kids Plus", false),
        new("demo-5", "5", "World News 24", false),
        new("demo-6", "6", "Sport Live", false),
        new("demo-7", "7", "Docs & Nature", false),
        new("demo-8", "8", "Cinema Classic", false),
    ];

    /// <summary>Each channel's day, from 06:00: (minutes, title, category).</summary>
    private static readonly Dictionary<string, (int Minutes, string Title, string Category)[]> Days = new(StringComparer.Ordinal)
    {
        ["Channel One"] =
        [
            (180, "Good Morning", "Talk"), (60, "Midday News", "News"), (90, "The Antique Hunters ({0})", "Leisure"),
            (60, "Harbour Vets ({0}:8)", "Documentary"), (90, "Afternoon Film", "Film"), (30, "Evening News", "News"),
            (60, "Quiz Night ({0})", "Entertainment"), (90, "Inspector Hale III ({0})", "Crime"), (60, "Late News", "News"),
            (90, "Night Film", "Film"), (420, "Overnight Repeats", "Other"),
        ],
        ["Northline"] =
        [
            (120, "Breakfast Show", "Talk"), (120, "Home Makeover ({0})", "Leisure"), (60, "Lunch Report", "News"),
            (120, "Road Patrol ({0})", "Documentary"), (90, "Kitchen Duel ({0})", "Entertainment"), (30, "Northline News", "News"),
            (60, "Island Life ({0}:10)", "Documentary"), (120, "Saturday Film", "Film"), (60, "Comedy Hour", "Entertainment"),
            (480, "Night Mix", "Other"),
        ],
        ["Studio Drama"] =
        [
            (240, "Drama Repeats", "Drama"), (120, "The Family Farm ({0})", "Drama"), (120, "Hospital Ward ({0})", "Drama"),
            (120, "Coast Guard ({0})", "Drama"), (60, "Inspector Hale II ({0})", "Crime"), (90, "The Long Winter ({0}:6)", "Drama"),
            (90, "Courtroom ({0})", "Drama"), (510, "Night Drama", "Drama"),
        ],
        ["Kids Plus"] =
        [
            (180, "Morning Cartoons", "Kids"), (120, "Puzzle Pals ({0})", "Kids"), (120, "Space Rangers ({0})", "Kids"),
            (120, "Craft Club", "Kids"), (120, "Bedtime Stories", "Kids"), (780, "Kids Plus Sleeps", "Kids"),
        ],
        ["World News 24"] =
        [
            (60, "World Today", "News"), (60, "Markets", "News"), (60, "World Today", "News"), (60, "Business Hour", "News"),
            (60, "World Today", "News"), (60, "Science Now", "News"), (60, "World Today", "News"), (60, "Talking Point", "News"),
            (60, "World Today", "News"), (60, "Sport Today", "News"), (60, "World Today", "News"), (60, "Weekend Report", "News"),
            (720, "World Overnight", "News"),
        ],
        ["Sport Live"] =
        [
            (180, "Sport Highlights", "Sport"), (120, "Cycling: Stage {0}", "Sport"), (120, "Tennis Live", "Sport"),
            (120, "Football Countdown", "Sport"), (120, "Football: League Match", "Sport"), (60, "Match Review", "Sport"),
            (720, "Sport Overnight", "Sport"),
        ],
        ["Docs & Nature"] =
        [
            (180, "Wild Places ({0})", "Documentary"), (120, "Ocean Giants ({0}:6)", "Documentary"), (120, "Lost Cities ({0})", "Documentary"),
            (120, "Mountain Rescue ({0})", "Documentary"), (60, "Planet Kitchen", "Documentary"), (60, "Wild Places ({0})", "Documentary"),
            (60, "The Big Build ({0})", "Documentary"), (720, "Docs Overnight", "Documentary"),
        ],
        ["Cinema Classic"] =
        [
            (120, "Morning Matinee", "Film"), (120, "Western Classic", "Film"), (120, "Musical Afternoon", "Film"),
            (120, "Silent Era", "Film"), (120, "Film Noir", "Film"), (150, "Prime Classic", "Film"), (690, "Night Classics", "Film"),
        ],
    };

    /// <summary>The programs of a demo channel that overlap [from, to), built for the days around them.</summary>
    public static IReadOnlyList<TvScheduleProgram> ProgramsFor(string channelName, DateTimeOffset from, DateTimeOffset to)
    {
        if (!Days.TryGetValue(channelName.Trim(), out var day) ||
            Channels.FirstOrDefault(c => c.Name == channelName.Trim()) is not { } channel)
        {
            return [];
        }

        var zone = TimeZoneInfo.Local;
        var first = TvScheduleTime.DayOf(from, zone).AddDays(-1);
        var last = TvScheduleTime.DayOf(to, zone);
        var list = new List<TvScheduleProgram>();
        for (var date = first; date <= last; date = date.AddDays(1))
        {
            var start = TvScheduleTime.StartOfDay(date, zone).AddHours(6);
            var episode = date.DayNumber % 12 + 1;
            foreach (var (minutes, title, category) in day)
            {
                var end = start.AddMinutes(minutes);
                if (end > from && start < to)
                {
                    list.Add(new TvScheduleProgram(channel.Id, string.Format(System.Globalization.CultureInfo.InvariantCulture, title, episode), start, end, category));
                }

                start = end;
            }
        }

        return list;
    }

    /// <summary>Made-up Live TV viewing of the last weeks: who is watched most, and two series watched before.</summary>
    public static IReadOnlyList<PluginWatchSession> Sessions(DateTimeOffset now) =>
    [
        Session(now.AddDays(-6), 3 * 3600, "Northline", "Island Life (3:10)"),
        Session(now.AddDays(-5), 2 * 3600, "Channel One", "Inspector Hale III (4)"),
        Session(now.AddDays(-4), 5400, "Docs & Nature", "Ocean Giants (2:6)"),
        Session(now.AddDays(-3), 3600, "Channel One", "Evening News"),
        Session(now.AddDays(-2), 2400, "Sport Live", "Football: League Match"),
        Session(now.AddDays(-1), 1800, "World News 24", "World Today"),
    ];

    private static PluginWatchSession Session(DateTimeOffset start, int seconds, string channel, string title) =>
        new(start, seconds, "tv_channel", title, new Dictionary<string, string>
        {
            ["kind"] = "tv_channel",
            ["title"] = title,
            ["channelName"] = channel,
            ["programName"] = title,
        });
}
