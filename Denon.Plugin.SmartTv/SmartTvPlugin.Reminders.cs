using System.Globalization;
using System.Text.Json;
using Denon.App.PluginSdk;

namespace Denon.Plugin.SmartTv;

/// <summary>
/// Guide reminders (<see cref="TvReminderStore"/>): five minutes before a program the user marked, a message on the TV
/// (when it is on), a notification on the PC and a <c>tv.reminder</c> event that automations can start from.
/// </summary>
public sealed partial class SmartTvPlugin
{
    private static readonly TimeSpan ReminderCheckEvery = TimeSpan.FromSeconds(30);

    private TvReminderStore? _reminders;
    private CancellationTokenSource? _reminderCts;

    internal TvReminderStore? Reminders => _reminders;

    private void InitializeReminders(IPluginContext context)
    {
        _reminders = new TvReminderStore(context.Storage.PluginDataDirectory, context.Logger.Warning);
        _reminders.Changed += () => _viewModel?.OnGuideDataChanged();
    }

    private void StartReminderLoop()
    {
        var cts = new CancellationTokenSource();
        Interlocked.Exchange(ref _reminderCts, cts)?.Cancel();
        var token = cts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    await CheckRemindersAsync(DateTimeOffset.Now, token);
                    await Task.Delay(ReminderCheckEvery, token);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                _context?.Logger.Warning($"TV reminders stopped: {ex.Message}");
            }
        }, token);
    }

    private void StopReminderLoop() => Interlocked.Exchange(ref _reminderCts, null)?.Cancel();

    /// <summary>Tells about each reminder that is due at <paramref name="now"/>.</summary>
    internal async Task CheckRemindersAsync(DateTimeOffset now, CancellationToken ct)
    {
        if (_reminders is not { } store)
        {
            return;
        }

        foreach (var due in store.TakeDue(now, ProgramsFor))
        {
            await AnnounceAsync(due, now, ct);
        }
    }

    /// <summary>"Barnaby starts at 20:00 on DR1." (or "started at" once it runs).</summary>
    internal string ReminderText(TvReminderDue due, DateTimeOffset now)
    {
        var at = TimeZoneInfo.ConvertTime(due.Program.Start, GuideZone).ToString("HH:mm", CultureInfo.InvariantCulture);
        return due.Program.Start > now
            ? $"{due.Program.Title} starts at {at} on {due.Reminder.ChannelName}."
            : $"{due.Program.Title} started at {at} on {due.Reminder.ChannelName}.";
    }

    private async Task AnnounceAsync(TvReminderDue due, DateTimeOffset now, CancellationToken ct)
    {
        var text = ReminderText(due, now);
        _context?.Logger.Info($"TV reminder: {text}");
        _context?.Notify("TV reminder", text);
        _context?.Events.RecordEvent(
            "tv.reminder",
            new Dictionary<string, object?>
            {
                ["channelName"] = due.Reminder.ChannelName,
                ["title"] = due.Program.Title,
                ["start"] = due.Program.Start.ToString("O", CultureInfo.InvariantCulture),
                ["end"] = due.Program.End.ToString("O", CultureInfo.InvariantCulture),
                ["series"] = due.Reminder.IsSeries,
            },
            stream: "tv",
            origin: "plugin");

        // On the TV only while it is on: a message must never wake it.
        var state = _client.CurrentState;
        if (_config.ReminderOnTv && !_config.DemoMode && state.IsConnected && !state.IsScreenOff &&
            string.Equals(state.PowerState, "Active", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                await _client.SendToastAsync($"⏰ {text}", ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _context?.Logger.Info($"TV reminder: the TV did not show the message ({ex.Message}).");
            }
        }
    }

    /// <summary>
    /// Sets or clears the reminder for an airing (<paramref name="series"/>: every episode on the channel). A bell that
    /// shows a reminder clears the one it shows: an episode's bell filled by a series reminder clears that series one.
    /// </summary>
    internal bool ToggleReminder(string channelName, TvScheduleProgram program, bool series)
    {
        if (_reminders is not { } store)
        {
            return false;
        }

        var key = series ? TvGuideBuilder.SeriesKey(program.Title) : null;
        var existing = series
            ? store.Find(channelName, program.Start, key is { Length: > 0 } ? key : null)
            : store.CoveringReminder(channelName, program);
        if (existing is not null)
        {
            store.Remove(existing.Id);
            return false;
        }

        store.Add(channelName, program, series);
        return true;
    }

    /// <summary>
    /// <c>tv.remind</c>: a reminder for the program on <c>channel</c> at <c>start</c> (or the next one when no start is
    /// given); <c>series=true</c> for every episode. <c>tv.reminders</c> lists them; <c>tv.remind_cancel</c> removes one.
    /// </summary>
    private PluginActionResult RemindAction(IReadOnlyDictionary<string, string>? parameters)
    {
        if (_reminders is not { } store)
        {
            return PluginActionResult.Fail("Reminders are not ready.");
        }

        var wanted = parameters?.GetValueOrDefault("channel")?.Trim();
        if (string.IsNullOrEmpty(wanted) || FindChannel(Channels, wanted) is not { } channel)
        {
            return PluginActionResult.Fail(string.IsNullOrEmpty(wanted) ? "Name the channel." : $"The TV has no channel \"{wanted}\".");
        }

        var now = DateTimeOffset.Now;
        var programs = ProgramsFor(channel.Name, now, now.AddDays(TvScheduleCache.DayCount));
        TvScheduleProgram? program;
        if (parameters?.GetValueOrDefault("start") is { Length: > 0 } startText)
        {
            if (!DateTimeOffset.TryParse(startText, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var start))
            {
                return PluginActionResult.Fail("\"start\" is a time such as 2026-11-30T20:00:00+01:00.");
            }

            program = programs.FirstOrDefault(p => p.Start == start) ?? programs.FirstOrDefault(p => p.Start <= start && start < p.End);
        }
        else
        {
            program = programs.FirstOrDefault(p => p.Start > now);
        }

        if (program is null)
        {
            return PluginActionResult.Fail($"No program on {channel.Name} at that time in the schedule.");
        }

        if (program.End <= now)
        {
            return PluginActionResult.Fail($"{program.Title} has ended.");
        }

        var series = string.Equals(parameters?.GetValueOrDefault("series"), "true", StringComparison.OrdinalIgnoreCase);
        var reminder = store.Add(channel.Name, program, series);
        return PluginActionResult.OkWithData(
            series ? $"Reminder set for every {program.Title} on {channel.Name}." : $"Reminder set: {program.Title} at {program.Start.ToLocalTime():HH:mm} on {channel.Name}.",
            JsonSerializer.Serialize(ReminderJson(reminder), ComputerJsonOptions));
    }

    private PluginActionResult RemindersAction() =>
        _reminders is not { } store
            ? PluginActionResult.Fail("Reminders are not ready.")
            : PluginActionResult.OkWithData(
                $"{store.All.Count} reminders.",
                JsonSerializer.Serialize(new { reminders = store.All.Select(ReminderJson) }, ComputerJsonOptions));

    private PluginActionResult CancelReminderAction(IReadOnlyDictionary<string, string>? parameters) =>
        parameters?.GetValueOrDefault("id")?.Trim() is not { Length: > 0 } id
            ? PluginActionResult.Fail("Give the reminder's id (from tv.reminders).")
            : _reminders?.Remove(id) == true
                ? PluginActionResult.Ok("Reminder removed.")
                : PluginActionResult.Fail("No reminder with that id.");

    private static object ReminderJson(TvReminder r) => new
    {
        id = r.Id,
        channel = r.ChannelName,
        title = r.Title,
        start = r.Start.ToString("O", CultureInfo.InvariantCulture),
        end = r.End.ToString("O", CultureInfo.InvariantCulture),
        everyEpisode = r.IsSeries,
    };
}
