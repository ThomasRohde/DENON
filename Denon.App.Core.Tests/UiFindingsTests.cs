using Denon.App.Core.Mcp;
using Denon.App.Core.Models;
using Denon.App.Desktop.ViewModels;
using Xunit;

namespace Denon.App.Core.Tests;

/// <summary>Findings from the computer-use run of 2026-11-24.</summary>
public sealed class UiFindingsTests
{
    [Theory]
    [InlineData(41, false)]
    [InlineData(42, true)]
    [InlineData(43, false)]
    public void A_volume_preset_lights_only_at_its_own_level(int volume, bool lit)
    {
        var normal = new VolumePresetItem(42, "Normal");

        normal.UpdateActive(volume);

        Assert.Equal(lit, normal.IsActive);
    }

    [Fact]
    public void The_tray_quick_inputs_are_the_deck_items_so_the_current_input_lights_up()
    {
        var all = DenonCatalog.InputSources.Select(static o => new InputSourceItem(o.Code, o.DisplayName, o.ShortLabel)).ToList();

        var quick = MainViewModel.SelectQuickInputs(all);

        Assert.Equal(["NET", "TV", "GAME", "BD", "BT"], quick.Select(static i => i.Code));
        Assert.All(quick, q => Assert.Contains(all, a => ReferenceEquals(a, q)));

        // The deck marks the current input on its items; the tray shows the same objects.
        all.Single(static i => i.Code == "TV").IsActive = true;
        Assert.True(quick.Single(static i => i.Code == "TV").IsActive);
    }

    [Fact]
    public void The_brain_habits_name_the_top_input_instead_of_its_code()
    {
        var habits = new RoomHabitsMemory { TotalObservations = 12 };
        habits.InputUsageCounts["MPLAY"] = 9;
        habits.InputUsageCounts["TV"] = 3;

        var summary = RoomIntelligenceService.DescribeHabits(habits);

        Assert.Contains("Top input: Media Player", summary);
        Assert.DoesNotContain("MPLAY", summary);
    }
}
