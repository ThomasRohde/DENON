namespace Denon.App.PluginSdk;

public interface IPluginLogger
{
    void Info(string message);

    void Warning(string message);

    void Error(string message, Exception? exception = null);
}

public interface IPluginEventLogger
{
    /// <summary>
    /// Emits a structured, habit-ready JSONL telemetry event into this plugin's event stream
    /// (or a shared domain stream such as "tv", "lighting", or "media").
    /// </summary>
    void RecordEvent(
        string eventName,
        IReadOnlyDictionary<string, object?>? data = null,
        string? stream = null,
        string origin = "plugin");

    /// <summary>
    /// Like <see cref="RecordEvent(string, IReadOnlyDictionary{string, object?}?, string?, string)"/>, for an event
    /// written later than it happened (a session that a crash left open, closed at the next start). The event gets
    /// <paramref name="occurredAt"/> as its time.
    /// </summary>
    void RecordEvent(
        string eventName,
        IReadOnlyDictionary<string, object?>? data,
        string? stream,
        string origin,
        DateTimeOffset occurredAt);

    /// <summary>
    /// False while the user has event logging turned off: the host writes no events then, and a plugin should keep no
    /// viewing or listening activity in its own files either.
    /// </summary>
    bool IsEnabled { get; }
}

public interface IPluginStorage
{
    string PluginDataDirectory { get; }

    /// <summary>Encrypts and decrypts keys and tokens that the plugin keeps in its own files.</summary>
    IPluginSecrets Secrets { get; }

    /// <summary>
    /// Reads config.json. Properties marked with <see cref="PluginSecretAttribute"/> come back as plain text; when
    /// one was still saved as plain text, the host saves the config again at once, encrypted.
    /// </summary>
    Task<T> LoadConfigAsync<T>(Func<T> defaultFactory, CancellationToken cancellationToken = default)
        where T : class;

    /// <summary>Writes config.json. Properties marked with <see cref="PluginSecretAttribute"/> are written encrypted.</summary>
    Task SaveConfigAsync<T>(T config, CancellationToken cancellationToken = default)
        where T : class;
}

public interface IPluginReceiverBridge
{
    PluginReceiverSnapshot CurrentSnapshot { get; }
}

/// <summary>
/// A watch session the host logged for the plugin's own device (a <c>session.ended</c> event on the <c>media</c>
/// stream). <paramref name="Seconds"/> is the time that counted, not covered by a more specific parallel session, as in
/// Insights. <paramref name="Details"/> holds the event's text fields, for example <c>channelName</c> and
/// <c>programName</c> for Live TV.
/// </summary>
public sealed record PluginWatchSession(
    DateTimeOffset Start,
    int Seconds,
    string Kind,
    string Title,
    IReadOnlyDictionary<string, string> Details);

/// <summary>What the plugin's own device played, from the host's event log (SDK 2.7).</summary>
public interface IPluginWatchHistory
{
    /// <summary>
    /// The ended watch sessions of this plugin's own device (never another device's) that started in the last
    /// <paramref name="days"/> local days (1–90), oldest first. Empty while the user has event logging off.
    /// </summary>
    IReadOnlyList<PluginWatchSession> GetSessions(int days);
}

public interface IPluginContext
{
    string PluginId { get; }

    IPluginLogger Logger { get; }

    IPluginEventLogger Events { get; }

    /// <summary>What the plugin's own device played (SDK 2.7), for example the TV channels watched most.</summary>
    IPluginWatchHistory WatchHistory { get; }

    IPluginStorage Storage { get; }

    IPluginReceiverBridge Receiver { get; }

    /// <summary>
    /// Receiver command channel. It is null when the plugin manifest does not declare
    /// <see cref="PluginCapabilities.ReceiverControl"/>.
    /// </summary>
    IPluginReceiverControl? ReceiverControl { get; }

    /// <summary>
    /// True while the host app is exiting (user exit, Windows logoff/shutdown, installer upgrade), so
    /// <see cref="IDenonPlugin.StopAsync"/> can tell an app exit from the plugin being stopped or disabled
    /// (for example to end sessions with <c>reason: "app_shutdown"</c>).
    /// </summary>
    bool IsAppShuttingDown { get; }

    /// <summary>
    /// Creates an HttpClient suitable for communicating with external or local LAN hardware bridges.
    /// When <paramref name="allowLocalSelfSignedTls"/> is true, self-signed TLS certificates on RFC1918
    /// private LAN addresses (such as Philips Hue Bridges) are permitted.
    /// </summary>
    HttpClient CreateHttpClient(bool allowLocalSelfSignedTls = false, TimeSpan? timeout = null);

    /// <summary>
    /// Publishes the plugin's live health state and human-readable status message to the Plugins UI.
    /// </summary>
    void ReportStatus(string statusText, PluginHealthState health);

    /// <summary>
    /// Like <see cref="ReportStatus(string, PluginHealthState)"/>, plus structured details the host reads instead of
    /// parsing the status text (for example the TV channel and program: <c>channelName</c>, <c>programName</c>).
    /// Each report replaces the previous details; <c>null</c> clears them. Keys and values are plain strings
    /// (times as ISO 8601 round-trip text).
    /// </summary>
    void ReportStatus(string statusText, PluginHealthState health, IReadOnlyDictionary<string, string>? details);

    /// <summary>
    /// Shows the user a short notification on the PC (the tray balloon), for something they asked to hear about, such
    /// as a TV reminder (SDK 2.8). Nothing shows while the user has notifications off in Settings. Keep it rare.
    /// </summary>
    void Notify(string title, string message);

    /// <summary>
    /// Runs an action of another plugin, as the host does for a Smart Scene step (for example the TV plugin asks the
    /// Cast plugin to wake the TV over HDMI-CEC). Fails, without throwing, when that plugin is missing or disabled,
    /// and for the calling plugin itself. Events the other plugin writes for this change are not "external".
    /// </summary>
    Task<PluginActionResult> RunPluginActionAsync(
        string pluginId,
        string actionId,
        IReadOnlyDictionary<string, string>? parameters = null,
        CancellationToken cancellationToken = default);
}
