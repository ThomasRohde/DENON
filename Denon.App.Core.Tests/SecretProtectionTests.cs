using System.Reflection;
using System.Text.Json.Nodes;
using Denon.App.Core.Infrastructure;
using Denon.App.Core.Plugins;
using Denon.App.Core.Services;
using Denon.App.PluginSdk;
using Denon.Plugin.HomeAssistant;
using Denon.Plugin.PhilipsHue.Models;
using Denon.Plugin.SmartTv;
using Xunit;

namespace Denon.App.Core.Tests;

/// <summary>
/// Secrets at rest (#63): the DPAPI protector, the settings tokens (settings.json and its .bak and .corrupt-*
/// copies), plugin config secrets marked with <see cref="PluginSecretAttribute"/>, and the one-time encryption of
/// plain values saved before.
/// </summary>
public sealed class SecretProtectionTests : IDisposable
{
    // Made-up values that are easy to find in a file. Never real tokens.
    private const string Bearer = "test-bearer-0f3c9a7e51";
    private const string Owner = "own_test-owner-6d1b2e";
    private const string Guest = "gst_test-guest-90aa41";
    private const string Webhook = "hook_test-webhook-3c7d";

    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "denon-secrets-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly DpapiSecretProtector _protector = DpapiSecretProtector.Instance;

    public SecretProtectionTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private string SettingsPath => Path.Combine(_tempDir, "settings.json");

    private AppLogStore NewLog() => new(Path.Combine(_tempDir, "app.log"));

    // ---- The protector ------------------------------------------------------------------------------------

    [Fact]
    public void Protect_and_unprotect_give_the_text_back_with_the_versioned_prefix()
    {
        var stored = _protector.Protect(Bearer);

        Assert.StartsWith("dpapi:v1:", stored);
        Assert.DoesNotContain(Bearer, stored);
        Assert.True(_protector.IsProtected(stored));
        Assert.NotEqual(stored, _protector.Protect(Bearer)); // DPAPI adds a random salt
        Assert.True(_protector.TryUnprotect(stored, out var plain));
        Assert.Equal(Bearer, plain);
        Assert.Equal(Bearer, ((IPluginSecrets)_protector).Unprotect(stored));
    }

    [Fact]
    public void Empty_and_protected_values_stay_and_plain_text_passes_through()
    {
        Assert.Equal(string.Empty, _protector.Protect(string.Empty));
        var stored = _protector.Protect("x");
        Assert.Equal(stored, _protector.Protect(stored));

        Assert.True(_protector.TryUnprotect("plain-key", out var plain));
        Assert.Equal("plain-key", plain);
        Assert.False(_protector.IsProtected("plain-key"));
        Assert.False(_protector.IsProtected(null));
    }

    [Fact]
    public void A_damaged_or_foreign_value_cannot_be_read_and_gives_an_empty_text()
    {
        Assert.False(_protector.TryUnprotect("dpapi:v1:AAAA", out var plain));
        Assert.Equal(string.Empty, plain);
        Assert.False(_protector.TryUnprotect("dpapi:v1:not base64!", out _));
        Assert.Equal(string.Empty, ((IPluginSecrets)_protector).Unprotect("dpapi:v1:AAAA"));
    }

    [Fact]
    public void ProtectValues_encrypts_only_the_named_plain_values_and_keeps_the_rest_of_the_text()
    {
        var already = _protector.Protect("kept");
        var json = $$"""{ "ownerToken": "{{Owner}}", "OTHER": "visible", "guestToken" : "", "bearerToken": "{{already}}", "webhookToken": "REDACTED", "broken": """;

        var (text, changed) = SecretJsonText.ProtectValues(json, AppSettingsStore.SecretKeys, _protector, AppSettingsStore.RedactedSecretPlaceholder);

        Assert.Equal(1, changed);
        Assert.DoesNotContain(Owner, text);
        Assert.Contains("\"OTHER\": \"visible\"", text);
        Assert.Contains("\"guestToken\" : \"\"", text);
        Assert.Contains(already, text);
        Assert.Contains("\"webhookToken\": \"REDACTED\"", text);
        Assert.EndsWith("\"broken\": ", text);
    }

    // ---- settings.json ------------------------------------------------------------------------------------

