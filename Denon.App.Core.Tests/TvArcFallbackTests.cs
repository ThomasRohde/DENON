using Denon.Plugin.SmartTv;
using Xunit;

namespace Denon.App.Core.Tests;

/// <summary>
/// After an HDMI-CEC wake the LG dropped HDMI ARC to its speakers while the link to the Denon started (2026-11-29:
/// ARC → speakers → ARC → speakers within 4 s). Only that drop counts as a fallback to undo.
/// </summary>
public sealed class TvArcFallbackTests
{
    [Theory]
    [InlineData("external_arc", "tv_speaker", true)]
    [InlineData("external_arc_earc", "tv_speaker", true)]
    [InlineData("external_optical", "tv_speaker", false)]   // the user's own choice of output
    [InlineData("tv_speaker", "external_arc", false)]
    [InlineData(null, "tv_speaker", false)]                  // first read after a connect
    public void Only_a_drop_from_arc_to_the_speakers_is_a_fallback(string? from, string to, bool fallback) =>
        Assert.Equal(fallback, SmartTvPlugin.IsTvSpeakerFallback(from, to));
}
