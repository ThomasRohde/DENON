using System.Text.RegularExpressions;
using Xunit;

namespace Denon.App.Core.Tests;

/// <summary>
/// Volume is shown and said as the receiver's 0–98 number. Only the Deck's readout offers dB, as a switch the user
/// picks (Primary dB readout); the Brain page, the room brain, the MCP replies and Insights give the number alone.
/// </summary>
public sealed partial class VolumeNumberTextTests
{
    private static readonly string Root = FindRepoRoot();

    public static TheoryData<string> NumberOnlyFiles() =>
    [
        "Denon.App.Core/Mcp/RoomIntelligenceService.cs",
        "Denon.App.Core/Mcp/DenonMcpServer.Tools.cs",
        "Denon.App.Core/Mcp/DenonMcpServer.Apps.cs",
        "Denon.App.Core/Insights/ActivityFeed.cs",
        "Denon.App.Core/Insights/InsightsReport.cs",
        "Denon.App.Desktop/ViewModels/MainViewModel.Mcp.cs",
        "Denon.App.Desktop/Insights/insights.js",
        "Denon.App.Core/Mcp/Apps/insights.html",
        "Denon.App.Core/Mcp/Apps/now-playing.html",
    ];

    [Theory]
    [MemberData(nameof(NumberOnlyFiles))]
    public void Volume_text_has_no_decibels(string file)
    {
        var text = File.ReadAllText(Path.Combine(Root, file));
        Assert.DoesNotContain("FormatDecibels(", text, StringComparison.Ordinal);

        // The sub and dialogue trims are in dB on the receiver too: they are levels, not the volume.
        var lines = text.Split('\n').Where(l => !l.Contains("Trim", StringComparison.Ordinal) && DecibelText().IsMatch(l)).ToList();
        Assert.True(lines.Count == 0, "Volume in dB: " + string.Join(" | ", lines.Select(l => l.Trim())));
    }

    [Fact]
    public void The_late_night_hint_gives_whole_numbers()
    {
        var text = File.ReadAllText(Path.Combine(Root, "Denon.App.Core/Mcp/RoomIntelligenceService.cs"));
        Assert.DoesNotContain("{status.Volume}.0", text, StringComparison.Ordinal);
        Assert.DoesNotContain("lowering to 34.0", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Server_instructions_name_the_server_as_the_client_config_does()
    {
        // Codex showed tools as mcp__denon_desktop__…, and a resource read for "denon_desktop" failed before it reached
        // the app. The instructions carry a ready read with the name the client config uses.
        var instructions = Denon.App.Core.Mcp.DenonMcpServer.Instructions;
        Assert.Equal("denon-desktop", Denon.App.Core.Mcp.DenonMcpServer.ClientServerName);
        Assert.Contains("read_mcp_resource({server: \"denon-desktop\", uri: \"denon://room/state\"})", instructions, StringComparison.Ordinal);
        Assert.Contains("0-98 number, not in dB", instructions, StringComparison.Ordinal);

        var server = File.ReadAllText(Path.Combine(Root, "Denon.App.Core/Mcp/DenonMcpServer.cs"));
        Assert.Contains("[ClientServerName] = serverEntry", server, StringComparison.Ordinal);
    }

    /// <summary>A number or interpolation followed by " dB" in a string: "-30 dB", "{db} dB".</summary>
    [GeneratedRegex(@"(\d|\})\s?dB\b")]
    private static partial Regex DecibelText();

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
