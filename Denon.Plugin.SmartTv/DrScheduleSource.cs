using System.Globalization;
using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace Denon.Plugin.SmartTv;

/// <summary>
/// DR's own channels (DR1, DR2, DR Ramasjang, …) from the JSON API behind dr.dk/drtv: the TV-guide channel list
/// (<c>/api/lists/195869</c>; DR's own have the category "dr"), then <c>/api/schedules</c> with all of them for one
/// 24-hour window per local day. The window is given in UTC (<c>date</c> and <c>hour</c> of local midnight).
/// </summary>
public sealed class DrScheduleSource : ITvScheduleSource
{
    internal const string BaseUrl = "https://production-cdn.dr-massive.com/api";
    private const long MaxBytes = 16L * 1024 * 1024;

    public string Id => "dr";

    public string Name => "dr.dk";

    public async Task<IReadOnlyList<TvScheduleDay>> FetchAsync(HttpClient http, IReadOnlyList<DateOnly> days, TimeZoneInfo zone, CancellationToken ct)
    {
        if (days.Count == 0)
        {
            return [];
        }

        var channels = ParseChannels(await GetAsync(http, $"{BaseUrl}/lists/195869?page=1&page_size=100", ct));
        if (channels.Count == 0)
        {
            throw new TvScheduleFormatException("the channel list has no DR channels");
        }

        var ids = new StringBuilder();
        foreach (var channel in channels)
        {
            ids.Append("&channels=").Append(Uri.EscapeDataString(channel.Id));
        }

        var result = new List<TvScheduleDay>();
        foreach (var day in days.Distinct().Order())
        {
            var fetched = new List<TvScheduleProgram>();
            foreach (var (start, hours) in Windows(day, zone))
            {
                var url = $"{BaseUrl}/schedules?date={start.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}" +
                          $"&hour={start.Hour.ToString(CultureInfo.InvariantCulture)}&duration={hours.ToString(CultureInfo.InvariantCulture)}{ids}";
                fetched.AddRange(ParseSchedules(await GetAsync(http, url, ct)));
            }

            var programs = fetched
                .Where(p => TvScheduleTime.DayOf(p.Start, zone) == day)
                .DistinctBy(p => (p.ChannelId, p.Start))
                .OrderBy(p => p.Start)
                .ToList();
            if (programs.Count > 0)
            {
                result.Add(new TvScheduleDay(day, channels, programs));
            }
        }

        return result;
    }

    /// <summary>
    /// The UTC windows (start, whole hours) of the API that cover a local day: one of 24 h, and a second one for the
    /// 25th hour of the day the clocks go back (the API takes at most 24 h).
    /// </summary>
    internal static IReadOnlyList<(DateTime StartUtc, int Hours)> Windows(DateOnly day, TimeZoneInfo zone)
    {
        var start = TvScheduleTime.StartOfDay(day, zone).UtcDateTime;
        var hours = (int)Math.Ceiling((TvScheduleTime.StartOfDay(day.AddDays(1), zone).UtcDateTime - start).TotalHours);
        return hours <= 24
            ? [(start, 24)]
            : [(start, 24), (start.AddHours(24), hours - 24)];
    }

    /// <summary>DR's own channels in the TV-guide list: <c>{"items":[{"id":"20875","title":"DR1","categories":["dr"]}]}</c>.</summary>
    public static IReadOnlyList<TvScheduleChannel> ParseChannels(byte[] json)
    {
        using var doc = Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
        {
            throw new TvScheduleFormatException("the channel list has no \"items\" array");
        }

        var channels = new List<TvScheduleChannel>();
        foreach (var item in items.EnumerateArray())
        {
            var isDr = item.TryGetProperty("categories", out var categories) && categories.ValueKind == JsonValueKind.Array &&
                       categories.EnumerateArray().Any(c => c.ValueKind == JsonValueKind.String && c.GetString() == "dr");
            if (isDr && Text(item, "id") is { Length: > 0 } id && Text(item, "title") is { Length: > 0 } title)
            {
                channels.Add(new TvScheduleChannel(id, title));
            }
        }

        return channels;
    }

