using System.Collections.Immutable;

namespace Denon.App.Core.Models;

/// <summary>
/// The input names and hidden inputs the receiver reports on port 23. X-series models from 2016 on answer
/// "SSFUN ?" with one line per input and its name ("SSFUNTV TV Audio", "SSFUNMPLAY Apple TV") and "SSSOD ?" with
/// one line per input that Source Delete can hide ("SSSODBT USE", "SSSODCD DEL"). Both answers end with an END line.
/// A model that does not know these commands leaves this empty, and the app uses <see cref="DenonCatalog"/>'s names.
/// </summary>
public sealed record ReceiverInputNames
{
    public static ReceiverInputNames Empty { get; } = new();

    /// <summary>The name for each input code the receiver reported, in the order it reported them.</summary>
    public ImmutableList<KeyValuePair<string, string>> Names { get; init; } = [];

    /// <summary>The input codes the receiver hides (Source Delete set to Delete).</summary>
    public ImmutableHashSet<string> Deleted { get; init; } = ImmutableHashSet.Create<string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>The input codes the receiver shows (Source Delete set to Use).</summary>
    public ImmutableHashSet<string> Used { get; init; } = ImmutableHashSet.Create<string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>True when the receiver reported at least one name or one used or deleted input.</summary>
    public bool HasAny => !Names.IsEmpty || !Deleted.IsEmpty || !Used.IsEmpty;

    /// <summary>The receiver's name for <paramref name="code"/>, or null when it did not report one.</summary>
    public string? NameFor(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return null;
        }

        var trimmed = code.Trim();
        foreach (var (key, value) in Names)
        {
            if (string.Equals(key, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                return value;
            }
        }

        return null;
    }

    public bool IsDeleted(string? code) => !string.IsNullOrWhiteSpace(code) && Deleted.Contains(code.Trim());

    /// <summary>True for an SSFUN or SSSOD line (an answer or a line the receiver pushes).</summary>
    public static bool IsInputNameLine(string line)
    {
        var trimmed = line.TrimStart();
        return trimmed.StartsWith("SSFUN", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("SSSOD", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The names and hidden inputs in the lines of an SSFUN and an SSSOD answer, in any order.</summary>
    public static ReceiverInputNames Parse(IEnumerable<string> lines) =>
        lines.Aggregate(Empty, static (names, line) => names.Apply(line));

    /// <summary>
    /// Reads one line. "SSFUN" and the code, a space and the name; "SSSOD" and the code, a space and USE or DEL. The
    /// END line and a line it cannot read leave the state as it is.
    /// </summary>
    public ReceiverInputNames Apply(string rawLine)
    {
        var line = rawLine.Trim();
        if (line.StartsWith("SSFUN", StringComparison.OrdinalIgnoreCase))
        {
            return SplitCodeAndValue(line["SSFUN".Length..]) is { } named ? WithName(named.Code, named.Value) : this;
        }

        if (line.StartsWith("SSSOD", StringComparison.OrdinalIgnoreCase))
        {
            if (SplitCodeAndValue(line["SSSOD".Length..]) is not { } sod)
            {
                return this;
            }

            return sod.Value.ToUpperInvariant() switch
            {
                "DEL" => this with { Deleted = Deleted.Add(sod.Code), Used = Used.Remove(sod.Code) },
                "USE" => this with { Deleted = Deleted.Remove(sod.Code), Used = Used.Add(sod.Code) },
                _ => this,
            };
        }

        return this;
    }

    /// <summary>
    /// <paramref name="newer"/> on top of this: its names and its used and deleted inputs win, and what it does not
    /// say stays as it is. Each line says one input's whole state, so lines read in any order give the same result.
    /// </summary>
    public ReceiverInputNames Merge(ReceiverInputNames newer)
    {
        ArgumentNullException.ThrowIfNull(newer);
        var merged = newer.Names.Aggregate(this, static (names, pair) => names.WithName(pair.Key, pair.Value));
        return merged with
        {
            Deleted = merged.Deleted.Except(newer.Used).Union(newer.Deleted),
            Used = merged.Used.Except(newer.Deleted).Union(newer.Used),
        };
    }

    private ReceiverInputNames WithName(string code, string name)
    {
        var index = Names.FindIndex(pair => string.Equals(pair.Key, code, StringComparison.OrdinalIgnoreCase));
        var pair = new KeyValuePair<string, string>(code, name);
        return this with { Names = index < 0 ? Names.Add(pair) : Names.SetItem(index, pair) };
    }

    /// <summary>
    /// "TV TV Audio" → ("TV", "TV Audio"). Null for the END line, for text with no space (a code with no value), and
    /// for a code that cannot be an input code.
    /// </summary>
    private static (string Code, string Value)? SplitCodeAndValue(string rest)
    {
        var text = rest.Trim();
        var space = text.IndexOf(' ');
        if (space <= 0)
        {
            return null;
        }

        var code = text[..space].ToUpperInvariant();
        var value = new string(text[(space + 1)..].Where(static c => !char.IsControl(c)).ToArray()).Trim();
        if (value.Length == 0 || !IsInputCode(code))
        {
            return null;
        }

        return (code, value);
    }

    /// <summary>Letters, digits, '/', '.' and '-' (SAT/CBL, V.AUX), and not only digits. At most 12 characters.</summary>
    internal static bool IsInputCode(string code) =>
        code.Length is > 0 and <= 12 &&
        code.All(static c => char.IsAsciiLetterOrDigit(c) || c is '/' or '.' or '-') &&
        !code.All(char.IsAsciiDigit) &&
        code != "END";

    public bool Equals(ReceiverInputNames? other) =>
        other is not null &&
        Names.SequenceEqual(other.Names) &&
        Deleted.SetEquals(other.Deleted) &&
        Used.SetEquals(other.Used);

    public override int GetHashCode() => HashCode.Combine(Names.Count, Deleted.Count, Used.Count);
}
