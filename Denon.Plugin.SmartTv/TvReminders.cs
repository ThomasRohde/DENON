using System.IO;
using System.Text.Json;

namespace Denon.Plugin.SmartTv;

/// <summary>
/// A Guide reminder: one program (<paramref name="Series"/> null), or every episode of a series on a channel
/// (<paramref name="Series"/> is its <see cref="TvGuideBuilder.SeriesKey"/>; Start and End are the airing it was set on).
/// </summary>
public sealed record TvReminder(string Id, string ChannelName, string Title, DateTimeOffset Start, DateTimeOffset End, string? Series = null)
{
    public bool IsSeries => Series is not null;
}

/// <summary>A reminder that is due now, with the airing it is for.</summary>
public sealed record TvReminderDue(TvReminder Reminder, TvScheduleProgram Program);

/// <summary>
/// The Guide's reminders, kept in <c>tv-reminders.json</c> in the plugin data folder. A reminder is due
/// <see cref="Lead"/> before its program starts, and once per airing: a series reminder for each episode the schedule
/// has. A one-time reminder goes away when its program has ended.
/// </summary>
public sealed class TvReminderStore
{
    public const string FileName = "tv-reminders.json";

    /// <summary>How long before the start a reminder is due.</summary>
    public static readonly TimeSpan Lead = TimeSpan.FromMinutes(5);

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private readonly string _path;
    private readonly Action<string> _warn;
    private readonly object _sync = new();
    private StoreFile _file;

    public TvReminderStore(string pluginDataDirectory, Action<string> warn)
    {
        _path = Path.Combine(pluginDataDirectory, FileName);
        _warn = warn;
        _file = Load();
    }

    /// <summary>Raised after a reminder was added or removed.</summary>
    public event Action? Changed;

    public IReadOnlyList<TvReminder> All
    {
        get
        {
            lock (_sync)
            {
                return _file.Reminders.OrderBy(r => r.Start).ToList();
            }
        }
    }

    /// <summary>A one-time reminder for this airing, or a series reminder for this series on this channel.</summary>
    public TvReminder? Find(string channelName, DateTimeOffset start, string? series = null)
    {
        lock (_sync)
        {
            return _file.Reminders.FirstOrDefault(r =>
                string.Equals(r.ChannelName, channelName, StringComparison.OrdinalIgnoreCase) &&
                (series is null ? r.Series is null && r.Start == start : r.Series == series));
        }
    }

    /// <summary>True when a reminder (one-time or series) covers this airing.</summary>
    public bool Covers(string channelName, TvScheduleProgram program) => CoveringReminder(channelName, program) is not null;

    /// <summary>The reminder that covers this airing: its one-time reminder first, else a series reminder.</summary>
    public TvReminder? CoveringReminder(string channelName, TvScheduleProgram program)
    {
        var key = TvGuideBuilder.SeriesKey(program.Title);
        lock (_sync)
        {
            var onChannel = _file.Reminders.Where(r => string.Equals(r.ChannelName, channelName, StringComparison.OrdinalIgnoreCase)).ToList();
            return onChannel.FirstOrDefault(r => r.Series is null && r.Start == program.Start) ??
                   onChannel.FirstOrDefault(r => r.Series is not null && key.Length > 0 && r.Series == key);
        }
    }

    /// <summary>Adds a reminder (once: the same airing or series is not added twice).</summary>
    public TvReminder Add(string channelName, TvScheduleProgram program, bool series)
    {
        var key = series ? TvGuideBuilder.SeriesKey(program.Title) : null;
        if (key is { Length: 0 })
        {
            key = null;
        }

        TvReminder reminder;
        lock (_sync)
        {
            if (Find(channelName, program.Start, key) is { } existing)
            {
                return existing;
            }

            reminder = new TvReminder(Guid.NewGuid().ToString("N")[..12], channelName.Trim(), program.Title, program.Start, program.End, key);
            _file.Reminders.Add(reminder);
            Save();
        }

        Changed?.Invoke();
        return reminder;
    }

    public bool Remove(string id)
    {
        lock (_sync)
        {
            if (_file.Reminders.RemoveAll(r => r.Id == id) == 0)
            {
                return false;
            }

            Save();
        }

        Changed?.Invoke();
        return true;
    }

    /// <summary>
    /// The reminders due at <paramref name="now"/>: each airing once, from <see cref="Lead"/> before its start until it
    /// ends. They are marked as told. One-time reminders whose program ended are dropped.
    /// </summary>
    public IReadOnlyList<TvReminderDue> TakeDue(DateTimeOffset now, Func<string, DateTimeOffset, DateTimeOffset, IReadOnlyList<TvScheduleProgram>> programsFor)
    {
        var due = new List<TvReminderDue>();
        var changed = false;
        lock (_sync)
        {
            foreach (var reminder in _file.Reminders.ToList())
            {
                if (reminder.Series is null)
                {
                    if (reminder.End <= now)
                    {
                        _file.Reminders.Remove(reminder);
                        changed = true;
                        continue;
                    }

                    var program = new TvScheduleProgram(string.Empty, reminder.Title, reminder.Start, reminder.End);
                    if (reminder.Start - Lead <= now && _file.Told.Add(TellKey(reminder.ChannelName, reminder.Start)))
                    {
                        due.Add(new TvReminderDue(reminder, program));
                        changed = true;
                    }

                    continue;
                }

                foreach (var program in programsFor(reminder.ChannelName, now, now + Lead + TimeSpan.FromSeconds(1)))
                {
                    if (program.Start - Lead <= now && now < program.End &&
                        TvGuideBuilder.SeriesKey(program.Title) == reminder.Series &&
                        _file.Told.Add(TellKey(reminder.ChannelName, program.Start)))
                    {
                        due.Add(new TvReminderDue(reminder, program));
                        changed = true;
                    }
                }
            }

            // Told keys of airings that ended a day ago are not needed again.
            changed |= _file.Told.RemoveWhere(k => StartOf(k) is { } start && start < now - TimeSpan.FromDays(1)) > 0;
            if (changed)
            {
                Save();
            }
        }

        if (changed)
        {
            Changed?.Invoke();
        }

        return due;
    }

    private static string TellKey(string channel, DateTimeOffset start) =>
        $"{start.UtcDateTime:yyyy-MM-ddTHH:mm:ssZ}|{channel.ToLowerInvariant()}";

    private static DateTimeOffset? StartOf(string key) =>
        DateTimeOffset.TryParse(key.Split('|')[0], System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal, out var start)
            ? start
            : null;

    private StoreFile Load()
    {
        try
        {
            return File.Exists(_path)
                ? JsonSerializer.Deserialize<StoreFile>(File.ReadAllBytes(_path)) ?? new StoreFile()
                : new StoreFile();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            _warn($"TV reminders: {FileName} could not be read ({ex.Message}); starting without reminders.");
            return new StoreFile();
        }
    }

    private void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllBytes(_path + ".part", JsonSerializer.SerializeToUtf8Bytes(_file, Json));
            File.Move(_path + ".part", _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _warn($"TV reminders: {FileName} could not be saved ({ex.Message}).");
        }
    }

    private sealed class StoreFile
    {
        public List<TvReminder> Reminders { get; set; } = [];

        /// <summary>Airings already told about: "start (UTC)|channel".</summary>
        public HashSet<string> Told { get; set; } = new(StringComparer.Ordinal);
    }
}
