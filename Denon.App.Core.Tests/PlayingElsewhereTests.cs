using System.Text.Json;
using Denon.App.Core.Mcp;
using Denon.App.Core.Plugins;
using Denon.App.PluginSdk;
using Xunit;

namespace Denon.App.Core.Tests;

/// <summary>Insights' "Right now" shows what plays on a speaker a plugin drives itself (a HomePod).</summary>
public sealed class PlayingElsewhereTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "denon-elsewhere-" + Guid.NewGuid().ToString("N")[..8]);

    public PlayingElsewhereTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private static PluginRecordSnapshot Plugin(string id, Dictionary<string, string> details, bool started = true) => new()
    {
        Id = id,
        Name = id,
        Version = "1.0.0",
        Author = "test",
        Description = "",
        Category = "",
        AccentHex = "#000000",
        IconGlyph = "X",
        Capabilities = PluginCapabilities.Actions,
        Origin = PluginOrigin.ExternalDll,
        AssemblyPath = null,
        IsEnabled = true,
        IsStarted = started,
        HasDashboardView = false,
        Health = PluginHealthState.Connected,
        StatusText = "",
        StatusDetails = details,
        LastError = null,
        Actions = [],
    };

    [Fact]
    public void Only_plugins_that_say_what_plays_are_listed()
    {
        var list = RoomIntelligenceService.PlayingElsewhere(
        [
            Plugin("homepod", new() { ["kind"] = "homepod", ["speaker"] = "Køkken", ["app"] = "Music", ["playbackState"] = "Playing", ["title"] = "So What", ["artist"] = "Miles Davis", ["artworkPath"] = "x.jpg" }),
            Plugin("smart-tv", new() { ["kind"] = "live_tv", ["channelName"] = "DR1" }),                     // no playbackState: not a speaker
            Plugin("paused", new() { ["speaker"] = "Bedroom", ["playbackState"] = "Paused", ["title"] = "Podcast" }),
            Plugin("apple-tv", new() { ["device"] = "Stuen", ["playbackState"] = "Playing", ["title"] = "Film" }), // through the TV: not elsewhere
            Plugin("stopped", new() { ["playbackState"] = "Playing", ["title"] = "x" }, started: false),   // not running
        ]);

        var json = JsonSerializer.SerializeToElement(list);
        Assert.Equal(2, json.GetArrayLength());
        var first = json[0];
        Assert.Equal("Køkken", first.GetProperty("speaker").GetString());
        Assert.Equal("So What", first.GetProperty("title").GetString());
        Assert.True(first.GetProperty("playing").GetBoolean());
        Assert.True(first.GetProperty("hasArtwork").GetBoolean());
        Assert.False(json[1].GetProperty("playing").GetBoolean());
    }

    [Fact]
    public void Artwork_is_served_only_from_the_plugins_own_folder()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_tempDir, "homepod")).FullName;
        var art = Path.Combine(folder, "artwork", "a1.jpg");
        Directory.CreateDirectory(Path.GetDirectoryName(art)!);
        File.WriteAllBytes(art, [0xFF, 0xD8, 0xFF]);
        var outside = Path.Combine(_tempDir, "secret.jpg");
        File.WriteAllBytes(outside, [0xFF, 0xD8, 0xFF]);
        var notImage = Path.Combine(folder, "config.json");
        File.WriteAllText(notImage, "{}");

        Assert.Equal(art, RoomIntelligenceService.ImageInFolder(art, folder));
        Assert.Null(RoomIntelligenceService.ImageInFolder(outside, folder));
        Assert.Null(RoomIntelligenceService.ImageInFolder(Path.Combine(folder, "..", "secret.jpg"), folder)); // no climbing out
        Assert.Null(RoomIntelligenceService.ImageInFolder(notImage, folder));
        Assert.Null(RoomIntelligenceService.ImageInFolder(Path.Combine(folder, "gone.jpg"), folder));
        Assert.Null(RoomIntelligenceService.ImageInFolder(folder + "-other" + Path.DirectorySeparatorChar + "a.jpg", folder)); // a look-alike folder
    }
}
