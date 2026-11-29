using System.IO;
using Denon.App.Core.Heos;
using Denon.App.Core.Plugins;
using Denon.App.Core.Services;
using Denon.App.PluginSdk;
using Xunit;

namespace Denon.App.Core.Tests;

/// <summary>A plugin's notification (SDK 2.8 <c>Notify</c>) reaches the desktop, also one raised while the app starts.</summary>
public sealed class PluginNotificationTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "denon-notify-" + Guid.NewGuid().ToString("N"));

    public PluginNotificationTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_tempDir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private sealed class NullLogger : IPluginLogger
    {
        public void Info(string message)
        {
        }

        public void Warning(string message)
        {
        }

        public void Error(string message, Exception? exception = null)
        {
        }
    }

    [Fact]
    public async Task A_notification_before_anyone_listens_reaches_the_first_listener()
    {
        var log = new AppLogStore(Path.Combine(_tempDir, "n.log"));
        var store = new AppSettingsStore(log, Path.Combine(_tempDir, "n-settings.json"));
        await store.InitializeAsync();
        using var bus = new RoomEventBus(log);
        await using var telemetry = new EventTelemetryLog(store, log, bus, Path.Combine(_tempDir, "n-events"));
        var state = new ReceiverStateStore();
        var controller = new ReceiverController(new HeosClient(), new DenonAvrClient(), store, state, telemetry, log);
        await using var host = new PluginHostService([], store, state, controller, telemetry, log);

        // A reminder due while the app starts: the tray does not listen yet.
        host.RaiseNotification("smart-tv", new NullLogger(), "TV reminder", "Barnaby starts at 14:55 on DR1.");
        host.RaiseNotification("smart-tv", new NullLogger(), "  ", "");

        var seen = new List<string>();
        host.PluginNotified += (id, title, message) => seen.Add($"{id}|{title}|{message}");
        Assert.Equal(["smart-tv|TV reminder|Barnaby starts at 14:55 on DR1."], seen);

        // Later ones go straight through; the kept one is not given twice.
        host.RaiseNotification("smart-tv", new NullLogger(), "TV reminder", new string('x', 300));
        Assert.Equal(2, seen.Count);
        Assert.Equal(256, seen[1].Split('|')[2].Length);
    }
}
