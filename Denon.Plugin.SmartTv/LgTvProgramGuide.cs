using System.Globalization;
using System.Text.Json;

namespace Denon.Plugin.SmartTv;

/// <summary>
/// Reads the TV's program information. <c>ssap://tv/getChannelCurrentProgramInfo</c> names the program on air (DVB EIT
/// present); <c>ssap://tv/getChannelProgramInfo</c> is the channel's guide, which on some TVs holds another day (seen:
/// the next day's schedule, so a daily series at the same hour looked right). Times come as "yyyy,MM,dd,HH,mm,ss" in
/// UTC (<c>startTime</c>) and TV-local time (<c>localStartTime</c>).
/// </summary>
public static class LgTvProgramGuide
{
    /// <summary>The current and next program.</summary>
    public sealed record Pick(LgTvProgram? Current, LgTvProgram? Next);

    /// <summary>
    /// The programs in the reply, sorted by start (UTC instants with the TV's local offset). Programs without a name
    /// or with an unreadable time are skipped.
    /// </summary>
    public static IReadOnlyList<LgTvProgram> Parse(JsonElement payload)
    {
        var list = new List<LgTvProgram>();
        if (payload.ValueKind != JsonValueKind.Object ||
            !payload.TryGetProperty("programList", out var programs) ||
            programs.ValueKind != JsonValueKind.Array)
        {
            return list;
        }

        foreach (var p in programs.EnumerateArray())
        {
            if (ParseProgram(p) is { } program)
            {
                list.Add(program);
            }
        }

        list.Sort((a, b) => a.Start.CompareTo(b.Start));
        return list;
    }

    /// <summary>
    /// The program on air from <c>getChannelCurrentProgramInfo</c>: the reply itself, or its <c>program</c> object.
    /// Null without a name or readable times.
    /// </summary>
    public static LgTvProgram? ParseCurrent(JsonElement payload) =>
        payload.ValueKind != JsonValueKind.Object ? null
        : payload.TryGetProperty("program", out var inner) && inner.ValueKind == JsonValueKind.Object ? ParseProgram(inner)
        : ParseProgram(payload);

    private static LgTvProgram? ParseProgram(JsonElement p)
    {
        var name = Str(p, "programName")?.Trim();
        if (string.IsNullOrEmpty(name) ||
            ParseTime(Str(p, "startTime")) is not { } startUtc ||
            ParseTime(Str(p, "endTime")) is not { } endUtc ||
            endUtc <= startUtc)
        {
            return null;
        }

        // The TV's offset from UTC, from its local start time (whole minutes, within ±14 h).
        var offset = TimeSpan.Zero;
        if (ParseTime(Str(p, "localStartTime")) is { } localStart)
        {
            var minutes = Math.Round((localStart - startUtc).TotalMinutes);
            if (Math.Abs(minutes) <= 14 * 60)
            {
                offset = TimeSpan.FromMinutes(minutes);
            }
        }

        return new LgTvProgram(
            name,
            new DateTimeOffset(startUtc + offset, offset),
            new DateTimeOffset(endUtc + offset, offset));
    }

    /// <summary>
    /// The program on air at <paramref name="now"/> and the one after it, best source first: <paramref name="onAir"/>
    /// (the TV's <c>getChannelCurrentProgramInfo</c>) when it covers now, then the public <paramref name="schedule"/>
    /// (<see cref="TvScheduleCache"/>), then the TV's <paramref name="guide"/> (<c>getChannelProgramInfo</c>) only where
    /// it covers now: it can hold another day, and no title is better than another day's.
    /// </summary>
    public static Pick PickCurrent(
        IReadOnlyList<LgTvProgram> guide,
        DateTimeOffset now,
        LgTvProgram? onAir = null,
        IReadOnlyList<LgTvProgram>? schedule = null)
    {
        schedule ??= [];
        var current = onAir is { } a && a.Start <= now && now < a.End
            ? a
            : schedule.FirstOrDefault(p => p.Start <= now && now < p.End) ??
              guide.FirstOrDefault(p => p.Start <= now && now < p.End);
        if (current is null)
        {
            return new Pick(null, null);
        }

        return new Pick(current, NextAfter(schedule, current) ?? NextAfter(guide, current));
    }

    /// <summary>
    /// The program that starts where <paramref name="current"/> ends (slack for rounded guide times). A guide for
    /// another day has nothing there, so no "next" either.
    /// </summary>
    private static LgTvProgram? NextAfter(IReadOnlyList<LgTvProgram> programs, LgTvProgram current) =>
        programs.FirstOrDefault(p =>
            p.Start > current.Start &&
            p.Start >= current.End - TimeSpan.FromMinutes(1) &&
            p.Start <= current.End + TimeSpan.FromMinutes(15));

    /// <summary>"2026,11,25,13,55,00" as a <see cref="DateTime"/> (kind unspecified), or null.</summary>
    internal static DateTime? ParseTime(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var parts = text.Split(',');
        if (parts.Length != 6)
        {
            return null;
        }

        var n = new int[6];
        for (var i = 0; i < 6; i++)
        {
            if (!int.TryParse(parts[i].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out n[i]))
            {
                return null;
            }
        }

        try
        {
            return new DateTime(n[0], n[1], n[2], n[3], n[4], n[5], DateTimeKind.Unspecified);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
