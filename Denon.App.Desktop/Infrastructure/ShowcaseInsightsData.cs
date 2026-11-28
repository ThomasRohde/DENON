using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using Denon.App.Core.Insights;
using Denon.App.Core.Services;

namespace Denon.App.Desktop.Infrastructure;

/// <summary>
/// Made-up habit events for the Insights screenshot (screenshot mode only). It writes 60 days of demo sessions,
/// volume changes, automations and lights into the empty temporary data folder of screenshot mode, so the picture
/// never shows the user's own event log. Fixed seed: the same week looks the same on every run.
/// </summary>
internal static class ShowcaseInsightsData
{
    private const string Avr = "Denon AVR-X2400H";

    private static readonly JsonSerializerOptions LineOptions = new() { WriteIndented = false };

    private static readonly (string App, string[] Titles)[] Shows =
    [
        ("Netflix", ["The Quiet Harbour: Episode 3", "The Quiet Harbour: Episode 4", "Northern Lights Kitchen", "Deep Field: Episode 1"]),
        ("Apple TV+", ["Blue Hour: Episode 2", "Blue Hour: Episode 3", "The Long Coast"]),
        ("Disney+", ["Starlight Valley", "Paper Planes"]),
    ];

    private static readonly string[] Channels = ["News 24", "Arena Sport", "Classic Movies"];

    private static readonly string[] Tracks =
    [
        "Daft Punk - Get Lucky (Official Audio) ft. Pharrell Williams",
        "Daft Punk - Instant Crush (Video) ft. Julian Casablancas",
        "Daft Punk - Lose Yourself to Dance (Official Audio)",
    ];

    private static readonly string[] Stations = ["Radio Paradise — Main Mix", "SomaFM Groove Salad", "DR P8 Jazz"];

    public static void Write(string eventsDirectory, DateTimeOffset now)
    {
        Directory.CreateDirectory(eventsDirectory);
        var random = new Random(73);
        var lines = new List<(string Stream, DateTimeOffset At, string Json)>();

        void Add(string stream, string device, string name, string origin, DateTimeOffset at, Dictionary<string, object?> data)
        {
            if (at > now)
            {
                return;
            }

            var envelope = new Dictionary<string, object?>
            {
                ["ts"] = at.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture),
                ["day"] = at.ToString("ddd", CultureInfo.InvariantCulture),
                ["block"] = InsightsReport.BlockOf(at.Hour),
                ["stream"] = stream,
                ["device"] = device,
                ["event"] = name,
                ["origin"] = origin,
                ["data"] = data,
            };
            lines.Add((stream, at, JsonSerializer.Serialize(envelope, LineOptions)));
        }

        // A session on the receiver input under it: power on, the session, volume changes, power off.
        void Sitting(DateTimeOffset start, int minutes, string input, string inputName, string soundMode, double volume,
            string kind, string device, string title, Dictionary<string, object?> extra, string powerOrigin)
        {
            var end = start.AddMinutes(minutes);
            if (end > now)
            {
                return; // Only finished sittings: the receiver plays the demo radio right now.
            }

            var seconds = minutes * 60;
            Add(EventTelemetryLog.StreamAvr, Avr, "power.changed", powerOrigin, start,
                new() { ["from"] = "standby", ["to"] = "on", ["input"] = input, ["volume"] = volume });
            Add(EventTelemetryLog.StreamAvr, Avr, "input.changed", powerOrigin, start.AddSeconds(20),
                new() { ["from"] = "NET", ["to"] = input, ["friendlyName"] = inputName });

            var startData = new Dictionary<string, object?>(extra) { ["kind"] = kind, ["title"] = title };
            Add(EventTelemetryLog.StreamMedia, device, "session.started", "external", start.AddSeconds(30), startData);

            var level = volume;
            string[] origins = ["external", "desktop_ui", "phone_remote", "external", "hotkey", "mcp_agent"];
            var changes = 1 + random.Next(3);
            for (var i = 0; i < changes; i++)
            {
                var to = Math.Clamp(Math.Round(level + random.Next(-4, 6)), 20, 60);
                Add(EventTelemetryLog.StreamAvr, Avr, "volume.settled", origins[random.Next(origins.Length)],
                    start.AddSeconds(seconds * (i + 1) / (changes + 1)),
                    new() { ["from"] = level, ["to"] = to, ["delta"] = to - level, ["input"] = input, ["soundMode"] = soundMode });
                level = to;
            }

            var ended = new Dictionary<string, object?>(extra)
            {
                ["kind"] = kind,
                ["title"] = title,
                ["durationSec"] = seconds,
                ["exclusiveSec"] = seconds,
                ["avgVolume"] = Math.Round((volume + level) / 2, 1),
            };
            Add(EventTelemetryLog.StreamMedia, device, "session.ended", "external", end, ended);

            // The receiver input ran the whole time; the session above counts the time, so this one counts none.
            Add(EventTelemetryLog.StreamMedia, Avr, "session.ended", "external", end.AddSeconds(40), new()
            {
                ["kind"] = "avr_input",
                ["title"] = inputName,
                ["input"] = input,
                ["soundMode"] = soundMode,
                ["durationSec"] = seconds + 60,
                ["exclusiveSec"] = 0,
            });
            Add(EventTelemetryLog.StreamAvr, Avr, "power.changed", "automation", end.AddSeconds(50),
                new() { ["from"] = "on", ["to"] = "standby", ["input"] = input, ["volume"] = level });
        }

