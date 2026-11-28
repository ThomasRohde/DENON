using System.Net;
using System.Text;
using Denon.Plugin.AppleTv.Discovery;
using Denon.Plugin.Shared.Discovery;
using Xunit;

namespace Denon.Plugin.HomePod.Tests;

/// <summary>
/// A stereo pair's leader moves to the other HomePod: the HomePods announce it with their AirPlay <c>igl</c> TXT key,
/// and the plugin runs discovery at once (HomePodGroups.LeaderMoved), which picks the new leader.
/// </summary>
public sealed class HomePodLeaderTests
{
    private const string PairGid = "AC6297B5-12FE-5C0D-AE2A-D17B43B34162+0+6A1DA44F-771E-4360-8BDD-15A8023B3B1A";
    private static readonly DateTimeOffset Now = new(2026, 11, 28, 20, 0, 0, TimeSpan.Zero);

    private static HomePodSpeakerConfig Pair(string leaderId = "L") => new()
    {
        Id = leaderId,
        Name = "HomePod Left + Right",
        Host = leaderId == "L" ? "192.168.1.8" : "192.168.1.9",
        Members = ["HomePod Left", "HomePod Right"],
        MemberIds = ["L", "R"],
    };

    private static HomePodSpeakerConfig Single(string id, string name) => new() { Id = id, Name = name, Host = "192.168.1.7", Members = [name], MemberIds = [id] };

    private static Dictionary<string, string> Txt(string deviceId, string? igl)
    {
        var txt = new Dictionary<string, string> { ["deviceid"] = deviceId, ["gid"] = PairGid, ["model"] = "AudioAccessory5,1" };
        if (igl is not null)
        {
            txt["igl"] = igl;
        }

        return txt;
    }

    [Theory]
    [InlineData("R", "1", true)]  // the other HomePod says it leads now
    [InlineData("L", "0", true)]  // the saved leader says it no longer leads
    [InlineData("L", "1", false)] // the saved leader still leads
    [InlineData("R", "0", false)] // the member is still a member
    [InlineData("R", null, false)] // no igl: says nothing
    public void A_pair_announcement_says_whether_the_leader_moved(string deviceId, string? igl, bool moved)
    {
        Assert.Equal(moved, HomePodGroups.LeaderMoved([Pair()], Txt(deviceId, igl), "192.168.1.9"));
    }

    [Fact]
    public void After_discovery_took_the_new_leader_the_same_announcement_says_nothing()
    {
        Assert.False(HomePodGroups.LeaderMoved([Pair("R")], Txt("R", "1"), "192.168.1.9"));
        Assert.False(HomePodGroups.LeaderMoved([Pair("R")], Txt("L", "0"), "192.168.1.8"));
    }

    [Fact]
    public void A_single_homepod_or_an_unknown_one_says_nothing()
    {
        // A single HomePod leads its own (multi-room) group; igl changes there are no pair's leader.
        Assert.False(HomePodGroups.LeaderMoved([Single("K", "Køkken")], Txt("K", "0"), "192.168.1.7"));
        Assert.False(HomePodGroups.LeaderMoved([Pair()], Txt("X", "1"), "192.168.1.20"));
    }

    [Fact]
    public void Without_a_device_id_the_homepod_is_found_by_its_address()
    {
        var pair = Pair();
        pair.MemberIds = ["L", "192.168.1.9"]; // a member saved by address (no deviceid in its TXT)
        var txt = new Dictionary<string, string> { ["igl"] = "1" };

        Assert.True(HomePodGroups.LeaderMoved([pair], txt, "192.168.1.9"));
    }

    [Fact]
    public void An_announcement_packet_leads_to_the_new_leader()
    {
        // The right HomePod's announcement of its new TXT record, as it goes out on the mDNS group.
        const string instance = "HomePod Right._airplay._tcp.local";
        var packet = Announcement(instance, "deviceid=R", $"gid={PairGid}", "igl=1", "model=AudioAccessory5,1");
        var update = Assert.Single(DnsSdListener.ReadTxtUpdates(packet, IPAddress.Parse("192.168.1.9"), [AppleServiceTypes.AirPlay]));
        Assert.Equal(AppleServiceTypes.AirPlay, update.Type);
        Assert.Equal(instance, update.Instance);

        var saved = Pair();
        Assert.True(HomePodGroups.LeaderMoved([saved], update.Txt, update.Sender.ToString()));

        // The discovery pass it starts: both HomePods answer with the new roles.
        var left = Pod("HomePod Left", "192.168.1.8", "L", ("gid", PairGid), ("igl", "0"), ("pgid", PairGid));
        var right = Pod("HomePod Right", "192.168.1.9", "R", ("gid", PairGid), ("igl", "1"));
        var found = HomePodGroups.Build([left, right]);
        var merge = HomePodGroups.Merge([saved], found, Now);

        var speaker = Assert.Single(merge.Speakers);
        Assert.Equal("R", speaker.Id);
        Assert.Equal("192.168.1.9", speaker.Host);
        Assert.Equal("L", Assert.Single(merge.Restart).OldId);
        Assert.False(HomePodGroups.LeaderMoved(merge.Speakers, update.Txt, update.Sender.ToString()));
    }

    [Fact]
    public void Only_txt_records_of_the_wanted_type_are_reported()
    {
        var packet = Announcement("Stue._googlecast._tcp.local", "id=abc");

        Assert.Empty(DnsSdListener.ReadTxtUpdates(packet, IPAddress.Parse("192.168.1.30"), [AppleServiceTypes.AirPlay]));
    }

    private static AppleDevice Pod(string name, string ip, string deviceId, params (string Key, string Value)[] txt)
    {
        var records = txt.ToDictionary(t => t.Key, t => t.Value);
        records["model"] = "AudioAccessory5,1";
        var airplay = new DnsSdService(AppleServiceTypes.AirPlay, $"{name}.{AppleServiceTypes.AirPlay}", null, 7000, records, IPAddress.Parse(ip));
        return new AppleDevice(name, IPAddress.Parse(ip), "AudioAccessory5,1", "HomePod mini", AppleDeviceKind.HomePod, "27.2.1", deviceId, [airplay]);
    }

    /// <summary>An unsolicited mDNS response (flags 0x8400) with one TXT answer.</summary>
    private static byte[] Announcement(string instance, params string[] entries)
    {
        var bytes = new List<byte> { 0, 0, 0x84, 0, 0, 0, 0, 1, 0, 0, 0, 0 };
        foreach (var label in instance.Split('.'))
        {
            var b = Encoding.UTF8.GetBytes(label);
            bytes.Add((byte)b.Length);
            bytes.AddRange(b);
        }

        bytes.Add(0);
        var data = new List<byte>();
        foreach (var entry in entries)
        {
            var b = Encoding.UTF8.GetBytes(entry);
            data.Add((byte)b.Length);
            data.AddRange(b);
        }

        bytes.AddRange([0, 16, 0x80, 1, 0, 0, 0x11, 0x94, (byte)(data.Count >> 8), (byte)data.Count]); // TXT, cache-flush IN, TTL 4500
        bytes.AddRange(data);
        return [.. bytes];
    }
}
