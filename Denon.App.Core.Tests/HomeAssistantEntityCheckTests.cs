using Denon.Plugin.HomeAssistant;
using Xunit;

namespace Denon.App.Core.Tests;

/// <summary>A dry run names a Home Assistant entity that does not exist, once the entities were read.</summary>
public sealed class HomeAssistantEntityCheckTests
{
    private static readonly HashSet<string> Known = new(StringComparer.OrdinalIgnoreCase) { "scene.movie_time", "switch.subwoofer" };

    private static IReadOnlyList<string> Check(string entityId, IReadOnlySet<string>? known) =>
        HomeAssistantPlugin.CheckEntity("ha.trigger_entity", new Dictionary<string, string> { ["entityId"] = entityId }, known);

    [Fact]
    public void A_known_entity_passes_and_an_unknown_one_is_named()
    {
        Assert.Empty(Check("scene.movie_time", Known));
        Assert.Equal(["Home Assistant has no entity 'scene.movie_tim'."], Check("scene.movie_tim", Known));
    }

    [Fact]
    public void Before_the_entities_are_read_only_the_form_is_checked()
    {
        Assert.Empty(Check("scene.anything", null));
        Assert.Single(Check("not-an-entity", null));
        Assert.Single(Check("sensor.temperature", Known)); // not a domain the action can trigger
    }
}
