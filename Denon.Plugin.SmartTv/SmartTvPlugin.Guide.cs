using System.IO;
using System.Globalization;
using System.Text.Json;
using Denon.App.PluginSdk;

namespace Denon.Plugin.SmartTv;

/// <summary>The Guide tab and the public schedules (<see cref="TvScheduleCache"/>).</summary>
public sealed partial class SmartTvPlugin
{
    /// <summary>The schedule cache checks each hour; each source is fetched once a day.</summary>
    private static readonly TimeSpan GuideCheckEvery = TimeSpan.FromHours(1);

    /// <summary>Weeks of viewing for the ranking and the highlights.</summary>
    internal const int GuideHistoryDays = 28;

    private TvScheduleCache? _scheduleCache;
    private CancellationTokenSource? _guideCts;
    private string? _guideSourcesKey;
    private (DateTimeOffset At, IReadOnlyList<PluginWatchSession> Sessions) _history = (DateTimeOffset.MinValue, []);

    internal TvScheduleCache? ScheduleCache => _scheduleCache;

    /// <summary>The TV's channel list (empty until the TV sent it).</summary>
    internal IReadOnlyList<LgTvChannel> Channels => _config.DemoMode ? DemoTvGuide.Channels : _channels;

    private void InitializeGuide(IPluginContext context)
    {
        _scheduleCache = new TvScheduleCache(
            context.Storage.PluginDataDirectory,
            () => context.CreateHttpClient(timeout: TimeSpan.FromSeconds(30)),
            context.Logger.Info,
            context.Logger.Warning);
        _scheduleCache.Updated += OnScheduleUpdated;
        if (_channels.Count == 0)
        {
            // The list the TV sent last time: the Guide and series reminders work while the TV is off.
            _channels = TvChannelListFile.Load(context.Storage.PluginDataDirectory, context.Logger.Warning);
        }

        InitializeReminders(context);
        _client.ScheduleLookup = LookupSchedule;
        _guideSourcesKey = null;
        ConfigureGuideSources();
    }

    /// <summary>
    /// The schedule sources, best first: the user's XMLTV file, then tvtid.tv2.dk and dr.dk when Windows' region is
    /// Denmark (their channels are Danish). None while the guide is off.
    /// </summary>
    internal static IReadOnlyList<ITvScheduleSource> SourcesFor(SmartTvConfig config, string isoRegion)
    {
        var sources = new List<ITvScheduleSource>();
        if (!config.PublicTvSchedules)
        {
            return sources;
        }

        if (XmltvScheduleSource.IsValidLocation(config.TvGuideXmltvUrl))
        {
            sources.Add(new XmltvScheduleSource(config.TvGuideXmltvUrl));
        }

        if (string.Equals(isoRegion, "DK", StringComparison.OrdinalIgnoreCase))
        {
            sources.Add(new TvTidScheduleSource());
            sources.Add(new DrScheduleSource());
        }

        return sources;
    }

    /// <summary>Sets the sources from the config; a change fetches at once (the cache still fetches each once a day).</summary>
    private void ConfigureGuideSources()
    {
        if (_scheduleCache is not { } cache)
        {
            return;
        }

        var sources = _config.DemoMode ? [] : SourcesFor(_config, RegionInfo.CurrentRegion.TwoLetterISORegionName);
        var key = string.Join("|", sources.Select(s => s is XmltvScheduleSource x ? $"xmltv:{x.Location}" : s.Id));
        if (key == _guideSourcesKey)
        {
            return;
        }

        _guideSourcesKey = key;
        cache.Configure(sources, _channels);
        if (_isStarted)
        {
            StartGuideRefresh();
        }
    }

