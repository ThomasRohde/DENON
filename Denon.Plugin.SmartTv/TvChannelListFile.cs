using System.IO;
using System.Text.Json;

namespace Denon.Plugin.SmartTv;

/// <summary>
/// The TV's channel list as it was last sent (<c>tv-channels.json</c> in the plugin data folder), so the Guide and
/// series reminders work while the TV is off, also after a restart. The TV's own list replaces it when it connects.
/// </summary>
public static class TvChannelListFile
{
    public const string FileName = "tv-channels.json";

    public static IReadOnlyList<LgTvChannel> Load(string pluginDataDirectory, Action<string> warn)
    {
        var path = Path.Combine(pluginDataDirectory, FileName);
        try
        {
            return File.Exists(path)
                ? JsonSerializer.Deserialize<List<LgTvChannel>>(File.ReadAllBytes(path))?.Where(c => !string.IsNullOrWhiteSpace(c.Name)).ToList() ?? []
                : [];
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            warn($"TV channels: {FileName} could not be read ({ex.Message}); the list comes again when the TV is on.");
            return [];
        }
    }

    public static void Save(string pluginDataDirectory, IReadOnlyList<LgTvChannel> channels, Action<string> warn)
    {
        var path = Path.Combine(pluginDataDirectory, FileName);
        try
        {
            Directory.CreateDirectory(pluginDataDirectory);
            File.WriteAllBytes(path + ".part", JsonSerializer.SerializeToUtf8Bytes(channels));
            File.Move(path + ".part", path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            warn($"TV channels: {FileName} could not be saved ({ex.Message}).");
        }
    }
}
