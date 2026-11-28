using System.Net;
using System.Net.Sockets;
using System.Text;
using Denon.Plugin.AppleTv.Discovery;
using Denon.Plugin.AppleTv.Protocol.Mrp;
using Denon.Plugin.Shared.Discovery;
using Xunit;

namespace Denon.Plugin.HomePod.Tests;

/// <summary>
/// "Add by IP" (#79): a unicast DNS-SD query to the typed address (and the saved speakers). A fake responder on
/// loopback answers. Made-up ids.
/// </summary>
public sealed class HomePodAddByIpTests
{
    private const string PairId = "PAIR-GROUP-ID";

    private static AppleDevice Pod(string name, string ip, string deviceId, params (string Key, string Value)[] txt)
    {
        var records = txt.ToDictionary(t => t.Key, t => t.Value);
        records["model"] = "AudioAccessory5,1";
        var airplay = new DnsSdService(AppleServiceTypes.AirPlay, $"{name}.{AppleServiceTypes.AirPlay}", null, 7000, records, IPAddress.Parse(ip));
        return new AppleDevice(name, IPAddress.Parse(ip), "AudioAccessory5,1", "HomePod mini", AppleDeviceKind.HomePod, "27.2", deviceId, [airplay]);
    }

    [Fact]
    public async Task The_homepod_that_answers_the_unicast_query_is_added()
    {
        var instance = "Køkken." + AppleServiceTypes.AirPlay;
        var answer = Answer(
            (AppleServiceTypes.AirPlay, 12, Name(instance)),
            (instance, 33, [0, 0, 0, 0, 0x1B, 0x58, .. Name("Kokken.local")]),
            (instance, 16, Txt("model=AudioAccessory5,1", "deviceid=AA:00:00:00:00:07", "osvers=27.2")));

        var devices = await QueryFakeResponderAsync(answer);
        var speakers = HomePodGroups.Build(devices);
        var speaker = HomePodPlugin.PickAddedSpeaker(speakers, devices, IPAddress.Loopback);

        Assert.Equal("Køkken", speaker.Name);
        Assert.Equal("127.0.0.1", speaker.Host);
        Assert.Equal(7000, speaker.AirPlayPort);
        var merge = HomePodGroups.Merge([], speakers, DateTimeOffset.UtcNow);
        Assert.Equal(1, merge.Added);
        Assert.Equal("AA:00:00:00:00:07", Assert.Single(merge.Speakers).Id);
    }

    [Fact]
    public void The_second_homepod_of_a_pair_added_by_ip_joins_the_first()
    {
        // The first HomePod was added by IP alone. The second one's query also asks the saved speaker, so both answer.
        var saved = HomePodGroups.Merge([], HomePodGroups.Build([Pod("HomePod Left", "192.168.1.8", "L", ("gid", PairId), ("igl", "1"))]), DateTimeOffset.UtcNow).Speakers;
        List<AppleDevice> devices =
        [
            Pod("HomePod Right", "192.168.1.9", "R", ("gid", PairId), ("igl", "0"), ("pgid", PairId)),
            Pod("HomePod Left", "192.168.1.8", "L", ("gid", PairId), ("igl", "1")),
        ];

        var found = HomePodGroups.Build(devices);
        var speaker = HomePodPlugin.PickAddedSpeaker(found, devices, IPAddress.Parse("192.168.1.9"));
        var merge = HomePodGroups.Merge(saved, found, DateTimeOffset.UtcNow);

        Assert.Equal("HomePod Left + Right", speaker.Name);
        var pair = Assert.Single(merge.Speakers);
        Assert.Equal("L", pair.Id);
        Assert.Equal(["L", "R"], pair.MemberIds.Order());
        Assert.Equal(0, merge.Added);
    }

    [Fact]
    public void Adding_other_homepods_by_ip_never_splits_a_saved_pair()
    {
        // The saved pair's leader answers the Add by IP query alone: its other HomePod was not asked.
        var saved = HomePodGroups.Merge([], HomePodGroups.Build(
        [
            Pod("HomePod Left", "192.168.1.8", "L", ("gid", PairId), ("igl", "1")),
            Pod("HomePod Right", "192.168.1.9", "R", ("gid", PairId), ("igl", "0"), ("pgid", PairId)),
        ]), DateTimeOffset.UtcNow).Speakers;
        var leaderAlone = HomePodGroups.Build([Pod("HomePod Left", "192.168.1.8", "L", ("gid", PairId), ("igl", "1"))]);

        for (var i = 0; i < HomePodGroups.MaxPartialPasses + 2; i++)
        {
            saved = HomePodGroups.Merge(saved, leaderAlone, DateTimeOffset.UtcNow, targeted: true).Speakers;
        }

        var pair = Assert.Single(saved);
        Assert.Equal(["L", "R"], pair.MemberIds.Order());
        Assert.Equal(0, pair.PartialPasses);
    }

