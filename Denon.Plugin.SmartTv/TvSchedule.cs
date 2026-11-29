using System.IO;
using System.Net.Http;

namespace Denon.Plugin.SmartTv;

/// <summary>A channel in a public TV schedule: the source's own id and the name it shows.</summary>
public sealed record TvScheduleChannel(string Id, string Name);

/// <summary>
/// A program in a public TV schedule. <paramref name="Episode"/> is the source's episode label ("S2 E5", "5:8"), when
/// it has one; <paramref name="Series"/> its series id or title, when it says which programs belong together.
/// </summary>
public sealed record TvScheduleProgram(
    string ChannelId,
    string Title,
    DateTimeOffset Start,
    DateTimeOffset End,
    string? Category = null,
    string? Episode = null,
    string? Series = null)
{
    public bool IsOnAir(DateTimeOffset now) => Start <= now && now < End;

    public LgTvProgram ToProgram() => new(Title, Start, End);
}

/// <summary>One local day of a source: all the channels it lists and their programs that start on that day.</summary>
public sealed record TvScheduleDay(DateOnly Date, IReadOnlyList<TvScheduleChannel> Channels, IReadOnlyList<TvScheduleProgram> Programs);

/// <summary>
/// A public TV schedule. A source fetches whole days for its whole channel list, never one channel: a server must not
/// learn what is watched. It throws <see cref="TvScheduleFormatException"/> for a reply it cannot read, and lets
/// <see cref="HttpRequestException"/> through for network trouble; the cache logs both once and falls back.
/// </summary>
public interface ITvScheduleSource
{
    /// <summary>A short id for the cache file and the log ("tvtid", "dr", "xmltv").</summary>
    string Id { get; }

    /// <summary>The name shown in Settings ("tvtid.tv2.dk").</summary>
    string Name { get; }

    /// <summary>
    /// The days it has of <paramref name="days"/> (local days in <paramref name="zone"/>). A source with one file for
    /// all days (XMLTV) reads it once.
    /// </summary>
    Task<IReadOnlyList<TvScheduleDay>> FetchAsync(HttpClient http, IReadOnlyList<DateOnly> days, TimeZoneInfo zone, CancellationToken ct);
}

/// <summary>A schedule reply in a shape the source does not read (the service changed).</summary>
public sealed class TvScheduleFormatException(string message) : Exception(message);

/// <summary>Helpers for the sources.</summary>
internal static class TvScheduleTime
{
    /// <summary>Midnight of <paramref name="date"/> in <paramref name="zone"/>, as an instant.</summary>
    public static DateTimeOffset StartOfDay(DateOnly date, TimeZoneInfo zone) => LocalTime(date, TimeOnly.MinValue, zone);

    /// <summary>
    /// The wall-clock <paramref name="time"/> on <paramref name="date"/> in <paramref name="zone"/>, with that moment's
    /// own offset (18:00 stays 18:00 on a summer-time change). A time the clock skips moves on to the first valid one.
    /// </summary>
    public static DateTimeOffset LocalTime(DateOnly date, TimeOnly time, TimeZoneInfo zone)
    {
        var local = date.ToDateTime(time, DateTimeKind.Unspecified);
        while (zone.IsInvalidTime(local))
        {
            local = local.AddMinutes(30);
        }

        return new DateTimeOffset(local, zone.GetUtcOffset(local));
    }

    /// <summary>The local day in <paramref name="zone"/> on which <paramref name="instant"/> falls.</summary>
    public static DateOnly DayOf(DateTimeOffset instant, TimeZoneInfo zone) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(instant, zone).DateTime);

    /// <summary>A reply body must arrive within this; the client's own timeout ends once the headers are in.</summary>
    internal static readonly TimeSpan BodyTimeout = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Reads at most <paramref name="maxBytes"/> of a reply (a schedule is never that large), within
    /// <see cref="BodyTimeout"/>: a server that stalls in the body is a failed fetch, not a hang.
    /// </summary>
    public static async Task<byte[]> ReadCappedAsync(HttpResponseMessage response, long maxBytes, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(BodyTimeout);
        try
        {
            return await ReadCappedCoreAsync(response, maxBytes, timeout.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new HttpRequestException($"the reply did not arrive within {BodyTimeout.TotalMinutes:0} minutes");
        }
    }

    private static async Task<byte[]> ReadCappedCoreAsync(HttpResponseMessage response, long maxBytes, CancellationToken ct)
    {
        if (response.Content.Headers.ContentLength is { } length && length > maxBytes)
        {
            throw new TvScheduleFormatException($"the reply is {length / (1024 * 1024)} MB, more than {maxBytes / (1024 * 1024)} MB");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct)) > 0)
        {
            buffer.Write(chunk, 0, read);
            if (buffer.Length > maxBytes)
            {
                throw new TvScheduleFormatException($"the reply is more than {maxBytes / (1024 * 1024)} MB");
            }
        }

        return buffer.ToArray();
    }
}
