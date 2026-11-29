using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Denon.Plugin.SmartTv;

/// <summary>The Guide tab: 7 days of public schedules for the TV's channels, ranked by the user's watch time.</summary>
public sealed partial class SmartTvDashboardViewModel
{
    private readonly Dictionary<string, ImageSource?> _logoImages = new(StringComparer.OrdinalIgnoreCase);
    private DateOnly _guideDay;
    private DateOnly _guideToday;
    private DispatcherTimer? _guideTimer;
    private int _guideBuild;
    private bool _tvGuide = true;
    private string _tvGuideXmltvUrl = string.Empty;
    private string _guideStatusText = string.Empty;
    private string _guideEmptyText = "Loading the schedule…";
    private bool _hasGuide;
    private TvGuide _guide = TvGuide.Empty;
    private GuideChannelOption? _selectedGuideChannel;
    private ICommand? _watchChannelCommand;
    private ICommand? _toggleReminderCommand;
    private ICommand? _removeReminderCommand;
    private bool _reminderOnTv = true;

    public bool IsGuideTab { get => _selectedTab == SmartTvConfig.GuideTab; set { if (value) SelectTab(SmartTvConfig.GuideTab); } }

    /// <summary>Public TV schedules on or off (Settings → TV GUIDE).</summary>
    public bool PublicTvSchedules
    {
        get => _tvGuide;
        set { if (Set(ref _tvGuide, value)) TriggerAutoSave(); }
    }

    /// <summary>An XMLTV address or file for any country (Settings → TV GUIDE).</summary>
    public string TvGuideXmltvUrl
    {
        get => _tvGuideXmltvUrl;
        set { if (Set(ref _tvGuideXmltvUrl, value?.Trim() ?? string.Empty)) TriggerAutoSave(); }
    }

    public ObservableCollection<GuideDayOption> GuideDays { get; } = [];

    public ObservableCollection<GuideNowRow> GuideOnNow { get; } = [];

    public ObservableCollection<GuideTonightRow> GuideTonight { get; } = [];

    public ObservableCollection<GuideProgramRow> GuideHighlights { get; } = [];

    public ObservableCollection<GuideChannelOption> GuideChannels { get; } = [];

    public ObservableCollection<GuideProgramRow> GuideChannelPrograms { get; } = [];

    public string GuideStatusText { get => _guideStatusText; private set => Set(ref _guideStatusText, value); }

    /// <summary>Why the Guide is empty (no schedule yet, no source, no channel list).</summary>
    public string GuideEmptyText { get => _guideEmptyText; private set => Set(ref _guideEmptyText, value); }

    public bool HasGuide { get => _hasGuide; private set { if (Set(ref _hasGuide, value)) Raise(nameof(HasNoGuide)); } }

    public bool HasNoGuide => !_hasGuide;

    public bool HasOnNow => GuideOnNow.Count > 0;

    public bool HasHighlights => GuideHighlights.Count > 0;

    public bool HasTonight => GuideTonight.Count > 0;

    /// <summary>The reminders that are set, soonest first.</summary>
    public ObservableCollection<GuideReminderRow> GuideReminders { get; } = [];

    public bool HasReminders => GuideReminders.Count > 0;

    /// <summary>A reminder also shows a message on the TV (Settings → TV GUIDE).</summary>
    public bool ReminderOnTv
    {
        get => _reminderOnTv;
        set { if (Set(ref _reminderOnTv, value)) TriggerAutoSave(); }
    }

    /// <summary>Sets or clears the reminder of a program row (a "For you" row: every episode).</summary>
    public ICommand ToggleReminderCommand => _toggleReminderCommand ??= new AsyncRelayCommand(p =>
    {
        if (p is GuideProgramRow { Program: { } program } row)
        {
            var set = _plugin.ToggleReminder(row.ChannelName, program, row.SeriesReminder);
            StatusMessage = set
                ? row.SeriesReminder
                    ? $"✓ Reminder set for every {program.Title} on {row.ChannelName}."
                    : $"✓ Reminder set: {program.Title}, {row.TimeText} on {row.ChannelName}."
                : $"✓ Reminder removed: {program.Title}.";
            RefreshGuide();
        }

        return Task.CompletedTask;
    });

    /// <summary>Removes a reminder (parameter: its id).</summary>
    public ICommand RemoveReminderCommand => _removeReminderCommand ??= new AsyncRelayCommand(p =>
    {
        if (p is string id && _plugin.Reminders?.Remove(id) == true)
        {
            StatusMessage = "✓ Reminder removed.";
            RefreshGuide();
        }

        return Task.CompletedTask;
    });

