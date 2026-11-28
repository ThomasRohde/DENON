using System.Globalization;
using System.Text.RegularExpressions;
using Denon.App.Core.Models;
using Denon.App.Desktop.ViewModels;

namespace Denon.App.Desktop.CommandPalette;

/// <summary>What the palette reads to list the Zone 2 and HEOS group rows. A snapshot taken when the palette opens.</summary>
/// <param name="Zone2SourceCode">The source Zone 2 plays now, or null before the first read.</param>
/// <param name="Zone2Sources">The sources the Control deck's Zone 2 picker shows.</param>
/// <param name="HeosPlayers">The other HEOS players (the Control deck's chips).</param>
/// <param name="HeosGroupVolume">The volume of the group this receiver is in (0–100), or null.</param>
public sealed record CommandPaletteRoomState(
    bool IsZone2On,
    bool IsZone2Muted,
    string? Zone2SourceCode,
    IReadOnlyList<InputSourceItem> Zone2Sources,
    IReadOnlyList<HeosPlayerChip> HeosPlayers,
    bool IsInHeosGroup,
    bool IsHeosGroupMuted,
    int? HeosGroupVolume);

/// <summary>What a Zone 2 or HEOS group row does.</summary>
public enum CommandPaletteRoomAction
{
    Zone2Power,
    Zone2VolumeUp,
    Zone2VolumeDown,
    Zone2SetVolume,
    Zone2Mute,
    Zone2Source,
    GroupMember,
    GroupLeave,
    GroupVolumeUp,
    GroupVolumeDown,
    GroupSetVolume,
    GroupMute,
}

/// <summary>The payload of a Zone 2 or HEOS group row: the action and its value (a level, a source or a player).</summary>
public sealed record CommandPaletteRoomCommand(CommandPaletteRoomAction Action, object? Argument = null);

/// <summary>
/// The Zone 2 rows (power, volume, mute, source) and the HEOS group rows (group or ungroup a player, leave, group
/// volume and mute). Plain data, so the rows are unit-tested. "zone 2 40" or "group volume 25" adds a row that sets
/// that number.
/// </summary>
public static partial class CommandPaletteRoomCommands
{
    /// <summary>The largest HEOS group volume.</summary>
    public const int MaxGroupVolume = 100;

    /// <summary>The step the group volume rows take, the same as the Control deck's − and + buttons.</summary>
    public const int GroupVolumeStep = 2;

    private static readonly HashSet<string> VolumeWords = new(StringComparer.Ordinal)
    {
        "set", "zone2", "heos", "group", "volume", "vol", "to", "level",
    };

    /// <summary>The rows the palette always has (before the user types a number).</summary>
    public static IReadOnlyList<CommandPaletteEntry> Entries(CommandPaletteRoomState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        var entries = new List<CommandPaletteEntry>
        {
            Zone2(
                "zone2:power",
                state.IsZone2On ? "Turn Zone 2 off" : "Turn Zone 2 on",
                state.IsZone2On ? "Zone 2 is on" : "Zone 2 is off",
                ["power", "on", "off", "toggle"],
                new(CommandPaletteRoomAction.Zone2Power)),
            Zone2("zone2:volume-up", "Zone 2 volume up", "One step louder. Type \"zone 2 40\" to set a number", ["louder", "increase", "+"], new(CommandPaletteRoomAction.Zone2VolumeUp)),
            Zone2("zone2:volume-down", "Zone 2 volume down", "One step quieter. Type \"zone 2 40\" to set a number", ["quieter", "decrease", "-"], new(CommandPaletteRoomAction.Zone2VolumeDown)),
            Zone2(
                "zone2:mute",
                state.IsZone2Muted ? "Unmute Zone 2" : "Mute Zone 2",
                state.IsZone2Muted ? "Zone 2 is muted" : "Silence Zone 2",
                ["mute", "unmute", "silence"],
                new(CommandPaletteRoomAction.Zone2Mute)),
        };

        foreach (var source in state.Zone2Sources)
        {
            entries.Add(Zone2(
                $"zone2:source:{source.Code}",
                $"Zone 2: {source.DisplayName}",
                "Play this source in Zone 2",
                ["source", "input", source.Code, source.ShortLabel],
                new(CommandPaletteRoomAction.Zone2Source, source)));
        }

        foreach (var player in state.HeosPlayers)
        {
            entries.Add(Group(
                $"group:member:{player.PlayerId}",
                player.IsActive ? $"Ungroup {player.Name}" : $"Group with {player.Name}",
                player.IsActive ? "Take this HEOS player out of the group" : "Play this receiver's music on this HEOS player too",
                ["multi-room", "join", "ungroup", "speaker", "room"],
                new(CommandPaletteRoomAction.GroupMember, player)));
        }

        if (state.IsInHeosGroup)
        {
            entries.Add(Group(
                "group:leave",
                "Leave the HEOS group",
                "This receiver plays alone again",
                ["ungroup", "alone", "split"],
                new(CommandPaletteRoomAction.GroupLeave)));
            entries.Add(Group(
                "group:volume-up",
                "Group volume up",
                CurrentGroupVolume(state),
                ["louder", "increase", "+"],
                new(CommandPaletteRoomAction.GroupVolumeUp, GroupVolumeStep)));
            entries.Add(Group(
                "group:volume-down",
                "Group volume down",
                CurrentGroupVolume(state),
                ["quieter", "decrease", "-"],
                new(CommandPaletteRoomAction.GroupVolumeDown, -GroupVolumeStep)));
            entries.Add(Group(
                "group:mute",
                state.IsHeosGroupMuted ? "Unmute the HEOS group" : "Mute the HEOS group",
                "Every player in the group",
                ["mute", "unmute", "silence"],
                new(CommandPaletteRoomAction.GroupMute)));
        }

        return entries;
    }