    [Fact]
    public async Task Plain_tokens_from_an_older_version_are_kept_and_saved_encrypted_once()
    {
        await WritePlainSettingsAsync(SettingsPath);
        File.Copy(SettingsPath, SettingsPath + ".bak");

        var store = new AppSettingsStore(NewLog(), SettingsPath);
        var settings = await store.InitializeAsync();

        // Nobody pairs again: the tokens are the same in memory.
        Assert.Equal(Bearer, settings.Mcp.BearerToken);
        Assert.Equal(Owner, settings.Remote.OwnerToken);
        Assert.Equal(Guest, settings.Remote.GuestToken);
        Assert.Equal(Webhook, settings.Remote.WebhookToken);

        var onDisk = JsonNode.Parse(File.ReadAllText(SettingsPath))!;
        Assert.StartsWith(DpapiSecretProtector.Prefix, onDisk["mcp"]!["bearerToken"]!.GetValue<string>());
        Assert.StartsWith(DpapiSecretProtector.Prefix, onDisk["remote"]!["ownerToken"]!.GetValue<string>());
        AssertNoPlainToken(SettingsPath);
        AssertNoPlainToken(SettingsPath + ".bak");

        var reopened = new AppSettingsStore(NewLog(), SettingsPath);
        var again = await reopened.InitializeAsync();
        Assert.Equal(Bearer, again.Mcp.BearerToken);
        Assert.Equal(Webhook, again.Remote.WebhookToken);
    }

    [Fact]
    public async Task No_save_writes_a_plain_token_to_the_file_the_backup_or_a_temp_file()
    {
        var store = new AppSettingsStore(NewLog(), SettingsPath);
        await store.InitializeAsync();
        await store.UpdateAsync(s =>
        {
            s.Mcp.BearerToken = Bearer;
            s.Remote.OwnerToken = Owner;
            s.Remote.GuestToken = Guest;
            s.Remote.WebhookToken = Webhook;
        });
        await store.UpdateQuietAsync(s => s.Media.CinemaSyncOffsetMs = 300);
        await store.SaveUiStateAsync(ui => ui.Theme = "Light");

        Assert.Equal(Owner, store.Current.Remote.OwnerToken);
        foreach (var file in Directory.EnumerateFiles(_tempDir, "settings.json*"))
        {
            AssertNoPlainToken(file);
        }

        // The export stays redacted (not encrypted, not plain).
        var export = store.ExportJson();
        Assert.DoesNotContain(Bearer, export);
        Assert.DoesNotContain(DpapiSecretProtector.Prefix, export);
    }

    [Fact]
    public async Task Old_corrupt_copies_and_a_new_corrupt_copy_get_no_plain_token()
    {
        var oldCopy = SettingsPath + ".corrupt-20261101-101010";
        await File.WriteAllTextAsync(oldCopy, $$"""{ "remote": { "ownerToken": "{{Owner}}", "guestToken": "{{Guest}}" """);
        await WritePlainSettingsAsync(SettingsPath + ".bak");
        await File.WriteAllTextAsync(SettingsPath, $$"""{ "mcp": { "bearerToken": "{{Bearer}}" }, broken""");

        var store = new AppSettingsStore(NewLog(), SettingsPath);
        var settings = await store.InitializeAsync();

        // Recovered from the backup, with its tokens.
        Assert.NotNull(store.LastLoadWarning);
        Assert.Equal(Owner, settings.Remote.OwnerToken);

        var corruptCopies = Directory.GetFiles(_tempDir, "settings.json.corrupt-*");
        Assert.Equal(2, corruptCopies.Length);
        foreach (var file in corruptCopies.Append(SettingsPath + ".bak"))
        {
            AssertNoPlainToken(file);
        }

        // The old copy keeps its text, only the token values changed.
        Assert.StartsWith("{ \"remote\": { \"ownerToken\": \"dpapi:v1:", File.ReadAllText(oldCopy));
    }

    [Fact]
    public async Task A_token_this_user_cannot_decrypt_is_replaced_with_a_new_one()
    {
        await WritePlainSettingsAsync(SettingsPath);
        var node = JsonNode.Parse(File.ReadAllText(SettingsPath))!;
        node["remote"]!["guestToken"] = "dpapi:v1:AAAA";
        await File.WriteAllTextAsync(SettingsPath, node.ToJsonString());

        var store = new AppSettingsStore(NewLog(), SettingsPath);
        var settings = await store.InitializeAsync();

        Assert.StartsWith("gst_", settings.Remote.GuestToken);
        Assert.Equal(Owner, settings.Remote.OwnerToken);
        var reopened = await new AppSettingsStore(NewLog(), SettingsPath).InitializeAsync();
        Assert.Equal(settings.Remote.GuestToken, reopened.Remote.GuestToken);
    }

