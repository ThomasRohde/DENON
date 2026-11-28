using System.Net;
using System.Net.Sockets;
using Denon.Plugin.AppleTv.Discovery;
using Denon.Plugin.Shared.Discovery;
using Xunit;

namespace Denon.Plugin.AppleTv.Tests;

/// <summary>"Add by IP" (#79): a unicast DNS-SD query to one address. A fake responder on loopback answers.</summary>
public sealed class AddByIpTests
{
    private const string TvId = "AA:BB:CC:DD:EE:01";

    [Fact]
    public async Task The_apple_tv_that_answers_the_unicast_query_is_added()
    {
        var answer = new DiscoveryTests.DnsPacketBuilder()
            .Ptr(AppleServiceTypes.Companion, "Stue." + AppleServiceTypes.Companion)
            .Srv("Stue." + AppleServiceTypes.Companion, "Stue.local", 49153)
            .Txt("Stue." + AppleServiceTypes.Companion, "rpMd=AppleTV11,1")
            .Ptr(AppleServiceTypes.AirPlay, "Stue." + AppleServiceTypes.AirPlay)
            .Srv("Stue." + AppleServiceTypes.AirPlay, "Stue.local", 7000)
            .Txt("Stue." + AppleServiceTypes.AirPlay, "model=AppleTV11,1", $"deviceid={TvId}", "osvers=26.1")
            .Build();

        var (found, query) = await QueryFakeResponderAsync(answer);

        Assert.Equal(AppleServiceTypes.All.Count, (query[4] << 8) | query[5]); // the normal PTR query, sent unicast
        var tv = AppleTvPlugin.PickAddedAppleTv(found, IPAddress.Loopback);
        var devices = new List<AppleTvDeviceConfig>();
        Assert.Equal(1, AppleTvPlugin.MergeDiscovered(devices, [tv], [], []));
        var config = Assert.Single(devices);
        Assert.Equal(TvId, config.Id);
        Assert.Equal("Stue", config.Name);
        Assert.Equal("127.0.0.1", config.Host);
        Assert.Equal(49153, config.CompanionPort);
        Assert.False(config.IsPaired); // it still needs the PIN
    }

    [Fact]
    public void A_typed_address_must_be_on_the_private_lan()
    {
        Assert.Equal(IPAddress.Parse("192.168.1.20"), AppleDeviceDiscovery.ParseLanAddress(" 192.168.1.20 "));
        Assert.Throws<ArgumentException>(() => AppleDeviceDiscovery.ParseLanAddress("8.8.8.8"));
        Assert.Throws<ArgumentException>(() => AppleDeviceDiscovery.ParseLanAddress("apple-tv.local"));
        Assert.Throws<ArgumentException>(() => AppleDeviceDiscovery.ParseLanAddress("127.0.0.1"));
    }

    [Fact]
    public void Pick_explains_why_nothing_was_added()
    {
        var address = IPAddress.Parse("192.168.50.2");
        Assert.Contains("Nothing answered", Assert.Throws<InvalidOperationException>(() => AppleTvPlugin.PickAddedAppleTv([], address)).Message);

        var pod = new AppleDevice("Køkken", address, "AudioAccessory5,1", "HomePod mini", AppleDeviceKind.HomePod, null, "id",
            [new DnsSdService(AppleServiceTypes.AirPlay, "Køkken." + AppleServiceTypes.AirPlay, null, 7000, new Dictionary<string, string>(), address)]);
        Assert.Contains("not an Apple TV", Assert.Throws<InvalidOperationException>(() => AppleTvPlugin.PickAddedAppleTv([pod], address)).Message);

        var noId = new AppleDevice("Stue", address, "AppleTV11,1", "Apple TV 4K", AppleDeviceKind.AppleTv, null, null,
            [new DnsSdService(AppleServiceTypes.Companion, "Stue." + AppleServiceTypes.Companion, null, 49153, new Dictionary<string, string>(), address)]);
        Assert.Contains("device id", Assert.Throws<InvalidOperationException>(() => AppleTvPlugin.PickAddedAppleTv([noId], address)).Message);
    }

    /// <summary>Runs the unicast query against a fake responder on loopback; returns what was found and the query sent.</summary>
    internal static async Task<(IReadOnlyList<AppleDevice> Found, byte[] Query)> QueryFakeResponderAsync(byte[] answer)
    {
        using var responder = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)responder.Client.LocalEndPoint!).Port;
        using var stop = new CancellationTokenSource();
        byte[]? query = null;
        var serve = Task.Run(async () =>
        {
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    var request = await responder.ReceiveAsync(stop.Token);
                    query ??= request.Buffer;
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
        return (found, query ?? throw new InvalidOperationException("The responder got no query."));
    }
}