    [Fact]
    public void Pick_explains_why_nothing_was_added()
    {
        var address = IPAddress.Parse("192.168.1.30");
        Assert.Contains("Nothing answered", Assert.Throws<InvalidOperationException>(() => HomePodPlugin.PickAddedSpeaker([], [], address)).Message);

        var tv = new AppleDevice("Stue", address, "AppleTV11,1", "Apple TV 4K", AppleDeviceKind.AppleTv, null, "TV",
            [new DnsSdService(AppleServiceTypes.AirPlay, "Stue." + AppleServiceTypes.AirPlay, null, 7000, new Dictionary<string, string>(), address)]);
        Assert.Contains("not a HomePod", Assert.Throws<InvalidOperationException>(() => HomePodPlugin.PickAddedSpeaker(HomePodGroups.Build([tv]), [tv], address)).Message);
    }

    [Fact]
    public async Task Now_playing_returns_the_saved_artwork_of_what_plays_unless_include_image_is_false()
    {
        var directory = Path.Combine(Path.GetTempPath(), "denon-homepod-artwork-" + Guid.NewGuid().ToString("N"));
        try
        {
            var state = new HomePodState("K")
            {
                Link = HomePodLink.Connected,
                NowPlaying = NowPlayingSnapshot.Empty with { AppBundleId = "com.apple.Music", Title = "Song", ContentIdentifier = "c1", State = MrpPlaybackState.Playing },
            };
            byte[] png = [0x89, 0x50, 0x4E, 0x47, 1, 2];
            var path = await new MrpArtworkCache(directory, 40).SaveAsync(state.NowPlaying.ArtworkKey!, new MrpArtwork(png, ".png"), CancellationToken.None);
            state = state with { ArtworkKey = state.NowPlaying.ArtworkKey, ArtworkPath = path };
            var speaker = new HomePodSpeakerConfig { Id = "K", Name = "Køkken", Host = "192.168.1.7" };

            var withImage = await HomePodPlugin.NowPlayingAsync(speaker, state, null, CancellationToken.None);
            var without = await HomePodPlugin.NowPlayingAsync(speaker, state, new Dictionary<string, string> { ["includeImage"] = "False" }, CancellationToken.None);
            var paused = await HomePodPlugin.NowPlayingAsync(speaker, state with { Link = HomePodLink.Disconnected }, null, CancellationToken.None);

            Assert.Equal(Convert.ToBase64String(png), withImage.ImageBase64);
            Assert.Equal("image/png", withImage.ImageMimeType);
            Assert.Null(without.ImageBase64);
            Assert.Null(paused.ImageBase64); // no link, no media: no artwork
            Assert.Null((state with { ArtworkKey = "old|key" }).CurrentArtworkPath);
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    private static async Task<IReadOnlyList<AppleDevice>> QueryFakeResponderAsync(byte[] answer)
    {
        using var responder = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)responder.Client.LocalEndPoint!).Port;
        using var stop = new CancellationTokenSource();
        var serve = Task.Run(async () =>
        {
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    var request = await responder.ReceiveAsync(stop.Token);
                    await responder.SendAsync(answer, request.RemoteEndPoint, stop.Token);
                }
            }
            catch (OperationCanceledException)
            {
            }
        });

        var found = await AppleDeviceDiscovery.QueryHostsAsync([IPAddress.Loopback], TimeSpan.FromSeconds(1), CancellationToken.None, static _ => true, port);
        await stop.CancelAsync();
        await serve;
        return found;
    }

    private static byte[] Answer(params (string Name, int Type, byte[] Data)[] records)
    {
        var packet = new List<byte> { 0, 0, 0x84, 0, 0, 0, 0, (byte)records.Length, 0, 0, 0, 0 };
        foreach (var (name, type, data) in records)
        {
            packet.AddRange(Name(name));
            packet.AddRange([0, (byte)type, 0, 1, 0, 0, 0, 120, (byte)(data.Length >> 8), (byte)data.Length]);
            packet.AddRange(data);
        }

        return [.. packet];
    }

    private static byte[] Name(string name)
    {
        var bytes = new List<byte>();
        foreach (var label in name.Split('.'))
        {
            var b = Encoding.UTF8.GetBytes(label);
            bytes.Add((byte)b.Length);
            bytes.AddRange(b);
        }

        bytes.Add(0);
        return [.. bytes];
    }

    private static byte[] Txt(params string[] entries)
    {
        var bytes = new List<byte>();
        foreach (var entry in entries)
        {
            var b = Encoding.UTF8.GetBytes(entry);
            bytes.Add((byte)b.Length);
            bytes.AddRange(b);
        }

        return [.. bytes];
    }
}