    [Fact]
    public async Task Importing_a_saved_settings_file_decrypts_its_tokens()
    {
        await WritePlainSettingsAsync(SettingsPath);
        var first = new AppSettingsStore(NewLog(), SettingsPath);
        await first.InitializeAsync();
        var savedFile = File.ReadAllText(SettingsPath);
        Assert.Contains(DpapiSecretProtector.Prefix, savedFile);

        var other = new AppSettingsStore(NewLog(), Path.Combine(_tempDir, "other", "settings.json"));
        await other.InitializeAsync();
        var keptGuest = other.Current.Remote.GuestToken;
        var node = JsonNode.Parse(savedFile)!;
        node["remote"]!["guestToken"] = "dpapi:v1:AAAA";
        var imported = await other.ImportJsonAsync(node.ToJsonString());

        Assert.Equal(Bearer, imported.Mcp.BearerToken);
        Assert.Equal(Owner, imported.Remote.OwnerToken);
        Assert.Equal(Webhook, imported.Remote.WebhookToken);
        Assert.Equal(keptGuest, imported.Remote.GuestToken);
        AssertNoPlainToken(Path.Combine(_tempDir, "other", "settings.json"));
    }

    // ---- Plugin config.json -------------------------------------------------------------------------------

    private sealed class FakeDevice
    {
        public string Name { get; set; } = string.Empty;

        [PluginSecret]
        public string Credentials { get; set; } = string.Empty;
    }

    private sealed class FakeConfig
    {
        public string Host { get; set; } = string.Empty;

        [PluginSecret]
        public string Token { get; set; } = string.Empty;

        public List<FakeDevice> Devices { get; set; } = [];
    }

    private sealed class ListLogger : IPluginLogger
    {
        public List<string> Lines { get; } = [];

        public void Info(string message) => Lines.Add("info: " + message);

        public void Warning(string message) => Lines.Add("warning: " + message);

        public void Error(string message, Exception? exception = null) => Lines.Add("error: " + message);
    }

    [Fact]
    public async Task Plugin_secrets_are_saved_encrypted_also_in_lists_and_load_as_plain_text()
    {
        var storage = new PluginStorage(_tempDir, _protector, null);
        await storage.SaveConfigAsync(new FakeConfig
        {
            Host = "192.0.2.10",
            Token = Bearer,
            Devices = [new FakeDevice { Name = "Living room", Credentials = Owner }],
        });

        var text = File.ReadAllText(Path.Combine(_tempDir, "config.json"));
        Assert.DoesNotContain(Bearer, text);
        Assert.DoesNotContain(Owner, text);
        Assert.Contains("192.0.2.10", text);
        Assert.Contains("Living room", text);
        Assert.False(File.Exists(Path.Combine(_tempDir, "config.json.tmp")));

        var loaded = await storage.LoadConfigAsync(static () => new FakeConfig());
        Assert.Equal(Bearer, loaded.Token);
        Assert.Equal(Owner, loaded.Devices[0].Credentials);
        Assert.Same(_protector, storage.Secrets);
    }

    [Fact]
    public async Task A_plain_plugin_secret_is_encrypted_on_the_first_load()
    {
        var path = Path.Combine(_tempDir, "config.json");
        await File.WriteAllTextAsync(path, $$"""{ "host": "192.0.2.10", "token": "{{Bearer}}", "devices": [ { "name": "a", "credentials": "{{Owner}}" } ] }""");
        var logger = new ListLogger();

        var loaded = await new PluginStorage(_tempDir, _protector, logger).LoadConfigAsync(static () => new FakeConfig());

        Assert.Equal(Bearer, loaded.Token);
        Assert.Equal(Owner, loaded.Devices[0].Credentials);
        var text = File.ReadAllText(path);
        Assert.DoesNotContain(Bearer, text);
        Assert.DoesNotContain(Owner, text);
        Assert.Contains(logger.Lines, static l => l.StartsWith("info: Encrypted 2 saved key(s)", StringComparison.Ordinal));

        // An encrypted file is not written again on load.
        var before = File.GetLastWriteTimeUtc(path);
        var again = await new PluginStorage(_tempDir, _protector, logger).LoadConfigAsync(static () => new FakeConfig());
        Assert.Equal(Bearer, again.Token);
        Assert.Equal(before, File.GetLastWriteTimeUtc(path));
    }

