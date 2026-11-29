using Denon.Plugin.AppleTv.Protocol;
using Denon.Plugin.AppleTv.Protocol.Mrp;
using Xunit;

namespace Denon.Plugin.AppleTv.Tests;

/// <summary>MRP volume as pyatv sends and reads it (SetVolumeMessage, VolumeDidChangeMessage, GetVolumeResultMessage).</summary>
public sealed class MrpVolumeTests
{
    private static ProtoReader Message(int type, int extension, ProtoWriter inner) =>
        new(new ProtoWriter().Uint(1, (ulong)type).Message(extension, inner).ToArray());

    [Fact]
    public void Set_volume_sends_a_float_from_0_to_1_and_the_output_device()
    {
        var message = new ProtoReader(MrpMessages.SetVolume("CLUSTER-1", 35));
        Assert.Equal((ulong)MrpType.SetVolume, message.Uint(1));
        Assert.Null(message.String(2)); // no identifier: the device answers with a volume change
        var inner = message.Message(MrpExtension.SetVolume)!;
        Assert.Equal(0.35f, inner.Float(1)!.Value, 3);
        Assert.Equal("CLUSTER-1", inner.String(2));

        Assert.Equal(1f, new ProtoReader(MrpMessages.SetVolume("x", 130)).Message(MrpExtension.SetVolume)!.Float(1)); // clamped
    }

    [Fact]
    public void The_own_device_is_the_cluster_else_the_device_uid()
    {
        Assert.Equal("CL", MrpVolume.OwnDeviceUid(new ProtoReader(new ProtoWriter().String(19, "DEV").String(35, "CL").ToArray())));
        Assert.Equal("DEV", MrpVolume.OwnDeviceUid(new ProtoReader(new ProtoWriter().String(19, "DEV").ToArray())));
        Assert.Null(MrpVolume.OwnDeviceUid(null));
    }

    [Fact]
    public void A_volume_change_counts_only_for_this_device()
    {
        var own = Message(MrpType.VolumeDidChange, MrpExtension.VolumeDidChange, new ProtoWriter().Float(1, 0.42f).String(3, "CL"));
        var other = Message(MrpType.VolumeDidChange, MrpExtension.VolumeDidChange, new ProtoWriter().Float(1, 0.9f).String(3, "AIRPLAY-SPEAKER"));
        var unnamed = Message(MrpType.VolumeDidChange, MrpExtension.VolumeDidChange, new ProtoWriter().Float(1, 0.1f));

        Assert.True(MrpVolume.TryReadChange(own, "CL", out var volume));
        Assert.Equal(42, volume);
        Assert.False(MrpVolume.TryReadChange(other, "CL", out _));
        Assert.True(MrpVolume.TryReadChange(unnamed, "CL", out volume));
        Assert.Equal(10, volume);
        Assert.False(MrpVolume.TryReadChange(Message(MrpType.SetState, MrpExtension.SetState, new ProtoWriter()), "CL", out _));
    }

    [Fact]
    public void A_get_volume_reply_reads_as_0_to_100()
    {
        var reply = Message(MrpType.GetVolumeResult, MrpExtension.GetVolumeResult, new ProtoWriter().Float(1, 0.255f));
        Assert.Equal(25.5, MrpVolume.ReadResult(reply)!.Value, 1);
        Assert.Null(MrpVolume.ReadResult(Message(MrpType.GetVolumeResult, MrpExtension.GetVolumeResult, new ProtoWriter())));
    }
}
