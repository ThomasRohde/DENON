using Denon.Plugin.Shared.Sessions;

namespace Denon.Plugin.HomePod;

/// <summary>
/// HomePod listening sessions on the <c>media</c> stream, with the shared rules of <see cref="WatchSessionLog"/>
/// (<c>kind: "homepod"</c>, <c>source: "HomePod"</c>, <c>homepodDevice</c>, <c>homepodModel</c>, artist, album, and
/// <c>homepodSpeakers</c> for a stereo pair). One session per item per speaker (a song, an episode, a radio stream).
/// End reasons: "switched", "stopped", "paused", "disconnected", "plugin_stopped", "app_shutdown",
/// "speaker_disabled". No app-run summary and no receiver data: the host counts HomePod time in full, as listening in
/// its own room.
/// </summary>
internal sealed class HomePodListenLog(Action<string, Dictionary<string, object?>> record)
{
    public const int DwellSeconds = WatchSessionLog.DwellSeconds;

    public static readonly TimeSpan PauseTimeout = WatchSessionLog.PauseTimeout;

    private static readonly WatchSessionKind Kind = new("homepod", "homepodDevice", "homepodModel", AppEndedEvent: null);

    private readonly WatchSessionLog _log = new(record, Kind);

    /// <summary>The shared log, for the crash checkpoint.</summary>
    internal WatchSessionLog Sessions => _log;

    /// <summary>Call on every state change of a speaker.</summary>
    public void Update(HomePodSpeakerConfig speaker, HomePodState state, DateTimeOffset now) =>
        _log.Update(
            DeviceOf(speaker),
            new WatchState(
                IsPlaying: state.IsPlaying,
                Item: state.HasMedia ? ItemOf(state) : null,
                EndReason: state.Link == HomePodLink.Connected ? "stopped" : "disconnected",
                IsConnected: state.Link == HomePodLink.Connected),
            now);

    /// <summary>Call every few seconds: counts play time, confirms the dwell, ends long pauses.</summary>
    public void Tick(DateTimeOffset now) => _log.Tick(now);

    /// <summary>Ends the open session of one speaker (removed, disabled).</summary>
    public void EndSpeaker(string speakerId, DateTimeOffset now, string reason) => _log.EndAll(now, reason, speakerId);

    /// <summary>Ends every open session (plugin stop, app exit).</summary>
    public void EndAll(DateTimeOffset now, string reason) => _log.EndAll(now, reason);

    private static WatchDevice DeviceOf(HomePodSpeakerConfig speaker)
    {
        var members = string.Join(", ", speaker.Members);
        return new WatchDevice(
            speaker.Id,
            speaker.Name,
            speaker.ModelName,
            members.Contains(',', StringComparison.Ordinal) ? [new("homepodSpeakers", members)] : null);
    }

    private static WatchItem ItemOf(HomePodState state)
    {
        var np = state.NowPlaying;
        var item = new WatchItem(np.AppBundleId!, state.AppName ?? "HomePod", np.AppBundleId, source: "HomePod")
        {
            Title = Clean(np.Title),
        };
        if (Clean(np.Artist) is { } artist)
        {
            item.Details.Add(new("artist", artist));
        }

        if (Clean(np.Album) is { } album)
        {
            item.Details.Add(new("album", album));
        }

        return item;
    }

    private static string? Clean(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();
}
