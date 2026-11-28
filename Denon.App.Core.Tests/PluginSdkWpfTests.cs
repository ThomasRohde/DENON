using System.Reflection;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using Denon.App.Core.Plugins;
using Denon.App.PluginSdk.Wpf;
using Xunit;

namespace Denon.App.Core.Tests;

/// <summary>
/// The Plugin SDK WPF helpers (#78): the typed token names match the host's theme files both ways, the helpers work
/// without a host, and the host shares the assembly with external plugins.
/// </summary>
public sealed partial class PluginSdkWpfTests
{
    private static readonly string Themes = Path.Combine(FindRepoRoot(), "Denon.App.Desktop", "Themes");

    [Fact]
    public void Every_host_brush_has_a_name_and_every_name_is_a_host_brush()
    {
        var host = Keys("Brushes.xaml").Where(static k => k.EndsWith("Brush", StringComparison.Ordinal))
            .Select(static k => k[..^"Brush".Length]).ToHashSet(StringComparer.Ordinal);
        var names = Constants(typeof(HostBrushes));

        Assert.Empty(host.Except(names));
        Assert.Empty(names.Except(host));
    }

    [Fact]
    public void Every_typography_key_of_the_skins_has_a_name_and_every_name_is_in_each_skin()
    {
        var names = Constants(typeof(HostTypography));
        var defaults = Keys(Path.Combine("Skins", "Default.xaml")).Except(["SpaceScale", "SizeScale"]).ToHashSet(StringComparer.Ordinal);
        Assert.Empty(defaults.Except(names));

        foreach (var skin in Directory.EnumerateFiles(Path.Combine(Themes, "Skins"), "*.xaml"))
        {
            var keys = Keys(Path.Combine("Skins", Path.GetFileName(skin)));
            Assert.True(names.IsSubsetOf(keys), $"{Path.GetFileName(skin)} lacks: {string.Join(", ", names.Except(keys))}");
        }
    }

    [Fact]
    public void Every_style_name_is_a_host_style()
    {
        var styles = Keys("Styles.xaml");
        var names = Constants(typeof(HostStyles));

        Assert.NotEmpty(names);
        Assert.Empty(names.Except(styles));
    }

    [Fact]
    public void Without_a_host_a_brush_is_transparent_a_style_is_null_and_the_skin_scale_is_one() =>
        RunSta(() =>
        {
            Assert.Null(Application.Current);
            Assert.Same(System.Windows.Media.Brushes.Transparent, HostTheme.Brush(HostBrushes.TextPrimary));
            Assert.Null(HostTheme.Style(HostStyles.PrimaryButton));

            var inner = new Border { Margin = new Thickness(8, 4, 8, 4), Width = 32, Height = 1 };
            var root = HostSkin.Follow(new Border { Padding = new Thickness(12), Child = inner });

            Assert.True(BindingOperations.IsDataBound(root, Border.PaddingProperty));
            Assert.True(BindingOperations.IsDataBound(inner, FrameworkElement.MarginProperty));
            Assert.True(BindingOperations.IsDataBound(inner, FrameworkElement.WidthProperty));
            Assert.False(BindingOperations.IsDataBound(inner, FrameworkElement.HeightProperty)); // a hairline stays
            Assert.Equal(new Thickness(8, 4, 8, 4), inner.Margin);
            Assert.Equal(32, inner.Width);

            var text = new TextBlock().Token(TextBlock.FontSizeProperty, HostTypography.FontSize10);
            Assert.NotNull(text);
        });

    [Fact]
    public void The_sdk_and_its_wpf_helpers_have_one_version()
    {
        var sdk = typeof(Denon.App.PluginSdk.IDenonPlugin).Assembly.GetName();
        var wpf = typeof(HostTheme).Assembly.GetName();

        Assert.Equal(PluginHostService.SdkAssemblyName, sdk.Name);
        Assert.Equal(PluginHostService.SdkWpfAssemblyName, wpf.Name);
        Assert.Equal(sdk.Version, wpf.Version);
    }

    [Fact]
    public void A_plugin_that_uses_the_wpf_helpers_needs_their_sdk_version()
    {
        // This test assembly references both, like a plugin with a dashboard.
        var needed = PluginHostService.RequiredSdkVersion(typeof(PluginSdkWpfTests).Assembly);

        Assert.Equal(typeof(HostTheme).Assembly.GetName().Version, needed);
        Assert.Null(PluginHostService.RequiredSdkVersion(typeof(object).Assembly));
    }

    private static HashSet<string> Constants(Type type) =>
        type.GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(static f => f.IsLiteral)
            .Select(static f => (string)f.GetRawConstantValue()!)
            .ToHashSet(StringComparer.Ordinal);

    private static HashSet<string> Keys(string file) =>
        XKey().Matches(File.ReadAllText(Path.Combine(Themes, file))).Select(static m => m.Groups[1].Value).ToHashSet(StringComparer.Ordinal);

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

        throw new InvalidOperationException("Repository root (DenonDesktop.slnx) not found.");
    }

    [GeneratedRegex("x:Key=\"([^\"{}]+)\"")]
    private static partial Regex XKey();
}
