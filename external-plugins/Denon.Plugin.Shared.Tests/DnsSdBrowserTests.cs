using System.IO;
using System.Net;
using System.Text;
using Denon.Plugin.Shared.Discovery;
using Xunit;

namespace Denon.Plugin.Shared.Tests;

/// <summary>The shared DNS-SD parser (#78), used by the Apple TV, HomePod and Chromecast plugins.</summary>
public sealed class DnsSdBrowserTests
{
    private const string Cast = "_googlecast._tcp.local";
    private const string Companion = "_companion-link._tcp.local";
    private static readonly IPAddress Sender = IPAddress.Parse("192.168.50.40");

    [Fact]
    public void Ptr_srv_txt_and_a_records_make_one_service()
    {
        var packet = new Packet()
            .Answer(Packet.Name(Cast), 12, Packet.Name("Stue." + Cast))
            .Answer(Packet.Name("Stue." + Cast), 33, Packet.Srv(8009, "stue.local"))
            .Answer(Packet.Name("Stue." + Cast), 16, Packet.Txt("id=abc", "fn=Living Room", "flag", ""))
            .Answer(Packet.Name("stue.local"), 1, [192, 168, 50, 41])
            .Build();

        var service = Assert.Single(Parse(packet, [Cast]));

        Assert.Equal(Cast, service.Type);
        Assert.Equal("Stue", service.InstanceLabel);
        Assert.Equal("stue.local", service.Target);
        Assert.Equal(8009, service.Port);
        Assert.Equal(IPAddress.Parse("192.168.50.41"), service.Address);
        Assert.Equal("abc", service.Txt["id"]);
        Assert.Equal("Living Room", service.Txt["fn"]);
        Assert.Equal(string.Empty, service.Txt["flag"]);
    }

    [Fact]
    public void Without_an_a_record_the_sender_is_the_address()
    {
        var packet = new Packet().Answer(Packet.Name(Companion), 12, Packet.Name("Den." + Companion)).Build();

        Assert.Equal(Sender, Assert.Single(Parse(packet, [Companion])).Address);
    }

    [Fact]
    public void Only_wanted_types_count_and_an_srv_alone_of_a_wanted_type_is_kept()
    {
        var packet = new Packet()
            .Answer(Packet.Name("_other._tcp.local"), 12, Packet.Name("X._other._tcp.local"))
            .Answer(Packet.Name("Kitchen." + Cast), 33, Packet.Srv(8009, "k.local"))
            .Answer(Packet.Name("Y._other._tcp.local"), 33, Packet.Srv(80, "y.local"))
            .Build();

        var service = Assert.Single(Parse(packet, [Cast]));
        Assert.Equal("Kitchen." + Cast, service.Instance);
        Assert.Equal(Cast, service.Type);
    }

    [Fact]
    public void An_address_off_the_lan_is_left_out_unless_the_plugin_counts_it()
    {
        var packet = new Packet()
            .Answer(Packet.Name(Cast), 12, Packet.Name("A." + Cast))
            .Answer(Packet.Name("A." + Cast), 33, Packet.Srv(8009, "a.local"))
            .Answer(Packet.Name("a.local"), 1, [169, 254, 3, 4])
            .Build();

        Assert.Empty(Parse(packet, [Cast]));

        var records = new DnsSdBrowser.RecordSet([Cast], static a => a.GetAddressBytes()[0] == 169);
        DnsSdBrowser.ParsePacket(packet, Sender, records);
        Assert.Equal(IPAddress.Parse("169.254.3.4"), Assert.Single(records.Build()).Address);
    }

