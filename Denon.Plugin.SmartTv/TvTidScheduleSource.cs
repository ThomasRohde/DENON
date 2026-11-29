using System.Globalization;
using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace Denon.Plugin.SmartTv;

/// <summary>
/// The Danish schedule of tvtid.tv2.dk (unofficial JSON API, as the community clients use it): the channel list from
/// <c>/schedules/channels</c>, then <c>/epg/dayviews/{yyyy-MM-dd}</c> with every channel (<c>ch=</c> repeated) in one
/// call per day. A dayview is a "TV day" (about 05–06 to 05–06 local), so the day before the first wanted day is read
/// too and the programs are regrouped by local calendar day. Times are Unix seconds (UTC).
/// </summary>
public sealed class TvTidScheduleSource : ITvScheduleSource
{
    internal const string BaseUrl = "https://tvtid-api.api.tv2.dk/api/tvtid/v1";
    private const long MaxBytes = 16L * 1024 * 1024;

    public string Id => "tvtid";

    public string Name => "tvtid.tv2.dk";

    public async Task<IReadOnlyList<TvScheduleDay>> FetchAsync(HttpClient http, IReadOnlyList<DateOnly> days, TimeZoneInfo zone, CancellationToken ct)
    {
        if (days.Count == 0)
        {
            return [];
        }

        var channels = ParseChannels(await GetAsync(http, $"{BaseUrl}/schedules/channels", ct));
        if (channels.Count == 0)
        {
            throw new TvScheduleFormatException("the channel list is empty");
        }

        var query = new StringBuilder();
        foreach (var channel in channels)
        {
            query.Append(query.Length == 0 ? '?' : '&').Append("ch=").Append(Uri.EscapeDataString(channel.Id));
        }

        var programs = new List<TvScheduleProgram>();
        var tvDays = days.Prepend(days.Min().AddDays(-1)).Distinct().Order().ToList();
        foreach (var day in tvDays)
        {
            var url = $"{BaseUrl}/epg/dayviews/{day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}{query}";
            byte[] reply;
            try
            {
                reply = await GetAsync(http, url, ct);
            }
            catch (HttpRequestException) when (day < days.Min())
            {
                continue; // The day before is only for the early hours; tvtid keeps one day back.
            }

            programs.AddRange(ParseDay(reply));
        }

        return Group(channels, programs, days, zone);
    }

    /// <summary>The channels of <c>/schedules/channels</c>: <c>{"channels":[{"id":"1","title":"DR1",…}]}</c>.</summary>
    public static IReadOnlyList<TvScheduleChannel> ParseChannels(byte[] json)
    {
        using var doc = Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("channels", out var list) || list.ValueKind != JsonValueKind.Array)
        {
            throw new TvScheduleFormatException("the channel list has no \"channels\" array");
        }

        var channels = new List<TvScheduleChannel>();
        foreach (var c in list.EnumerateArray())
        {
            var id = Text(c, "id");
            var title = Text(c, "title");
            if (!string.IsNullOrEmpty(id) && !string.IsNullOrEmpty(title))
            {
                channels.Add(new TvScheduleChannel(id, title));
            }
        }

        return channels;
    }

    /// <summary>
    /// The programs of a dayview: <c>[{"id":"1","programs":[{"id","title","start","stop","categories"}]}]</c>. A
    /// reply that is not that array is a changed API.
    /// </summary>
    public static IReadOnlyList<TvScheduleProgram> ParseDay(byte[] json)
    {
        using var doc = Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
        {
            throw new TvScheduleFormatException($"a dayview is a {doc.RootElement.ValueKind}, not an array");
        }

        var programs = new List<TvScheduleProgram>();
        foreach (var channel in doc.RootElement.EnumerateArray())
        {
            var channelId = Text(channel, "id");
            if (string.IsNullOrEmpty(channelId) ||
                !channel.TryGetProperty("programs", out var list) || list.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var p in list.EnumerateArray())
            {
                var title = Text(p, "title");
                if (string.IsNullOrEmpty(title) || Seconds(p, "start") is not { } start || Seconds(p, "stop") is not { } stop || stop <= start)
                {
                    continue;
                }

                string? category = null;
                if (p.TryGetProperty("categories", out var categories) && categories.ValueKind == JsonValueKind.Array)
                {
                    category = categories.EnumerateArray()
                        .Where(c => c.ValueKind == JsonValueKind.String)
                        .Select(c => c.GetString())
                        .FirstOrDefault(c => !string.IsNullOrWhiteSpace(c) && c != "Programmer");
                }

                programs.Add(new TvScheduleProgram(
                    channelId,
                    title,
                    DateTimeOffset.FromUnixTimeSeconds(start),
                    DateTimeOffset.FromUnixTimeSeconds(stop),
                    category));
            }
        }

        return programs;
    }

    /// <summary>The programs by local calendar day of their start, for the wanted days.</summary>
    internal static IReadOnlyList<TvScheduleDay> Group(
        IReadOnlyList<TvScheduleChannel> channels,
        IEnumerable<TvScheduleProgram> programs,
        IReadOnlyList<DateOnly> days,
        TimeZoneInfo zone)
    {
        var wanted = days.ToHashSet();
        return programs
            .DistinctBy(p => (p.ChannelId, p.Start))
            .GroupBy(p => TvScheduleTime.DayOf(p.Start, zone))
            .Where(g => wanted.Contains(g.Key))
            .OrderBy(g => g.Key)
            .Select(g => new TvScheduleDay(g.Key, channels, g.OrderBy(p => p.Start).ToList()))
            .ToList();
    }

    private static async Task<byte[]> GetAsync(HttpClient http, string url, CancellationToken ct)
    {
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"HTTP {(int)response.StatusCode} for {new Uri(url).AbsolutePath}");
        }

        return await TvScheduleTime.ReadCappedAsync(response, MaxBytes, ct);
    }

    private static JsonDocument Parse(byte[] json)
    {
        try
        {
            return JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new TvScheduleFormatException($"the reply is not JSON ({ex.Message})");
        }
    }

    /// <summary>A trimmed text field (tvtid ends some titles with a no-break space), or a number as text.</summary>
    private static string? Text(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v)
            ? v.ValueKind switch
            {
                JsonValueKind.String => v.GetString()?.Trim(' ', ' ', '\t', '\r', '\n'),
                JsonValueKind.Number => v.GetRawText(),
                _ => null,
            }
            : null;

    private static long? Seconds(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) && n > 0 ? n : null;
}
