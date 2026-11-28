namespace Denon.App.PluginSdk;

/// <summary>
/// Encrypts a plugin's keys and tokens for storage on disk. The host uses Windows DPAPI for the current Windows user:
/// only this user on this PC can read the text back. A protected value is plain text that starts with
/// <c>dpapi:v1:</c>, so it fits in any JSON string.
/// </summary>
/// <remarks>
/// Most plugins do not call this directly: mark the property with <see cref="PluginSecretAttribute"/> and
/// <see cref="IPluginStorage.LoadConfigAsync{T}"/> and <see cref="IPluginStorage.SaveConfigAsync{T}"/> do it.
/// </remarks>
public interface IPluginSecrets
{
    /// <summary>Encrypts <paramref name="plainText"/>. An empty text stays empty; a protected text is returned as it is.</summary>
    string Protect(string plainText);

    /// <summary>
    /// Decrypts a value from <see cref="Protect"/>. A text without the <c>dpapi:v1:</c> prefix is returned as it is (a
    /// key saved before encryption). A value that this Windows user cannot decrypt (copied from another PC or user)
    /// gives an empty string, so the plugin pairs again.
    /// </summary>
    string Unprotect(string storedText);

    /// <summary>True when <paramref name="text"/> is a protected value (it starts with <c>dpapi:v1:</c>).</summary>
    bool IsProtected(string? text);
}

/// <summary>
/// Marks a <see cref="string"/> property of a plugin config as a secret (a token, a pairing key, a private key).
/// <see cref="IPluginStorage.SaveConfigAsync{T}"/> writes it encrypted with <see cref="IPluginSecrets"/>, and
/// <see cref="IPluginStorage.LoadConfigAsync{T}"/> gives it back as plain text. It works in nested objects and in
/// lists of objects. A plain value in an older config.json is encrypted the first time it is loaded.
/// </summary>
[AttributeUsage(AttributeTargets.Property, Inherited = true, AllowMultiple = false)]
public sealed class PluginSecretAttribute : Attribute;
