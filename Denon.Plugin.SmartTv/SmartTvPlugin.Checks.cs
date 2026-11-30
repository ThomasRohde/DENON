using Denon.App.PluginSdk;

namespace Denon.Plugin.SmartTv;

/// <summary>
/// Parameter checks for automation dry runs and the MCP preview: a remote button the TV does not know, an app that is
/// not installed, or a web address that is not one shows before a real run. Nothing is said about apps before the
/// TV's app list was read.
/// </summary>
public sealed partial class SmartTvPlugin : IPluginActionChecker
{
    /// <summary>The LG remote's button names that the webOS pointer socket takes (as the TV's own remote has them).</summary>
    internal static readonly IReadOnlySet<string> RemoteButtons = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "HOME", "BACK", "EXIT", "ENTER", "UP", "DOWN", "LEFT", "RIGHT", "MENU", "QMENU", "INFO", "GUIDE", "LIST",
        "CHANNELUP", "CHANNELDOWN", "VOLUMEUP", "VOLUMEDOWN", "MUTE",
        "PLAY", "PAUSE", "STOP", "REWIND", "FASTFORWARD", "RECORD",
        "RED", "GREEN", "YELLOW", "BLUE",
        "0", "1", "2", "3", "4", "5", "6", "7", "8", "9", "DASH", "ASTERISK",
        "CC", "AD", "SAP", "TELETEXT", "TEXTMODE", "LIVE_ZOOM", "MAGNIFIER_ZOOM", "SCREEN_REMOTE", "3D_MODE",
    };

    public IReadOnlyList<string> CheckActionParameters(string actionId, IReadOnlyDictionary<string, string> parameters) =>
        CheckTvParameters(actionId, parameters, FindsInstalledApp);

    /// <summary>The checks, with the installed-app lookup passed in (null when the TV's app list is not read yet).</summary>
    internal static IReadOnlyList<string> CheckTvParameters(
        string actionId, IReadOnlyDictionary<string, string> parameters, Func<string, bool?> findsInstalledApp)
    {
        static string? Value(IReadOnlyDictionary<string, string> p, string name) =>
            p.TryGetValue(name, out var v) && !string.IsNullOrWhiteSpace(v) ? v.Trim() : null;

        switch (actionId.ToLowerInvariant())
        {
            case "tv.button" when Value(parameters, "button") is { } button && !RemoteButtons.Contains(button):
                return [$"No TV remote button '{button}'. Known: {string.Join(", ", RemoteButtons.Order(StringComparer.Ordinal))}."];

            case "tv.launch_app" when Value(parameters, "appId") is { } app && findsInstalledApp(app) == false:
                return [$"No app '{app}' is installed on the TV."];

            case "tv.open_url" when Value(parameters, "url") is { } url && !LooksLikeWebAddress(url):
                return [$"'{url}' is not a web address (for example https://www.dr.dk)."];

            default:
                return [];
        }
    }

    /// <summary>A web address the TV's browser can open: http(s), or a host name with a dot (https:// is added).</summary>
    internal static bool LooksLikeWebAddress(string url)
    {
        var candidate = url.Contains("://", StringComparison.Ordinal) ? url : "https://" + url;
        return Uri.TryCreate(candidate, UriKind.Absolute, out var uri) &&
               (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) &&
               (uri.Host.Contains('.', StringComparison.Ordinal) || uri.IsLoopback);
    }

    private bool? FindsInstalledApp(string appIdOrName) => _client.FindsInstalledApp(appIdOrName);
}