    /// <summary>"Tonight" or "Tonight, Wed 2 Dec" for another day.</summary>
    public string GuideTonightTitle => _guideDay == _guideToday ? "TONIGHT" : $"TONIGHT · {DayLabel(_guideDay).ToUpperInvariant()}";

    public string GuideChannelTitle => _guideDay == _guideToday ? "CHANNEL · TODAY" : $"CHANNEL · {DayLabel(_guideDay).ToUpperInvariant()}";

    public GuideChannelOption? SelectedGuideChannel
    {
        get => _selectedGuideChannel;
        set
        {
            if (Set(ref _selectedGuideChannel, value))
            {
                FillChannelPrograms();
            }
        }
    }

    /// <summary>Switches the TV to the channel of a program on air now (parameter: the TV's channel id).</summary>
    public ICommand WatchChannelCommand => _watchChannelCommand ??= new AsyncRelayCommand(p => p is string id ? WatchChannelAsync(id) : Task.CompletedTask);

    /// <summary>New schedules or a new channel list: show them when the Guide is open.</summary>
    internal void OnGuideDataChanged() => RunOnUi(() =>
    {
        if (IsGuideTab && _isViewVisible)
        {
            RefreshGuide();
        }
    });

    private void SelectGuideDay(DateOnly day)
    {
        if (_guideDay == day)
        {
            return;
        }

        _guideDay = day;
        foreach (var option in GuideDays)
        {
            option.SetSelected(option.Date == day);
        }

        RefreshGuide();
    }

    /// <summary>Starts the minute refresh ("On now" moves on) while the Guide shows, and builds it once.</summary>
    private void UpdateGuideTimer()
    {
        var active = IsGuideTab && _isViewVisible;
        if (active)
        {
            _guideTimer ??= new DispatcherTimer(TimeSpan.FromMinutes(1), DispatcherPriority.Background, (_, _) => RefreshGuide(), Dispatcher.CurrentDispatcher);
            _guideTimer.Start();
            RefreshGuide();
        }
        else
        {
            _guideTimer?.Stop();
        }
    }

    /// <summary>Builds the Guide off the UI thread (the event log and a week of schedules) and shows it.</summary>
    private void RefreshGuide()
    {
        var now = DateTimeOffset.Now;
        var zone = _plugin.GuideZone;
        var today = TvScheduleTime.DayOf(now, zone);
        if (today != _guideToday || GuideDays.Count == 0)
        {
            _guideToday = today;
            if (_guideDay < today || _guideDay >= today.AddDays(TvScheduleCache.DayCount))
            {
                _guideDay = today;
            }

            GuideDays.Clear();
            for (var i = 0; i < TvScheduleCache.DayCount; i++)
            {
                var date = today.AddDays(i);
                GuideDays.Add(new GuideDayOption(date, DayLabel(date), date == _guideDay, SelectGuideDay));
            }
        }

        var day = _guideDay;
        var build = ++_guideBuild;
        _ = Task.Run(() =>
        {
            try
            {
                var guide = _plugin.BuildGuide(day, now);
                var status = _plugin.GuideStatusText();
                RunOnUi(() =>
                {
                    if (build == _guideBuild)
                    {
                        ApplyGuide(guide, status, now);
                    }
                });
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or ArgumentException)
            {
                RunOnUi(() => GuideStatusText = $"The guide could not be built: {ex.Message}");
            }
        });
    }

