using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows;
using Denon.App.Desktop.Infrastructure.Theming;
using Xunit;

namespace Denon.App.Core.Tests;

/// <summary>
/// The state aliases (docs/theming.md): Success, Warning, Danger, Info and Accent sit over the hue families in every
/// palette, every theme and skin resolves them, and views and code use them for states instead of the hues, so a
/// theme can recolor a state.
/// </summary>
public sealed partial class ThemeAliasTests
{
    private static readonly string Root = FindRepoRoot();
    private static readonly string Themes = Path.Combine(Root, "Denon.App.Desktop", "Themes");

    private static readonly string[] States = ["Success", "Warning", "Danger", "Info", "Accent"];

    /// <summary>The surfaces text sits on (as in ThemePaletteTests).</summary>
    private static readonly string[] Surfaces = ["Ink01", "Ink02", "Ink03", "Ink04", "Ink05", "Ink06", "Ink07", "Ink08"];

    /// <summary>
    /// Uses of an aliased hue that are not a state: a brand or a look, which a theme recoloring the states should not
    /// change. Each entry is a file, the key and how often it may appear there.
    /// </summary>
    private static readonly (string File, string Key, int Count, string Why)[] NotStates =
    [
        ("Controls/SpectrumAnalyzerControl.xaml.cs", "AccentEmeraldBright", 1, "spectrum source color (Denon)"),
        ("Controls/SpectrumAnalyzerControl.xaml.cs", "AccentCyanBright", 1, "spectrum source color (room mic)"),
        ("Controls/SpectrumAnalyzerControl.xaml.cs", "AccentAmberBright", 1, "spectrum source color (PC)"),
        ("Controls/SpectrumAnalyzerControl.xaml.cs", "AccentCrimsonBright", 1, "spectrum source color (muted)"),
        ("Views/ControlDeckView.xaml", "AccentCrimsonBgBrush", 1, "YouTube badge (brand red)"),
        ("Views/ControlDeckView.xaml", "AccentCrimsonBrush", 1, "YouTube badge (brand red)"),
        ("Views/ControlDeckView.xaml", "AccentCrimsonTextBrush", 1, "YouTube badge (brand red)"),
        ("Views/YouTubeMusicView.xaml", "AccentCrimsonBgBrush", 1, "YouTube badge (brand red)"),
        ("Views/YouTubeMusicView.xaml", "AccentCrimsonBrush", 1, "YouTube badge (brand red)"),
        ("Views/YouTubeMusicView.xaml", "AccentCrimsonTextBrush", 1, "YouTube badge (brand red)"),
        ("YouTubeCinemaWindow.xaml", "AccentCrimsonBgDeepBrush", 1, "YouTube badge (brand red)"),
        ("YouTubeCinemaWindow.xaml", "AccentCrimsonBrush", 1, "YouTube badge (brand red)"),
        ("YouTubeCinemaWindow.xaml", "AccentCrimsonTextBrush", 1, "YouTube badge (brand red)"),
        ("Views/ControlDeckView.xaml", "AccentAmberBrush", 2, "sound mode in receiver-display amber"),
        ("Views/CastRemoteView.xaml", "AccentAmberBrush", 1, "codec badge in receiver-display amber"),
        ("Views/StationsStreamsView.xaml", "AccentAmberBrush", 1, "codec badge in receiver-display amber"),
        ("Views/StationsStreamsView.xaml", "AccentBlueSubtleBgBrush", 1, "station placeholder icon"),
        ("Views/HelpGuideView.xaml", "AccentAmberBrush", 2, "shortcut scope and FAQ questions"),
        ("Views/ScenesAcousticsView.xaml", "AccentAmberBrush", 2, "bass value and the action icon"),
        ("Views/McpIntelligenceView.xaml", "AccentAmberSubtleBgBrush", 1, "activity category chip"),
        ("Views/McpIntelligenceView.xaml", "AccentAmberBrush", 1, "activity category chip"),
        ("Views/McpIntelligenceView.xaml", "AccentAmberTextBrush", 1, "activity category chip"),
    ];

