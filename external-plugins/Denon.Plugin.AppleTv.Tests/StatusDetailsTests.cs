using Denon.Plugin.AppleTv.Protocol.Companion;
using Denon.Plugin.AppleTv.Protocol.Mrp;
using Xunit;

namespace Denon.Plugin.AppleTv.Tests;

/// <summary>The status details automations read from the Apple TV (condition.plugin).</summary>
public sealed class StatusDetailsTests
{
    private static AppleTvDeviceState State(MrpPlaybackState playback, string? title, AttentionState power = AttentionState.Awake) =>
        new AppleTvDeviceState("atv1")
        {
            Link = AppleTvLink.Connected,
            Power = power,
            NowPlayingLinked = true,
            AppName = "DRTV",
            NowPlaying = NowPlayingSnapshot.Empty with { AppBundleId = "dk.dr.tv", State = playback, Title = title, Artist = "DR" },
        };

    [Fact]
    public void A_program_gives_its_state_app_and_title()
    {
        var details = AppleTvPlugin.StatusDetails("Stuen", State(MrpPlaybackState.Playing, "Matador"));

        Assert.Equal("Stuen", details["device"]);
        Assert.Equal("awake", details["power"]);
        Assert.Equal("Playing", details["playbackState"]);
        Assert.Equal("DRTV", details["app"]);
        Assert.Equal("Matador", details["title"]);
        Assert.Equal("DR", details["artist"]);
        Assert.False(details.ContainsKey("speaker")); // through the TV: not "playing elsewhere"
    }

    [Fact]
    public void Asleep_or_without_a_program_gives_only_device_and_power()
    {
        var asleep = AppleTvPlugin.StatusDetails("Stuen", State(MrpPlaybackState.Playing, "Matador", AttentionState.Asleep));

        Assert.Equal("asleep", asleep["power"]);
        Assert.False(asleep.ContainsKey("playbackState"));
        Assert.Equal("Paused", AppleTvPlugin.StatusDetails("Stuen", State(MrpPlaybackState.Paused, "Matador"))["playbackState"]);
    }
}
