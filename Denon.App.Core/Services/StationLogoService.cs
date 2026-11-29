using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Denon.App.Core.Infrastructure;
using Denon.App.Core.Models;

namespace Denon.App.Core.Services;

/// <summary>A station in TuneIn's public directory (one search result).</summary>
public sealed record TuneInStation(string Name, string ImageUrl, string GuideId);

/// <summary>
/// Logos for the saved stations. The receiver gives no picture for a station that this app starts from a stream
/// address (HEOS reports "Url Stream" with an empty image), so the logo comes from TuneIn's public directory: one
/// search by the station's name, once per station, over https. The logo's address is kept in <c>station-logos.json</c>;
/// later starts ask nothing. Only the station's name goes to TuneIn. A station can have its own logo instead (an https
/// address or an image file) and can turn the TuneIn lookup off (<see cref="StationPreset.LogoUrl"/>, <see cref="StationPreset.TuneInLogo"/>).
/// </summary>
public sealed class StationLogoService
{
    private const string SearchUrl = "https://opml.radiotime.com/Search.ashx";
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private readonly AppLogStore _logStore;
    private readonly HttpClient _httpClient;
    private readonly string _cacheFile;
    private readonly object _sync = new();
    private readonly Dictionary<string, StoredLogo> _logos = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Task<string?>> _lookups = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _dataUris = new(StringComparer.Ordinal);
    private bool _loaded;