    [Theory]
    [InlineData(0x40)]
    [InlineData(0x80)]
    public void A_reserved_label_ends_the_packet_and_keeps_what_was_read(byte label)
    {
        var packet = new Packet()
            .Answer(Packet.Name(Cast), 12, Packet.Name("A." + Cast))
            .Answer([label, (byte)'x', 0], 16, Packet.Txt("id=other"))
            .Build();
        var records = new DnsSdBrowser.RecordSet([Cast]);

        DnsSdBrowser.ParsePacket(packet, Sender, records);

        Assert.True(records.Instances.ContainsKey("A." + Cast));
        Assert.Empty(records.Texts);
        var pos = 0;
        Assert.Throws<InvalidDataException>(() => DnsSdBrowser.ReadName([label, 0], ref pos));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    [InlineData(13)]
    [InlineData(30)]
    [InlineData(45)]
    public void A_cut_packet_does_not_throw(int length)
    {
        var packet = new Packet()
            .Answer(Packet.Name(Cast), 12, Packet.Name("A." + Cast))
            .Answer(Packet.Name("A." + Cast), 33, Packet.Srv(8009, "a.local"))
            .Build();

        var records = new DnsSdBrowser.RecordSet([Cast]);
        DnsSdBrowser.ParsePacket(packet[..Math.Min(length, packet.Length)], Sender, records);
        _ = records.Build();
    }

    [Fact]
    public void A_compressed_name_is_read_through_the_pointer()
    {
        // "a.local" at 0, then "b" + pointer to "local" (offset 2).
        byte[] data = [1, (byte)'a', 5, (byte)'l', (byte)'o', (byte)'c', (byte)'a', (byte)'l', 0, 1, (byte)'b', 0xC0, 2];
        var pos = 9;

        Assert.Equal("b.local", DnsSdBrowser.ReadName(data, ref pos));
        Assert.Equal(data.Length, pos);
    }

    [Fact]
    public void The_query_asks_ptr_for_each_type()
    {
        var query = DnsSdBrowser.BuildPtrQuery([Cast, Companion]);

        Assert.Equal(2, query[5]);
        var pos = 12;
        Assert.Equal(Cast, DnsSdBrowser.ReadName(query, ref pos));
        Assert.Equal(new byte[] { 0, 12, 0, 1 }, query[pos..(pos + 4)]);
        pos += 4;
        Assert.Equal(Companion, DnsSdBrowser.ReadName(query, ref pos));
        Assert.Equal(query.Length, pos + 4);
    }

    [Theory]
    [InlineData("10.0.0.1", true)]
    [InlineData("172.16.5.5", true)]
    [InlineData("172.32.0.1", false)]
    [InlineData("192.168.1.1", true)]
    [InlineData("8.8.8.8", false)]
    [InlineData("169.254.1.1", false)]
    [InlineData("::1", false)]
    public void The_default_lan_test_is_rfc_1918(string address, bool lan) =>
        Assert.Equal(lan, DnsSdBrowser.IsPrivateLanAddress(IPAddress.Parse(address)));

    private static IReadOnlyList<DnsSdService> Parse(byte[] packet, IReadOnlyList<string> types)
    {
        var records = new DnsSdBrowser.RecordSet(types);
        DnsSdBrowser.ParsePacket(packet, Sender, records);
        return records.Build();
    }

    [Fact]
    public async Task A_unicast_host_query_reads_the_answer_of_that_host()
    {
        var answer = new Packet()
            .Answer(Packet.Name(Cast), 12, Packet.Name("Stue." + Cast))
            .Answer(Packet.Name("Stue." + Cast), 33, Packet.Srv(8009, "stue.local"))
            .Answer(Packet.Name("Stue." + Cast), 16, Packet.Txt("fn=Living Room"))
            .Build();
        using var responder = new System.Net.Sockets.UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)responder.Client.LocalEndPoint!).Port;
        var serve = Task.Run(async () =>
        {
            var request = await responder.ReceiveAsync();
            await responder.SendAsync(answer, request.RemoteEndPoint);
            return request.Buffer;
        });

        var services = await DnsSdBrowser.QueryHostsAsync([IPAddress.Loopback], [Cast], TimeSpan.FromSeconds(1), CancellationToken.None, static _ => true, port);

        Assert.Equal(DnsSdBrowser.BuildPtrQuery([Cast]), await serve);
        var service = Assert.Single(services);
        Assert.Equal(IPAddress.Loopback, service.Address);
        Assert.Equal("Living Room", service.Txt["fn"]);
    }

    [Fact]
    public async Task A_host_query_without_an_ipv4_host_sends_nothing()
    {
        Assert.Empty(await DnsSdBrowser.QueryHostsAsync([IPAddress.IPv6Loopback], [Cast], TimeSpan.FromSeconds(5), CancellationToken.None));
    }

    /// <summary>Builds a DNS answer packet (no compression), for the parser tests.</summary>
    private sealed class Packet
    {
        private readonly List<byte[]> _answers = [];

        public Packet Answer(byte[] name, int type, byte[] data)
        {
            var record = new List<byte>(name) { (byte)(type >> 8), (byte)type, 0, 1, 0, 0, 0, 120, (byte)(data.Length >> 8), (byte)data.Length };
            record.AddRange(data);
            _answers.Add([.. record]);
            return this;
        }

        public byte[] Build()
        {
            var packet = new List<byte> { 0, 0, 0x84, 0, 0, 0, 0, (byte)_answers.Count, 0, 0, 0, 0 };
            foreach (var answer in _answers)
            {
                packet.AddRange(answer);
            }

            return [.. packet];
        }

        public static byte[] Name(string name)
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

        public static byte[] Srv(int port, string target) =>
            [0, 0, 0, 0, (byte)(port >> 8), (byte)port, .. Name(target)];

        public static byte[] Txt(params string[] entries)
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
}