    private void StartGuideRefresh()
    {
        var cts = new CancellationTokenSource();
        Interlocked.Exchange(ref _guideCts, cts)?.Cancel();
        if (_scheduleCache is not { } cache || _config.DemoMode)
        {
            return;
        }

        var token = cts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), token);
                while (!token.IsCancellationRequested)
                {
                    await cache.RefreshAsync(token);
                    await Task.Delay(GuideCheckEvery, token);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                _context?.Logger.Warning($"TV guide: the schedule refresh stopped: {ex.Message}");
            }
        }, token);
    }

    private void StopGuideRefresh() => Interlocked.Exchange(ref _guideCts, null)?.Cancel();

    /// <summary>The schedule around <paramref name="now"/> for the Live TV program (second after the TV's on-air program).</summary>
    private IReadOnlyList<LgTvProgram> LookupSchedule(string channelName, DateTimeOffset now) =>
        _config.PublicTvSchedules && !_config.DemoMode && _scheduleCache is { } cache
            ? cache.ProgramsFor(channelName, now.AddHours(-12), now.AddHours(12)).Select(p => p.ToProgram()).ToList()
            : [];

    private void OnScheduleUpdated()
    {
        _client.ScheduleChanged();
        _viewModel?.OnGuideDataChanged();
    }

    /// <summary>The Live TV sessions of the last weeks, read at most every 5 minutes (the event log is a set of files).</summary>
    internal IReadOnlyList<PluginWatchSession> WatchSessions()
    {
        if (_config.DemoMode)
        {
            return DemoTvGuide.Sessions(DateTimeOffset.Now);
        }

        var now = DateTimeOffset.Now;
        if (now - _history.At < TimeSpan.FromMinutes(5) || _context is null)
        {
            return _history.Sessions;
        }

        try
        {
            _history = (now, _context.WatchHistory.GetSessions(GuideHistoryDays));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _context.Logger.Warning($"TV guide: the viewing history could not be read: {ex.Message}");
            _history = (now, []);
        }

        return _history.Sessions;
    }

    /// <summary>The schedule of one channel between two times: the demo's in Demo Mode, else the public schedule.</summary>
    internal IReadOnlyList<TvScheduleProgram> ProgramsFor(string channelName, DateTimeOffset from, DateTimeOffset to) =>
        _config.DemoMode
            ? DemoTvGuide.ProgramsFor(channelName, from, to)
            : _config.PublicTvSchedules && _scheduleCache is { } cache ? cache.ProgramsFor(channelName, from, to) : [];

    /// <summary>The cached logo of a channel, when logos are on.</summary>
    internal string? ChannelLogoPath(string channelName) =>
        _config.ChannelLogos ? _logoCache?.TryGetLogoPath(channelName) : null;

    internal TimeZoneInfo GuideZone => _scheduleCache?.Zone ?? TimeZoneInfo.Local;

    /// <summary>What the Guide tab shows for <paramref name="day"/>.</summary>
    internal TvGuide BuildGuide(DateOnly day, DateTimeOffset now) =>
        TvGuideBuilder.Build(Channels, ProgramsFor, WatchSessions(), now, day, GuideZone);

    /// <summary>A line for the Guide tab and Settings: the sources and how many of the TV's channels they cover.</summary>
    internal string GuideStatusText()
    {
        if (_config.DemoMode)
        {
            return "Demo schedule (made up, no download).";
        }

        if (!_config.PublicTvSchedules)
        {
            return "Public TV schedules are off (Settings → TV GUIDE).";
        }

        var status = _scheduleCache?.Status ?? TvScheduleCache.CacheStatus.Empty;
        if (status.Sources.Count == 0)
        {
            return "No schedule source: set an XMLTV address in Settings → TV GUIDE.";
        }

        var parts = status.Sources.Select(s =>
            s.LastError is { } error && s.DaysAhead == 0 ? $"{s.Name}: failed ({error})"
            : s.FetchedAtUtc is null && s.DaysAhead == 0 ? $"{s.Name}: not fetched yet"
            : $"{s.Name}: {s.DaysAhead} days, {s.MatchedTvChannels} channels" + (s.LastError is not null ? " (cached; the last update failed)" : string.Empty));
        var channels = status.TvChannels > 0
            ? $" {status.MatchedTvChannels} of the TV's {status.TvChannels} channels have a schedule."
            : " The TV's channel list arrives when it is on.";
        return string.Join(" · ", parts) + "." + channels;
    }

    /// <summary>
    /// The TV channel that <paramref name="wanted"/> names: its number exactly (TV channels only, before radio), else
    /// its name as the guide matches names ("DR1 HD" finds "DR1"). Null when none does.
    /// </summary>
    internal static LgTvChannel? FindChannel(IReadOnlyList<LgTvChannel> channels, string wanted)
    {
        wanted = wanted.Trim();
        if (wanted.Length == 0)
        {
            return null;
        }

        var byNumber = channels.Where(c => string.Equals(c.Number, wanted, StringComparison.OrdinalIgnoreCase)).OrderBy(c => c.IsRadio).FirstOrDefault();
        return byNumber
            ?? channels.FirstOrDefault(c => !c.IsRadio && string.Equals(c.Name, wanted, StringComparison.OrdinalIgnoreCase))
            ?? ChannelLogoMatcher.MatchName(wanted, channels.Where(c => !c.IsRadio).ToList(), c => c.Name);
    }

    /// <summary>
    /// Switches the TV to <paramref name="channel"/> (Live TV first when another app shows). Does not turn the TV on.
    /// </summary>
    internal async Task<PluginActionResult> WatchChannelAsync(LgTvChannel channel, CancellationToken ct = default)
    {
        if (!_isStarted)
        {
            return PluginActionResult.Fail("Smart TV plugin is disabled.");
        }

        try
        {
            if (!_config.DemoMode)
            {
                if (!await TryConnectAsync(ct))
                {
                    return PluginActionResult.Fail("The TV is off. Press Power On first.");
                }

                if (!await WaitForTvOnAsync(TvStartWait, ct))
                {
                    return PluginActionResult.Fail("The TV is in standby. Press Power On first.");
                }
            }

            await _client.OpenChannelAsync(channel, ct);
            return ReportAction($"Switched the TV to {channel.Name}.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return PluginActionResult.Fail($"Could not switch to {channel.Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// The <c>tv.whats_on</c> action (read-only): what the top channels show now and next, from the public schedule,
    /// or one channel's day with <c>channel</c>.
    /// </summary>
    private PluginActionResult WhatsOn(IReadOnlyDictionary<string, string>? parameters)
    {
        var now = DateTimeOffset.Now;
        var zone = GuideZone;
        var today = TvScheduleTime.DayOf(now, zone);
        var channelName = parameters?.GetValueOrDefault("channel")?.Trim();
        var day = today;
        if (parameters?.GetValueOrDefault("day") is { Length: > 0 } dayText)
        {
            if (int.TryParse(dayText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var offset) && offset is >= 0 and < TvScheduleCache.DayCount)
            {
                day = today.AddDays(offset);
            }
            else if (DateOnly.TryParseExact(dayText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) &&
                     date >= today && date < today.AddDays(TvScheduleCache.DayCount))
            {
                day = date;
            }
            else
            {
                return PluginActionResult.Fail($"\"day\" is 0–6 (days from today) or a date from {today:yyyy-MM-dd} to {today.AddDays(TvScheduleCache.DayCount - 1):yyyy-MM-dd}.");
            }
        }

        var guide = BuildGuide(day, now);
        if (guide.Channels.Count == 0)
        {
            return PluginActionResult.Fail($"No TV schedule yet. {GuideStatusText()}");
        }

        // The cached logo's file name ("dr1-dk.png"), when logos are on: pages ask for it by that name only.
        string? Logo(string name) => ChannelLogoPath(name) is { } path ? Path.GetFileName(path) : null;

        static object Program(TvScheduleProgram p) => new
        {
            title = p.Title,
            start = p.Start.ToString("O", CultureInfo.InvariantCulture),
            end = p.End.ToString("O", CultureInfo.InvariantCulture),
            category = p.Category,
            episode = p.Episode,
        };

        if (!string.IsNullOrEmpty(channelName))
        {
            var match = ChannelLogoMatcher.MatchName(channelName, guide.Channels.Select(c => c.Channel).ToList(), c => c.Name);
            if (match is null)
            {
                return PluginActionResult.Fail($"No schedule for \"{channelName}\". Channels with one: {string.Join(", ", guide.Channels.Take(30).Select(c => c.Channel.Name))}.");
            }

            var programs = ProgramsFor(match.Name, TvScheduleTime.StartOfDay(day, zone), TvScheduleTime.StartOfDay(day.AddDays(1), zone));
            return PluginActionResult.OkWithData(
                $"{match.Name} on {day:yyyy-MM-dd}: {programs.Count} programs.",
                JsonSerializer.Serialize(new { channel = match.Name, number = match.Number, logo = Logo(match.Name), day = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), programs = programs.Select(Program) }, ComputerJsonOptions));
        }

        var data = new
        {
            day = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            onNow = guide.OnNow.Select(n => new { channel = n.Channel.Channel.Name, number = n.Channel.Channel.Number, logo = Logo(n.Channel.Channel.Name), program = Program(n.Program), next = n.Next is { } x ? Program(x) : null }),
            tonight = guide.Tonight.Select(t => new { channel = t.Channel.Channel.Name, number = t.Channel.Channel.Number, logo = Logo(t.Channel.Channel.Name), programs = t.Programs.Select(Program) }),
            forYou = guide.Highlights.Select(h => new { channel = h.Channel.Channel.Name, number = h.Channel.Channel.Number, logo = Logo(h.Channel.Channel.Name), program = Program(h.Program) }),
            source = GuideStatusText(),
        };
        var summary = guide.OnNow.Count > 0
            ? "On now: " + string.Join("; ", guide.OnNow.Take(5).Select(n => $"{n.Channel.Channel.Name}: {n.Program.Title}")) + "."
            : $"{guide.Tonight.Count} channels with programs tonight.";
        return PluginActionResult.OkWithData(summary, JsonSerializer.Serialize(data, ComputerJsonOptions));
    }
}
