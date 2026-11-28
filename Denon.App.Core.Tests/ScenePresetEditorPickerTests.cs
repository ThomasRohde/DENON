using Denon.App.Core.Models;
using Denon.App.Desktop.ViewModels;
using Xunit;

namespace Denon.App.Core.Tests;

/// <summary>#75 follow-up: the scene editor picks the Zone 2 source from a list and the HEOS group from chips.</summary>
public sealed class ScenePresetEditorPickerTests
{
    private static readonly InputSourceItem[] Sources =
    [
        new("SOURCE", "Main zone source", "MAIN"),
        new("TV", "TV Audio", "TV"),
        new("NET", "Living room HEOS", "HEOS"), // the list's own names, whatever they are
    ];

    private static ScenePresetEditor Editor(string? zone2Source = null, params string[] members)
    {
        var editor = ScenePresetEditor.FromModel(new ScenePreset { Id = "s", Name = "S", Zone2Source = zone2Source, HeosGroupMembers = [.. members] });
        return editor;
    }

    private static HeosPlayerChip[] Players(params (int Id, string Name)[] players) =>
        [.. players.Select(static p => new HeosPlayerChip(p.Id, p.Name))];

    // ---- Zone 2 source -----------------------------------------------------------------------------------------

    [Fact]
    public void The_source_picker_lists_No_change_then_the_given_sources()
    {
        var editor = Editor();
        editor.SetPickerSources(Sources, []);

        Assert.Equal(["No change", "Main zone source", "TV Audio", "Living room HEOS"], editor.Zone2SourceOptions.Select(o => o.DisplayName));
        Assert.Equal(string.Empty, editor.Zone2SourceOptions[0].Code);
        Assert.Equal(string.Empty, editor.Zone2Source);
        Assert.Null(editor.ToModel().Zone2Source);
    }

    [Fact]
    public void Picking_a_source_saves_its_code()
    {
        var editor = Editor();
        editor.SetPickerSources(Sources, []);

        editor.Zone2Source = editor.Zone2SourceOptions.Single(o => o.DisplayName == "TV Audio").Code;

        Assert.Equal("TV", editor.ToModel().Zone2Source);
    }

    [Fact]
    public void A_saved_code_in_other_case_selects_the_listed_code()
    {
        var editor = Editor("tv");
        editor.SetPickerSources(Sources, []);

        Assert.Equal("TV", editor.Zone2Source);
        Assert.Equal(4, editor.Zone2SourceOptions.Count); // no extra row
    }

    [Fact]
    public void A_saved_code_the_list_does_not_have_stays_as_its_own_row()
    {
        var editor = Editor("AUX2");
        editor.SetPickerSources(Sources, []);

        var last = editor.Zone2SourceOptions[^1];
        Assert.Equal("AUX2", last.Code);
        Assert.Equal("AUX2", editor.Zone2Source);
        Assert.Equal("AUX2", editor.ToModel().Zone2Source);
    }

    [Fact]
    public void A_null_from_the_picker_keeps_the_source()
    {
        var editor = Editor("TV");
        editor.SetPickerSources(Sources, []);

        editor.Zone2Source = null!; // a ComboBox sends null while its list is replaced

        Assert.Equal("TV", editor.ToModel().Zone2Source);
    }

    [Fact]
    public void Choosing_No_change_clears_the_source()
    {
        var editor = Editor("TV");
        editor.SetPickerSources(Sources, []);

        editor.Zone2Source = editor.Zone2SourceOptions[0].Code;

        Assert.Null(editor.ToModel().Zone2Source);
    }

    // ---- HEOS group ----------------------------------------------------------------------------------------------

    [Fact]
    public void Each_other_HEOS_player_is_a_chip_lit_when_the_scene_groups_it()
    {
        var editor = Editor(null, "kitchen");
        editor.SetPickerSources([], Players((11, "Kitchen"), (12, "Patio")));

        Assert.Equal(["Kitchen", "Patio"], editor.HeosPlayerChoices.Select(c => c.Name));
        Assert.True(editor.HeosPlayerChoices[0].IsSelected);
        Assert.False(editor.HeosPlayerChoices[1].IsSelected);
        Assert.All(editor.HeosPlayerChoices, c => Assert.True(c.IsKnown));
        Assert.True(editor.HasHeosPlayerChoices);
    }

