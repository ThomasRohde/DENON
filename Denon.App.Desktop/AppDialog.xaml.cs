using System.Windows;
using System.Windows.Automation;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using Denon.App.Desktop.Infrastructure.Theming;
using Button = System.Windows.Controls.Button;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;

namespace Denon.App.Desktop;

/// <summary>What a dialog is about; it picks the colour of the dot beside the title.</summary>
public enum AppDialogTone
{
    Question,
    Info,
    Warning,
    Error,
}

/// <summary>
/// The app's own question and notice box, in place of <see cref="System.Windows.MessageBox"/>: it follows the theme
/// and the skin. The buttons say what they do. Enter presses the default button, Escape (or closing the window)
/// picks the cancel button.
/// </summary>
public partial class AppDialog : Window
{
    private readonly int _cancelIndex;
    private int _result;

    private AppDialog(Window? owner, string title, string message, IReadOnlyList<string> buttons, int defaultIndex, int cancelIndex, AppDialogTone tone)
    {
        InitializeComponent();
        if (owner is { IsVisible: true })
        {
            Owner = owner;
        }
        else
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        FitToScreen(owner);
        Title = title;
        TitleText.Text = title;
        MessageText.Text = message;
        AutomationProperties.SetName(this, title);
        AutomationProperties.SetHelpText(this, message);
        ToneDot.SetResourceReference(Shape.FillProperty, tone switch
        {
            AppDialogTone.Warning => "WarningBrush",
            AppDialogTone.Error => "DangerBrush",
            _ => "AccentBrush",
        });

        _cancelIndex = cancelIndex;
        _result = cancelIndex;
        Button? first = null;
        for (var i = 0; i < buttons.Count; i++)
        {
            var index = i;
            var button = new Button { Content = buttons[i], IsDefault = i == defaultIndex };
            button.SetResourceReference(StyleProperty, i == defaultIndex ? "PrimaryButton" : "SecondaryButton");
            SkinBinding.Size(button, MinWidthProperty, 92);
            if (i > 0)
            {
                SkinBinding.Space(button, MarginProperty, 8, 0, 0, 0);
            }

            button.Click += (_, _) =>
            {
                _result = index;
                DialogResult = true;
            };
            ButtonRow.Children.Add(button);
            if (i == defaultIndex)
            {
                first = button;
            }
        }

        Loaded += (_, _) => first?.Focus();
    }

    /// <summary>Shows the dialog and returns the index of the button pressed (the cancel button on Escape or close).</summary>
    public static int Show(
        Window? owner,
        string title,
        string message,
        IReadOnlyList<string> buttons,
        int defaultIndex = 0,
        int cancelIndex = -1,
        AppDialogTone tone = AppDialogTone.Question)
    {
        if (buttons.Count == 0)
        {
            throw new ArgumentException("A dialog needs at least one button.", nameof(buttons));
        }

        var dialog = new AppDialog(owner ?? ActiveWindow(), title, message, buttons, defaultIndex,
            cancelIndex < 0 ? buttons.Count - 1 : cancelIndex, tone);
        dialog.ShowDialog();
        return dialog._result;
    }

    /// <summary>A dialog that is not shown yet, for the screenshot capture (--capture-dialog).</summary>
    internal static AppDialog Preview(string title, string message, IReadOnlyList<string> buttons) =>
        new(null, title, message, buttons, defaultIndex: 0, cancelIndex: buttons.Count - 1, AppDialogTone.Question);

    /// <summary>A question with a confirm and a cancel button; true when the user confirmed.</summary>
    public static bool Confirm(Window? owner, string title, string message, string confirmText, string cancelText = "Cancel",
        AppDialogTone tone = AppDialogTone.Question) =>
        Show(owner, title, message, [confirmText, cancelText], defaultIndex: 0, cancelIndex: 1, tone) == 0;

    /// <summary>A notice with one OK button.</summary>
    public static void Notice(Window? owner, string title, string message, AppDialogTone tone = AppDialogTone.Info) =>
        Show(owner, title, message, ["OK"], defaultIndex: 0, cancelIndex: 0, tone);

    /// <summary>
    /// Caps the window at the work area of the owner's screen (the primary screen without an owner), so a long message
    /// scrolls inside the card and the buttons stay on screen.
    /// </summary>
    private void FitToScreen(Window? owner)
    {
        var workHeight = SystemParameters.WorkArea.Height;
        if (owner is not null && new WindowInteropHelper(owner).Handle is var handle && handle != IntPtr.Zero)
        {
            var pixels = System.Windows.Forms.Screen.FromHandle(handle).WorkingArea.Height;
            workHeight = pixels / VisualTreeHelper.GetDpi(owner).DpiScaleY;
        }

        MaxHeight = Math.Max(200, workHeight - 24);
    }

    private static Window? ActiveWindow()
    {
        var app = System.Windows.Application.Current;
        return app?.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive) ?? app?.MainWindow;
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            _result = _cancelIndex;
            e.Handled = true;
            DialogResult = false;
        }
    }

    private void Card_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }
}
