using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Denon.App.Desktop.Infrastructure.Theming;
using Xunit;

namespace Denon.App.Core.Tests;

/// <summary>
/// Found in a screen check (2026-11-29): buttons with a style of their own that showed WPF's dotted focus box, the
/// Play/Pause ring hidden in its own glow, and a plugin page that kept the old theme's colors because it was in no
/// window when the theme changed.
/// </summary>
public sealed partial class FocusAndThemeRefreshTests
{
    private static readonly string Desktop = Path.Combine(FindRepoRoot(), "Denon.App.Desktop");

    [Fact]
    public void Every_button_style_of_a_view_sets_the_app_focus_ring()
    {
        // A style without FocusVisualStyle gets WPF's 1 px dotted line, which cannot be seen on the dark chassis.
        var missing = new List<string>();
        foreach (var file in Directory.EnumerateFiles(Desktop, "*.xaml", SearchOption.AllDirectories))
        {
            if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") ||
                file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            {
                continue;
            }

            var text = File.ReadAllText(file);
            foreach (Match style in InlineButtonStyle().Matches(text))
            {
                if (!style.Groups["body"].Value.Contains("Property=\"FocusVisualStyle\"", StringComparison.Ordinal))
                {
                    var line = text[..style.Index].Count(c => c == '\n') + 1;
                    missing.Add($"{Path.GetRelativePath(Desktop, file)}:{line}");
                }
            }
        }

        Assert.True(missing.Count == 0, "Button styles without a focus ring: " + string.Join(", ", missing));
    }

    [Fact]
    public void Play_pause_has_a_ring_in_the_text_color_outside_its_glow()
    {
        var styles = File.ReadAllText(Path.Combine(Desktop, "Themes", "Styles.xaml"));
        var hero = Regex.Match(styles, "x:Key=\"HeroPlayCircleButton\"[^>]*>\\s*<Setter Property=\"FocusVisualStyle\" Value=\"\\{StaticResource (?<ring>\\w+)\\}\"");
        Assert.True(hero.Success, "HeroPlayCircleButton sets no focus ring first.");
        Assert.Equal("FocusRingRoundOnAccent", hero.Groups["ring"].Value);

        var ring = Regex.Match(styles, "x:Key=\"FocusRingRoundOnAccent\".*?</Style>", RegexOptions.Singleline).Value;
        Assert.Contains("Stroke=\"{DynamicResource TextPrimaryBrush}\"", ring, StringComparison.Ordinal);
    }

    [Fact]
    public void A_tracked_view_outside_any_window_follows_a_theme_switch() => RunSta(() =>
    {
        // A plugin page builds its headings with the theme's brush of that moment (HostTheme.Brush) and the host keeps
        // the page while another one shows.
        var darkText = new SolidColorBrush(Colors.White);
        var heading = new TextBlock { Text = "Apple TV", Foreground = darkText };
        var page = new StackPanel();
        page.Children.Add(heading);
        page.Resources["TextPrimaryBrush"] = new SolidColorBrush(Colors.Black); // the new theme's brush
        ThemeManager.TrackDetachedRoot(page);
        ThemeManager.TrackDetachedRoot(page); // kept once

        ThemeManager.RefreshDetachedRoots(new Dictionary<Brush, string>(ReferenceEqualityComparer.Instance) { [darkText] = "TextPrimaryBrush" });

        Assert.Equal(Colors.Black, ((SolidColorBrush)heading.Foreground).Color);
        Assert.IsNotType<SolidColorBrush>(heading.ReadLocalValue(TextBlock.ForegroundProperty)); // a live reference now
    });

    [Fact]
    public void Plugin_pages_get_the_skin_body_size()
    {
        // Plugin text without a size token inherits it, so it grows with the Large skin like the app's own text.
        var view = File.ReadAllText(Path.Combine(Desktop, "Views", "PluginsView.xaml"));
        Assert.Matches("<ContentControl Content=\"\\{Binding SelectedPluginView\\}\"\\s+TextElement\\.FontSize=\"\\{DynamicResource FontSize06\\}\"", view);
    }

    /// <summary>An inline <c>&lt;Style TargetType="Button"&gt;</c> (no key) up to its first template or its end.</summary>
    [GeneratedRegex("<Style TargetType=\"Button\">(?<body>.*?)(?:<Setter Property=\"Template\"|</Style>)", RegexOptions.Singleline)]
    private static partial Regex InlineButtonStyle();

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

    private static string FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "DenonDesktop.slnx")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException("Repository root not found.");
    }
}
