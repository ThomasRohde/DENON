using System.Xml.Linq;
using Xunit;

namespace Denon.App.Core.Tests;

/// <summary>
/// Screen-reader names on the pages (Settings, Scenes, Stations, Cast, Plugins and the plugin dashboards). WPF names a
/// button only from plain text content (a string or a single TextBlock): a button that shows a symbol, an icon or a
/// panel of icon and text has no name for Narrator unless AutomationProperties.Name is set. Inputs and lists have no
/// name of their own at all; their label beside them is a separate element.
/// </summary>
public sealed class AccessibilityNameScanTests
{
    private const string Presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";

    private static readonly string Root = FindRepoRoot();

    // Controls a user reaches with Tab that take no name from their content.
    private static readonly HashSet<string> Inputs =
        ["TextBox", "PasswordBox", "ComboBox", "Slider", "ListBox", "ListView", "DataGrid", "TreeView"];

    // Controls named by their content when it is plain text.
    private static readonly HashSet<string> ContentControls =
        ["Button", "RepeatButton", "ToggleButton", "CheckBox", "RadioButton"];

    public static TheoryData<string> Pages =>
    [
        "Denon.App.Desktop/Views/SettingsView.xaml",
        "Denon.App.Desktop/Views/ScenesAcousticsView.xaml",
        "Denon.App.Desktop/Views/StationsStreamsView.xaml",
        "Denon.App.Desktop/Views/CastRemoteView.xaml",
        "Denon.App.Desktop/Views/PluginsView.xaml",
        "Denon.App.Desktop/Views/YouTubeMusicView.xaml",
        "Denon.Plugin.HomeAssistant/HomeAssistantDashboardView.xaml",
        "Denon.Plugin.PhilipsHue/Views/HueDashboardView.xaml",
        "Denon.Plugin.SmartTv/SmartTvDashboardView.xaml",
    ];

    [Theory]
    [MemberData(nameof(Pages))]
    public void Every_control_on_the_page_has_a_screen_reader_name(string file)
    {
        var doc = XDocument.Load(Path.Combine(Root, file), LoadOptions.SetLineInfo);
        var unnamed = doc.Descendants()
            .Where(e => e.Name.NamespaceName == Presentation)
            .Where(e => Inputs.Contains(e.Name.LocalName) || ContentControls.Contains(e.Name.LocalName))
            .Where(e => !InsideControlTemplate(e))
            .Where(e => !HasName(e))
            .Select(e => $"{file}:{((System.Xml.IXmlLineInfo)e).LineNumber}: <{e.Name.LocalName}>")
            .ToList();

        Assert.True(unnamed.Count == 0,
            "Give these controls AutomationProperties.Name (or LabeledBy):\n" + string.Join("\n", unnamed));
    }

    [Theory]
    [InlineData("Denon.App.Desktop/Views/SettingsView.xaml")]
    [InlineData("Denon.App.Desktop/Views/ScenesAcousticsView.xaml")]
    [InlineData("Denon.App.Desktop/Views/StationsStreamsView.xaml")]
    [InlineData("Denon.App.Desktop/Views/CastRemoteView.xaml")]
    [InlineData("Denon.App.Desktop/Views/PluginsView.xaml")]
    public void Each_page_announces_its_status_text(string file)
    {
        var text = File.ReadAllText(Path.Combine(Root, file));
        Assert.Contains("AutomationProperties.LiveSetting=\"Polite\"", text);
    }

    private static bool HasName(XElement e)
    {
        if (e.Attributes().Any(a => a.Name.LocalName is "AutomationProperties.Name" or "AutomationProperties.LabeledBy"))
        {
            return true;
        }

        if (!ContentControls.Contains(e.Name.LocalName))
        {
            return false;
        }

        // Content="Save" or Content="{Binding Label}" (a text binding).
        var content = e.Attribute("Content")?.Value;
        if (content is not null)
        {
            return content.StartsWith('{') || content.Any(char.IsLetter);
        }

        // <Button>Save</Button>
        var text = string.Concat(e.Nodes().OfType<XText>().Select(t => t.Value)).Trim();
        if (text.Any(char.IsLetter))
        {
            return true;
        }

        // <Button><TextBlock Text="Save" /></Button>, or the same inside <Button.Content>.
        var children = e.Elements().Where(c => !c.Name.LocalName.Contains('.')).ToList();
        var contentProperty = e.Element(XName.Get(e.Name.LocalName + ".Content", Presentation));
        if (contentProperty is not null)
        {
            children = contentProperty.Elements().ToList();
        }

        return children is [{ Name.LocalName: "TextBlock" or "AccessText" } only]
            && (only.Attribute("Text") is not null || only.Nodes().OfType<XText>().Any() || only.Elements().Any());
    }

    private static bool InsideControlTemplate(XElement e) =>
        e.Ancestors().Any(a => a.Name.LocalName is "ControlTemplate" or "Style");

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
}
