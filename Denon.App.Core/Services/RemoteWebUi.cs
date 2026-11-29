using System.Collections.Concurrent;
using System.Reflection;

namespace Denon.App.Core.Services;

/// <summary>
/// The phone remote's files: the page (one file, its style and script inline, so it paints at once), the web app
/// manifest and the home-screen icons. They are embedded in Core (<c>Remote\Web</c>). The manifest and the icons hold
/// no pairing code, so they are served without one; the page asks for the code itself.
/// </summary>
public static class RemoteWebUi
{
    private const string ResourcePrefix = "Denon.App.Core.Remote.Web.";

    private static readonly Dictionary<string, (string File, string ContentType)> AssetMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["/manifest.webmanifest"] = ("manifest.webmanifest", "application/manifest+json; charset=utf-8"),
        ["/icons/icon-180.png"] = ("icon-180.png", "image/png"),
        ["/icons/icon-192.png"] = ("icon-192.png", "image/png"),
        ["/icons/icon-512.png"] = ("icon-512.png", "image/png"),
        // iOS asks for these at the root when a page names no icon (and for a bookmark).
        ["/apple-touch-icon.png"] = ("icon-180.png", "image/png"),
        ["/apple-touch-icon-precomposed.png"] = ("icon-180.png", "image/png"),
    };

    private static readonly ConcurrentDictionary<string, byte[]> Cache = new(StringComparer.Ordinal);

    /// <summary>The phone remote page.</summary>
    public static string PageHtml { get; } = System.Text.Encoding.UTF8.GetString(Read("index.html"));

    /// <summary>The address paths the phone remote answers: the page, its files and <c>/api/*</c>.</summary>
    public static IReadOnlyCollection<string> AssetPaths => AssetMap.Keys;

    public static bool IsPagePath(string path) =>
        path == "/" || path.Equals("/index.html", StringComparison.OrdinalIgnoreCase);

    public static bool IsRemotePath(string path) =>
        IsPagePath(path) || path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase) || AssetMap.ContainsKey(path);

    /// <summary>A file of the page (manifest, icon) by its address path; false for any other path.</summary>
    public static bool TryGetAsset(string path, out string contentType, out byte[] bytes)
    {
        if (AssetMap.TryGetValue(path, out var asset))
        {
            contentType = asset.ContentType;
            bytes = Read(asset.File);
            return true;
        }

        contentType = string.Empty;
        bytes = [];
        return false;
    }

    private static byte[] Read(string file) => Cache.GetOrAdd(file, static f =>
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(ResourcePrefix + f)
            ?? throw new InvalidOperationException($"The phone remote file '{f}' is not embedded.");
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    });
}