    private void ApplyGuide(TvGuide guide, string status, DateTimeOffset now)
    {
        _guide = guide;
        GuideStatusText = status;
        HasGuide = guide.Channels.Count > 0;
        GuideEmptyText = _plugin.Channels.Count == 0
            ? "The Guide shows the TV's channels: it needs the channel list, which the TV sends when it is on."
            : status;

        GuideOnNow.Clear();
        foreach (var n in guide.OnNow)
        {
            var channel = n.Channel.Channel;
            GuideOnNow.Add(new GuideNowRow(
                channel.Id,
                channel.Name,
                channel.Number,
                Logo(channel.Name),
                n.Program.Title,
                $"{Clock(n.Program.Start)}–{Clock(n.Program.End)}",
                n.Next is { } next ? $"Next {Clock(next.Start)} {next.Title}" : string.Empty,
                Math.Round(n.Progress * 100),
                Detail(n.Program)));
        }

        GuideTonight.Clear();
        foreach (var t in guide.Tonight)
        {
            var channel = t.Channel.Channel;
            GuideTonight.Add(new GuideTonightRow(
                channel.Name,
                Logo(channel.Name),
                t.Programs.Select(p => ProgramRow(channel, p, now, withDay: false)).ToList()));
        }

        GuideReminders.Clear();
        foreach (var r in _plugin.Reminders?.All ?? [])
        {
            GuideReminders.Add(new GuideReminderRow(
                r.Id,
                r.IsSeries ? "Every episode" : $"{DayLabel(TvScheduleTime.DayOf(r.Start, _plugin.GuideZone))} {Clock(r.Start)}",
                r.IsSeries ? TvSeriesTitle(r.Title) : r.Title,
                r.ChannelName));
        }

        GuideHighlights.Clear();
        foreach (var h in guide.Highlights)
        {
            var row = ProgramRow(h.Channel.Channel, h.Program, now, withDay: true, series: true);
            GuideHighlights.Add(row with { Detail = $"{h.Channel.Channel.Name} · {WatchedText(h.WatchedSeconds)} watched" });
        }

        // The channel list keeps the chosen channel (by id) across refreshes.
        var selectedId = _selectedGuideChannel?.Channel.Id;
        GuideChannels.Clear();
        foreach (var c in guide.Channels)
        {
            var label = string.IsNullOrWhiteSpace(c.Channel.Number) ? c.Channel.Name : $"{c.Channel.Number} · {c.Channel.Name}";
            GuideChannels.Add(new GuideChannelOption(c.Channel, c.WatchSeconds > 0 ? $"{label} — {WatchedText(c.WatchSeconds)}" : label));
        }

        _selectedGuideChannel = GuideChannels.FirstOrDefault(c => c.Channel.Id == selectedId) ?? GuideChannels.FirstOrDefault();
        Raise(nameof(SelectedGuideChannel));
        FillChannelPrograms();

        Raise(nameof(HasOnNow));
        Raise(nameof(HasHighlights));
        Raise(nameof(HasTonight));
        Raise(nameof(HasReminders));
        Raise(nameof(GuideTonightTitle));
        Raise(nameof(GuideChannelTitle));
    }

    private void FillChannelPrograms()
    {
        GuideChannelPrograms.Clear();
        if (_selectedGuideChannel is not { } option)
        {
            return;
        }

        var zone = _plugin.GuideZone;
        var now = DateTimeOffset.Now;
        var from = TvScheduleTime.StartOfDay(_guideDay, zone);
        var to = TvScheduleTime.StartOfDay(_guideDay.AddDays(1), zone);
        foreach (var program in _plugin.ProgramsFor(option.Channel.Name, from, to).Where(p => p.Start >= from || p.IsOnAir(now)))
        {
            GuideChannelPrograms.Add(ProgramRow(option.Channel, program, now, withDay: false));
        }
    }

    private async Task WatchChannelAsync(string channelId)
    {
        if (_plugin.Channels.FirstOrDefault(c => c.Id == channelId) is not { } channel)
        {
            StatusMessage = "⚠ That channel is not in the TV's channel list.";
            return;
        }

        var result = await _plugin.WatchChannelAsync(channel);
        StatusMessage = result.Success ? $"✓ {result.Message}" : $"⚠ {result.Message}";
    }

    private GuideProgramRow ProgramRow(LgTvChannel channel, TvScheduleProgram p, DateTimeOffset now, bool withDay, bool series = false) =>
        new(
            channel.Id,
            channel.Name,
            Logo(channel.Name),
            withDay ? $"{DayLabel(TvScheduleTime.DayOf(p.Start, _plugin.GuideZone))} {Clock(p.Start)}" : Clock(p.Start),
            p.Title,
            Detail(p),
            p.IsOnAir(now),
            p.End <= now)
        {
            Program = p,
            SeriesReminder = series,
            IsReminded = series
                ? _plugin.Reminders?.Find(channel.Name, p.Start, TvGuideBuilder.SeriesKey(p.Title)) is not null
                : _plugin.Reminders?.Covers(channel.Name, p) == true,
            BySeries = !series && _plugin.Reminders?.CoveringReminder(channel.Name, p) is { IsSeries: true },
        };

    /// <summary>"Kriminalkommissær Barnaby XVI (5)" as "Kriminalkommissær Barnaby XVI": the series, not the episode.</summary>
    private static string TvSeriesTitle(string title)
    {
        var at = title.IndexOf(" (", StringComparison.Ordinal);
        return at > 0 ? title[..at] : title;
    }

    private string DayLabel(DateOnly date)
    {
        var today = _guideToday == default ? TvScheduleTime.DayOf(DateTimeOffset.Now, _plugin.GuideZone) : _guideToday;
        return date == today ? "Today"
            : date == today.AddDays(1) ? "Tomorrow"
            : date.ToString("ddd d MMM", CultureInfo.InvariantCulture);
    }