    /// <summary>
    /// The "set the volume" row for a query like "zone 2 40", "z2 vol 35" or "group volume 25", or nothing. The number
    /// is clamped to the scale: 0–98 for Zone 2 (the receiver's number), 0–100 for a HEOS group. A group row needs a
    /// group.
    /// </summary>
    public static IReadOnlyList<CommandPaletteEntry> ForQuery(string? query, CommandPaletteRoomState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (string.IsNullOrWhiteSpace(query))
        {
            return [];
        }

        var text = Zone2Words().Replace(query.Trim().ToLowerInvariant(), " zone2 ");
        var tokens = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var numbers = tokens.Where(static t => t.All(char.IsAsciiDigit)).ToList();
        var words = tokens.Where(static t => !t.All(char.IsAsciiDigit)).ToList();
        if (numbers.Count != 1 || numbers[0].Length > 3 || words.Any(w => !VolumeWords.Contains(w)))
        {
            return [];
        }

        var level = int.Parse(numbers[0], NumberStyles.None, CultureInfo.InvariantCulture);
        var isZone2 = words.Contains("zone2");
        var isGroup = words.Contains("group");
        if (isZone2 == isGroup)
        {
            return [];
        }

        if (isZone2)
        {
            level = Math.Min(level, DenonVolumeMath.MaxAbsoluteVolume);
            return
            [
                Zone2(
                    $"zone2:set-volume:{level}",
                    $"Set Zone 2 volume to {level}",
                    "The receiver's 0–98 number",
                    ["volume", "set"],
                    new(CommandPaletteRoomAction.Zone2SetVolume, level)),
            ];
        }

        if (!state.IsInHeosGroup)
        {
            return [];
        }

        level = Math.Min(level, MaxGroupVolume);
        return
        [
            Group(
                $"group:set-volume:{level}",
                $"Set the group volume to {level}",
                "The HEOS group's 0–100 number",
                ["volume", "set"],
                new(CommandPaletteRoomAction.GroupSetVolume, level)),
        ];
    }

    private static string CurrentGroupVolume(CommandPaletteRoomState state) =>
        state.HeosGroupVolume is int volume
            ? $"Now {volume.ToString(CultureInfo.InvariantCulture)}. Type \"group volume 30\" to set it"
            : "Type \"group volume 30\" to set it";

    private static CommandPaletteEntry Zone2(string key, string title, string subtitle, IReadOnlyList<string> keywords, CommandPaletteRoomCommand command) =>
        new(key, CommandPaletteCategory.Zone2, title, subtitle, keywords, command);

    private static CommandPaletteEntry Group(string key, string title, string subtitle, IReadOnlyList<string> keywords, CommandPaletteRoomCommand command) =>
        new(key, CommandPaletteCategory.HeosGroup, title, subtitle, keywords, command);

    /// <summary>"zone 2", "zone2" and "z2", so the 2 is not read as the volume.</summary>
    [GeneratedRegex(@"\bzone\s*2\b|\bz2\b", RegexOptions.CultureInvariant)]
    private static partial Regex Zone2Words();
}
