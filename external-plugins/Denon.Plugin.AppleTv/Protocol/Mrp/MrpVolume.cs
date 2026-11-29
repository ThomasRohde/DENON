namespace Denon.Plugin.AppleTv.Protocol.Mrp;

/// <summary>
/// MRP volume (pyatv: mrp/protobuf VolumeDidChangeMessage, SetVolumeMessage, GetVolumeMessage and MrpAudio). On the
/// wire a volume is a float from 0.0 to 1.0; here it is 0–100, as the speaker's own app shows it. A device names its
/// own output device by the cluster id of its DEVICE_INFO (a stereo pair), else its device UID.
/// </summary>
internal static class MrpVolume
{
    /// <summary>The device's own output device id: DeviceInfoMessage clusterID (35), else deviceUID (19).</summary>
    public static string? OwnDeviceUid(ProtoReader? deviceInfo) =>
        deviceInfo is null ? null : NonEmpty(deviceInfo.String(35)) ?? NonEmpty(deviceInfo.String(19));

    /// <summary>
    /// A VOLUME_DID_CHANGE_MESSAGE for <paramref name="ownUid"/> (or with no device named): its volume, 0–100. Changes
    /// of other output devices (an AirPlay speaker the HomePod sends to) are not this speaker's volume.
    /// </summary>
    public static bool TryReadChange(ProtoReader message, string? ownUid, out double volume)
    {
        volume = 0;
        if (message.Uint(1) != MrpType.VolumeDidChange || message.Message(MrpExtension.VolumeDidChange) is not { } inner ||
            inner.Float(1) is not { } level)
        {
            return false;
        }

        var device = NonEmpty(inner.String(3));
        if (ownUid is not null && device is not null && !string.Equals(device, ownUid, StringComparison.Ordinal))
        {
            return false;
        }

        volume = ToPercent(level);
        return true;
    }

    /// <summary>The volume in a GET_VOLUME_RESULT reply, 0–100; null when it has none.</summary>
    public static double? ReadResult(ProtoReader reply) =>
        reply.Message(MrpExtension.GetVolumeResult)?.Float(1) is { } level ? ToPercent(level) : null;

    /// <summary>0–100 to the wire's 0.0–1.0, clamped.</summary>
    public static float ToWire(double percent) => (float)(Math.Clamp(percent, 0, 100) / 100.0);

    private static double ToPercent(float level) => Math.Round(Math.Clamp(level, 0f, 1f) * 100.0, 1);

    private static string? NonEmpty(string? text) => string.IsNullOrWhiteSpace(text) ? null : text;
}
