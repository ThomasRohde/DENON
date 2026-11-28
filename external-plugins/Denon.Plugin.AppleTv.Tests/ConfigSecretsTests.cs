using System.Reflection;
using System.Text.Json;
using Denon.App.PluginSdk;
using Xunit;

namespace Denon.Plugin.AppleTv.Tests;

/// <summary>The Apple TV keys are saved encrypted by the host (#63): the HAP credentials are a plugin secret.</summary>
public sealed class ConfigSecretsTests
{
    [Fact]
    public void The_hap_credentials_are_marked_as_a_secret_and_nothing_else_is()
    {
        var secrets = typeof(AppleTvDeviceConfig).GetProperties()
            .Where(static p => p.GetCustomAttribute<PluginSecretAttribute>() is not null)
            .Select(static p => p.Name);

        Assert.Equal([nameof(AppleTvDeviceConfig.Credentials)], secrets);
        Assert.Equal(typeof(string), typeof(AppleTvDeviceConfig).GetProperty(nameof(AppleTvDeviceConfig.Credentials))!.PropertyType);
        Assert.True(typeof(AppleTvDeviceConfig).GetProperty(nameof(AppleTvDeviceConfig.Credentials))!.CanWrite);
    }

    [Fact]
    public void The_credentials_stay_a_settable_json_property_in_the_device_list()
    {
        // The host decrypts through the property setter, so the config must deserialize through it.
        var config = JsonSerializer.Deserialize<AppleTvConfig>("""{ "Devices": [ { "Id": "AA", "Credentials": "x:y:z:w" } ] }""")!;

        Assert.Equal("x:y:z:w", Assert.Single(config.Devices).Credentials);
    }
}
