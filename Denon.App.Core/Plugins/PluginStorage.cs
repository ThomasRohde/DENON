using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Denon.App.Core.Infrastructure;
using Denon.App.PluginSdk;

namespace Denon.App.Core.Plugins;

/// <summary>
/// A plugin's config.json in its data folder. String properties marked with <see cref="PluginSecretAttribute"/> are
/// written encrypted (<see cref="ISecretProtector"/>) and read back as plain text.
/// </summary>
internal sealed class PluginStorage : IPluginStorage
{
    private const string ConfigFileName = "config.json";

    private readonly SemaphoreSlim _ioGate = new(1, 1);
    private readonly ISecretProtector _protector;
    private readonly IPluginLogger? _logger;
    private readonly JsonSerializerOptions _saveOptions;

    public PluginStorage(string pluginDataDirectory, DpapiSecretProtector protector, IPluginLogger? logger)
        : this(pluginDataDirectory, protector, protector, logger)
    {
    }

    internal PluginStorage(string pluginDataDirectory, ISecretProtector protector, IPluginSecrets secrets, IPluginLogger? logger)
    {
        PluginDataDirectory = pluginDataDirectory;
        _protector = protector;
        Secrets = secrets;
        _logger = logger;
        _saveOptions = CreateOptions(protector, report: null);
    }

    public string PluginDataDirectory { get; }

    public IPluginSecrets Secrets { get; }

    private string ConfigPath => Path.Combine(PluginDataDirectory, ConfigFileName);

    public async Task<T> LoadConfigAsync<T>(Func<T> defaultFactory, CancellationToken cancellationToken = default)
        where T : class
    {
        await _ioGate.WaitAsync(cancellationToken);
        try
        {
            Directory.CreateDirectory(PluginDataDirectory);
            if (!File.Exists(ConfigPath))
            {
                return defaultFactory();
            }

            var json = await File.ReadAllTextAsync(ConfigPath, cancellationToken);
            var report = new SecretReadReport();
            var config = JsonSerializer.Deserialize<T>(json, CreateOptions(_protector, report));
            if (config is null)
            {
                return defaultFactory();
            }

            if (report.Unreadable > 0)
            {
                _logger?.Warning($"{report.Unreadable} saved key(s) could not be decrypted (saved by another Windows user or PC). Pair again.");
            }

            if (report.Plain > 0)
            {
                // Saved before keys were encrypted: write it again at once, so the plain key leaves the disk.
                // A failed write keeps the loaded config (the next save tries again).
                try
                {
                    await WriteLockedAsync(config, cancellationToken);
                    _logger?.Info($"Encrypted {report.Plain} saved key(s) in {ConfigFileName}.");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger?.Warning($"Could not save {ConfigFileName} with encrypted keys yet: {ex.Message}");
                }
            }

            return config;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Only the exception type: a JSON error message can quote the file (and so a key).
            _logger?.Warning($"Could not read {ConfigFileName} ({ex.GetType().Name}). The plugin starts with its default settings; the file is not changed until the plugin saves.");
            return defaultFactory();
        }
        finally
        {
            _ioGate.Release();
        }
    }

    public async Task SaveConfigAsync<T>(T config, CancellationToken cancellationToken = default)
        where T : class
    {
        await _ioGate.WaitAsync(cancellationToken);
        try
        {
            await WriteLockedAsync(config, cancellationToken);
        }
        finally
        {
            _ioGate.Release();
        }
    }

    private async Task WriteLockedAsync<T>(T config, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(PluginDataDirectory);
        var tempPath = ConfigPath + ".tmp";
        var json = JsonSerializer.Serialize(config, _saveOptions);
        await File.WriteAllTextAsync(tempPath, json, cancellationToken);
        File.Move(tempPath, ConfigPath, overwrite: true);
    }

    /// <summary>
    /// JSON options that encrypt secret properties when writing and decrypt them when reading. With a
    /// <paramref name="report"/>, reading counts plain and unreadable values.
    /// </summary>
    internal static JsonSerializerOptions CreateOptions(ISecretProtector protector, SecretReadReport? report)
    {
        var resolver = new DefaultJsonTypeInfoResolver();
        resolver.Modifiers.Add(info =>
        {
            if (info.Kind != JsonTypeInfoKind.Object)
            {
                return;
            }

            foreach (var property in info.Properties)
            {
                if (property.PropertyType != typeof(string) ||
                    property.AttributeProvider?.IsDefined(typeof(PluginSecretAttribute), inherit: true) != true)
                {
                    continue;
                }

                if (property.Get is { } get)
                {
                    property.Get = owner => get(owner) is string plain ? protector.Protect(plain) : null;
                }

                if (property.Set is { } set)
                {
                    property.Set = (owner, value) => set(owner, value is string stored ? Read(stored) : value);
                }
            }
        });

        return new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNameCaseInsensitive = true,
            TypeInfoResolver = resolver,
        };

        string Read(string stored)
        {
            if (stored.Length == 0)
            {
                return stored;
            }

            if (!protector.IsProtected(stored))
            {
                report?.CountPlain();
                return stored;
            }

            if (protector.TryUnprotect(stored, out var plain))
            {
                return plain;
            }

            report?.CountUnreadable();
            return string.Empty;
        }
    }

    internal sealed class SecretReadReport
    {
        public int Plain { get; private set; }

        public int Unreadable { get; private set; }

        public void CountPlain() => Plain++;

        public void CountUnreadable() => Unreadable++;
    }
}
