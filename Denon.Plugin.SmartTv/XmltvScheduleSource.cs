using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Xml;

namespace Denon.Plugin.SmartTv;

/// <summary>
/// An XMLTV file the user sets (https://wiki.xmltv.org/index.php/XMLTVFormat): an http(s) address or a file on this PC,
/// plain or gzipped. One file holds every channel and every day, so it is read once for all days. Works for any country
/// and provider that publishes XMLTV.
/// </summary>
public sealed class XmltvScheduleSource(string location) : ITvScheduleSource
{
    /// <summary>A whole-country XMLTV file is tens of MB; more than this is not a TV schedule.</summary>
    private const long MaxBytes = 256L * 1024 * 1024;

    public string Id => "xmltv";

    public string Name => "XMLTV";

    public string Location { get; } = location.Trim();

    /// <summary>An http(s) address or an absolute file path; anything else is not used.</summary>
    public static bool IsValidLocation(string? location)
    {
        var text = location?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        if (Uri.TryCreate(text, UriKind.Absolute, out var uri))
        {
            return uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp || uri.IsFile;
        }

        return Path.IsPathFullyQualified(text);
    }

    public async Task<IReadOnlyList<TvScheduleDay>> FetchAsync(HttpClient http, IReadOnlyList<DateOnly> days, TimeZoneInfo zone, CancellationToken ct)
    {
        byte[] bytes;
        if (Uri.TryCreate(Location, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
        {
            using var response = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode)
            {
                throw new HttpRequestException($"HTTP {(int)response.StatusCode}");
            }

            bytes = await TvScheduleTime.ReadCappedAsync(response, MaxBytes, ct);
        }
        else
        {
            var path = uri is { IsFile: true } ? uri.LocalPath : Location;
            if (new FileInfo(path) is not { Exists: true } file)
            {
                throw new HttpRequestException($"the file {path} does not exist");
            }

            if (file.Length > MaxBytes)
            {
                throw new TvScheduleFormatException($"the file is more than {MaxBytes / (1024 * 1024)} MB");
            }

            bytes = await File.ReadAllBytesAsync(path, ct);
        }

        return Parse(bytes, days, zone);
    }

    /// <summary>The days of <paramref name="days"/> in an XMLTV document (plain or gzipped bytes).</summary>
    public static IReadOnlyList<TvScheduleDay> Parse(byte[] bytes, IReadOnlyList<DateOnly> days, TimeZoneInfo zone)
    {
        using var raw = new MemoryStream(bytes);
        using Stream stream = bytes.Length > 2 && bytes[0] == 0x1F && bytes[1] == 0x8B
            ? new GZipStream(raw, CompressionMode.Decompress)
            : raw;
        var (channels, programs) = Read(stream);
        if (channels.Count == 0 && programs.Count == 0)
        {
            throw new TvScheduleFormatException("no <channel> or <programme> in the XMLTV file");
        }

        // A programme without a stop time ends where the next one on its channel starts.
        var complete = new List<TvScheduleProgram>(programs.Count);
        foreach (var group in programs.GroupBy(p => p.Program.ChannelId, StringComparer.Ordinal))
        {
            var sorted = group.OrderBy(p => p.Program.Start).ToList();
            for (var i = 0; i < sorted.Count; i++)
            {
                var (program, hasStop) = sorted[i];
                if (!hasStop)
                {
                    if (i + 1 >= sorted.Count || sorted[i + 1].Program.Start <= program.Start)
                    {
                        continue;
                    }

                    program = program with { End = sorted[i + 1].Program.Start };
                }

                if (program.End > program.Start)
                {
                    complete.Add(program);
                }
            }
        }

        // Channels with no display name use their id; programmes for channels the file does not list still count.
        var channelList = channels.Values.ToList();
        foreach (var id in complete.Select(p => p.ChannelId).Distinct(StringComparer.Ordinal).Where(id => !channels.ContainsKey(id)))
        {
            channelList.Add(new TvScheduleChannel(id, CleanName(id)));
        }

        var wanted = days.ToHashSet();
        return complete
            .GroupBy(p => TvScheduleTime.DayOf(p.Start, zone))
            .Where(g => wanted.Contains(g.Key))
            .OrderBy(g => g.Key)
            .Select(g => new TvScheduleDay(g.Key, channelList, g.OrderBy(p => p.Start).ToList()))
            .ToList();
    }

    private static (Dictionary<string, TvScheduleChannel> Channels, List<(TvScheduleProgram Program, bool HasStop)> Programs) Read(Stream stream)
    {
        var channels = new Dictionary<string, TvScheduleChannel>(StringComparer.Ordinal);
        var programs = new List<(TvScheduleProgram, bool)>();
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Ignore, // XMLTV files name xmltv.dtd; never fetch or expand it.
            XmlResolver = null,
            IgnoreComments = true,
            IgnoreWhitespace = true,
        };

        try
        {
            using var reader = XmlReader.Create(stream, settings);
            while (reader.Read())
            {
                if (reader.NodeType != XmlNodeType.Element)
                {
                    continue;
                }

                if (reader.LocalName == "channel" && reader.GetAttribute("id") is { Length: > 0 } channelId)
                {
                    var name = ReadChannelName(reader);
                    channels.TryAdd(channelId, new TvScheduleChannel(channelId, CleanName(string.IsNullOrWhiteSpace(name) ? channelId : name)));
                }
                else if (reader.LocalName == "programme" &&
                         reader.GetAttribute("channel") is { Length: > 0 } programChannel &&
                         ParseTime(reader.GetAttribute("start")) is { } start)
                {
                    var stop = ParseTime(reader.GetAttribute("stop"));
                    if (ReadProgramme(reader, programChannel, start, stop) is { } program)
                    {
                        programs.Add((program, stop is not null));
                    }
                }
            }
        }
        catch (XmlException ex)
        {
            throw new TvScheduleFormatException($"the XMLTV file is not valid XML ({ex.Message})");
        }
        catch (InvalidDataException ex)
        {
            throw new TvScheduleFormatException($"the gzipped XMLTV file is damaged ({ex.Message})");
        }

        return (channels, programs);
    }

