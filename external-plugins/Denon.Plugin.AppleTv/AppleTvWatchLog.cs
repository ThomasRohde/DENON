using Denon.App.PluginSdk;
using Denon.Plugin.AppleTv.Protocol.Companion;
using Denon.Plugin.Shared.Sessions;

namespace Denon.Plugin.AppleTv;

/// <summary>
/// Apple TV watch sessions on the <c>media</c> stream, with the shared rules of <see cref="WatchSessionLog"/>
/// (<c>kind: "appletv"</c>, <c>appleTvDevice</c>, <c>appleTvModel</c>, subtitle, season and episode). One
/// <c>appletv.app_ended</c> summary per app run. An item of the same app without a title keeps the open session.
/// End reasons: "switched", "app_closed", "standby" (Apple TV sleeps), "disconnected", "paused", "plugin_stopped",
/// "app_shutdown", "device_disabled".
/// </summary>
internal sealed class AppleTvWatchLog
{
    public const int DwellSeconds = WatchSessionLog.DwellSeconds;

    public static readonly TimeSpan PauseTimeout = WatchSessionLog.PauseTimeout;

    /// <summary>
    /// Grace window after an app closes while the Apple TV is still awake: pressing the remote's power button
    /// stops playback ~30 s before tvOS reports <see cref="AttentionState.Asleep"/>, so deferring emission
    /// briefly lets those sessions finalize with <c>"standby"</c> instead of <c>"app_closed"</c>.
    /// </summary>
    public static readonly TimeSpan StandbyGracePeriod = TimeSpan.FromSeconds(35);

    private readonly WatchSessionLog _log;

    /// <summary>The shared log, for the crash checkpoint.</summary>
    internal WatchSessionLog Sessions => _log;

    public AppleTvWatchLog(Action<string, Dictionary<string, object?>> record, TimeSpan? standbyGracePeriod = null) =>
        _log = new WatchSessionLog(
            record,
            new WatchSessionKind(
                "appletv",
                "appleTvDevice",
                "appleTvModel",
                "appletv.app_ended",
                standbyGracePeriod ?? StandbyGracePeriod,
                KeepSessionWhenTitleGoes: true));

    /// <summary>Call on every device state change.</summary>
    public void Update(AppleTvDeviceConfig device, AppleTvDeviceState state, PluginReceiverSnapshot receiver, DateTimeOffset now) =>
        _log.Update(
            new WatchDevice(device.Id, device.Name, device.Model),
            new WatchState(
                IsPlaying: state.IsPlaying,
                Item: state.HasMedia ? ItemOf(state, receiver) : null,
                EndReason: EndReason(state),
                AppRunKey: state.HasMedia ? state.NowPlaying.AppBundleId : null,
                AppRunName: AppNameOf(state),
                AppRunId: state.NowPlaying.AppBundleId,
                ReceiverInput: receiver.IsPoweredOn ? receiver.InputSource : null,
                IsConnected: state.Link == AppleTvLink.Connected,
                IsAsleep: state.Power is AttentionState.Asleep),
            now);

    /// <summary>Call every few seconds: confirms the dwell, flushes expired standby grace windows, samples volume and play time.</summary>
    public void Tick(Func<PluginReceiverSnapshot> receiver, DateTimeOffset now) => _log.Tick(now, _ => receiver());

    /// <summary>Closes every open and deferred session (app shutdown, plugin stop, device removed or disabled).</summary>
    public void EndAll(DateTimeOffset now, string reason, string? deviceId = null) => _log.EndAll(now, reason, deviceId);

    /// <summary>"standby" when the Apple TV sleeps, "disconnected" when the link is down, else "app_closed".</summary>
    internal static string EndReason(AppleTvDeviceState state) =>
        state.Link != AppleTvLink.Connected ? "disconnected"
        : state.Power is AttentionState.Asleep ? "standby"
        : "app_closed";

    private static string AppNameOf(AppleTvDeviceState state) =>
        state.AppName ?? state.NowPlaying.AppName ?? state.NowPlaying.AppBundleId ?? "Unknown app";

    private static WatchItem ItemOf(AppleTvDeviceState state, PluginReceiverSnapshot receiver)
    {
        var np = state.NowPlaying;
        var appName = AppNameOf(state);
        var title = string.IsNullOrWhiteSpace(np.Title) ? null : np.Title.Trim();
        if (title is not null && title.Equals(appName, StringComparison.OrdinalIgnoreCase))
        {
            title = null; // an app name is not a program title
        }

        var subtitle = !string.IsNullOrWhiteSpace(np.SeriesName) && !string.Equals(np.SeriesName, title, StringComparison.OrdinalIgnoreCase)
            ? np.SeriesName
            : np.Artist ?? np.Subtitle;

        var appKey = np.AppBundleId ?? appName;
        var item = new WatchItem(appKey, appName, appKey)
        {
            Title = title,
            ReceiverInput = receiver.IsPoweredOn ? receiver.InputSource : null,
            ReceiverSoundMode = receiver.IsPoweredOn ? receiver.SoundMode : null,
        };
        if (!string.IsNullOrWhiteSpace(subtitle))
        {
            item.Details.Add(new("subtitle", subtitle.Trim()));
        }

        if (np.Season is not null)
        {
            item.Details.Add(new("season", np.Season));
            item.Details.Add(new("episode", np.Episode));
        }

        return item;
    }
}
