using System.IO;
using System.Net.Http;
using System.Text.Json;

namespace Denon.Plugin.SmartTv;

/// <summary>
/// Public TV schedules for the Guide tab and the Live TV program, kept for 7 days in the plugin data folder
/// (<c>tv-schedule/&lt;source&gt;.json</c>). Each source is fetched at most once a local day, for whole days and its
/// whole channel list (a server never learns what is watched, as with the tv-logos download). A source that fails or
/// changes shape is logged once; the cached days and the other sources stay in use, and it is tried again after
/// <see cref="FailedRetry"/> at the earliest. The TV's channels are matched to the sources' channels by name
/// (<see cref="ChannelLogoMatcher.MatchName{T}"/>); the first source in the list that has a channel wins.
/// </summary>
public sealed class TvScheduleCache
{
    public const string FolderName = "tv-schedule";

    /// <summary>Today and the 6 days after it.</summary>
    public const int DayCount = 7;

    internal static readonly TimeSpan FailedRetry = TimeSpan.FromHours(6);

    /// <summary>All of one source's requests must finish within this, so a stalled server cannot hold the others up.</summary>
    internal static readonly TimeSpan SourceTimeout = TimeSpan.FromMinutes(5);

    private static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };

    private readonly string _directory;
    private readonly Func<HttpClient> _httpFactory;
    private readonly Action<string> _info;
    private readonly Action<string> _warn;
    private readonly Func<DateTimeOffset> _now;
    private readonly TimeZoneInfo _zone;
    private readonly string? _isoRegion;
    private readonly TimeSpan _sourceTimeout;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _rebuildLock = new();
    private readonly HashSet<string> _loggedFailures = new(StringComparer.Ordinal);
    private IReadOnlyList<ITvScheduleSource> _sources = [];
    private IReadOnlyList<LgTvChannel> _tvChannels = [];
    private volatile Snapshot _snapshot = Snapshot.Empty;

    public TvScheduleCache(
        string pluginDataDirectory,
        Func<HttpClient> httpFactory,
        Action<string> info,
        Action<string> warn,
        Func<DateTimeOffset>? now = null,
        TimeZoneInfo? zone = null,
        string? isoRegion = null,
        TimeSpan? sourceTimeout = null)
    {
        _directory = Path.Combine(pluginDataDirectory, FolderName);
        _httpFactory = httpFactory;
        _info = info;
        _warn = warn;
        _now = now ?? (() => DateTimeOffset.Now);
        _zone = zone ?? TimeZoneInfo.Local;
        _isoRegion = isoRegion;
        _sourceTimeout = sourceTimeout ?? SourceTimeout;
    }

    /// <summary>Raised after new schedules or a new channel list changed what the cache answers.</summary>
    public event Action? Updated;

    public string Directory => _directory;

    public TimeZoneInfo Zone => _zone;

    /// <summary>Today, in the schedule's time zone.</summary>
    public DateOnly Today => TvScheduleTime.DayOf(_now(), _zone);

    /// <summary>
    /// The sources, best first, and the TV's channel list. Cached days of the sources are read from disk; a source no
    /// longer in the list is not used (its file stays until it is used again or the folder is cleared).
    /// </summary>
    public void Configure(IReadOnlyList<ITvScheduleSource> sources, IReadOnlyList<LgTvChannel>? tvChannels = null)
    {
        _sources = sources.ToList();
        if (tvChannels is not null)
        {
            _tvChannels = tvChannels;
        }

        Rebuild(_sources.Select(s => (s, Load(s))).ToList());
    }

    /// <summary>The TV's channel list changed: match it again.</summary>
    public void SetTvChannels(IReadOnlyList<LgTvChannel> tvChannels)
    {
        _tvChannels = tvChannels;
        Rebuild(_snapshot.Sources.Select(s => (s.Source, (CacheFile?)s.File)).ToList());
    }

    /// <summary>
    /// Fetches each source that is due (not fetched today, and not failed within <see cref="FailedRetry"/>). Never
    /// throws for network trouble or a reply it cannot read: it logs that once per source and keeps the cached days.
    /// </summary>
    public async Task RefreshAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var now = _now();
            var today = TvScheduleTime.DayOf(now, _zone);
            // Yesterday too: a program that started before midnight is still on air after it.
            var wanted = Enumerable.Range(-1, DayCount + 1).Select(today.AddDays).ToList();
            var sources = _sources;
            var states = new List<(ITvScheduleSource Source, CacheFile? File)>();
            var changed = false;
            HttpClient? http = null;
            try
            {
                foreach (var source in sources)
                {
                    ct.ThrowIfCancellationRequested();
                    var file = Load(source);
                    if (!IsDue(file, source, now, today))
                    {
                        states.Add((source, file));
                        continue;
                    }

                    if (http is null)
                    {
                        http = _httpFactory();
                        http.DefaultRequestHeaders.UserAgent.ParseAdd("DenonDesktop-SmartTv/1.0");
                    }

                    file = await FetchAsync(http, source, file, wanted, now, today, ct);
                    states.Add((source, file));
                    changed = true;
                }
            }
            finally
            {
                http?.Dispose();
            }

            // Sources set again while this ran: that setup stands (it read the files this run saved, or fetches anew).
            if (changed && ReferenceEquals(sources, _sources))
            {
                Rebuild(states);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// The schedule of the TV channel named <paramref name="tvChannelName"/> that overlaps
    /// [<paramref name="from"/>, <paramref name="to"/>), sorted by start; empty when no source has the channel.
    /// </summary>
    public IReadOnlyList<TvScheduleProgram> ProgramsFor(string? tvChannelName, DateTimeOffset from, DateTimeOffset to)
    {
        if (string.IsNullOrWhiteSpace(tvChannelName) ||
            !_snapshot.ProgramsByTvChannel.TryGetValue(tvChannelName.Trim(), out var programs))
        {
            return [];
        }

        return programs.Where(p => p.End > from && p.Start < to).ToList();
    }

    /// <summary>True when a source has the TV channel named <paramref name="tvChannelName"/>.</summary>
    public bool HasChannel(string? tvChannelName) =>
        !string.IsNullOrWhiteSpace(tvChannelName) && _snapshot.ProgramsByTvChannel.ContainsKey(tvChannelName.Trim());

    /// <summary>What Settings shows: each source's days, channels and state, and how many TV channels matched.</summary>
    public CacheStatus Status => _snapshot.Status;

    private bool IsDue(CacheFile? file, ITvScheduleSource source, DateTimeOffset now, DateOnly today)
    {
        if (file is null || file.Location != LocationOf(source))
        {
            return true;
        }

        if (file.LastAttemptUtc is { } attempt && file.LastError is not null && now - attempt < FailedRetry)
        {
            return false;
        }

        return file.FetchedAtUtc is not { } fetched || TvScheduleTime.DayOf(fetched, _zone) != today;
    }

    private async Task<CacheFile> FetchAsync(
        HttpClient http,
        ITvScheduleSource source,
        CacheFile? old,
        IReadOnlyList<DateOnly> wanted,
        DateTimeOffset now,
        DateOnly today,
        CancellationToken ct)
    {
        var location = LocationOf(source);
        var file = old is not null && old.Location == location ? old : new CacheFile { Source = source.Name, Location = location };
        file.LastAttemptUtc = now.ToUniversalTime();
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(_sourceTimeout);
            var days = await source.FetchAsync(http, wanted, _zone, limit.Token);
            var fresh = days.Where(d => d.Programs.Count > 0).ToDictionary(d => d.Date);
            if (fresh.Count == 0)
            {
                throw new TvScheduleFormatException("no programs for the coming days");
            }

            // New days replace the cached ones; cached days the reply lacks stay until they are too old.
            file.Days = file.Days
                .Where(d => !fresh.ContainsKey(d.Date))
                .Concat(fresh.Values.Select(CachedDay.From))
                .OrderBy(d => d.Date)
                .ToList();
            file.FetchedAtUtc = now.ToUniversalTime();
            file.LastError = null;
            if (_loggedFailures.Remove(source.Id))
            {
                _info($"TV guide: {source.Name} works again.");
            }

            _info($"TV guide: {source.Name} gave {fresh.Count} days, {fresh.Values.SelectMany(d => d.Programs).Count()} programs, " +
                  $"{fresh.Values.SelectMany(d => d.Channels).Select(c => c.Id).Distinct(StringComparer.Ordinal).Count()} channels.");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TvScheduleFormatException or JsonException or IOException or
                                       OperationCanceledException or UnauthorizedAccessException or FormatException or InvalidOperationException)
        {
            file.LastError = ex is OperationCanceledException ? "timed out" : ex.Message;
            if (_loggedFailures.Add(source.Id))
            {
                var kept = file.Days.Count(d => d.Date >= today);
                _warn($"TV guide: {source.Name} failed ({file.LastError}); " +
                      (kept > 0 ? $"its {kept} cached days are used" : "the other sources and the TV's own guide are used") +
                      $". It is tried again in {FailedRetry.TotalHours:0} h.");
            }
        }

        // Keep yesterday (programs that run past midnight) to 6 days ahead.
        file.Days = file.Days.Where(d => d.Date >= today.AddDays(-1) && d.Date < today.AddDays(DayCount)).ToList();
        Save(source, file);
        return file;
    }

    private void Rebuild(IReadOnlyList<(ITvScheduleSource Source, CacheFile? File)> states)
    {
        lock (_rebuildLock)
        {
            RebuildLocked(states);
        }

        Updated?.Invoke();
    }

    private void RebuildLocked(IReadOnlyList<(ITvScheduleSource Source, CacheFile? File)> states)
    {
        var today = Today;
        var sources = new List<SourceState>();
        foreach (var (source, file) in states)
        {
            var days = file?.Days.Where(d => d.Date >= today.AddDays(-1) && d.Date < today.AddDays(DayCount)).ToList() ?? [];
            var channels = days.SelectMany(d => d.Channels)
                .GroupBy(c => c.Id, StringComparer.Ordinal)
                .Select(g => new TvScheduleChannel(g.Key, g.First().Name))
                .ToList();
            var programs = days.SelectMany(d => d.Programs)
                .Select(p => p.ToProgram())
                .ToLookup(p => p.ChannelId, StringComparer.Ordinal);
            sources.Add(new SourceState(source, file, channels, programs, days.Count(d => d.Date >= today)));
        }

        var byTvChannel = new Dictionary<string, IReadOnlyList<TvScheduleProgram>>(StringComparer.OrdinalIgnoreCase);
        var matchedBy = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var name in _tvChannels.Where(c => !c.IsRadio).Select(c => c.Name.Trim()).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            foreach (var source in sources)
            {
                if (ChannelLogoMatcher.MatchName(name, source.Channels, c => c.Name, _isoRegion) is { } channel &&
                    source.Programs[channel.Id].ToList() is { Count: > 0 } list)
                {
                    byTvChannel[name] = list
                        .GroupBy(p => p.Start)
                        .Select(g => g.First())
                        .OrderBy(p => p.Start)
                        .ToList();
                    matchedBy[source.Source.Id] = matchedBy.GetValueOrDefault(source.Source.Id) + 1;
                    break;
                }
            }
        }

        var status = new CacheStatus(
            sources.Select(s => new SourceStatus(
                    s.Source.Id,
                    s.Source.Name,
                    s.DaysAhead,
                    s.Channels.Count,
                    matchedBy.GetValueOrDefault(s.Source.Id),
                    s.File?.FetchedAtUtc,
                    s.File?.LastError))
                .ToList(),
            byTvChannel.Count,
            _tvChannels.Count(c => !c.IsRadio));
        _snapshot = new Snapshot(sources, byTvChannel, status);
    }

    private static string LocationOf(ITvScheduleSource source) => source is XmltvScheduleSource x ? x.Location : source.Id;

    private string PathOf(ITvScheduleSource source) => Path.Combine(_directory, $"{source.Id}.json");

    private CacheFile? Load(ITvScheduleSource source)
    {
        try
        {
            var path = PathOf(source);
            return File.Exists(path) ? JsonSerializer.Deserialize<CacheFile>(File.ReadAllBytes(path)) : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            if (_loggedFailures.Add($"read:{source.Id}"))
            {
                _warn($"TV guide: the cached {source.Name} schedule could not be read ({ex.Message}); it is fetched again.");
            }

            return null;
        }
    }

    private void Save(ITvScheduleSource source, CacheFile file)
    {
        try
        {
            System.IO.Directory.CreateDirectory(_directory);
            var path = PathOf(source);
            File.WriteAllBytes(path + ".part", JsonSerializer.SerializeToUtf8Bytes(file, Json));
            File.Move(path + ".part", path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (_loggedFailures.Add($"write:{source.Id}"))
            {
                _warn($"TV guide: the {source.Name} schedule could not be saved ({ex.Message}).");
            }
        }
    }

    /// <summary>Settings' view of one source.</summary>
    public sealed record SourceStatus(
        string Id,
        string Name,
        int DaysAhead,
        int Channels,
        int MatchedTvChannels,
        DateTimeOffset? FetchedAtUtc,
        string? LastError);

    /// <summary>Settings' view of the cache.</summary>
    public sealed record CacheStatus(IReadOnlyList<SourceStatus> Sources, int MatchedTvChannels, int TvChannels)
    {
        public static readonly CacheStatus Empty = new([], 0, 0);
    }

    private sealed record SourceState(
        ITvScheduleSource Source,
        CacheFile? File,
        IReadOnlyList<TvScheduleChannel> Channels,
        ILookup<string, TvScheduleProgram> Programs,
        int DaysAhead);

    private sealed record Snapshot(
        IReadOnlyList<SourceState> Sources,
        IReadOnlyDictionary<string, IReadOnlyList<TvScheduleProgram>> ProgramsByTvChannel,
        CacheStatus Status)
    {
        public static readonly Snapshot Empty = new([], new Dictionary<string, IReadOnlyList<TvScheduleProgram>>(), CacheStatus.Empty);
    }

    internal sealed class CacheFile
    {
        public string Source { get; set; } = string.Empty;

        /// <summary>The source id, or the XMLTV address: a new address starts a new cache.</summary>
        public string Location { get; set; } = string.Empty;

        public DateTimeOffset? FetchedAtUtc { get; set; }

        public DateTimeOffset? LastAttemptUtc { get; set; }

        public string? LastError { get; set; }

        public List<CachedDay> Days { get; set; } = [];
    }

    internal sealed class CachedDay
    {
        public DateOnly Date { get; set; }

        public List<TvScheduleChannel> Channels { get; set; } = [];

        public List<CachedProgram> Programs { get; set; } = [];

        public static CachedDay From(TvScheduleDay day) => new()
        {
            Date = day.Date,
            Channels = day.Channels.ToList(),
            Programs = day.Programs.Select(p => new CachedProgram
            {
                C = p.ChannelId,
                T = p.Title,
                S = p.Start,
                E = p.End,
                G = p.Category,
                Ep = p.Episode,
                Se = p.Series,
            }).ToList(),
        };
    }

    /// <summary>A program on disk, with short names: a week of 100 channels is some 20,000 of them.</summary>
    internal sealed class CachedProgram
    {
        public string C { get; set; } = string.Empty;

        public string T { get; set; } = string.Empty;

        public DateTimeOffset S { get; set; }

        public DateTimeOffset E { get; set; }

        public string? G { get; set; }

        public string? Ep { get; set; }

        public string? Se { get; set; }

        public TvScheduleProgram ToProgram() => new(C, T, S, E, G, Ep, Se);
    }
}