    /// <summary>The first display-name of a &lt;channel&gt;; the reader ends on its end tag.</summary>
    private static string? ReadChannelName(XmlReader reader)
    {
        string? name = null;
        foreach (var child in Children(reader))
        {
            if (child == "display-name" && name is null)
            {
                name = reader.ReadElementContentAsString();
            }
            else
            {
                reader.Skip();
            }
        }

        return name;
    }

    private static TvScheduleProgram? ReadProgramme(XmlReader reader, string channelId, DateTimeOffset start, DateTimeOffset? stop)
    {
        string? title = null, category = null, onScreen = null, xmltvNs = null;
        foreach (var child in Children(reader))
        {
            switch (child)
            {
                case "title" when title is null:
                    title = reader.ReadElementContentAsString();
                    break;
                case "category" when category is null:
                    category = reader.ReadElementContentAsString();
                    break;
                case "episode-num":
                    var system = reader.GetAttribute("system");
                    var value = reader.ReadElementContentAsString();
                    if (system == "onscreen")
                    {
                        onScreen ??= value;
                    }
                    else if (system == "xmltv_ns")
                    {
                        xmltvNs ??= value;
                    }

                    break;
                default:
                    reader.Skip();
                    break;
            }
        }

        if (string.IsNullOrWhiteSpace(title))
        {
            return null;
        }

        return new TvScheduleProgram(
            channelId,
            title.Trim(),
            start,
            stop ?? start,
            string.IsNullOrWhiteSpace(category) ? null : category.Trim(),
            !string.IsNullOrWhiteSpace(onScreen) ? onScreen.Trim() : EpisodeFromXmltvNs(xmltvNs),
            title.Trim());
    }

