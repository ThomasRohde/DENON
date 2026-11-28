using System.Security.Cryptography;
using System.Text;
using System.Windows.Media.Imaging;

namespace Denon.Plugin.AppleTv.Protocol.Mrp;

/// <summary>
/// The artwork files of one plugin (Apple TV or HomePod): one JPEG or PNG per program, named by a hash of the
/// program key, at most <see cref="MaxFileBytes"/> each, and only the newest <c>filesKept</c> files stay. The
/// dashboard cards, the host's now-playing hero and the <c>now-playing</c> action read these files.
/// </summary>
internal sealed class MrpArtworkCache(string directory, int filesKept, int maxFileBytes = MrpArtworkCache.MaxFileBytes)
{
    /// <summary>The largest artwork file that is saved or read (4 MB).</summary>
    public const int MaxFileBytes = 4 * 1024 * 1024;

    private static readonly string[] Extensions = [".jpg", ".png"];

    /// <summary>A file name from the program key (the key can hold any character).</summary>
    public static string FileNameOf(string key) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..24];

    /// <summary>The saved artwork file of the program <paramref name="key"/>, or null.</summary>
    public string? Find(string key)
    {
        var name = FileNameOf(key);
        return Extensions.Select(ext => Path.Combine(directory, name + ext)).FirstOrDefault(File.Exists);
    }

    /// <summary>
    /// Saves the artwork of the program <paramref name="key"/> and returns the file's path, or null when it is
    /// larger than the limit. It is written to a temporary file and then moved into place, so a reader never sees
    /// half a file. Older files beyond the kept count are deleted.
    /// </summary>
    public async Task<string?> SaveAsync(string key, MrpArtwork artwork, CancellationToken ct)
    {
        if (artwork.Data.Length > maxFileBytes)
        {
            return null;
        }

        Directory.CreateDirectory(directory);
        var name = FileNameOf(key);
        var path = Path.Combine(directory, name + artwork.Extension);
        var temp = Path.Combine(directory, $"{name}.{Guid.NewGuid():N}.tmp");
        try
        {
            await File.WriteAllBytesAsync(temp, artwork.Data, ct);
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            File.Delete(temp); // no-op after the move
        }

        Prune();
        return path;
    }

    /// <summary>Keeps the newest files only.</summary>
    public void Prune()
    {
        try
        {
            foreach (var old in new DirectoryInfo(directory).EnumerateFiles()
                         .OrderByDescending(f => f.LastWriteTimeUtc).Skip(filesKept))
            {
                old.Delete();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// The bytes and media type of a saved artwork file, or null when the file is gone, larger than
    /// <paramref name="maxBytes"/>, or not a JPEG or PNG.
    /// </summary>
    public static async Task<(byte[] Bytes, string MediaType)?> ReadAsync(string? path, int maxBytes, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(path))
        {
            return null;
        }

        try
        {
            await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 16 * 1024, useAsync: true);
            if (file.Length is 0 || file.Length > maxBytes)
            {
                return null;
            }

            var bytes = new byte[file.Length];
            await file.ReadExactlyAsync(bytes, ct);
            return MrpArtwork.ExtensionOf(bytes) switch
            {
                ".jpg" => (bytes, "image/jpeg"),
                ".png" => (bytes, "image/png"),
                _ => null,
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null; // pruned or replaced while it was read
        }
    }

    /// <summary>
    /// A frozen image of a saved artwork file for a dashboard card (safe to make off the UI thread), or null.
    /// The file is read into memory first, so it is never locked and pruning can still delete it.
    /// </summary>
    public static async Task<BitmapSource?> LoadImageAsync(string? path, int decodePixelWidth, CancellationToken ct = default)
    {
        if (await ReadAsync(path, MaxFileBytes, ct) is not { } art)
        {
            return null;
        }

        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.StreamSource = new MemoryStream(art.Bytes);
            image.DecodePixelWidth = decodePixelWidth;
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception ex) when (ex is NotSupportedException or FileFormatException or InvalidOperationException or ArgumentException)
        {
            return null; // damaged image data
        }
    }
}