    private string Clock(DateTimeOffset t) => TimeZoneInfo.ConvertTime(t, _plugin.GuideZone).ToString("HH:mm", CultureInfo.InvariantCulture);

    private static string Detail(TvScheduleProgram p) =>
        string.Join(" · ", new[] { p.Episode, p.Category }.Where(s => !string.IsNullOrWhiteSpace(s)));

    internal static string WatchedText(int seconds) =>
        seconds >= 3600 ? $"{seconds / 3600} h {seconds % 3600 / 60:00} min" : $"{Math.Max(1, seconds / 60)} min";

    /// <summary>The channel's cached logo (tv-logos), small and frozen; null without one.</summary>
    private ImageSource? Logo(string channelName)
    {
        // Keyed by the logo file the plugin gives now: a logo downloaded later, or logos turned off, show at once.
        if (_plugin.ChannelLogoPath(channelName) is not { } path)
        {
            return null;
        }

        if (_logoImages.TryGetValue(path, out var cached))
        {
            return cached;
        }

        ImageSource? image;
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.UriSource = new Uri(path, UriKind.Absolute);
            bmp.DecodePixelHeight = 48;
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.EndInit();
            bmp.Freeze();
            image = bmp;
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or UriFormatException or InvalidOperationException)
        {
            image = null;
        }

        _logoImages[path] = image;
        return image;
    }
}

/// <summary>A day in the Guide's day picker.</summary>
public sealed class GuideDayOption(DateOnly date, string label, bool isSelected, Action<DateOnly> select) : INotifyPropertyChanged
{
    private bool _isSelected = isSelected;

    public event PropertyChangedEventHandler? PropertyChanged;

    public DateOnly Date { get; } = date;

    public string Label { get; } = label;

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (value && !_isSelected)
            {
                SetSelected(true);
                select(Date);
            }
        }
    }

    internal void SetSelected(bool value)
    {
        if (_isSelected == value)
        {
            return;
        }

        _isSelected = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
    }
}

/// <summary>A channel in the Guide's channel box: the TV's channel and "1 · DR1 — 12 h 05 min".</summary>
public sealed record GuideChannelOption(LgTvChannel Channel, string Label);

/// <summary>A program on air now on a top channel.</summary>
public sealed record GuideNowRow(
    string ChannelId,
    string ChannelName,
    string ChannelNumber,
    ImageSource? Logo,
    string Title,
    string TimeText,
    string NextText,
    double Progress,
    string Detail)
{
    public bool HasLogo => Logo is not null;

    public bool HasDetail => Detail.Length > 0;
}

/// <summary>A program in a list (Tonight, For you, a channel's day).</summary>
public sealed record GuideProgramRow(
    string ChannelId,
    string ChannelName,
    ImageSource? Logo,
    string TimeText,
    string Title,
    string Detail,
    bool IsOnAir,
    bool IsPast)
{
    public bool HasLogo => Logo is not null;

    public bool HasDetail => Detail.Length > 0;

    /// <summary>The program itself (for a reminder).</summary>
    public TvScheduleProgram? Program { get; init; }

    /// <summary>The bell sets a reminder for every episode on the channel ("For you").</summary>
    public bool SeriesReminder { get; init; }

    public bool IsReminded { get; init; }

    /// <summary>The bell is filled by a reminder for every episode: a click stops that one.</summary>
    public bool BySeries { get; init; }

    /// <summary>A reminder can be set before the program starts.</summary>
    public bool CanRemind => Program is not null && !IsOnAir && !IsPast;

    public string ReminderTip => (SeriesReminder || BySeries, IsReminded) switch
    {
        (true, true) => "Reminding you of every episode on this channel. Click to stop.",
        (true, false) => "Remind me of every episode on this channel, 5 minutes before",
        (false, true) => "Reminder set. Click to remove it.",
        _ => "Remind me 5 minutes before",
    };

    /// <summary>The bell's name for Narrator.</summary>
    public string ReminderName => $"{(IsReminded ? "Remove reminder" : "Remind me")}: {TimeText} {Title}";
}

/// <summary>A reminder in the Guide's Reminders card.</summary>
public sealed record GuideReminderRow(string Id, string WhenText, string Title, string ChannelName)
{
    public string RemoveName => $"Remove reminder: {Title}";
}

/// <summary>A top channel's programs tonight.</summary>
public sealed record GuideTonightRow(string ChannelName, ImageSource? Logo, IReadOnlyList<GuideProgramRow> Programs)
{
    public bool HasLogo => Logo is not null;
}
