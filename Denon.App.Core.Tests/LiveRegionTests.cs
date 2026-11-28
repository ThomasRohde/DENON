using System.Windows.Automation;
using System.Windows.Controls;
using Denon.App.PluginSdk.Wpf;
using Xunit;

namespace Denon.App.Core.Tests;

/// <summary>LiveRegion.Polite marks a status text as a polite live region and takes the mark off again.</summary>
public sealed class LiveRegionTests
{
    [Fact]
    public void Polite_sets_and_clears_the_live_setting() => RunSta(() =>
    {
        var text = new TextBlock();

        LiveRegion.SetPolite(text, true);
        Assert.Equal(AutomationLiveSetting.Polite, AutomationProperties.GetLiveSetting(text));
        text.Text = "Found 2 receivers"; // not loaded: no event, no failure

        LiveRegion.SetPolite(text, false);
        Assert.Equal(AutomationLiveSetting.Off, AutomationProperties.GetLiveSetting(text));
    });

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
}
