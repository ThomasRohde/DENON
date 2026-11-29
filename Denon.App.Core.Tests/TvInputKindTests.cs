using System.Text.Json;
using Denon.App.Core.Services;
using Xunit;

namespace Denon.App.Core.Tests;

/// <summary>
/// The TV on one of its inputs is a session of its own kind, "tv_input": the picture then comes from a device behind
/// the TV, often the receiver itself. Seen on 2026-11-29: AirPlay to the Apple TV put the Denon on Media Player and the
/// TV on HDMI 2; a "TV on → TV audio" automation took the TV's new session for the TV playing by itself and switched
/// the Denon back to TV Audio, so the TV showed the Denon's own screen.
/// </summary>
public sealed class TvInputKindTests
{
    [Theory]
    [InlineData("Live TV (Ch 1 • DR1)", null, "tv_channel")]
    [InlineData("HDMI 2", "com.webos.app.hdmi2", "tv_input")]
    [InlineData("Apple TV", "com.webos.app.hdmi1", "tv_input")] // An input the user renamed on the TV.
    [InlineData("AV", "com.webos.app.externalinput.av1", "tv_input")]
    [InlineData("HBO Max", "com.hbo.hbomax", "tv_app")]
    [InlineData("Netflix", "netflix", "tv_app")]
    [InlineData("HDMI 2", null, "tv_input")] // No app id: the shown name decides.
    [InlineData("DVD Player (HDMI 1)", null, "tv_input")]
    [InlineData("YouTube", null, "tv_app")]
    public void Session_kind(string showing, string? appId, string kind)
    {
        var details = appId is null ? null : new Dictionary<string, string> { ["kind"] = "app", ["appId"] = appId };

        Assert.Equal(kind, EventTelemetryMonitorService.TvSessionKind(showing, details));
    }

    private static RoomEvent TvSession(string kind, string title) =>
        new(DateTimeOffset.Now, "media", "lg-tv", "session.started", "external",
            new Dictionary<string, object?> { ["kind"] = kind, ["title"] = title, ["source"] = "lg-webos" });

    [Fact]
    public void A_TV_audio_automation_can_leave_the_TVs_inputs_alone()
    {
        // "When the TV starts something, switch the Denon to TV Audio", without the TV's inputs.
        var terms = AutomationTriggers.ParseFilter("device=lg-tv, kind!=tv_input");

        Assert.False(AutomationTriggers.FilterMatches(TvSession("tv_input", "HDMI 2"), terms)); // AirPlay to the Apple TV.
        Assert.True(AutomationTriggers.FilterMatches(TvSession("tv_app", "HBO Max"), terms));
        Assert.True(AutomationTriggers.FilterMatches(TvSession("tv_channel", "TVA (1414)"), terms));
    }

    [Fact]
    public void Volume_memory_keys_an_input_apart_from_the_TVs_apps()
    {
        var empty = JsonDocument.Parse("{}").RootElement;

        Assert.Equal("tv_input:hdmi 2", ListeningSource.FromSession("tv_input", empty, "HDMI 2")?.Key);
        Assert.Equal("tv_app:hbo max", ListeningSource.FromSession("tv_app", empty, "HBO Max")?.Key);
    }
}
