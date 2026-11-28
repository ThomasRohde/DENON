using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Denon.App.PluginSdk;

namespace Denon.App.Core.Infrastructure;

/// <summary>
/// Encrypts tokens and keys for the files under <c>%LocalAppData%\DenonDesktop</c>. A protected value is the text
/// <c>dpapi:v1:</c> plus Base64, so it stays a plain JSON string.
/// </summary>
public interface ISecretProtector
{
    /// <summary>Encrypts <paramref name="plainText"/>. Empty stays empty; a protected value is returned as it is.</summary>
    string Protect(string plainText);

    /// <summary>
    /// Gives the plain text of <paramref name="storedText"/>. A value without the prefix is plain text already and is
    /// returned as it is. False when the value is protected but cannot be decrypted (another Windows user or PC, or
    /// a damaged value); <paramref name="plainText"/> is then empty.
    /// </summary>
    bool TryUnprotect(string storedText, out string plainText);

    /// <summary>True when <paramref name="text"/> starts with the protected-value prefix.</summary>
    bool IsProtected(string? text);
}

/// <summary>
/// Windows DPAPI (<see cref="ProtectedData"/>, <see cref="DataProtectionScope.CurrentUser"/>): only the same Windows
/// user on the same PC can decrypt. It also serves the plugins as <see cref="IPluginSecrets"/>.
/// </summary>
public sealed class DpapiSecretProtector : ISecretProtector, IPluginSecrets
{
    /// <summary>The prefix of a protected value. The version lets a later format sit next to this one.</summary>
    public const string Prefix = "dpapi:v1:";

    // Ties the encrypted bytes to this app: another program of the same user that calls DPAPI without it fails.
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Denon Desktop secret v1");

    public static DpapiSecretProtector Instance { get; } = new();

    public string Protect(string plainText)
    {
        if (string.IsNullOrEmpty(plainText) || IsProtected(plainText))
        {
            return plainText ?? string.Empty;
        }

        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Secrets are encrypted with Windows DPAPI.");
        }

        var cipher = ProtectedData.Protect(Encoding.UTF8.GetBytes(plainText), Entropy, DataProtectionScope.CurrentUser);
        return Prefix + Convert.ToBase64String(cipher);
    }

    public bool TryUnprotect(string storedText, out string plainText)
    {
        if (string.IsNullOrEmpty(storedText) || !IsProtected(storedText))
        {
            plainText = storedText ?? string.Empty;
            return true;
        }

        plainText = string.Empty;
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
            var cipher = Convert.FromBase64String(storedText[Prefix.Length..]);
            plainText = Encoding.UTF8.GetString(ProtectedData.Unprotect(cipher, Entropy, DataProtectionScope.CurrentUser));
            return true;
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            return false;
        }
    }

    public bool IsProtected(string? text) => text?.StartsWith(Prefix, StringComparison.Ordinal) == true;

    string IPluginSecrets.Unprotect(string storedText) =>
        TryUnprotect(storedText, out var plainText) ? plainText : string.Empty;
}

/// <summary>
/// Encrypts named string values in JSON text without parsing it as a whole, so it also works on a damaged file
/// (a <c>.corrupt-*</c> copy) and keeps the rest of the text as it was.
/// </summary>
public static partial class SecretJsonText
{
    /// <summary>
    /// Replaces each plain value of a key in <paramref name="keys"/> (any case) with its protected value. Empty
    /// values, protected values and <paramref name="keepAsIs"/> stay. Returns the new text and how many values
    /// changed.
    /// </summary>
    public static (string Text, int Changed) ProtectValues(
        string json,
        IReadOnlyCollection<string> keys,
        ISecretProtector protector,
        string? keepAsIs = null)
    {
        ArgumentNullException.ThrowIfNull(json);
        var changed = 0;
        var text = StringPropertyRegex().Replace(json, match =>
        {
            var key = match.Groups["key"].Value;
            if (!keys.Contains(key, StringComparer.OrdinalIgnoreCase))
            {
                return match.Value;
            }

            var raw = match.Groups["value"].Value;
            var value = Unescape(raw);
            if (value.Length == 0 ||
                protector.IsProtected(value) ||
                (keepAsIs is not null && string.Equals(value.Trim(), keepAsIs, StringComparison.OrdinalIgnoreCase)))
            {
                return match.Value;
            }

            changed++;
            var valueGroup = match.Groups["value"];
            return string.Concat(
                match.Value.AsSpan(0, valueGroup.Index - match.Index),
                protector.Protect(value),
                match.Value.AsSpan(valueGroup.Index - match.Index + valueGroup.Length));
        });
        return (text, changed);
    }

    private static string Unescape(string raw)
    {
        if (!raw.Contains('\\'))
        {
            return raw;
        }

        try
        {
            return JsonSerializer.Deserialize<string>("\"" + raw + "\"") ?? raw;
        }
        catch (JsonException)
        {
            return raw;
        }
    }

    [GeneratedRegex("\"(?<key>[A-Za-z0-9_]+)\"\\s*:\\s*\"(?<value>(?:[^\"\\\\]|\\\\.)*)\"", RegexOptions.CultureInvariant)]
    private static partial Regex StringPropertyRegex();
}
