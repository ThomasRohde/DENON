using Xunit;

namespace Denon.Plugin.Chromecast.Tests;

/// <summary>A misspelt device name shows in an automation's dry run, not first in a real run.</summary>
public sealed class DeviceCheckTests
{
    private static readonly CastDeviceConfig[] Known =
    [
        new() { Id = "a1", Name = "Stuen 2", Host = "192.168.1.20" },
        new() { Id = "b2", Name = "Soveværelset", Host = "192.168.1.19" },
    ];

    [Theory]
    [InlineData("Stuen 2")]
    [InlineData("stuen 2")]
    [InlineData("a1")]
    [InlineData("192.168.1.19")]
    [InlineData("only")]
    [InlineData(null)]
    public void A_known_device_or_none_passes(string? key) => Assert.Empty(ChromecastPlugin.CheckDevice(Known, key));

    [Fact]
    public void An_unknown_device_names_the_known_ones() =>
        Assert.Equal(["No Cast device 'Stuen'. Known: Stuen 2, Soveværelset."], ChromecastPlugin.CheckDevice(Known, "Stuen"));

    [Fact]
    public void Nothing_known_yet_is_no_problem() => Assert.Empty(ChromecastPlugin.CheckDevice([], "Stuen"));
}
