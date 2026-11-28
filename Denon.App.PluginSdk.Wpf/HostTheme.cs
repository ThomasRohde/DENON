using System.Windows;
using System.Windows.Media;

namespace Denon.App.PluginSdk.Wpf;

/// <summary>
/// Colors and styles from the Denon Desktop theme (the host's Themes/*.xaml), so a plugin follows the app's look.
/// Use the names in <see cref="HostBrushes"/> and <see cref="HostStyles"/>. Font sizes, radii, spacing and sizes
/// follow the skin through <see cref="HostSkin"/>. Without a host (unit tests) a brush is transparent and a style is
/// null.
/// </summary>
public static class HostTheme
{
    /// <summary>The brush of a theme token now (for example <see cref="HostBrushes.TextPrimary"/>).</summary>
    /// <remarks>An element that keeps this brush does not follow a theme switch: use <see cref="Bind"/> for that.</remarks>
    public static Brush Brush(string token) =>
        Application.Current?.TryFindResource(token + "Brush") as Brush ?? Brushes.Transparent;

    /// <summary>
    /// Binds a brush property to a theme token live (<c>SetResourceReference</c>): the element follows a theme switch.
    /// </summary>
    public static void Bind(FrameworkElement element, DependencyProperty property, string token)
    {
        ArgumentNullException.ThrowIfNull(element);
        element.SetResourceReference(property, token + "Brush");
    }

    /// <summary>A style from the host theme (for example <see cref="HostStyles.PrimaryButton"/>); null without a host.</summary>
    public static Style? Style(string key) => Application.Current?.TryFindResource(key) as Style;
}
