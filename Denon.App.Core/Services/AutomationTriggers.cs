using System.Text.RegularExpressions;
using Denon.App.Core.Models;

namespace Denon.App.Core.Services;

/// <summary>
/// Matching for the event and webhook trigger nodes of an <see cref="AutomationGraph"/>, and the shared
/// "key=value" filter.
/// </summary>
public static partial class AutomationTriggers
{
    /// <summary>The event that POST /api/hooks/{name} publishes on the control stream.</summary>
    public const string WebhookEventName = "webhook.received";

    public const string WebhookDevice = "webhook";

    public const string WebhookOrigin = "webhook";

    /// <summary>Origin of changes that the automation engine made itself.</summary>
    public const string AutomationOrigin = "automation";

    /// <summary>One filter term: <paramref name="Op"/> is =, !=, &gt;, &gt;=, &lt; or &lt;= (the last four compare numbers).</summary>
    public sealed record FilterTerm(string Key, string Value, bool Negate, string Op = "=");

    /// <summary>
    /// A hook name in lower case: letters, digits, '-' and '_', starting with a letter or digit, at most 64.
    /// Returns null when <paramref name="raw"/> is not a valid name.
    /// </summary>
    public static string? NormalizeHookName(string? raw)
    {
        var name = raw?.Trim().ToLowerInvariant() ?? string.Empty;
        return HookNamePattern().IsMatch(name) ? name : null;
    }

    /// <summary>
    /// Parses "key=value, key!=value, key&gt;50, key&lt;=40" terms: the first operator after the key counts. Terms without a
    /// key are ignored.
    /// </summary>
    public static IReadOnlyList<FilterTerm> ParseFilter(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return [];
        }