    /// <summary>
    /// The child elements of the element the reader is on, by name. The caller reads or skips each one (that moves the
    /// reader past it); the reader ends on the element's end tag (or stays on an empty element).
    /// </summary>
    private static IEnumerable<string> Children(XmlReader reader)
    {
        if (reader.IsEmptyElement)
        {
            yield break;
        }

        var depth = reader.Depth;
        reader.Read();
        while (!reader.EOF && !(reader.NodeType == XmlNodeType.EndElement && reader.Depth == depth))
        {
            if (reader.NodeType == XmlNodeType.Element)
            {
                yield return reader.LocalName; // The caller reads or skips it, which moves past it.
            }
            else
            {
                reader.Read();
            }
        }
    }

    /// <summary>
    /// A channel name as the TV would write it: without a country tag some feeds put in front ("DK - DR1") or an id's
    /// country domain ("TV.2.Charlie.dk" → "TV 2 Charlie").
    /// </summary>
    internal static string CleanName(string name)
    {
        var text = name.Trim();
        var tag = System.Text.RegularExpressions.Regex.Match(text, @"^[A-Za-z]{2,3}\s*[-:|]\s+(?<rest>.+)$");
        if (tag.Success)
        {
            text = tag.Groups["rest"].Value.Trim();
        }

        var domain = System.Text.RegularExpressions.Regex.Match(text, @"^(?<rest>[^\s]+)\.[a-z]{2}$");
        if (domain.Success)
        {
            text = domain.Groups["rest"].Value.Replace('.', ' ').Trim();
        }

        return text.Length > 0 ? text : name.Trim();
    }

    /// <summary>"1.4/10.0/1" (zero-based season.episode/total.part) as "S2 E5"; null when it says neither.</summary>
    internal static string? EpisodeFromXmltvNs(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var parts = value.Split('.');
        static int? Number(string part)
        {
            var n = part.Split('/')[0].Trim();
            return int.TryParse(n, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) && v >= 0 ? v + 1 : null;
        }

        var season = parts.Length > 0 ? Number(parts[0]) : null;
        var episode = parts.Length > 1 ? Number(parts[1]) : null;
        return (season, episode) switch
        {
            ({ } s, { } e) => $"S{s} E{e}",
            (null, { } e) => $"E{e}",
            ({ } s, null) => $"S{s}",
            _ => null,
        };
    }

    /// <summary>
    /// An XMLTV time: "yyyyMMddHHmmss" with an optional " +0100" (no offset is UTC, as the format says); shorter forms
    /// ("yyyyMMddHHmm") too. Null when unreadable.
    /// </summary>
    internal static DateTimeOffset? ParseTime(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var value = text.Trim();
        var offset = TimeSpan.Zero;
        var space = value.IndexOfAny([' ', '+', '-'], Math.Min(value.Length, 8));
        if (space > 0)
        {
            var zonePart = value[space..].Trim();
            value = value[..space];
            if (zonePart.Length == 5 && (zonePart[0] is '+' or '-') &&
                int.TryParse(zonePart.AsSpan(1, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var hh) &&
                int.TryParse(zonePart.AsSpan(3, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var mm) &&
                hh <= 14 && mm < 60)
            {
                offset = new TimeSpan(hh, mm, 0) * (zonePart[0] == '-' ? -1 : 1);
            }
            else if (zonePart.Length > 0 && !zonePart.Equals("UTC", StringComparison.OrdinalIgnoreCase) &&
                     !zonePart.Equals("GMT", StringComparison.OrdinalIgnoreCase) && zonePart != "Z")
            {
                return null;
            }
        }

        string[] formats = ["yyyyMMddHHmmss", "yyyyMMddHHmm"];
        return DateTime.TryParseExact(value, formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var local)
            ? new DateTimeOffset(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), offset)
            : null;
    }
}
