using Denon.App.Desktop.CommandPalette;
using Denon.App.Desktop.ViewModels;
using Xunit;

namespace Denon.App.Core.Tests;

/// <summary>#75 follow-up: the command palette's Zone 2 rows (power, volume, mute, source) and HEOS group rows.</summary>
public sealed class CommandPaletteRoomCommandsTests
{
    private static readonly InputSourceItem MainZone = new("SOURCE", "Main zone source", "MAIN");
    private static readonly InputSourceItem Tv = new("TV", "TV Audio", "TV");
    private static readonly InputSourceItem Heos = new("NET", "HEOS Music", "HEOS");

    private static CommandPaletteRoomState State(
        bool zone2On = false,
        bool zone2Muted = false,
        string? zone2Source = null,
        bool inGroup = false,
        bool groupMuted = false,
        int? groupVolume = null,
        params HeosPlayerChip[] players) =>
        new(zone2On, zone2Muted, zone2Source, [MainZone, Tv, Heos], players, inGroup, groupMuted, groupVolume);

    private static HeosPlayerChip Player(int id, string name, bool inGroup = false) => new(id, name) { IsActive = inGroup };

    private static CommandPaletteRoomCommand Command(IEnumerable<CommandPaletteEntry> entries, string key) =>
        Assert.IsType<CommandPaletteRoomCommand>(Assert.Single(entries, e => e.Key == key).Payload);

    [Fact]
    public void Zone_2_has_power_volume_mute_and_a_row_per_source()
    {
        var entries = CommandPaletteRoomCommands.Entries(State());

        Assert.Equal(CommandPaletteRoomAction.Zone2Power, Command(entries, "zone2:power").Action);
        Assert.Equal(CommandPaletteRoomAction.Zone2VolumeUp, Command(entries, "zone2:volume-up").Action);
        Assert.Equal(CommandPaletteRoomAction.Zone2VolumeDown, Command(entries, "zone2:volume-down").Action);
        Assert.Equal(CommandPaletteRoomAction.Zone2Mute, Command(entries, "zone2:mute").Action);

        var sources = entries.Where(e => e.Key.StartsWith("zone2:source:", StringComparison.Ordinal)).ToList();
        Assert.Equal(["Zone 2: Main zone source", "Zone 2: TV Audio", "Zone 2: HEOS Music"], sources.Select(e => e.Title));
        var tv = Command(entries, "zone2:source:TV");
        Assert.Equal(CommandPaletteRoomAction.Zone2Source, tv.Action);
        Assert.Same(Tv, tv.Argument);
        Assert.All(entries.Where(e => e.Key.StartsWith("zone2:", StringComparison.Ordinal)), e => Assert.Equal(CommandPaletteCategory.Zone2, e.Category));
    }

    [Theory]
    [InlineData(false, false, "Turn Zone 2 on", "Mute Zone 2")]
    [InlineData(true, false, "Turn Zone 2 off", "Mute Zone 2")]
    [InlineData(true, true, "Turn Zone 2 off", "Unmute Zone 2")]
    public void Power_and_mute_rows_say_what_they_will_do(bool on, bool muted, string power, string mute)
    {
        var entries = CommandPaletteRoomCommands.Entries(State(zone2On: on, zone2Muted: muted));

        Assert.Equal(power, Assert.Single(entries, e => e.Key == "zone2:power").Title);
        Assert.Equal(mute, Assert.Single(entries, e => e.Key == "zone2:mute").Title);
    }

    [Fact]
    public void Each_other_HEOS_player_is_a_group_or_ungroup_row()
    {
        var kitchen = Player(11, "Kitchen");
        var patio = Player(12, "Patio", inGroup: true);

        var entries = CommandPaletteRoomCommands.Entries(State(inGroup: true, players: [kitchen, patio]));

        Assert.Equal("Group with Kitchen", Assert.Single(entries, e => e.Key == "group:member:11").Title);
        Assert.Equal("Ungroup Patio", Assert.Single(entries, e => e.Key == "group:member:12").Title);
        var member = Command(entries, "group:member:11");
        Assert.Equal(CommandPaletteRoomAction.GroupMember, member.Action);
        Assert.Same(kitchen, member.Argument);
        Assert.All(entries.Where(e => e.Key.StartsWith("group:", StringComparison.Ordinal)), e => Assert.Equal(CommandPaletteCategory.HeosGroup, e.Category));
    }

