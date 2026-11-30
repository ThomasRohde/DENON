using System.Globalization;
using System.Text.Json;

namespace Denon.App.Core.Services;

/// <summary>A place a search found: its name, where it lies, and the degrees the sun times need.</summary>
public sealed record PlaceMatch(string Name, string? Region, string? Country, double Latitude, double Longitude)
{
    /// <summary>"Copenhagen, Capital Region, Denmark": the parts that are known, once each.</summary>
    public string Label => string.Join(", ", new[] { Name, Region, Country }
        .Where(static p => !string.IsNullOrWhiteSpace(p))
        .Distinct(StringComparer.OrdinalIgnoreCase));
}

/// <summary>
/// Finds a place's latitude and longitude from its name ("Copenhagen, Denmark") with the free Open-Meteo geocoding
/// service (GeoNames data, no key). Only the typed name is sent, and only when the user searches.
/// </summary>
public sealed class PlaceSearchService
{
    private const string Endpoint = "https://geocoding-api.open-meteo.com/v1/search";

    /// <summary>The longest name the search takes.</summary>
    public const int MaxQueryLength = 100;

    private readonly HttpClient _http;

    public PlaceSearchService()
        : this(new HttpClient())
    {
    }

    public PlaceSearchService(HttpClient http)
    {
        _http = http;
        _http.Timeout = TimeSpan.FromSeconds(10);
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("DenonDesktop/2.0");
    }

    /// <summary>
    /// Up to five places for <paramref name="query"/>. The service matches the place name only, so "Copenhagen,
    /// Denmark" searches "Copenhagen" and keeps the places whose country or region matches "Denmark".
    /// </summary>
    public async Task<IReadOnlyList<PlaceMatch>> SearchAsync(string query, CancellationToken ct = default)
    {
        var (name, within) = SplitQuery(query);
        if (name.Length == 0)
        {
            return [];
        }

        var url = $"{Endpoint}?name={Uri.EscapeDataString(name)}&count=20&language=en&format=json";
        var json = await _http.GetStringAsync(url, ct);
        return ParseResults(json, within);
    }

    /// <summary>The place name before the first comma, and what follows it (the country or region), trimmed.</summary>
    public static (string Name, string? Within) SplitQuery(string? query)
    {
        var text = (query ?? string.Empty).Trim();
        if (text.Length > MaxQueryLength)
        {
            text = text[..MaxQueryLength];
        }

        var comma = text.IndexOf(',');
        if (comma < 0)
        {
            return (text, null);
        }

        var within = text[(comma + 1)..].Trim();
        return (text[..comma].Trim(), within.Length == 0 ? null : within);
    }

    /// <summary>
    /// Reads the service's answer: places with valid degrees, in the service's order (largest first). With
    /// <paramref name="within"/> ("Illinois, US"), each comma-separated part is matched on its own against a place's
    /// country code and, as whole words, its country and region ("US" is not in "Australia"), and the places that
    /// match the most parts stay; when none matches any part,
    /// all of them (a misspelled country should not hide the city). At most five.
    /// </summary>
    public static IReadOnlyList<PlaceMatch> ParseResults(string json, string? within)
    {
        var places = new List<(PlaceMatch Place, string? Code)>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            foreach (var r in results.EnumerateArray())
            {
                var name = Text(r, "name");
                var latitude = Number(r, "latitude");
                var longitude = Number(r, "longitude");
                if (name is null || !SunTimes.IsValidLocation(latitude, longitude))
                {
                    continue;
                }

                places.Add((new PlaceMatch(name, Text(r, "admin1"), Text(r, "country"), latitude!.Value, longitude!.Value),
                    Text(r, "country_code")));
            }
        }
        catch (JsonException)
        {
            return [];
        }

        var parts = (within ?? string.Empty).Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length > 0)
        {
            var scored = places.Select(p => (p.Place, Score: parts.Count(part =>
                Contains(p.Place.Country, part) || Contains(p.Place.Region, part) ||
                string.Equals(p.Code, part, StringComparison.OrdinalIgnoreCase)))).ToList();
            var best = scored.Max(static s => (int?)s.Score) ?? 0;
            if (best > 0)
            {
                return scored.Where(s => s.Score == best).Take(5).Select(static s => s.Place).ToList();
            }
        }

        return places.Take(5).Select(static p => p.Place).ToList();

        // Whole words only, ignoring case and accents: "york" is in "New York", "us" is not in "Australia".
        static bool Contains(string? value, string part)
        {
            if (value is null || part.Length == 0)
            {
                return false;
            }

            var compare = CultureInfo.InvariantCulture.CompareInfo;
            var start = 0;
            while (start < value.Length)
            {
                var index = compare.IndexOf(value.AsSpan(start), part, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace, out var length);
                if (index < 0)
                {
                    return false;
                }

                index += start;
                var end = index + length;
                if ((index == 0 || !char.IsLetterOrDigit(value[index - 1])) && (end >= value.Length || !char.IsLetterOrDigit(value[end])))
                {
                    return true;
                }

                start = index + 1;
            }

            return false;
        }

        static string? Text(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString())
                ? v.GetString()!.Trim()
                : null;

        static double? Number(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;
    }
}
