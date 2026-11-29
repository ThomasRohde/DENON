using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Xunit;

namespace Denon.App.Core.Tests;

/// <summary>
/// The menus (ContextMenu, MenuItem, Separator, submenus, the disabled state) are drawn by the app's own templates in
/// every theme and skin, so none falls back to the light Windows menu.
/// </summary>
public sealed partial class MenuTemplateTests
{
    private static readonly string Root = FindRepoRoot();

    public static TheoryData<string, string> ThemesAndSkins()
    {
        var data = new TheoryData<string, string>();
        foreach (var palette in new[] { "Dark", "Light" })
        {
            foreach (var skin in new[] { "Default", "Compact", "HiFi", "Large" })
            {
                data.Add(palette, skin);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(ThemesAndSkins))]
    public void Context_menus_use_the_app_templates(string palette, string skin) => RunSta(() =>
    {
        var resources = ThemeStack(palette, skin);
        var copy = new MenuItem { Header = "Copy", InputGestureText = "Ctrl+C" };
        var off = new MenuItem { Header = "Paste", IsEnabled = false };
        var check = new MenuItem { Header = "Shuffle", IsCheckable = true, IsChecked = true };
        var separator = new Separator();
        var more = new MenuItem { Header = "More" };
        more.Items.Add(new MenuItem { Header = "Inside" });

        var menu = new ContextMenu { Resources = resources };
        foreach (var item in new object[] { copy, off, check, separator, more })
        {
            menu.Items.Add(item);
        }

        menu.Measure(new Size(400, 400));
        menu.Arrange(new Rect(0, 0, 400, 400));

        Assert.Same(resources[typeof(ContextMenu)], menu.Style);
        Assert.Equal(ColorOf(resources, "Ink03Brush"), ((SolidColorBrush)menu.Background).Color);

        var submenuTemplate = resources["MenuItemSubmenuTemplate"];
        foreach (var item in new[] { copy, off, check, more })
        {
            Assert.Same(submenuTemplate, item.Template);
        }

        Assert.Equal(MenuItemRole.SubmenuHeader, more.Role);
        Assert.NotNull(more.Template.FindName("PART_Popup", more));
        Assert.Same(resources[MenuItem.SeparatorStyleKey], separator.Style);
        Assert.Equal(ColorOf(resources, "TextDisabledBrush"), ((SolidColorBrush)off.Foreground).Color);
        Assert.Equal(ColorOf(resources, "TextPrimaryBrush"), ((SolidColorBrush)copy.Foreground).Color);
        Assert.Equal(Visibility.Visible, ((FrameworkElement)check.Template.FindName("CheckMark", check)).Visibility);
    });

    [Theory]
    [MemberData(nameof(ThemesAndSkins))]
    public void Text_and_password_boxes_get_the_app_menu_not_WPFs(string palette, string skin) => RunSta(() =>
    {
        // WPF's own text box menu is a private ContextMenu subclass: an implicit ContextMenu style never reaches it.
        var resources = ThemeStack(palette, skin);
        var box = new TextBox { Resources = resources };
        var other = new TextBox { Resources = resources };
        var password = new PasswordBox { Resources = resources };

        var menu = box.ContextMenu;
        Assert.NotNull(menu);
        Assert.Equal(typeof(ContextMenu), menu.GetType());
        Assert.NotSame(menu, other.ContextMenu);
        Assert.Equal(typeof(ContextMenu), password.ContextMenu?.GetType());

        var items = menu.Items.Cast<MenuItem>().ToList();
        Assert.Equal([ApplicationCommands.Cut, ApplicationCommands.Copy, ApplicationCommands.Paste], items.Select(i => i.Command));
        Assert.All(items, i => Assert.Equal(typeof(MenuItem), i.GetType()));

        menu.Resources = resources;
        menu.Measure(new Size(400, 400));
        menu.Arrange(new Rect(0, 0, 400, 400));
        Assert.Same(resources[typeof(ContextMenu)], menu.Style);
        Assert.Equal(ColorOf(resources, "Ink03Brush"), ((SolidColorBrush)menu.Background).Color);
        Assert.All(items, i => Assert.Same(resources["MenuItemSubmenuTemplate"], i.Template));
        Assert.Equal("Cut", items[0].Header);
        Assert.Equal("Ctrl+X", items[0].InputGestureText);
    });

    [Fact]
    public void A_plain_items_control_is_no_tab_stop_but_a_list_box_is() => RunSta(() =>
    {
        // A row of chips is reached through its buttons; the control around them had a dotted focus box of its own.
        var resources = ThemeStack("Dark", "Default");
        Assert.False(new ItemsControl { Resources = resources }.Focusable);
        Assert.True(new ListBox { Resources = resources }.Focusable);
    });

    /// <summary>
    /// The app's theme stack in App.xaml order: palette, brushes, skin, icons, control styles. Brushes.xaml finds its
    /// colors through the running Application, which a test has not got, so its solid brushes are built here from the
    /// same color keys (the menus use no gradient).
    /// </summary>
    private static ResourceDictionary ThemeStack(string palette, string skin)
    {
        _ = System.IO.Packaging.PackUriHelper.UriSchemePack; // registers pack://
        var colors = Load($"Palettes/{palette}");
        var brushes = new ResourceDictionary();
        foreach (Match m in SolidBrush().Matches(File.ReadAllText(Path.Combine(Root, "Denon.App.Desktop", "Themes", "Brushes.xaml"))))
        {
            brushes[m.Groups["key"].Value] = new SolidColorBrush((Color)colors[m.Groups["color"].Value]);
        }

        var stack = new ResourceDictionary();
        stack.MergedDictionaries.Add(colors);
        stack.MergedDictionaries.Add(brushes);
        stack.MergedDictionaries.Add(Load($"Skins/{skin}"));
        stack.MergedDictionaries.Add(Load("Icons"));
        stack.MergedDictionaries.Add(Load("Styles"));
        return stack;
    }

    private static ResourceDictionary Load(string path) => new()
    {
        Source = new Uri($"pack://application:,,,/Denon.App.Desktop;component/Themes/{path}.xaml", UriKind.Absolute),
    };

    private static Color ColorOf(ResourceDictionary resources, string key) => ((SolidColorBrush)resources[key]).Color;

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

    [GeneratedRegex("""<SolidColorBrush[^>]*x:Key="(?<key>\w+)"[^>]*Color="\{StaticResource (?<color>\w+)\}""")]
    private static partial Regex SolidBrush();
}
