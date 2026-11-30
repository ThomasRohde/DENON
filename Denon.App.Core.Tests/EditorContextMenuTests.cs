using Denon.App.Desktop;
using Xunit;

namespace Denon.App.Core.Tests;

/// <summary>The automation editor window shows no browser menu: only editing items, where there are any.</summary>
public sealed class EditorContextMenuTests
{
    private static (string, bool) Item(string name) => (name, false);

    private static readonly (string, bool) Sep = ("", true);

    [Fact]
    public void The_page_menu_has_nothing_to_keep()
    {
        var page = new[] { Item("back"), Item("forward"), Item("reload"), Sep, Item("saveAs"), Item("print"), Sep, Item("inspectElement") };
        Assert.Empty(AutomationEditorWindow.EditingMenuItems(page));
    }

    [Fact]
    public void A_text_field_keeps_its_editing_items_and_one_separator_between_groups()
    {
        var field = new[]
        {
            Item("emoji"), Sep, Item("undo"), Item("redo"), Sep, Sep, Item("cut"), Item("copy"), Item("paste"),
            Item("pasteAndMatchStyle"), Item("selectAll"), Sep, Item("spellCheck"), Sep, Item("inspectElement"),
        };

        var keep = AutomationEditorWindow.EditingMenuItems(field).Order().ToList();

        Assert.Equal([2, 3, 4, 6, 7, 8, 9, 10], keep); // the first separator after undo/redo, none at the ends
    }

    [Fact]
    public void Selected_text_keeps_copy()
    {
        var selection = new[] { Item("copy"), Sep, Item("searchWeb"), Item("print"), Sep, Item("inspectElement") };
        Assert.Equal([0], AutomationEditorWindow.EditingMenuItems(selection).ToList());
    }
}
