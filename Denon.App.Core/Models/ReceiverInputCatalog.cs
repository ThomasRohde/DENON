namespace Denon.App.Core.Models;

/// <summary>
/// The inputs to list and the names to show for them: <see cref="DenonCatalog"/>'s fixed table with the receiver's
/// own names (<see cref="ReceiverInputNames"/>) on top. The codes stay the codes; only the names change. An input the
/// receiver hides (Source Delete) leaves the lists. An input the receiver names that the fixed table does not have
/// (for example DVD or AUX2) comes after the fixed ones, in the receiver's order.
/// </summary>
public sealed class ReceiverInputCatalog
{
    public static ReceiverInputCatalog Default { get; } = new(ReceiverInputNames.Empty);

    public ReceiverInputCatalog(ReceiverInputNames names)
    {
        ArgumentNullException.ThrowIfNull(names);
        Names = names;

        var inputs = new List<AvrInputOption>();
        foreach (var option in DenonCatalog.FixedInputSources)
        {
            if (!names.IsDeleted(option.Code))
            {
                inputs.Add(option with { DisplayName = names.NameFor(option.Code) ?? option.DisplayName });
            }
        }

        foreach (var (code, name) in names.Names)
        {
            if (!names.IsDeleted(code) && !inputs.Any(o => string.Equals(o.Code, code, StringComparison.OrdinalIgnoreCase)))
            {
                inputs.Add(new AvrInputOption(code, name, code));
            }
        }

        InputSources = inputs;

        // Zone 2 takes only the codes it knows ("Z2" and the code): a code the receiver made up stays off the picker.
        Zone2Sources =
        [
            new("SOURCE", DenonCatalog.MainZoneSourceName, "MAIN"),
            .. inputs.Where(static o => DenonCatalog.IsZone2SourceCode(o.Code)),
        ];
    }

    /// <summary>What the receiver reported; empty for a model that does not report names.</summary>
    public ReceiverInputNames Names { get; }

    /// <summary>The main zone's inputs, for the Control deck, Ctrl+K, the tray and the automation editor.</summary>
    public IReadOnlyList<AvrInputOption> InputSources { get; }

    /// <summary>The Zone 2 pickers: SOURCE (the main zone's input) and the inputs Zone 2 can play.</summary>
    public IReadOnlyList<AvrInputOption> Zone2Sources { get; }

    /// <summary>
    /// The name for an input code: the receiver's name, else the fixed table's, else the code. A hidden input keeps
    /// its name here: the receiver can still be on it (another app or the remote chose it before it was hidden).
    /// </summary>
    public string GetFriendlyInputName(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return "Unknown";
        }

        var normalized = code.Trim().ToUpperInvariant();
        if (normalized is "IRADIO" or "HEOS" or "ONLINE MUSIC")
        {
            normalized = "NET";
        }

        if (Names.NameFor(normalized) is { } own)
        {
            return own;
        }

        foreach (var option in DenonCatalog.FixedInputSources)
        {
            if (string.Equals(option.Code, normalized, StringComparison.OrdinalIgnoreCase))
            {
                return option.DisplayName;
            }
        }

        return code.Trim();
    }

    /// <summary>The name for a Zone 2 source code; SOURCE is the main zone's source.</summary>
    public string GetFriendlyZone2SourceName(string? code) =>
        string.Equals(code?.Trim(), "SOURCE", StringComparison.OrdinalIgnoreCase)
            ? DenonCatalog.MainZoneSourceName
            : GetFriendlyInputName(code);
}