        var terms = new List<FilterTerm>();
        foreach (var part in raw.Split([',', ';', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var at = part.IndexOfAny(['!', '<', '>', '=']);
            if (at <= 0)
            {
                continue;
            }

            var two = at + 1 < part.Length && part[at + 1] == '=';
            var op = (part[at], two) switch
            {
                ('!', true) => "!=",
                ('>', true) => ">=",
                ('<', true) => "<=",
                ('>', false) => ">",
                ('<', false) => "<",
                ('=', _) => "=",
                _ => null,
            };
            if (op is null)
            {
                continue;
            }

            var key = part[..at].Trim();
            var value = part[(at + op.Length)..].Trim();
            if (key.Length > 0)
            {
                terms.Add(new FilterTerm(key, value, Negate: op == "!=", op));
            }
        }

        return terms;
    }

    private static bool TryNumber(string? text, out double value) =>
        double.TryParse(text?.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out value);

    /// <summary>
    /// True when <paramref name="eventName"/> is one of the comma-separated <paramref name="patterns"/>. A pattern
    /// ending in "*" matches every name that starts with the rest, e.g. "cast.*".
    /// </summary>
    public static bool EventNameMatches(string eventName, string patterns)
    {
        foreach (var wanted in patterns.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var match = wanted.EndsWith('*')
                ? eventName.StartsWith(wanted[..^1], StringComparison.OrdinalIgnoreCase)
                : string.Equals(eventName, wanted, StringComparison.OrdinalIgnoreCase);
            if (match)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// True when every term matches. "device", "origin" and "stream" match the event itself; other keys match
    /// its data. A missing value never equals anything.
    /// </summary>
    public static bool FilterMatches(RoomEvent roomEvent, IReadOnlyList<FilterTerm> terms)
    {
        foreach (var term in terms)
        {
            var actual = term.Key.ToLowerInvariant() switch
            {
                "device" => roomEvent.Device,
                "origin" => roomEvent.Origin,
                "stream" => roomEvent.Stream,
                _ => roomEvent.GetText(term.Key),
            };

            if (term.Op is ">" or ">=" or "<" or "<=")
            {
                // A number compare ("volume>50"): a missing or non-number value never matches.
                if (!TryNumber(actual, out var left) || !TryNumber(term.Value, out var right) || !(term.Op switch
                    {
                        ">" => left > right,
                        ">=" => left >= right,
                        "<" => left < right,
                        _ => left <= right,
                    }))
                {
                    return false;
                }

                continue;
            }

            // "source=DR1|TV 2" matches either value; "source!=DR1|TV 2" matches neither.
            var equal = actual is not null && term.Value
                .Split('|', StringSplitOptions.TrimEntries)
                .Any(value => string.Equals(actual.Trim(), value, StringComparison.OrdinalIgnoreCase));
            if (equal == term.Negate)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// True when the trigger node fires on <paramref name="roomEvent"/>. Only trigger.event and trigger.webhook react
    /// to events; the enabled state and the cooldown are checked by the engine. Room event triggers never fire on
    /// changes made by an automation, so an automation cannot start itself. An event name ending in "*" matches every
    /// event that starts with the rest, e.g. "cast.*".
    /// </summary>
    public static bool Matches(AutomationNode trigger, RoomEvent roomEvent)
    {
        switch (trigger.Type)
        {
            case AutomationNodeTypes.TriggerEvent:
            {
                var wanted = trigger.Get("event");
                if (wanted.Length == 0 ||
                    string.Equals(roomEvent.Origin, AutomationOrigin, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                return EventNameMatches(roomEvent.Event, wanted) && FilterMatches(roomEvent, ParseFilter(trigger.Get("filter")));
            }

            case AutomationNodeTypes.TriggerSource:
            {
                if (!string.Equals(roomEvent.Event, VolumeMemoryService.SourceChangedEvent, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(roomEvent.Origin, AutomationOrigin, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                var only = trigger.Get("source").Trim();
                return (only.Length == 0 || string.Equals(roomEvent.GetText("source"), only, StringComparison.OrdinalIgnoreCase)) &&
                       FilterMatches(roomEvent, ParseFilter(trigger.Get("filter")));
            }

            case AutomationNodeTypes.TriggerWebhook:
            {
                var hook = NormalizeHookName(trigger.Get("hook"));
                return hook is not null &&
                       string.Equals(roomEvent.Event, WebhookEventName, StringComparison.Ordinal) &&
                       string.Equals(roomEvent.GetText("hook"), hook, StringComparison.Ordinal) &&
                       FilterMatches(roomEvent, ParseFilter(trigger.Get("filter")));
            }

            default:
                return false;
        }
    }

    /// <summary>
    /// When a sunset or sunrise trigger fires on the local calendar <paramref name="date"/>: the sun time plus the
    /// node's offset, and the sun time itself. Null when the location is not set or the sun does not rise or set
    /// that day.
    /// </summary>
    public static (DateTimeOffset At, DateTimeOffset Sun)? SunTriggerTime(AutomationNode trigger, LocationSettings location, DateOnly date)
    {
        if (!location.IsSet)
        {
            return null;
        }

        var (rise, set) = SunTimes.For(date, location.Latitude!.Value, location.Longitude!.Value);
        var sun = trigger.Get("event") == "sunrise" ? rise : set;
        if (sun is not { } time)
        {
            return null;
        }

        var offset = int.TryParse(trigger.Get("offset"), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var minutes)
            ? Math.Clamp(minutes, -240, 240)
            : 0;
        return (time.AddMinutes(offset), time);
    }

    /// <summary>"Sunset 16:02 + 15 min", in local time.</summary>
    public static string DescribeSun(AutomationNode trigger, DateTimeOffset sun)
    {
        var offset = int.TryParse(trigger.Get("offset"), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var minutes)
            ? Math.Clamp(minutes, -240, 240)
            : 0;
        var name = trigger.Get("event") == "sunrise" ? "Sunrise" : "Sunset";
        var shift = offset switch
        {
            > 0 => $" + {offset} min",
            < 0 => $" − {-offset} min",
            _ => string.Empty,
        };
        return $"{name} {sun.ToLocalTime():HH:mm}{shift}";
    }

    /// <summary>"Weekdays", "Weekends", or anything else for every day.</summary>
    public static bool MatchesDays(string? days, DayOfWeek day) =>
        (days?.Trim().ToLowerInvariant()) switch
        {
            "weekdays" => day is >= DayOfWeek.Monday and <= DayOfWeek.Friday,
            "weekends" => day is DayOfWeek.Saturday or DayOfWeek.Sunday,
            _ => true,
        };

    /// <summary>A short line for the activity log, e.g. "power.changed (from=standby, to=on)".</summary>
    public static string Describe(RoomEvent roomEvent)
    {
        var pairs = (roomEvent.Data ?? new Dictionary<string, object?>())
            .Keys
            .Take(4)
            .Select(k => $"{k}={Truncate(roomEvent.GetText(k), 40)}");
        var detail = string.Join(", ", pairs);
        return detail.Length > 0 ? $"{roomEvent.Event} ({detail})" : roomEvent.Event;
    }

    private static string Truncate(string? text, int max) =>
        text is null ? "" : text.Length <= max ? text : text[..max] + "…";

    [GeneratedRegex("^[a-z0-9][a-z0-9_-]{0,63}$")]
    private static partial Regex HookNamePattern();
}
