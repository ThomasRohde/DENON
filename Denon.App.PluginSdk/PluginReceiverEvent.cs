namespace Denon.App.PluginSdk;

public enum PluginReceiverEventType
{
    PowerChanged = 0,
    InputChanged = 1,
    PlaybackChanged = 2,
    SoundModeChanged = 3,
    SceneActivated = 4,
    VolumeChanged = 5,

    /// <summary>The receiver was muted or unmuted (sent at once, not held back like <see cref="VolumeChanged"/>).</summary>
    MuteChanged = 6,

    /// <summary>
    /// The main zone turned on or off (SDK 2.9), see <see cref="PluginReceiverSnapshot.IsMainZoneOn"/>: sent whenever
    /// <c>IsMainZoneOn</c> changes. A power on or off that also switches the main zone gives a <see cref="PowerChanged"/>
    /// too; Zone 2 going on or off alone gives only <see cref="PowerChanged"/>, and the main zone going on or off while
    /// Zone 2 keeps the receiver on gives only this event.
    /// </summary>
    MainZoneChanged = 7,
}

public sealed record PluginReceiverSnapshot(
    bool IsConnected,
    bool IsPoweredOn,
    int Volume,
    bool IsMuted,
    string InputSource,
    string SoundMode,
    string PlayState,
    string NowPlayingTitle,
    string ModelName)
{
    /// <summary>
    /// The main zone is on (SDK 2.9). <see cref="IsPoweredOn"/> is the receiver as a whole: Zone 2 alone keeps it true
    /// while the main zone (the TV and HDMI sources) is off.
    /// </summary>
    public bool IsMainZoneOn { get; init; }

    public static PluginReceiverSnapshot Empty { get; } = new(
        IsConnected: false,
        IsPoweredOn: false,
        Volume: 0,
        IsMuted: false,
        InputSource: string.Empty,
        SoundMode: string.Empty,
        PlayState: "Stopped",
        NowPlayingTitle: string.Empty,
        ModelName: string.Empty);
}

public sealed record PluginReceiverEvent(
    PluginReceiverEventType EventType,
    PluginReceiverSnapshot Snapshot,
    string? SceneId = null,
    string? SceneName = null,
    DateTimeOffset Timestamp = default)
{
    public DateTimeOffset OccurredAt => Timestamp == default ? DateTimeOffset.Now : Timestamp;
}
