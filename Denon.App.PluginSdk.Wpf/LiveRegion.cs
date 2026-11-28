using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;

namespace Denon.App.PluginSdk.Wpf;

/// <summary>
/// A status line that Narrator reads when its text changes. WPF's <c>AutomationProperties.LiveSetting</c> only marks
/// a live region: nothing is read until code raises <c>LiveRegionChanged</c>. <c>LiveRegion.Polite="True"</c> on a
/// <see cref="TextBlock"/> sets the live setting and raises the event after each text change while the text block
/// is loaded. In XAML: <c>xmlns:skin="clr-namespace:Denon.App.PluginSdk.Wpf;assembly=Denon.App.PluginSdk.Wpf"</c>,
/// then <c>&lt;TextBlock Text="{Binding StatusMessage}" skin:LiveRegion.Polite="True" /&gt;</c>.
/// </summary>
public static class LiveRegion
{
    public static readonly DependencyProperty PoliteProperty = DependencyProperty.RegisterAttached(
        "Polite", typeof(bool), typeof(LiveRegion), new PropertyMetadata(false, OnPoliteChanged));

    private static readonly DependencyPropertyDescriptor TextDescriptor =
        DependencyPropertyDescriptor.FromProperty(TextBlock.TextProperty, typeof(TextBlock));

    public static bool GetPolite(DependencyObject element)
    {
        ArgumentNullException.ThrowIfNull(element);
        return (bool)element.GetValue(PoliteProperty);
    }

    public static void SetPolite(DependencyObject element, bool value)
    {
        ArgumentNullException.ThrowIfNull(element);
        element.SetValue(PoliteProperty, value);
    }

    private static void OnPoliteChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not TextBlock text)
        {
            return;
        }

        // The text watch holds the element, so it lives only while the element is loaded (no leak when a page goes).
        text.Loaded -= Watch;
        text.Unloaded -= Unwatch;
        TextDescriptor.RemoveValueChanged(text, Announce);

        if (e.NewValue is true)
        {
            AutomationProperties.SetLiveSetting(text, AutomationLiveSetting.Polite);
            text.Loaded += Watch;
            text.Unloaded += Unwatch;
            if (text.IsLoaded)
            {
                TextDescriptor.AddValueChanged(text, Announce);
            }
        }
        else
        {
            text.ClearValue(AutomationProperties.LiveSettingProperty);
        }
    }

    private static void Watch(object sender, RoutedEventArgs e)
    {
        TextDescriptor.RemoveValueChanged(sender, Announce);
        TextDescriptor.AddValueChanged(sender, Announce);
    }

    private static void Unwatch(object sender, RoutedEventArgs e) => TextDescriptor.RemoveValueChanged(sender, Announce);

    private static void Announce(object? sender, EventArgs e)
    {
        if (sender is not TextBlock text || string.IsNullOrWhiteSpace(text.Text) ||
            !AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged))
        {
            return;
        }

        (UIElementAutomationPeer.FromElement(text) ?? UIElementAutomationPeer.CreatePeerForElement(text))
            ?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }
}
