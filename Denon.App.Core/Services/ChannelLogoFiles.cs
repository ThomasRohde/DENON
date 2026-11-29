using Denon.App.Core.Infrastructure;
using Denon.App.Core.Insights;

namespace Denon.App.Core.Services;

/// <summary>
/// The Smart TV plugin's cached channel logos (<c>channel-logos</c> in its data folder), for pages that show them
/// (Insights, the phone remote). A logo is asked for by its plain file name only ("dr1-dk.png"), never by a path.
/// </summary>
public static class ChannelLogoFiles
{
    public static string DefaultFolder => Path.Combine(AppDataPaths.GetPluginDataDirectory("smart-tv"), "channel-logos");

    /// <summary>The logo file in <paramref name="folder"/> that <paramref name="name"/> names, or null for any other name.</summary>
    public static string? PathOf(string folder, string? name)
    {
        var file = InsightsReport.LogoName(name);
        if (file is null)
        {
            return null;
        }

        var path = Path.Combine(folder, file);
        return File.Exists(path) ? path : null;
    }

    public static string ContentType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" => "image/jpeg",
        ".webp" => "image/webp",
        _ => "image/png",
    };
}
