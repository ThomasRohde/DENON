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

    /// <summary>The built-in plugins (they ship with the app), as <see cref="NotStates"/>; the file is from the repo root.</summary>
    /// <summary>Hue uses in the external plugins (Apple TV, Chromecast, HomePod) that are a look, not a state.</summary>
    private static readonly (string File, string Key, int Count, string Why)[] ExternalPluginNotStates =
    [
        ("Denon.Plugin.Chromecast/ChromecastDashboardView.cs", "AccentAmber", 1, "the app name and the \"Speaker group\" label in receiver-display amber (look)"),
    ];

    private static readonly (string File, string Key, int Count, string Why)[] PluginNotStates =
    [
        // Home Assistant: emerald is the page's own look, the same in every state.
        ("Denon.Plugin.HomeAssistant/HomeAssistantDashboardView.xaml", "AccentEmeraldSubtleBgDeepBrush", 1, "connection badge, emerald in every state (page look)"),
        ("Denon.Plugin.HomeAssistant/HomeAssistantDashboardView.xaml", "AccentEmeraldBrush", 11, "connection badge and status line (emerald in every state), selected filter chips, domain badge, entity hover (page look)"),
        ("Denon.Plugin.HomeAssistant/HomeAssistantDashboardView.xaml", "AccentEmeraldSubtleBgBrush", 6, "selected filter chips (page look)"),
        ("Denon.Plugin.HomeAssistant/HomeAssistantDashboardView.xaml", "AccentEmeraldTextBrush", 6, "selected filter chips (page look)"),
        // Philips Hue: warm amber is lamp light, and the music sync meters and modes have their own colors.
        ("Denon.Plugin.PhilipsHue/Views/HueDashboardView.xaml", "AccentAmberBrush", 11, "lamp-light look: header tile, bridge label, sync badge, Bass Pulse mode, sensitivity, beat light, selected room, dimmer, target room, light on"),
        ("Denon.Plugin.PhilipsHue/Views/HueDashboardView.xaml", "AccentAmberSubtleBgBrush", 4, "lamp-light look: header tile, Bass Pulse mode, selected room, light on"),
        ("Denon.Plugin.PhilipsHue/Views/HueDashboardView.xaml", "AccentAmberTextBrush", 3, "lamp-light look: Bass Pulse mode, light on, warmth in kelvin"),
        ("Denon.Plugin.PhilipsHue/Views/HueDashboardView.xaml", "AccentCyanSubtleBgBrush", 1, "Spectrum Split mode color"),
        ("Denon.Plugin.PhilipsHue/Views/HueDashboardView.xaml", "AccentCyanBrightBrush", 1, "Spectrum Split mode color"),
        ("Denon.Plugin.PhilipsHue/Views/HueDashboardView.xaml", "AccentCyanBrush", 3, "Spectrum Split mode color and the MIDS meter"),
        // Smart TV: the three telemetry tiles each have a color, and the OLED button its own.
        ("Denon.Plugin.SmartTv/SmartTvDashboardView.xaml", "AccentCyanBrightBrush", 1, "telemetry tile: now showing"),
        ("Denon.Plugin.SmartTv/SmartTvDashboardView.xaml", "AccentEmeraldBrush", 1, "telemetry tile: audio output"),
        ("Denon.Plugin.SmartTv/SmartTvDashboardView.xaml", "AccentAmberBrush", 1, "telemetry tile: TV volume"),
        ("Denon.Plugin.SmartTv/SmartTvDashboardView.xaml", "AccentBlueTextSoftBrush", 1, "OLED button (violet and indigo look)"),
    ];

    /// <summary>
    /// The browser pages (Insights, the automation editor), as <see cref="NotStates"/>: the key is the CSS variable from
    /// <c>/theme.css</c> (<c>--accent-emerald</c> is <c>AccentEmerald</c>).
    /// </summary>
    private static readonly (string File, string Key, int Count, string Why)[] PageNotStates =
    [
        ("Insights/insights.js", "--accent-cyan", 5, "chart series: Cast, media stream, app and desktop origins, watching"),
        ("Insights/insights.js", "--accent-emerald", 6, "chart series: Spotify, receiver stream, phone origin, listening, receiver use per day and inputs"),
        ("Insights/insights.js", "--accent-emerald-bright", 1, "chart series: local DLNA"),
        ("Insights/insights.js", "--accent-amber", 4, "chart series: TV apps, TV stream, automation origin, receiver inputs"),
        ("Insights/insights.js", "--accent-amber-bright", 1, "chart series: TV channels"),
        ("Insights/insights.js", "--accent-amber-deep", 1, "chart series: TV inputs (HDMI)"),
        ("Insights/insights.js", "--accent-crimson", 1, "chart series: YouTube (brand red)"),
        ("Insights/insights.js", "--accent-blue-text", 2, "chart series: TIDAL, and an unknown origin"),
        ("Insights/insights.js", "--accent-sky", 2, "chart series: Amazon Music, hotkey origin"),
        ("Automations/editor.css", "--accent-amber", 1, "trigger block color"),
        ("Automations/editor.css", "--accent-sky", 1, "action block color"),
    ];

    /// <summary>The browser page files under Denon.App.Desktop that read <c>/theme.css</c>.</summary>
    private static readonly string[] PageFolders = ["Insights", "Automations"];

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
        var app = Path.Combine(Root, "Denon.App.Desktop");
        var files = SourceFiles(app)
            .Where(f => !f.Rel.StartsWith("Themes/Palettes/", StringComparison.Ordinal) && f.Rel != "Themes/Brushes.xaml");

        AssertNoStateHues(files, WpfKeys, NotStates, nameof(NotStates));
    }

    [Fact]
    public void External_plugins_use_the_state_aliases_not_the_hues_behind_them()
    {
        // Apple TV, Chromecast and HomePod: released on their own, they need SDK 2.5 or later for the aliases.
        var plugins = new[] { "AppleTv", "Chromecast", "HomePod" }
            .Select(name => Path.Combine(Root, "external-plugins", $"Denon.Plugin.{name}"))
            .ToList();
        Assert.All(plugins, static p => Assert.True(Directory.Exists(p), p));
        var files = plugins.SelectMany(p => SourceFiles(p).Select(f => (f.File, Rel: Path.GetFileName(p) + "/" + f.Rel)));

        AssertNoStateHues(files, WpfKeys, ExternalPluginNotStates, nameof(ExternalPluginNotStates));
    }

    [Fact]
    public void Built_in_plugins_use_the_state_aliases_not_the_hues_behind_them()
    {
        // The plugins that ship with the app.
        var plugins = Directory.EnumerateDirectories(Root, "Denon.Plugin.*").ToList();
        Assert.Equal(3, plugins.Count);
        var files = plugins.SelectMany(p => SourceFiles(p).Select(f => (f.File, Rel: Path.GetFileName(p) + "/" + f.Rel)));

        AssertNoStateHues(files, WpfKeys, PluginNotStates, nameof(PluginNotStates));
    }

    [Fact]
    public void Browser_pages_use_the_state_aliases_not_the_hues_behind_them()
    {
        // The CSS variables come from /theme.css (ThemeCss), one per palette color: --accent-emerald is AccentEmerald.
        AssertNoStateHues(PageFiles(), (_, text) => CssVariable().Matches(text).Select(m => m.Groups[1].Value), PageNotStates,
            nameof(PageNotStates), Pascal);
    }

    [Fact]
    public void Browser_pages_name_only_colors_that_theme_css_has()
    {
        // /theme.css has a variable per palette color (ThemeCss.Build): an alias the pages name must be one of them.
        var colors = Colors("Dark").Keys.Select(Kebab).ToHashSet(StringComparer.Ordinal);
        var unknown = PageFiles()
            .SelectMany(f => StateVariable().Matches(File.ReadAllText(f.File)).Select(m => (f.Rel, Name: m.Groups[1].Value)))
            .Where(u => !colors.Contains(u.Name))
            .Select(u => $"{u.Rel}: --{u.Name}")
            .Distinct()
            .ToList();

        Assert.True(unknown.Count == 0, "Not a palette color, so /theme.css has no such variable:\n" + string.Join("\n", unknown));
    }

    private static IEnumerable<string> WpfKeys(string file, string text) =>
        (file.EndsWith(".cs", StringComparison.Ordinal) ? CodeToken() : XamlToken()).Matches(text).Select(m => m.Groups[1].Value)
        .Concat(file.EndsWith(".cs", StringComparison.Ordinal) ? HostBrushesToken().Matches(text).Select(m => m.Groups[1].Value) : []);

    private static void AssertNoStateHues(IEnumerable<(string File, string Rel)> files, Func<string, string, IEnumerable<string>> keys,
        (string File, string Key, int Count, string Why)[] notStates, string listName, Func<string, string>? toToken = null)
    {
        toToken ??= static k => k;
        var aliased = Aliases("Dark").Values.Select(v => v.Hue).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var allowed = notStates.ToDictionary(n => (n.File, n.Key), n => n.Count);

        var counts = files
            .SelectMany(f => keys(f.File, File.ReadAllText(f.File))
                .Where(key => aliased.Contains(Base(toToken(key))))
                .Select(key => (f.Rel, Key: key)))
            .GroupBy(u => u)
            .ToDictionary(g => g.Key, g => g.Count());

        var uses = counts
            .Where(u => u.Value > allowed.GetValueOrDefault(u.Key))
            .Select(u => $"{u.Key.Rel}: {u.Key.Key} ×{u.Value} (use the state alias: {AliasFor(toToken(u.Key.Key))})")
            .ToList();
        Assert.True(uses.Count == 0,
            "A state takes its color from a state alias (Success, Warning, Danger, Info, Accent), so a theme can recolor it. " +
            $"A use that is not a state goes in {listName} with a reason:\n" + string.Join("\n", uses));

        // An entry that allows more uses than there are would let a new state use in.
        var stale = notStates
            .Where(n => counts.GetValueOrDefault((n.File, n.Key)) != n.Count)
            .Select(n => $"{n.File}: {n.Key} is there ×{counts.GetValueOrDefault((n.File, n.Key))}, {listName} says ×{n.Count}")
            .ToList();
        Assert.True(stale.Count == 0, $"Update {listName} to the uses that are left:\n" + string.Join("\n", stale));
    }

    private static IEnumerable<(string File, string Rel)> SourceFiles(string project) =>
        Directory.EnumerateFiles(project, "*.*", SearchOption.AllDirectories)
            .Where(f => f.EndsWith(".xaml", StringComparison.Ordinal) || f.EndsWith(".cs", StringComparison.Ordinal))
            .Select(f => (File: f, Rel: Path.GetRelativePath(project, f).Replace('\\', '/')))
            .Where(f => !f.Rel.StartsWith("bin/", StringComparison.Ordinal) && !f.Rel.StartsWith("obj/", StringComparison.Ordinal));

    private static List<(string File, string Rel)> PageFiles()
    {
        var app = Path.Combine(Root, "Denon.App.Desktop");
        var files = PageFolders
            .SelectMany(folder => Directory.EnumerateFiles(Path.Combine(app, folder)))
            .Where(f => Path.GetExtension(f) is ".css" or ".js" or ".html")
            .Select(f => (File: f, Rel: Path.GetRelativePath(app, f).Replace('\\', '/')))
            .ToList();
        Assert.Contains(files, f => f.Rel == "Insights/insights.css");
        Assert.Contains(files, f => f.Rel == "Automations/editor.css");
        return files;
    }

    private static string Base(string key) =>
        key.EndsWith("Brush", StringComparison.Ordinal) ? key[..^5] : key.EndsWith("Color", StringComparison.Ordinal) ? key[..^5] : key;

    private static string AliasFor(string key)
    {
        var hue = Base(key);
        return string.Join(" or ", Aliases("Dark").Where(a => a.Value.Hue == hue).Select(a => a.Key + key[hue.Length..]));
    }

    /// <summary>"--accent-cyan-subtle-bg" → "AccentCyanSubtleBg".</summary>
    private static string Pascal(string cssVariable) =>
        string.Concat(cssVariable.TrimStart('-').Split('-').Select(p => char.ToUpperInvariant(p[0]) + p[1..]));

    /// <summary>"AccentCyanSubtleBg" → "accent-cyan-subtle-bg", as ThemeCss names the variables.</summary>
    private static string Kebab(string name) =>
        string.Concat(name.Select((ch, i) => i > 0 && (char.IsUpper(ch) || char.IsDigit(ch) && char.IsLetter(name[i - 1])) ? "-" + char.ToLowerInvariant(ch) : char.ToLowerInvariant(ch).ToString()));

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

    [GeneratedRegex(@"\bHostBrushes\.(Accent[A-Za-z]+)\b")]
    private static partial Regex HostBrushesToken();

    [GeneratedRegex(@"(?<![\w-])(--accent-[a-z]+(?:-[a-z]+)*)")]
    private static partial Regex CssVariable();

    [GeneratedRegex(@"(?<![\w-])--((?:success|warning|danger|info|accent)(?:-[a-z]+)*)")]
    private static partial Regex StateVariable();
}
