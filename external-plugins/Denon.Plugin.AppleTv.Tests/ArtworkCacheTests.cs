using Denon.Plugin.AppleTv.Protocol.Mrp;
using Xunit;

namespace Denon.Plugin.AppleTv.Tests;

/// <summary>The artwork cache shared by the Apple TV and HomePod plugins (#79), and the now-playing image.</summary>
public sealed class ArtworkCacheTests : IDisposable
{
    private static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3];
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "denon-atv-artwork-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    [Fact]
    public async Task Artwork_is_saved_whole_and_found_again()
    {
        var cache = new MrpArtworkCache(_directory, filesKept: 30);
        Assert.Null(cache.Find("app|item"));

        var path = await cache.SaveAsync("app|item", new MrpArtwork(Jpeg, ".jpg"), CancellationToken.None);

        Assert.NotNull(path);
        Assert.Equal(Jpeg, File.ReadAllBytes(path));
        Assert.Equal(path, cache.Find("app|item"));
        Assert.Equal([path], Directory.GetFiles(_directory)); // no temporary file is left behind
    }

    [Fact]
    public async Task Artwork_over_the_size_limit_is_not_saved()
    {
        var cache = new MrpArtworkCache(_directory, filesKept: 30, maxFileBytes: 16);

        Assert.Null(await cache.SaveAsync("big", new MrpArtwork([.. Jpeg, .. new byte[16]], ".jpg"), CancellationToken.None));
        Assert.Null(cache.Find("big"));
        Assert.NotNull(await cache.SaveAsync("small", new MrpArtwork(Jpeg, ".jpg"), CancellationToken.None));
    }

    [Fact]
    public async Task Only_the_newest_files_are_kept()
    {
        var cache = new MrpArtworkCache(_directory, filesKept: 2);
        var first = await cache.SaveAsync("one", new MrpArtwork(Jpeg, ".jpg"), CancellationToken.None);
        File.SetLastWriteTimeUtc(first!, DateTime.UtcNow.AddMinutes(-10));
        await cache.SaveAsync("two", new MrpArtwork(Jpeg, ".jpg"), CancellationToken.None);
        await cache.SaveAsync("three", new MrpArtwork(Png, ".png"), CancellationToken.None);

        Assert.Null(cache.Find("one"));
        Assert.NotNull(cache.Find("two"));
        Assert.EndsWith(".png", cache.Find("three"));
    }

    [Fact]
    public async Task Reading_checks_the_limit_and_the_image_type()
    {
        Directory.CreateDirectory(_directory);
        var jpeg = Write("a.jpg", Jpeg);
        var png = Write("b.png", Png);
        var text = Write("c.jpg", "not an image"u8.ToArray());

        Assert.Equal("image/jpeg", (await MrpArtworkCache.ReadAsync(jpeg, 1024, CancellationToken.None))?.MediaType);
        Assert.Equal("image/png", (await MrpArtworkCache.ReadAsync(png, 1024, CancellationToken.None))?.MediaType);
        Assert.Null(await MrpArtworkCache.ReadAsync(jpeg, Jpeg.Length - 1, CancellationToken.None)); // too large
        Assert.Null(await MrpArtworkCache.ReadAsync(text, 1024, CancellationToken.None));
        Assert.Null(await MrpArtworkCache.ReadAsync(Path.Combine(_directory, "gone.jpg"), 1024, CancellationToken.None));
        Assert.Null(await MrpArtworkCache.ReadAsync(null, 1024, CancellationToken.None));
    }

    [Fact]
    public async Task A_damaged_image_gives_no_card_picture()
    {
        Directory.CreateDirectory(_directory);
        var damaged = Write("d.jpg", Jpeg); // a JPEG header with no image data

        Assert.Null(await MrpArtworkCache.LoadImageAsync(damaged, 192));
    }

    [Fact]
    public async Task Now_playing_returns_the_saved_artwork_unless_include_image_is_false()
    {
        var cache = new MrpArtworkCache(_directory, filesKept: 30);
        var state = Playing();
        var path = await cache.SaveAsync(state.NowPlaying.ArtworkKey!, new MrpArtwork(Jpeg, ".jpg"), CancellationToken.None);
        state = state with { Artwork = new AppleTvArtwork(state.NowPlaying.ArtworkKey!, path!) };
        var config = new AppleTvDeviceConfig { Id = "tv", Name = "Stue", Host = "192.168.50.2" };

        var withImage = await AppleTvPlugin.NowPlayingAsync(config, state, null, CancellationToken.None);
        var without = await AppleTvPlugin.NowPlayingAsync(config, state, new Dictionary<string, string> { ["includeImage"] = "false" }, CancellationToken.None);

        Assert.Equal(Convert.ToBase64String(Jpeg), withImage.ImageBase64);
        Assert.Equal("image/jpeg", withImage.ImageMimeType);
        Assert.Contains("Straffen", withImage.Message);
        Assert.Null(without.ImageBase64);
        Assert.Equal(withImage.DataJson, without.DataJson);
    }

    [Fact]
    public async Task Now_playing_sends_no_image_for_an_older_program()
    {
        var state = Playing() with { Artwork = new AppleTvArtwork("other|key", Write("old.jpg", Jpeg)) };

        var result = await AppleTvPlugin.NowPlayingAsync(new AppleTvDeviceConfig { Id = "tv", Name = "Stue" }, state, null, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Null(result.ImageBase64);
    }

    private static AppleTvDeviceState Playing() => new AppleTvDeviceState("tv")
    {
        Link = AppleTvLink.Connected,
        Power = Protocol.Companion.AttentionState.Awake,
        NowPlaying = NowPlayingSnapshot.Empty with
        {
            AppBundleId = "dk.dr.tv",
            Title = "Straffen",
            ContentIdentifier = "item-1",
            ArtworkAvailable = true,
            State = MrpPlaybackState.Playing,
        },
    };

    private string Write(string name, byte[] bytes)
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }
}
