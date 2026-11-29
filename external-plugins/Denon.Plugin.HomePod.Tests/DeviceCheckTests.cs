using Xunit;

namespace Denon.Plugin.HomePod.Tests;

/// <summary>A misspelt speaker name shows in an automation's dry run, not first in a real run.</summary>
public sealed class DeviceCheckTests
{
    private static readonly HomePodSpeakerConfig[] Known =
    [
        new() { Id = "hp-1", Name = "Køkken", Host = "192.168.1.7" },
        new() { Id = "hp-2", Name = "HomePod Left + Right", Host = "192.168.1.9", Members = ["HomePod Left", "HomePod Right"] },
    ];

    [Theory]
    [InlineData("Køkken")]
    [InlineData("køkken")]
    [InlineData("HomePod Right")] // a pair member
    [InlineData("192.168.1.9")]
    [InlineData(" ")]
    [InlineData(null)]
    public void A_known_speaker_or_none_passes(string? key) => Assert.Empty(HomePodPlugin.CheckDevice(Known, key));

    [Fact]
    public void An_unknown_speaker_names_the_known_ones() =>
        Assert.Equal(["No HomePod 'Kokken'. Known: Køkken, HomePod Left + Right."], HomePodPlugin.CheckDevice(Known, "Kokken"));
}
