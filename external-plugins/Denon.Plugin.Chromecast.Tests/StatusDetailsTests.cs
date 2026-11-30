using Denon.Plugin.Chromecast.Cast;
using Xunit;

namespace Denon.Plugin.Chromecast.Tests;

/// <summary>The status details automations read from the Chromecast (condition.plugin).</summary>
public sealed class StatusDetailsTests
{
    [Fact]
    public void A_cast_gives_its_app_state_and_title()
    {
        var state = new CastDeviceState("cc1", CastConnectionState.Connected, AppId: "233637DE", AppName: "YouTube",
            PlayerState: "PLAYING", Title: "Lo-fi beats");
        var details = ChromecastPlugin.StatusDetails("Stuen 2", state);

        Assert.Equal("Stuen 2", details["device"]);
        Assert.Equal("YouTube", details["app"]);
        Assert.Equal("false", details["idle"]);
        Assert.Equal("Playing", details["playbackState"]);
        Assert.Equal("Lo-fi beats", details["title"]);
        Assert.False(details.ContainsKey("speaker"));
    }

    [Fact]
    public void The_idle_screen_says_idle_and_no_playback()
    {
        var state = new CastDeviceState("cc1", CastConnectionState.Connected, AppId: "E8C28D3C", AppName: "Backdrop", IsIdleScreen: true);
        var details = ChromecastPlugin.StatusDetails("Stuen 2", state);

        Assert.Equal("Backdrop", details["app"]);
        Assert.Equal("true", details["idle"]);
        Assert.False(details.ContainsKey("playbackState"));
        Assert.False(details.ContainsKey("title"));
    }
}