    [Fact]
    public async Task A_plugin_secret_this_user_cannot_decrypt_loads_empty_with_a_warning()
    {
        await File.WriteAllTextAsync(Path.Combine(_tempDir, "config.json"), """{ "host": "h", "token": "dpapi:v1:AAAA" }""");
        var logger = new ListLogger();

        var loaded = await new PluginStorage(_tempDir, _protector, logger).LoadConfigAsync(static () => new FakeConfig());

        Assert.Equal("h", loaded.Host);
        Assert.Equal(string.Empty, loaded.Token);
        Assert.Contains(logger.Lines, static l => l.StartsWith("warning: 1 saved key(s) could not be decrypted", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_config_that_cannot_be_read_logs_a_warning_without_its_text()
    {
        await File.WriteAllTextAsync(Path.Combine(_tempDir, "config.json"), $$"""{ "token": "{{Bearer}}", """);
        var logger = new ListLogger();

        var loaded = await new PluginStorage(_tempDir, _protector, logger).LoadConfigAsync(static () => new FakeConfig { Host = "default" });

        Assert.Equal("default", loaded.Host);
        var line = Assert.Single(logger.Lines);
        Assert.StartsWith("warning: Could not read config.json (JsonException)", line);
        Assert.DoesNotContain(Bearer, line);
    }

    [Theory]
    [InlineData(typeof(HomeAssistantConfig), nameof(HomeAssistantConfig.AccessToken))]
    [InlineData(typeof(HomeAssistantConfig), nameof(HomeAssistantConfig.WebhookId))]
    [InlineData(typeof(HuePluginConfig), nameof(HuePluginConfig.ApplicationKey))]
    [InlineData(typeof(HuePluginConfig), nameof(HuePluginConfig.ClientKey))]
    [InlineData(typeof(SmartTvConfig), nameof(SmartTvConfig.ClientKey))]
    public void Built_in_plugin_keys_are_marked_as_secrets(Type configType, string property) =>
        Assert.NotNull(configType.GetProperty(property)!.GetCustomAttribute<PluginSecretAttribute>());

    [Fact]
    public async Task The_built_in_plugin_configs_save_no_plain_key()
    {
        var storage = new PluginStorage(_tempDir, _protector, null);
        await storage.SaveConfigAsync(new HuePluginConfig { BridgeIp = "192.0.2.2", ApplicationKey = Bearer, ClientKey = Owner });
        AssertNoPlainToken(Path.Combine(_tempDir, "config.json"));
        var hue = await storage.LoadConfigAsync(static () => new HuePluginConfig());
        Assert.Equal(Bearer, hue.ApplicationKey);
        Assert.Equal(Owner, hue.ClientKey);

        await storage.SaveConfigAsync(new SmartTvConfig { TvIp = "192.0.2.3", ClientKey = Guest });
        AssertNoPlainToken(Path.Combine(_tempDir, "config.json"));
        Assert.Equal(Guest, (await storage.LoadConfigAsync(static () => new SmartTvConfig())).ClientKey);

        await storage.SaveConfigAsync(new HomeAssistantConfig { AccessToken = Webhook, WebhookId = Guest });
        AssertNoPlainToken(Path.Combine(_tempDir, "config.json"));
        var ha = await storage.LoadConfigAsync(static () => new HomeAssistantConfig());
        Assert.Equal(Webhook, ha.AccessToken);
        Assert.Equal(Guest, ha.WebhookId);
    }

    // ---- Helpers ------------------------------------------------------------------------------------------

    private static async Task WritePlainSettingsAsync(string path)
    {
        var json = $$"""
            {
              "mcp": { "bearerToken": "{{Bearer}}" },
              "remote": { "ownerToken": "{{Owner}}", "guestToken": "{{Guest}}", "webhookToken": "{{Webhook}}" }
            }
            """;
        await File.WriteAllTextAsync(path, json);
    }

    private static void AssertNoPlainToken(string path)
    {
        var text = File.ReadAllText(path);
        foreach (var token in new[] { Bearer, Owner, Guest, Webhook })
        {
            Assert.DoesNotContain(token, text);
        }
    }
}