    [Fact]
    public void Tapping_chips_sets_the_group_members()
    {
        var editor = Editor();
        editor.SetPickerSources([], Players((11, "Kitchen"), (12, "Patio")));

        editor.HeosPlayerChoices[1].ToggleCommand.Execute(null);
        editor.HeosPlayerChoices[0].ToggleCommand.Execute(null);
        Assert.Equal(["Patio", "Kitchen"], editor.ToModel().HeosGroupMembers);

        editor.HeosPlayerChoices[1].ToggleCommand.Execute(null);
        Assert.Equal(["Kitchen"], editor.ToModel().HeosGroupMembers);
    }

    [Fact]
    public void A_saved_player_id_lights_its_chip_and_is_saved_as_it_was()
    {
        var editor = Editor(null, "12");
        editor.SetPickerSources([], Players((11, "Kitchen"), (12, "Patio")));

        Assert.True(editor.HeosPlayerChoices.Single(c => c.Name == "Patio").IsSelected);
        Assert.Equal(["12"], editor.ToModel().HeosGroupMembers);
        Assert.Equal(2, editor.HeosPlayerChoices.Count);
    }

    [Fact]
    public void Players_with_the_same_name_are_saved_by_id()
    {
        var editor = Editor();
        editor.SetPickerSources([], Players((11, "Speaker"), (12, "speaker"), (13, "Patio")));

        editor.HeosPlayerChoices[1].IsSelected = true;
        editor.HeosPlayerChoices[0].IsSelected = true;
        editor.HeosPlayerChoices[2].IsSelected = true;

        Assert.Equal(["12", "11", "Patio"], editor.ToModel().HeosGroupMembers);
    }

    [Fact]
    public void A_player_named_like_this_receiver_is_saved_by_id()
    {
        var editor = Editor();
        editor.SetPickerSources([], Players((11, "Living Room"), (13, "Patio")), ownPlayerName: "living room");

        editor.HeosPlayerChoices[0].IsSelected = true;
        editor.HeosPlayerChoices[1].IsSelected = true;

        Assert.Equal(["11", "Patio"], editor.ToModel().HeosGroupMembers);
    }

    [Fact]
    public void A_chip_saved_by_id_and_picked_again_keeps_an_id_when_names_are_shared()
    {
        var editor = Editor(null, "12");
        editor.SetPickerSources([], Players((11, "Speaker"), (12, "Speaker")));
        var second = editor.HeosPlayerChoices[1];
        Assert.True(second.IsSelected);

        second.IsSelected = false;
        second.IsSelected = true;

        Assert.Equal(["12"], editor.ToModel().HeosGroupMembers);
    }

    [Fact]
    public void A_saved_name_no_player_has_now_stays_as_a_lit_chip()
    {
        var editor = Editor(null, "Garage");
        editor.SetPickerSources([], Players((11, "Kitchen")));

        var garage = editor.HeosPlayerChoices.Single(c => c.Name == "Garage");
        Assert.False(garage.IsKnown);
        Assert.True(garage.IsSelected);
        Assert.Contains("no HEOS player has this name now", garage.AccessibleName, StringComparison.Ordinal);
        Assert.Equal(["Garage"], editor.ToModel().HeosGroupMembers);

        garage.IsSelected = false;
        Assert.Empty(editor.ToModel().HeosGroupMembers);
    }

    [Fact]
    public void The_same_lists_again_keep_the_chips()
    {
        var editor = Editor(null, "Kitchen");
        editor.SetPickerSources(Sources, Players((11, "Kitchen")));
        var chip = editor.HeosPlayerChoices[0];
        var options = editor.Zone2SourceOptions;

        editor.SetPickerSources(Sources, Players((11, "Kitchen")));

        Assert.Same(chip, editor.HeosPlayerChoices[0]);
        Assert.Same(options, editor.Zone2SourceOptions);
    }

    [Fact]
    public void A_new_player_list_keeps_the_choices()
    {
        var editor = Editor();
        editor.SetPickerSources([], Players((11, "Kitchen"), (12, "Patio")));
        editor.HeosPlayerChoices[0].IsSelected = true;

        editor.SetPickerSources([], Players((12, "Patio"), (11, "Kitchen"), (13, "Office")));

        Assert.Equal(["Patio", "Kitchen", "Office"], editor.HeosPlayerChoices.Select(c => c.Name));
        Assert.Equal([false, true, false], editor.HeosPlayerChoices.Select(c => c.IsSelected));
        Assert.Equal(["Kitchen"], editor.ToModel().HeosGroupMembers);
    }

    [Fact]
    public void A_scene_never_opened_in_the_editor_saves_its_members_unchanged()
    {
        var back = Editor(null, " Kitchen ", "Patio", "kitchen", "").ToModel();

        Assert.Equal(["Kitchen", "Patio"], back.HeosGroupMembers);
    }
}
