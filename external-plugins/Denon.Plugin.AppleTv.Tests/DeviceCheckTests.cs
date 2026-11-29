using Xunit;

namespace Denon.Plugin.AppleTv.Tests;

/// <summary>A misspelt device name shows in an automation's dry run, not first in a real run.</summary>
public sealed class DeviceCheckTests
{
    private static readonly AppleTvDeviceConfig[] Known = [new() { Id = "atv-1", Name = "Stuen (2)", Host = "192.168.1.2" }];

    [Theory]
    [InlineData("Stuen (2)")]
    [InlineData("stuen")] // part of the name, as an action finds it
    [InlineData("atv-1")]
    [InlineData("192.168.1.2")]
    [InlineData(null)]
    public void A_known_device_or_none_passes(string? key) => Assert.Empty(AppleTvPlugin.CheckDevice(Known, key));

    [Fact]
    public void An_unknown_device_names_the_known_ones() =>
        Assert.Equal(["No Apple TV 'Kitchen'. Known: Stuen (2)."], AppleTvPlugin.CheckDevice(Known, "Kitchen"));

    [Fact]
    public void Nothing_known_yet_is_no_problem() => Assert.Empty(AppleTvPlugin.CheckDevice([], "Kitchen"));
}