    [Fact]
    public void Leave_group_volume_and_group_mute_rows_need_a_group()
    {
        var alone = CommandPaletteRoomCommands.Entries(State(players: [Player(11, "Kitchen")]));
        Assert.DoesNotContain(alone, e => e.Key is "group:leave" or "group:volume-up" or "group:volume-down" or "group:mute");

        var grouped = CommandPaletteRoomCommands.Entries(State(inGroup: true, groupMuted: true, groupVolume: 30));
        Assert.Equal(CommandPaletteRoomAction.GroupLeave, Command(grouped, "group:leave").Action);
        Assert.Equal(CommandPaletteRoomCommands.GroupVolumeStep, Command(grouped, "group:volume-up").Argument);
        Assert.Equal(-CommandPaletteRoomCommands.GroupVolumeStep, Command(grouped, "group:volume-down").Argument);
        Assert.Equal("Unmute the HEOS group", Assert.Single(grouped, e => e.Key == "group:mute").Title);
        Assert.StartsWith("Now 30.", Assert.Single(grouped, e => e.Key == "group:volume-up").Subtitle);
    }

    [Theory]
    [InlineData("zone 2 40", 40)]
    [InlineData("Zone 2 volume 40", 40)]
    [InlineData("z2 vol 35", 35)]
    [InlineData("zone2 5", 5)]
    [InlineData("set zone 2 volume to 0", 0)]
    [InlineData("volume zone 2 12", 12)]
    [InlineData("zone 2 120", 98)] // the receiver's top
    public void A_number_after_zone_2_sets_the_zone_2_volume(string query, int level)
    {
        var row = Assert.Single(CommandPaletteRoomCommands.ForQuery(query, State()));

        var command = Assert.IsType<CommandPaletteRoomCommand>(row.Payload);
        Assert.Equal(CommandPaletteRoomAction.Zone2SetVolume, command.Action);
        Assert.Equal(level, command.Argument);
        Assert.Equal($"Set Zone 2 volume to {level}", row.Title);
        Assert.Equal(CommandPaletteCategory.Zone2, row.Category);
    }

    [Theory]
    [InlineData("group volume 25", 25)]
    [InlineData("heos group 40", 40)]
    [InlineData("group vol 150", 100)] // the group's top
    public void A_number_after_group_sets_the_group_volume(string query, int level)
    {
        var row = Assert.Single(CommandPaletteRoomCommands.ForQuery(query, State(inGroup: true)));

        var command = Assert.IsType<CommandPaletteRoomCommand>(row.Payload);
        Assert.Equal(CommandPaletteRoomAction.GroupSetVolume, command.Action);
        Assert.Equal(level, command.Argument);
        Assert.Equal(CommandPaletteCategory.HeosGroup, row.Category);
    }

    [Theory]
    [InlineData("")]
    [InlineData("zone 2")] // no number
    [InlineData("40")] // no zone
    [InlineData("zone 2 group 30")] // both
    [InlineData("zone 2 40 50")] // two numbers
    [InlineData("zone 2 1000")] // not a volume
    [InlineData("movie 2")]
    [InlineData("zone 2 tv 40")] // another word
    public void Other_queries_add_no_set_volume_row(string query) =>
        Assert.Empty(CommandPaletteRoomCommands.ForQuery(query, State(inGroup: true)));

    [Fact]
    public void A_group_volume_row_needs_a_group() =>
        Assert.Empty(CommandPaletteRoomCommands.ForQuery("group volume 25", State(inGroup: false)));

    [Theory]
    [InlineData("zone 2 mute", "zone2:mute")]
    [InlineData("z2 tv", "zone2:source:TV")]
    [InlineData("zone 2 heos", "zone2:source:NET")]
    [InlineData("group kitchen", "group:member:11")]
    [InlineData("leave group", "group:leave")]
    public void The_search_finds_the_rows(string query, string key)
    {
        var entries = CommandPaletteRoomCommands.Entries(State(inGroup: true, players: [Player(11, "Kitchen"), Player(12, "Patio")]));

        var first = CommandPaletteSearch.Search(entries, query).First();

        Assert.Equal(key, first.Entry.Key);
    }

    [Fact]
    public void The_categories_have_names()
    {
        Assert.Equal("Zone 2", CommandPaletteViewModel.CategoryLabel(CommandPaletteCategory.Zone2));
        Assert.Equal("HEOS group", CommandPaletteViewModel.CategoryLabel(CommandPaletteCategory.HeosGroup));
        Assert.Contains("z2", CommandPaletteSearch.CategoryWords(CommandPaletteCategory.Zone2));
        Assert.Contains("group", CommandPaletteSearch.CategoryWords(CommandPaletteCategory.HeosGroup));
    }
}