        void Lights(DateTimeOffset at, int from, int to, string origin) =>
            Add(EventTelemetryLog.StreamLighting, "philips-hue", "lighting.state_changed", origin, at,
                new() { ["from"] = from, ["to"] = to, ["total"] = 6 });

        void Automation(DateTimeOffset at, string name, string trigger, string outcome, string summary) =>
            Add(EventTelemetryLog.StreamControl, "automation", "automation.triggered", "automation", at,
                new() { ["automation"] = name, ["trigger"] = trigger, ["outcome"] = outcome, ["summary"] = summary });

        var today = now.Date;
        for (var back = 59; back >= 0; back--)
        {
            var date = today.AddDays(-back);
            DateTimeOffset At(double hour) => new DateTimeOffset(date, now.Offset).AddHours(hour);
            var weekend = date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday;
            var recent = back < 7 ? 1.15 : 1.0; // A little more this week than the week before.

            // Weekday mornings: radio on HEOS or the kitchen HomePod.
            if (!weekend && random.NextDouble() < 0.8)
            {
                var start = At(6.9 + random.NextDouble() * 0.4);
                Automation(start.AddSeconds(-5), "Morning radio", "07:00 on weekdays", "acted", "HEOS Music, Radio Paradise, volume 32");
                Sitting(start, 30 + random.Next(35), "NET", "HEOS Music", "STEREO", 32, "radio", "heos",
                    Stations[random.Next(Stations.Length)], new() { ["source"] = "Internet radio" }, "automation");
            }
            else if (!weekend)
            {
                Automation(At(7), "Morning radio", "07:00 on weekdays", "nothing", "The receiver was already on");
            }

            if (random.NextDouble() < 0.35)
            {
                var start = At(7.6 + random.NextDouble());
                var end = start.AddMinutes(20 + random.Next(30));
                if (end <= now)
                {
                    Add(EventTelemetryLog.StreamMedia, "homepod", "session.ended", "external", end, new()
                    {
                        ["kind"] = "homepod",
                        ["app"] = "Music",
                        ["title"] = "Morning Acoustic",
                        ["homepodDevice"] = "Kitchen",
                        ["durationSec"] = (int)(end - start).TotalSeconds,
                        ["exclusiveSec"] = (int)(end - start).TotalSeconds,
                    });
                }
            }

            // Weekend afternoons: YouTube Music from Denon Desktop.
            if (weekend && random.NextDouble() < 0.8)
            {
                Sitting(At(14 + random.NextDouble() * 2), (int)((40 + random.Next(80)) * recent), "NET", "HEOS Music", "STEREO", 38,
                    "youtube", "youtube", Tracks[random.Next(Tracks.Length)], new() { ["source"] = "YouTube" }, "desktop_ui");
            }

            // Evenings: a series on the Apple TV, a YouTube cast or live TV.
            if (random.NextDouble() < (weekend ? 0.95 : 0.8))
            {
                var start = At(19.4 + random.NextDouble() * 1.6);
                var minutes = (int)((weekend ? 110 : 70) * recent) + random.Next(60);
                var pick = random.NextDouble();
                Automation(start.AddSeconds(-8), "Movie night", "Apple TV woke", "acted", "Media Player, MULTI CH STEREO, volume 45, lights dimmed");
                Lights(start.AddSeconds(-4), 4, 2, "automation");
                if (pick < 0.6)
                {
                    var (app, titles) = Shows[random.Next(Shows.Length)];
                    Sitting(start, minutes, "MPLAY", "Media Player", weekend ? "DOLBY DIGITAL" : "MULTI CH STEREO", 45, "appletv", "appletv",
                        titles[random.Next(titles.Length)], new() { ["app"] = app, ["appleTvDevice"] = "Living Room" }, "automation");
                }
                else if (pick < 0.85)
                {
                    Sitting(start, minutes / 2, "TV", "TV Audio", "MULTI CH STEREO", 40, "cast", "chromecast",
                        "YouTube", new() { ["app"] = "YouTube", ["castDevice"] = "Living Room TV" }, "external");
                }
                else
                {
                    var channel = Channels[random.Next(Channels.Length)];
                    Sitting(start, minutes / 2, "TV", "TV Audio", "STEREO", 38, "tv_channel", "smart-tv",
                        $"Live TV ({channel})", new() { ["channelName"] = channel }, "external");
                }

                Lights(start.AddMinutes(minutes).AddMinutes(1), 2, 0, "external");
                if (weekend && random.NextDouble() < 0.5)
                {
                    Add(EventTelemetryLog.StreamLighting, "philips-hue", "music_sync.changed", "desktop_ui", start.AddMinutes(5),
                        new() { ["enabled"] = true, ["mode"] = "Movie" });
                }
            }

            if (random.NextDouble() < 0.25)
            {
                Add(EventTelemetryLog.StreamAvr, Avr, "scene.activated", "smart_scene", At(21.5), new() { ["sceneName"] = "Late Night" });
            }
        }

        foreach (var file in lines.GroupBy(l => (l.Stream, Day: l.At.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))))
        {
            var path = Path.Combine(eventsDirectory, $"{file.Key.Stream}-{file.Key.Day}.jsonl");
            File.WriteAllLines(path, file.OrderBy(l => l.At).Select(l => l.Json), new UTF8Encoding(false));
        }
    }
}
