using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using UserControl = System.Windows.Controls.UserControl;

namespace Denon.App.Desktop.Views;

/// <summary>Plugins page: plugin switcher, the active plugin dashboard and its actions.</summary>
public partial class PluginsView : UserControl
{
    public PluginsView()
    {
        InitializeComponent();
    }

    /// <summary>An action form that opens scrolls into view in the actions drawer.</summary>
    private void OnActionFormVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is true && sender is FrameworkElement form)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => form.BringIntoView());
        }
    }
}
