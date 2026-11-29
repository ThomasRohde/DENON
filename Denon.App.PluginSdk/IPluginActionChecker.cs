namespace Denon.App.PluginSdk;

/// <summary>
/// Optional (SDK 2.6): a plugin that can tell whether an action's parameter values make sense before the action runs,
/// for example a room or device name it does not know. Automation dry runs, the automation editor and the MCP
/// automation preview show what it says, so a misspelt name shows before a real run fails. The host itself already
/// reports parameter names the action does not declare and required ones that are missing.
/// </summary>
public interface IPluginActionChecker
{
    /// <summary>
    /// Problems with <paramref name="parameters"/> for <paramref name="actionId"/>, in plain words ("No Hue room
    /// 'Kitchn'."); empty when they look right or when the plugin cannot tell yet (no device list read so far).
    /// Must be quick, must not do network calls and must not change anything. Called on any thread.
    /// </summary>
    IReadOnlyList<string> CheckActionParameters(string actionId, IReadOnlyDictionary<string, string> parameters);
}
