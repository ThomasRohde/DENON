using System.IO;
using Denon.Plugin.SmartTv;
using Xunit;

namespace Denon.App.Core.Tests;

/// <summary>Guide reminders: due 5 minutes before, once per airing, every episode of a series, kept on disk.</summary>
public sealed class TvReminderTests : IDisposable
{
    private static readonly TimeSpan Cet = TimeSpan.FromHours(1);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "denon-tvreminders-" + Guid.NewGuid().ToString("N"));
    private readonly List<string> _warnings = [];

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (DirectoryNotFoundException)
        {
        }
    }

    private TvReminderStore Store() => new(_dir, _warnings.Add);

    private static TvScheduleProgram At(string title, int day, int hour, int minute, int minutes = 60) =>
        new("c1", title, new DateTimeOffset(2026, 11, day, hour, minute, 0, Cet), new DateTimeOffset(2026, 11, day, hour, minute, 0, Cet).AddMinutes(minutes));

    private static Func<string, DateTimeOffset, DateTimeOffset, IReadOnlyList<TvScheduleProgram>> Schedule(params (string Channel, TvScheduleProgram Program)[] programs) =>
        (channel, from, to) => programs
            .Where(p => string.Equals(p.Channel, channel, StringComparison.OrdinalIgnoreCase) && p.Program.End > from && p.Program.Start < to)
            .Select(p => p.Program)
            .ToList();

    private static readonly Func<string, DateTimeOffset, DateTimeOffset, IReadOnlyList<TvScheduleProgram>> NoSchedule = (_, _, _) => [];

    [Fact]
    public void A_reminder_is_due_5_minutes_before_and_only_once()
    {
        var store = Store();
        var film = At("Alene hjemme", 30, 20, 0, 120);
        store.Add("TV 2", film, series: false);

        Assert.Empty(store.TakeDue(new DateTimeOffset(2026, 11, 30, 19, 54, 0, Cet), NoSchedule));
        var due = Assert.Single(store.TakeDue(new DateTimeOffset(2026, 11, 30, 19, 55, 0, Cet), NoSchedule));
        Assert.Equal("Alene hjemme", due.Program.Title);
        Assert.Equal("TV 2", due.Reminder.ChannelName);
        Assert.Empty(store.TakeDue(new DateTimeOffset(2026, 11, 30, 19, 56, 0, Cet), NoSchedule));

        // Gone once the film has ended.
        store.TakeDue(new DateTimeOffset(2026, 11, 30, 22, 1, 0, Cet), NoSchedule);
        Assert.Empty(store.All);
    }

    [Fact]
    public void A_reminder_set_less_than_5_minutes_before_is_due_at_once()
    {
        var store = Store();
        store.Add("DR1", At("TV AVISEN", 30, 18, 30, 30), series: false);

        Assert.Single(store.TakeDue(new DateTimeOffset(2026, 11, 30, 18, 28, 0, Cet), NoSchedule));
    }

    [Fact]
    public void A_series_reminder_tells_each_episode_on_its_channel()
    {
        var store = Store();
        var monday = At("Kriminalkommissær Barnaby XVI (5)", 30, 14, 55, 90);
        var tuesday = new TvScheduleProgram("c1", "Kriminalkommissær Barnaby XVI (6): Mordene i København",
            new DateTimeOffset(2026, 12, 1, 14, 55, 0, Cet), new DateTimeOffset(2026, 12, 1, 16, 25, 0, Cet));
        var other = At("TVA", 30, 16, 25, 15);
        var schedule = Schedule(("DR1", monday), ("DR1", other), ("DR1", tuesday), ("DR2", At("Kriminalkommissær Barnaby III (1)", 30, 14, 55)));
        var reminder = store.Add("DR1", monday, series: true);
        Assert.True(reminder.IsSeries);
        Assert.Equal("kriminalkommissaer barnaby", reminder.Series);

        Assert.Equal("Kriminalkommissær Barnaby XVI (5)", Assert.Single(store.TakeDue(new DateTimeOffset(2026, 11, 30, 14, 50, 0, Cet), schedule)).Program.Title);
        Assert.Empty(store.TakeDue(new DateTimeOffset(2026, 11, 30, 16, 22, 0, Cet), schedule)); // TVA is not Barnaby.
        Assert.Equal("Kriminalkommissær Barnaby XVI (6): Mordene i København",
            Assert.Single(store.TakeDue(new DateTimeOffset(2026, 12, 1, 14, 51, 0, Cet), schedule)).Program.Title);

        // A series reminder stays for the next episodes.
        Assert.Single(store.All);
    }

    [Fact]
    public void Reminders_are_kept_on_disk()
    {
        var film = At("Alene hjemme", 30, 20, 0, 120);
        var first = Store();
        first.Add("TV 2", film, series: false);
        first.TakeDue(new DateTimeOffset(2026, 11, 30, 19, 56, 0, Cet), NoSchedule);

        // After a restart the reminder is still there, and is not told twice.
        var again = Store();
        Assert.Equal("Alene hjemme", Assert.Single(again.All).Title);
        Assert.Empty(again.TakeDue(new DateTimeOffset(2026, 11, 30, 19, 57, 0, Cet), NoSchedule));
        Assert.True(again.Covers("tv 2", film));
    }

    [Fact]
    public void The_TVs_channel_list_is_kept_for_when_the_TV_is_off()
    {
        // Series reminders and the Guide match schedules to the TV's channels: after a restart with the TV off, the
        // list the TV sent last time is used.
        LgTvChannel[] channels = [new("3_18_1_1", "1", "DR1", false), new("3_19_2_2", "2", "TV 2", false)];
        TvChannelListFile.Save(_dir, channels, _warnings.Add);

        Assert.Equal(channels, TvChannelListFile.Load(_dir, _warnings.Add));
        Assert.Empty(_warnings);

        File.WriteAllText(Path.Combine(_dir, TvChannelListFile.FileName), "[ broken");
        Assert.Empty(TvChannelListFile.Load(_dir, _warnings.Add));
        Assert.Single(_warnings);
        Assert.Empty(TvChannelListFile.Load(Path.Combine(_dir, "none"), _warnings.Add));
    }

    [Fact]
    public void A_damaged_file_starts_without_reminders()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, TvReminderStore.FileName), "{ not json");

        Assert.Empty(Store().All);
        Assert.Contains("could not be read", Assert.Single(_warnings), StringComparison.Ordinal);
    }

    [Fact]
    public void An_episode_covered_by_a_series_reminder_points_at_it()
    {
        var store = Store();
        var monday = At("Kriminalkommissær Barnaby XVI (5)", 30, 14, 55, 90);
        var tuesday = new TvScheduleProgram("c1", "Kriminalkommissær Barnaby XVI (6)",
            new DateTimeOffset(2026, 12, 1, 14, 55, 0, Cet), new DateTimeOffset(2026, 12, 1, 16, 25, 0, Cet));
        var series = store.Add("DR1", monday, series: true);

        // The episode's bell shows the series reminder, so a click there removes that one (not a new one-time reminder).
        Assert.Same(series, store.CoveringReminder("DR1", tuesday));
        var once = store.Add("DR1", tuesday, series: false);
        Assert.Same(once, store.CoveringReminder("DR1", tuesday)); // Its own one-time reminder comes first.
        Assert.Null(store.CoveringReminder("DR2", tuesday));
    }

    [Fact]
    public void The_same_reminder_is_not_added_twice_and_can_be_removed()
    {
        var store = Store();
        var film = At("Alene hjemme", 30, 20, 0, 120);
        var changes = 0;
        store.Changed += () => changes++;

        var a = store.Add("TV 2", film, series: false);
        var b = store.Add("TV 2", film, series: false);

        Assert.Same(a, b);
        Assert.Single(store.All);
        Assert.True(store.Remove(a.Id));
        Assert.False(store.Remove(a.Id));
        Assert.Empty(store.All);
        Assert.Equal(2, changes);
    }
}
