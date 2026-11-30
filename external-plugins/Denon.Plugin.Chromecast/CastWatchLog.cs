using Denon.App.PluginSdk;
using Denon.Plugin.Chromecast.Cast;
using Denon.Plugin.Shared.Sessions;

namespace Denon.Plugin.Chromecast;

/// <summary>
/// Cast watch sessions on the <c>media</c> stream, with the shared rules of <see cref="WatchSessionLog"/>
/// (<c>kind: "cast"</c>, <c>castDevice</c>, <c>castDeviceModel</c>, the subtitle as <c>artist</c>). One
/// <c>cast.app_ended</c> summary per app run (app + Cast session). End reasons: "switched", "app_closed",
/// "disconnected", "paused" and the plugin's own (stop, removed, disabled). Some apps (Prime Video) send the title only
/// for a moment: a state of the same app run without a title keeps the open session and its last title.
/// </summary>
internal sealed class CastWatchLog(Action<string, Dictionary<string, object?>> record)
{
    public const int DwellSeconds = WatchSessionLog.DwellSeconds;

    /// <summary>A session that stays paused this long ends (<c>reason: "paused"</c>); playing again starts a new one.</summary>
    public static readonly TimeSpan PauseTimeout = WatchSessionLog.PauseTimeout;

    private static readonly WatchSessionKind Kind = new("cast", "castDevice", "castDeviceModel", "cast.app_ended", KeepSessionWhenTitleGoes: true);

    private readonly WatchSessionLog _log = new(record, Kind);

    /// <summary>The shared log, for the crash checkpoint.</summary>
    internal WatchSessionLog Sessions => _log;

    /// <summary>Call on every device state change.</summary>
    public void Update(CastDeviceConfig device, CastDeviceState state, PluginReceiverSnapshot receiver, DateTimeOffset now) =>
        _log.Update(
            new WatchDevice(device.Id, device.Name, device.Model),
            new WatchState(
                IsPlaying: state.PlayerState is "PLAYING" or "BUFFERING",
                Item: state.HasActiveApp ? ItemOf(state, receiver) : null,
                EndReason: state.Connection == CastConnectionState.Connected ? "app_closed" : "disconnected",
                AppRunKey: state.HasActiveApp ? $"{state.AppId}|{state.SessionId}" : null,
                AppRunName: state.AppName ?? "Unknown app",
                AppRunId: state.AppId,
                ReceiverInput: receiver.InputSource,
                IsConnected: state.Connection == CastConnectionState.Connected),
            now);

    /// <summary>Call every few seconds: confirms the dwell, samples volume and play time.</summary>
    public void Tick(Func<string, PluginReceiverSnapshot> receiverFor, DateTimeOffset now) => _log.Tick(now, receiverFor);

    /// <summary>Closes every open session (plugin stop, device removed or disabled).</summary>
    public void EndAll(DateTimeOffset now, string reason, string? deviceId = null) => _log.EndAll(now, reason, deviceId);

    private static WatchItem ItemOf(CastDeviceState state, PluginReceiverSnapshot receiver)
    {
        var appName = state.AppName ?? "Unknown app";
        var title = string.IsNullOrWhiteSpace(state.Title) ? null : state.Title.Trim();

        // Some apps (Netflix) report only their own name as the media title: that is not a program title.
        if (title is not null && title.Equals(appName, StringComparison.OrdinalIgnoreCase))
        {
            title = null;
        }

        var item = new WatchItem($"{state.AppId}|{state.SessionId}", appName, state.AppId)
        {
            Title = title,
            ReceiverInput = receiver.IsPoweredOn ? receiver.InputSource : null,
            ReceiverSoundMode = receiver.IsPoweredOn ? receiver.SoundMode : null,
        };
        if (!string.IsNullOrWhiteSpace(state.Subtitle))
        {
            item.Details.Add(new("artist", state.Subtitle.Trim()));
        }

        return item;
    }
}