    private const int MaxLogoBytes = 512 * 1024;
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase) { ".png", ".jpg", ".jpeg", ".gif", ".webp" };

    public StationLogoService(AppLogStore logStore)
        : this(logStore, handler: null, cacheFile: null)
    {
    }

    internal StationLogoService(AppLogStore logStore, HttpMessageHandler? handler, string? cacheFile)
    {
        _logStore = logStore;
        _cacheFile = cacheFile ?? Path.Combine(AppDataPaths.RootDirectory, "station-logos.json");
        _httpClient = handler is null ? new HttpClient() : new HttpClient(handler);
        _httpClient.Timeout = TimeSpan.FromSeconds(8);
        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("DenonDesktop/2.0");
    }

    /// <summary>The deadline for a logo download (the headers and the body).</summary>
    internal TimeSpan DownloadTimeout { get; init; } = TimeSpan.FromSeconds(8);

    /// <summary>A lookup found a logo for this station name. Raised on a thread-pool thread.</summary>
    public event Action<string>? LogoFound;

    /// <summary>
    /// The logo of a saved station, never from the network: its own logo address when it has a valid one, else the
    /// TuneIn logo from the file on this PC (when its TuneIn lookup is on), else null.
    /// </summary>
    public string? TryGet(StationPreset? station)
    {
        if (station is null)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(station.LogoUrl))
        {
            return OwnLogoAddress(station.LogoUrl);
        }

        return station.TuneInLogo ? TryGet(station.DisplayName) : null;
    }

    /// <summary>
    /// The logo of a saved station: its own logo, else one TuneIn search (when its TuneIn lookup is on). A station
    /// with its own logo address never goes to TuneIn, even when the address does not work.
    /// </summary>
    public Task<string?> EnsureAsync(StationPreset? station, CancellationToken cancellationToken = default)
    {
        if (station is null)
        {
            return Task.FromResult<string?>(null);
        }

        if (!string.IsNullOrWhiteSpace(station.LogoUrl))
        {
            return Task.FromResult(OwnLogoAddress(station.LogoUrl));
        }

        return station.TuneInLogo ? EnsureAsync(station.DisplayName, cancellationToken) : Task.FromResult<string?>(null);
    }

    /// <summary>
    /// A station's own logo as an address the app can show: an https address, or an image file on this PC (a full
    /// path or a file:// address) as a file:// address. Null for anything else (plain http, a relative path, a file
    /// that is not there, an unknown picture type).
    /// </summary>
    public static string? OwnLogoAddress(string? logo)
    {
        var text = logo?.Trim().Trim('"');
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        if (Uri.TryCreate(text, UriKind.Absolute, out var uri))
        {
            if (uri.Scheme == Uri.UriSchemeHttps)
            {
                return uri.AbsoluteUri;
            }

            if (!uri.IsFile)
            {
                return null;
            }

            text = uri.LocalPath;
        }

        if (!Path.IsPathFullyQualified(text) || text.StartsWith(@"\\", StringComparison.Ordinal) ||
            !ImageExtensions.Contains(Path.GetExtension(text)) || !File.Exists(text))
        {
            return null;
        }

        return new Uri(text).AbsoluteUri;
    }

    /// <summary>
    /// TuneIn's logo servers answer over https too, so a TuneIn logo is always fetched over https. Other addresses
    /// are kept as they are.
    /// </summary>
    internal static string SecureTuneInAddress(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttp &&
            (uri.Host.EndsWith(".tunein.com", StringComparison.OrdinalIgnoreCase) ||
             uri.Host.EndsWith(".radiotime.com", StringComparison.OrdinalIgnoreCase)))
        {
            return new UriBuilder(uri) { Scheme = Uri.UriSchemeHttps, Port = -1 }.Uri.AbsoluteUri;
        }

        return url;
    }

    /// <summary>
    /// A logo as a data: address for a page that may not load pictures from other servers (the MCP card) or from
    /// this PC (the phone remote): an https address is downloaded once, a file:// address is read. Null when the
    /// picture does not load, is larger than 512 KB, or is not a PNG, JPEG, GIF or WebP picture.
    /// </summary>
    public async Task<string?> GetDataUriAsync(string? logoUrl, CancellationToken cancellationToken = default)
    {
        if (!Uri.TryCreate(logoUrl, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && !uri.IsFile))
        {
            return null;
        }

        lock (_sync)
        {
            if (_dataUris.TryGetValue(uri.AbsoluteUri, out var known))
            {
                return known;
            }
        }

        byte[]? bytes = null;
        try
        {
            if (uri.IsFile)
            {
                var info = new FileInfo(uri.LocalPath);
                if (info.Exists && info.Length <= MaxLogoBytes)
                {
                    bytes = await File.ReadAllBytesAsync(info.FullName, cancellationToken).ConfigureAwait(false);
                }
            }
            else
            {
                // One deadline for the headers and the body: a server that stalls in the body cannot hold the card.
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                deadline.CancelAfter(DownloadTimeout);
                using var response = await _httpClient.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
                if (response.IsSuccessStatusCode && response.Content.Headers.ContentLength is null or <= MaxLogoBytes)
                {
                    bytes = await ReadAtMostAsync(response.Content, deadline.Token).ConfigureAwait(false);
                }
            }
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException or IOException or UnauthorizedAccessException)
        {
            _logStore.Warning($"Station logo: could not load {uri.AbsoluteUri}: {exception.Message}");
            return null;
        }

        var dataUri = bytes is { Length: > 0 and <= MaxLogoBytes } && ImageMimeType(bytes) is { } mime
            ? $"data:{mime};base64,{Convert.ToBase64String(bytes)}"
            : null;
        if (dataUri is null)
        {
            return null;
        }

        lock (_sync)
        {
            if (_dataUris.Count >= 16)
            {
                _dataUris.Clear();
            }

            _dataUris[uri.AbsoluteUri] = dataUri;
        }

        return dataUri;
    }

    /// <summary>
    /// The body when it is at most 512 KB, else null. The read stops past the limit, so a server that sends no length
    /// (a chunked answer) cannot make the app hold a large download.
    /// </summary>
    private static async Task<byte[]?> ReadAtMostAsync(HttpContent content, CancellationToken cancellationToken)
    {
        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var buffer = new byte[MaxLogoBytes + 1];
        var total = 0;
        int read;
        while (total < buffer.Length &&
               (read = await stream.ReadAsync(buffer.AsMemory(total), cancellationToken).ConfigureAwait(false)) > 0)
        {
            total += read;
        }

        return total > MaxLogoBytes ? null : buffer[..total];
    }

    /// <summary>The picture type by its first bytes; null when it is not a PNG, JPEG, GIF or WebP picture.</summary>
    internal static string? ImageMimeType(ReadOnlySpan<byte> b) =>
        b.Length > 8 && b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47 ? "image/png" :
        b.Length > 3 && b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF ? "image/jpeg" :
        b.Length > 6 && b[0] == 'G' && b[1] == 'I' && b[2] == 'F' && b[3] == '8' ? "image/gif" :
        b.Length > 12 && b[0] == 'R' && b[1] == 'I' && b[2] == 'F' && b[3] == 'F' && b[8] == 'W' && b[9] == 'E' && b[10] == 'B' && b[11] == 'P' ? "image/webp" :
        null;

    /// <summary>The logo of a station from the file on this PC, or null. Never asks the network.</summary>
    public string? TryGet(string? stationName)
    {
        var key = Normalize(stationName);
        if (key.Length == 0)
        {
            return null;
        }

        lock (_sync)
        {
            EnsureLoaded();
            return _logos.TryGetValue(key, out var logo) ? logo.LogoUrl : null;
        }
    }

    /// <summary>
    /// The logo of a station: from the file, or from one search in TuneIn's directory. A name is searched at most
    /// once per start of the app; a station that TuneIn does not know stays without a logo.
    /// </summary>
    public Task<string?> EnsureAsync(string? stationName, CancellationToken cancellationToken = default)
    {
        var key = Normalize(stationName);
        if (key.Length == 0)
        {
            return Task.FromResult<string?>(null);
        }

        lock (_sync)
        {
            EnsureLoaded();
            if (_logos.TryGetValue(key, out var known))
            {
                return Task.FromResult<string?>(known.LogoUrl);
            }

            if (!_lookups.TryGetValue(key, out var lookup))
            {
                lookup = LookUpAsync(stationName!.Trim(), key, cancellationToken);
                _lookups[key] = lookup;
            }

            return lookup;
        }
    }

    private async Task<string?> LookUpAsync(string stationName, string key, CancellationToken cancellationToken)
    {
        try
        {
            // The search text has no brackets: "Radio Paradise (Main)" is "Radio Paradise" in the directory.
            var query = StripBrackets(stationName);
            var url = $"{SearchUrl}?query={Uri.EscapeDataString(query)}&types=station&render=json";
            using var response = await _httpClient.GetAsync(url, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var match = PickMatch(stationName, ParseSearch(json));
            if (match is null)
            {
                _logStore.Info($"Station logo: TuneIn has no station that matches \"{stationName}\".");
                return null;
            }

            var logoUrl = await LargestThatLoadsAsync(match.ImageUrl, cancellationToken).ConfigureAwait(false);
            lock (_sync)
            {
                _logos[key] = new StoredLogo(stationName, logoUrl, $"TuneIn {match.GuideId} ({match.Name})");
                Save();
            }

            _logStore.Info($"Station logo: {stationName} uses the logo of \"{match.Name}\" from TuneIn ({match.GuideId}).");
            LogoFound?.Invoke(stationName);
            return logoUrl;
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or JsonException or IOException)
        {
            _logStore.Warning($"Station logo: the search for \"{stationName}\" failed: {exception.Message}");
            return null;
        }
    }

    /// <summary>The 300 px logo when the directory has it, else the 145 px logo the search gave.</summary>
    private async Task<string> LargestThatLoadsAsync(string imageUrl, CancellationToken cancellationToken)
    {
        var larger = LargerLogo(imageUrl);
        if (larger == imageUrl)
        {
            return imageUrl;
        }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Head, larger);
            using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
            return response.IsSuccessStatusCode ? larger : imageUrl;
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
        {
            return imageUrl;
        }
    }

    /// <summary>TuneIn names its sizes by one letter: "logoq.png" is 145 px, "logod.png" is 300 px.</summary>
    internal static string LargerLogo(string imageUrl)
    {
        const string small = "/images/logoq.";
        var at = imageUrl.IndexOf(small, StringComparison.OrdinalIgnoreCase);
        return at < 0 ? imageUrl : string.Concat(imageUrl.AsSpan(0, at), "/images/logod.", imageUrl.AsSpan(at + small.Length));
    }

    /// <summary>The stations with a picture in a TuneIn search answer (also those inside a group).</summary>
    internal static IReadOnlyList<TuneInStation> ParseSearch(string json)
    {
        var stations = new List<TuneInStation>();
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("body", out var body))
        {
            Collect(body, stations);
        }

        return stations;

        static void Collect(JsonElement outlines, List<TuneInStation> into)
        {
            if (outlines.ValueKind != JsonValueKind.Array)
            {
                return;
            }

            foreach (var outline in outlines.EnumerateArray())
            {
                if (outline.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                if (Text(outline, "item") == "station" && Text(outline, "text") is { Length: > 0 } name &&
                    Text(outline, "image") is { Length: > 0 } image &&
                    (image.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || image.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
                {
                    into.Add(new TuneInStation(name, SecureTuneInAddress(image), Text(outline, "guide_id") ?? string.Empty));
                }

                if (outline.TryGetProperty("children", out var children))
                {
                    Collect(children, into);
                }
            }
        }

        static string? Text(JsonElement element, string name) =>
            element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()?.Trim() : null;
    }

    /// <summary>
    /// The search result that is this station: the same name first; else a result whose words are all in the
    /// station's name, or the other way (2 words or more: "SomaFM Groove Salad" and "Groove Salad"). Else null:
    /// no logo is better than the logo of another station.
    /// </summary>
    internal static TuneInStation? PickMatch(string stationName, IReadOnlyList<TuneInStation> results)
    {
        var wanted = Normalize(stationName);
        if (wanted.Length == 0)
        {
            return null;
        }

        var same = results.FirstOrDefault(r => Normalize(r.Name) == wanted);
        if (same is not null)
        {
            return same;
        }

        var wantedWords = wanted.Split(' ');
        foreach (var result in results)
        {
            var words = Normalize(result.Name).Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var shared = Math.Min(words.Length, wantedWords.Length);
            if (shared >= 2 && (words.All(wantedWords.Contains) || wantedWords.All(words.Contains)))
            {
                return result;
            }
        }

        return null;
    }

    /// <summary>
    /// A name for comparing: lower case, no text in brackets, Nordic and accented letters as plain letters
    /// ("København" and "Kobenhavn" are the same), only letters and digits, single spaces.
    /// </summary>
    internal static string Normalize(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return string.Empty;
        }

        var text = StripBrackets(name).ToLowerInvariant()
            .Replace("æ", "ae", StringComparison.Ordinal)
            .Replace("ø", "o", StringComparison.Ordinal)
            .Replace("å", "a", StringComparison.Ordinal)
            .Replace("ß", "ss", StringComparison.Ordinal);
        var builder = new StringBuilder(text.Length);
        foreach (var c in text.Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            builder.Append(char.IsLetterOrDigit(c) ? c : ' ');
        }

        return string.Join(' ', builder.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    private static string StripBrackets(string name)
    {
        var builder = new StringBuilder(name.Length);
        var depth = 0;
        foreach (var c in name)
        {
            if (c is '(' or '[')
            {
                depth++;
            }
            else if (c is ')' or ']')
            {
                depth = Math.Max(0, depth - 1);
            }
            else if (depth == 0)
            {
                builder.Append(c);
            }
        }

        return builder.ToString().Trim();
    }

    private void EnsureLoaded()
    {
        if (_loaded)
        {
            return;
        }

        _loaded = true;
        try
        {
            if (File.Exists(_cacheFile) &&
                JsonSerializer.Deserialize<LogoFile>(File.ReadAllText(_cacheFile), JsonOptions) is { Logos: { } logos })
            {
                foreach (var (key, logo) in logos)
                {
                    if (!string.IsNullOrWhiteSpace(logo.LogoUrl))
                    {
                        _logos[key] = logo with { LogoUrl = SecureTuneInAddress(logo.LogoUrl) };
                    }
                }
            }
        }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException)
        {
            _logStore.Warning($"Station logos: could not read {_cacheFile}: {exception.Message}");
        }
    }

    private void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_cacheFile)!);
            var temp = _cacheFile + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(new LogoFile(1, new SortedDictionary<string, StoredLogo>(_logos, StringComparer.Ordinal)), JsonOptions));
            File.Move(temp, _cacheFile, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logStore.Warning($"Station logos: could not write {_cacheFile}: {exception.Message}");
        }
    }

    private sealed record StoredLogo(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("logoUrl")] string LogoUrl,
        [property: JsonPropertyName("source")] string Source);

    private sealed record LogoFile(
        [property: JsonPropertyName("version")] int Version,
        [property: JsonPropertyName("logos")] IDictionary<string, StoredLogo> Logos);
}