    /// <summary>
    /// The programs of <c>/api/schedules</c>: <c>[{"channelId","schedules":[{"id","startDate","endDate","item":{"title",
    /// "seasonNumber","episodeNumber","keywords"}}]}]</c>. A program that overlaps the window edge comes in both
    /// windows; the schedule id says it is the same.
    /// </summary>
    public static IReadOnlyList<TvScheduleProgram> ParseSchedules(byte[] json)
    {
        using var doc = Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
        {
            throw new TvScheduleFormatException($"the schedules reply is a {doc.RootElement.ValueKind}, not an array");
        }

        var programs = new List<TvScheduleProgram>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var block in doc.RootElement.EnumerateArray())
        {
            if (!block.TryGetProperty("schedules", out var schedules) || schedules.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var s in schedules.EnumerateArray())
            {
                if (Text(s, "channelId") is not { Length: > 0 } channelId ||
                    !s.TryGetProperty("item", out var item) || item.ValueKind != JsonValueKind.Object ||
                    Text(item, "title") is not { Length: > 0 } title ||
                    Time(s, "startDate") is not { } start || Time(s, "endDate") is not { } end || end <= start ||
                    !seen.Add(Text(s, "id") ?? $"{channelId}|{start:O}"))
                {
                    continue;
                }

                programs.Add(new TvScheduleProgram(channelId, title, start, end, Genre(item), Episode(item)));
            }
        }

        return programs;
    }

    /// <summary>"S16 E5" from seasonNumber and episodeNumber (a season like 2026 is a year: just the episode).</summary>
    private static string? Episode(JsonElement item)
    {
        var season = Int(item, "seasonNumber");
        var episode = Int(item, "episodeNumber");
        if (season is > 100)
        {
            season = null;
        }

        return (season, episode) switch
        {
            ({ } s, { } e) => $"S{s} E{e}",
            (null, { } e) => $"E{e}",
            _ => null,
        };
    }

    /// <summary>The top genre keyword ("editorialptaxtop_serier" → "Serier").</summary>
    private static string? Genre(JsonElement item)
    {
        const string prefix = "editorialptaxtop_";
        if (!item.TryGetProperty("keywords", out var keywords) || keywords.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var top = keywords.EnumerateArray()
            .Where(k => k.ValueKind == JsonValueKind.String)
            .Select(k => k.GetString()!)
            .FirstOrDefault(k => k.StartsWith(prefix, StringComparison.Ordinal) && k.Length > prefix.Length);
        return top is null ? null : char.ToUpperInvariant(top[prefix.Length]) + top[(prefix.Length + 1)..];
    }

    private static async Task<byte[]> GetAsync(HttpClient http, string url, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.AcceptEncoding.ParseAdd("gzip");
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"HTTP {(int)response.StatusCode} for {new Uri(url).AbsolutePath}");
        }

        var bytes = await TvScheduleTime.ReadCappedAsync(response, MaxBytes, ct);
        return response.Content.Headers.ContentEncoding.Contains("gzip", StringComparer.OrdinalIgnoreCase)
            ? Gunzip(bytes)
            : bytes;
    }

    private static byte[] Gunzip(byte[] bytes)
    {
        using var input = new System.IO.MemoryStream(bytes);
        using var gzip = new System.IO.Compression.GZipStream(input, System.IO.Compression.CompressionMode.Decompress);
        using var output = new System.IO.MemoryStream();
        gzip.CopyTo(output);
        return output.ToArray();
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

    private static string? Text(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v)
            ? v.ValueKind switch
            {
                JsonValueKind.String => v.GetString()?.Trim(),
                JsonValueKind.Number => v.GetRawText(),
                _ => null,
            }
            : null;

    private static int? Int(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) && n > 0 ? n : null;

    private static DateTimeOffset? Time(JsonElement e, string name) =>
        Text(e, name) is { } text && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t)
            ? t
            : null;
}