    public static TheoryData<string> Palettes()
    {
        var data = new TheoryData<string>();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(Themes, "Palettes"), "*.xaml"))
        {
            data.Add(Path.GetFileNameWithoutExtension(file));
        }

        return data;
    }

    [Fact]
    public void Every_state_has_a_color_text_background_and_border()
    {
        var aliases = Aliases("Dark").Keys.ToHashSet(StringComparer.Ordinal);
        var missing = States.SelectMany(s => new[] { s, s + "Text", s + "Bg", s + "Border" }).Where(a => !aliases.Contains(a)).ToList();
        Assert.True(missing.Count == 0, "Missing aliases: " + string.Join(", ", missing));
        Assert.All(aliases, a => Assert.True(States.Any(s => a.StartsWith(s, StringComparison.Ordinal)), $"{a} is not a state alias"));
    }

    [Theory]
    [MemberData(nameof(Palettes))]
    public void Palette_defines_every_alias_and_keeps_the_hue_it_names(string palette)
    {
        var expected = Aliases("Dark").Keys.ToHashSet(StringComparer.Ordinal);
        var aliases = Aliases(palette);
        Assert.True(expected.SetEquals(aliases.Keys),
            $"{palette}: missing {string.Join(", ", expected.Except(aliases.Keys))}; extra {string.Join(", ", aliases.Keys.Except(expected))}");

        // An alias that names its hue has that hue's color, so editing a hue moves its states along.
        var colors = Colors(palette);
        var drifted = aliases.Where(a => a.Value.Hue is { } hue && !string.Equals(colors.GetValueOrDefault(hue), a.Value.Hex, StringComparison.OrdinalIgnoreCase))
            .Select(a => $"{a.Key} is {a.Value.Hex}, {a.Value.Hue} is {colors.GetValueOrDefault(a.Value.Hue!) ?? "not a color"}")
            .ToList();
        Assert.True(drifted.Count == 0, $"{palette}: {string.Join("; ", drifted)}");
    }

    [Fact]
    public void Every_theme_and_skin_gives_every_alias_a_color_when_loaded() =>
        RunSta(() =>
        {
            // Loaded as the app loads them (compiled XAML), not read as text: an alias must come back as a color.
            var aliases = Aliases("Dark").Keys.ToList();
            foreach (var theme in ThemeManager.Themes)
            {
                var palette = Load(theme.PaletteUri);
                var missing = aliases.Where(a => palette[a + "Color"] is not System.Windows.Media.Color).ToList();
                Assert.True(missing.Count == 0, $"{theme.Id}: no color for {string.Join(", ", missing)}");

                foreach (var skin in ThemeManager.Skins)
                {
                    // The skin sits after the brushes in the stack: a key of its own would hide the theme's alias.
                    var tokens = Load(skin.TokensUri);
                    var hidden = aliases.Where(a => tokens.Contains(a + "Color") || tokens.Contains(a + "Brush")).ToList();
                    Assert.True(hidden.Count == 0, $"{theme.Id} with {skin.Id}: the skin hides {string.Join(", ", hidden)}");
                }
            }
        });

    [Fact]
    public void Every_alias_has_a_brush_and_skins_set_no_colors()
    {
        // The brushes are built from the palette's alias colors; a skin (slot 2, after the brushes) sets no color, so
        // every theme and skin pair resolves every alias from its palette.
        var brushes = File.ReadAllText(Path.Combine(Themes, "Brushes.xaml"));
        var missing = Aliases("Dark").Keys
            .Where(a => !brushes.Contains($"x:Key=\"{a}Brush\" Color=\"{{StaticResource {a}Color}}\"", StringComparison.Ordinal))
            .ToList();
        Assert.True(missing.Count == 0, "Brushes.xaml lacks an alias brush for: " + string.Join(", ", missing));

        foreach (var skin in Directory.EnumerateFiles(Path.Combine(Themes, "Skins"), "*.xaml"))
        {
            var text = File.ReadAllText(skin);
            Assert.False(SkinColor().IsMatch(text), $"{Path.GetFileName(skin)} sets a color or brush; a skin takes its colors from the theme");
        }
    }

    [Theory]
    [MemberData(nameof(Palettes))]
    public void State_colors_stay_readable(string palette)
    {
        var colors = Colors(palette);
        var aliases = Aliases(palette);
        string Hex(string alias) => aliases[alias].Hex;

        var failures = new List<string>();
        foreach (var state in States)
        {
            foreach (var surface in Surfaces)
            {
                Check(Hex(state), colors[surface], 4, $"{state} on {surface}");
                Check(Hex(state + "Text"), colors[surface], 4.5, $"{state}Text on {surface}");
            }

            Check(Hex(state + "Text"), Hex(state + "Bg"), 4.5, $"{state}Text on {state}Bg");
        }

        Assert.True(failures.Count == 0, $"{palette}:\n" + string.Join("\n", failures));

        void Check(string fore, string back, double floor, string what)
        {
            var ratio = Contrast(fore, back);
            if (ratio < floor)
            {
                failures.Add($"{what}: {ratio:0.00} < {floor}");
            }
        }
    }

    [Fact]
    public void Views_and_code_use_the_state_aliases_not_the_hues_behind_them()
    {
        var aliased = Aliases("Dark").Values.Select(v => v.Hue).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var allowed = NotStates.ToDictionary(n => (n.File, n.Key), n => n.Count);
        var app = Path.Combine(Root, "Denon.App.Desktop");

        var uses = Directory.EnumerateFiles(app, "*.*", SearchOption.AllDirectories)
            .Where(f => f.EndsWith(".xaml", StringComparison.Ordinal) || f.EndsWith(".cs", StringComparison.Ordinal))
            .Select(f => (File: f, Rel: Path.GetRelativePath(app, f).Replace('\\', '/')))
            .Where(f => !f.Rel.StartsWith("bin/", StringComparison.Ordinal) && !f.Rel.StartsWith("obj/", StringComparison.Ordinal) &&
                        !f.Rel.StartsWith("Themes/Palettes/", StringComparison.Ordinal) && f.Rel != "Themes/Brushes.xaml")
            .SelectMany(f => (f.File.EndsWith(".cs", StringComparison.Ordinal) ? CodeToken() : XamlToken()).Matches(File.ReadAllText(f.File))
                .Select(m => m.Groups[1].Value)
                .Where(key => aliased.Contains(Base(key)))
                .Select(key => (f.Rel, Key: key)))
            .GroupBy(u => u)
            .Select(g => (g.Key.Rel, g.Key.Key, Count: g.Count()))
            .Where(u => u.Count > allowed.GetValueOrDefault((u.Rel, u.Key)))
            .Select(u => $"{u.Rel}: {u.Key} ×{u.Count} (use the state alias: {AliasFor(u.Key)})")
            .ToList();

        Assert.True(uses.Count == 0,
            "A state takes its color from a state alias (Success, Warning, Danger, Info, Accent), so a theme can recolor it. " +
            "A use that is not a state goes in NotStates with a reason:\n" + string.Join("\n", uses));
    }

    private static string Base(string key) =>
        key.EndsWith("Brush", StringComparison.Ordinal) ? key[..^5] : key.EndsWith("Color", StringComparison.Ordinal) ? key[..^5] : key;

    private static string AliasFor(string key)
    {
        var hue = Base(key);
        return string.Join(" or ", Aliases("Dark").Where(a => a.Value.Hue == hue).Select(a => a.Key + key[hue.Length..]));
    }

    /// <summary>Alias (without "Color") → its color and the hue it stands for (the comment after it), if any.</summary>
    private static Dictionary<string, (string Hex, string? Hue)> Aliases(string palette) =>
        AliasColor().Matches(File.ReadAllText(Path.Combine(Themes, "Palettes", palette + ".xaml")))
            .Where(m => AliasName().IsMatch(m.Groups[1].Value))
            .ToDictionary(m => m.Groups[1].Value, m => (m.Groups[2].Value, m.Groups[3].Success ? m.Groups[3].Value : null), StringComparer.Ordinal);

    private static ResourceDictionary Load(Uri pack) =>
        new() { Source = new Uri(pack.AbsoluteUri.Replace("pack://application:,,,/", "pack://application:,,,/Denon.App.Desktop;component/", StringComparison.Ordinal)) };

    private static void RunSta(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }

    /// <summary>Token (without "Color") → "#RRGGBB" or "#AARRGGBB".</summary>
    private static Dictionary<string, string> Colors(string palette) =>
        PaletteColor().Matches(File.ReadAllText(Path.Combine(Themes, "Palettes", palette + ".xaml")))
            .ToDictionary(m => m.Groups[1].Value, m => m.Groups[2].Value, StringComparer.Ordinal);

    private static double Contrast(string a, string b)
    {
        var la = Luminance(a);
        var lb = Luminance(b);
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }

    private static double Luminance(string hex)
    {
        var rgb = hex[^6..];
        double Channel(int i)
        {
            var c = int.Parse(rgb.Substring(i, 2), NumberStyles.HexNumber) / 255.0;
            return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }

        return 0.2126 * Channel(0) + 0.7152 * Channel(2) + 0.0722 * Channel(4);
    }

    private static string FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "DenonDesktop.slnx")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException("Repository root (DenonDesktop.slnx) not found.");
    }

    [GeneratedRegex("""<Color x:Key="(\w+)Color">(#[0-9A-Fa-f]{6,8})</Color>(?:\s*<!--\s*(\w+)\s*-->)?""")]
    private static partial Regex AliasColor();

    [GeneratedRegex("""<Color x:Key="(\w+)Color">(#[0-9A-Fa-f]{6,8})</Color>""")]
    private static partial Regex PaletteColor();

    [GeneratedRegex("^(Success|Warning|Danger|Info|Accent)(Bright|Vivid|Mid|Deep|Text|TextSoft|Dim|Bg|BgDeep|BgStrong|Border|BorderStrong|Glow|Ink)?$")]
    private static partial Regex AliasName();

    [GeneratedRegex(@"<(Color|SolidColorBrush|LinearGradientBrush|RadialGradientBrush)\b")]
    private static partial Regex SkinColor();

    [GeneratedRegex(@"\b(Accent[A-Za-z]+(?:Brush|Color))\b")]
    private static partial Regex XamlToken();

    [GeneratedRegex("\"(Accent[A-Za-z]+)\"")]
    private static partial Regex CodeToken();
}
