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
    public void Live_additions_and_removals_keep_the_check_current()
    {
        var plugin = new HomeAssistantPlugin();
        IReadOnlyList<string> Live(string id) => plugin.CheckActionParameters("ha.trigger_entity", new Dictionary<string, string> { ["entityId"] = id });

        plugin.NoteLiveEntity("scene.new", new HaEntityItem("scene.new", "New", "scene", "scening"));
        Assert.Empty(Live("scene.other")); // nothing read yet: only the form is checked

        plugin.SetKnownEntitiesForTest(["scene.movie_time"]);
        plugin.NoteLiveEntity("scene.new", new HaEntityItem("scene.new", "New", "scene", "scening"));
        Assert.Empty(Live("scene.new"));
        plugin.NoteLiveEntity("scene.movie_time", null);
        Assert.Single(Live("scene.movie_time"));
    }

    [Fact]
    public void An_older_read_finishing_late_does_not_undo_a_newer_one_or_live_changes()
    {
        var plugin = new HomeAssistantPlugin();
        IReadOnlyList<string> Live(string id) => plugin.CheckActionParameters("ha.trigger_entity", new Dictionary<string, string> { ["entityId"] = id });

        var startup = plugin.BeginKnownRead();
        var socket = plugin.BeginKnownRead();
        plugin.CompleteKnownRead(socket, ["scene.a"]);
        plugin.NoteLiveEntity("scene.b", new HaEntityItem("scene.b", "B", "scene", "scening"));
        plugin.CompleteKnownRead(startup, ["scene.a"]); // older, without scene.b: dropped

        Assert.Empty(Live("scene.b"));

        var next = plugin.BeginKnownRead();
        plugin.NoteLiveEntity("scene.c", new HaEntityItem("scene.c", "C", "scene", "scening"));
        plugin.CompleteKnownRead(next, ["scene.a", "scene.b"]); // began before scene.c: keeps it
        Assert.Empty(Live("scene.c"));
    }

    [Fact]
    public void An_empty_read_is_an_answer()
    {
        Assert.Single(Check("scene.anything", new HashSet<string>()));
    }

    [Fact]
    public void Before_the_entities_are_read_only_the_form_is_checked()
    {
        Assert.Empty(Check("scene.anything", null));
        Assert.Single(Check("not-an-entity", null));
        Assert.Single(Check("sensor.temperature", Known)); // not a domain the action can trigger
    }
}
