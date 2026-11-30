using Denon.App.PluginSdk;
using Denon.Plugin.SmartTv;
using Xunit;

namespace Denon.App.Core.Tests;

/// <summary>
/// The LG TV actions listed for automations (button, launch app, type text, open a web page) and their dry-run checks;
/// and when the HDMI-CEC wake may replace a cast that still runs on the Chromecast.
/// </summary>
public sealed class TvActionChecksTests
{
    private static IReadOnlyList<string> Check(string action, string name, string value, bool? installed = null) =>
        SmartTvPlugin.CheckTvParameters(action, new Dictionary<string, string> { [name] = value }, _ => installed);

    [Fact]
    public void The_four_actions_are_listed_with_their_parameters()
    {
        var actions = new SmartTvPlugin().GetActions().ToDictionary(a => a.ActionId);

        Assert.True(actions["tv.button"].Parameters.Single(p => p.Name == "button").Required);
        Assert.True(actions["tv.launch_app"].Parameters.Single(p => p.Name == "appId").Required);
        Assert.True(actions["tv.type_text"].Parameters.Single(p => p.Name == "text").Required);
        Assert.True(actions["tv.open_url"].Parameters.Single(p => p.Name == "url").Required);
        Assert.All(new[] { "tv.button", "tv.launch_app", "tv.type_text", "tv.open_url" }, id => Assert.Equal(false, actions[id].IsDestructive));
    }

    [Fact]
    public void A_button_the_remote_does_not_have_is_named()
    {
        Assert.Empty(Check("tv.button", "button", "home"));
        Assert.Empty(Check("tv.button", "button", "CHANNELUP"));
        var problem = Assert.Single(Check("tv.button", "button", "HOMEE"));
        Assert.StartsWith("No TV remote button 'HOMEE'. Known:", problem, StringComparison.Ordinal);
    }

    [Fact]
    public void An_app_is_checked_only_once_the_tvs_app_list_is_known()
    {
        Assert.Empty(Check("tv.launch_app", "appId", "netflix", installed: true));
        Assert.Empty(Check("tv.launch_app", "appId", "netflix", installed: null)); // not read yet: nothing to say
        Assert.Equal(["No app 'Nettflix' is installed on the TV."], Check("tv.launch_app", "appId", "Nettflix", installed: false));
    }

    [Theory]
    [InlineData("https://www.dr.dk", true)]
    [InlineData("www.dr.dk", true)]
    [InlineData("http://localhost:8080/x", true)]
    [InlineData("dr", false)]
    [InlineData("ftp://files.example.com", false)]
    [InlineData("javascript:alert(1)", false)]
    public void A_web_address_must_be_one(string url, bool ok) =>
        Assert.Equal(ok, Check("tv.open_url", "url", url).Count == 0);

    [Theory]
    [InlineData("com.webos.app.hdmi1", "com.webos.app.hdmi1", true)]   // the Chromecast took its input back
    [InlineData("com.webos.app.hdmi2", "com.webos.app.hdmi1", false)]  // another input the user picked stays
    [InlineData("com.webos.app.hdmi2", null, true)]                    // its input not known: any HDMI input
    [InlineData("com.webos.app.livetv", "com.webos.app.hdmi1", false)]
    [InlineData("netflix", null, false)]
    public void After_a_cec_wake_only_the_chromecasts_input_is_taken_back(string appId, string? castInput, bool reclaim) =>
        Assert.Equal(reclaim, SmartTvPlugin.IsCastInputReclaim(appId, castInput));

    [Fact]
    public void A_cast_the_user_starts_during_the_hold_is_read_as_casting()
    {
        const string list = """
            [{"id":"a1","name":"Stuen 2","app":"YouTube","isIdleScreen":false},
             {"id":"b2","name":"Bedroom","app":"Backdrop","isIdleScreen":true},
             {"id":"c3","name":"Kitchen","app":null,"isIdleScreen":false},
             {"id":"d4","name":"Office","app":null,"isIdleScreen":false,"connection":"Disconnected"}]
            """;

        Assert.True(SmartTvPlugin.ReadIsCasting(list, "a1"));
        Assert.True(SmartTvPlugin.ReadIsCasting(list, "Stuen 2"));
        Assert.False(SmartTvPlugin.ReadIsCasting(list, "b2"));   // the idle screen is not a cast
        Assert.False(SmartTvPlugin.ReadIsCasting(list, "c3"));
        Assert.Null(SmartTvPlugin.ReadIsCasting(list, "d4"));   // not connected: unknown, not "no cast"
        Assert.Null(SmartTvPlugin.ReadIsCasting(list, "zz"));
        Assert.Null(SmartTvPlugin.ReadIsCasting("not json", "a1"));
    }

    [Fact]
    public void A_tv_that_did_not_answer_wake_on_lan_gets_the_chromecast_sooner()
    {
        Assert.Equal(SmartTvPlugin.WakeOnLanWindow, SmartTvPlugin.WakeOnLanWait(null, tvAnswered: false));   // not known yet
        Assert.Equal(SmartTvPlugin.WakeOnLanWindow, SmartTvPlugin.WakeOnLanWait(true, tvAnswered: false));
        Assert.Equal(SmartTvPlugin.ShortWakeOnLanWindow, SmartTvPlugin.WakeOnLanWait(false, tvAnswered: false));
        // The TV answers on the network now (starting up): Wake-on-LAN works this time and gets its full window.
        Assert.Equal(SmartTvPlugin.WakeOnLanWindow, SmartTvPlugin.WakeOnLanWait(false, tvAnswered: true));
        Assert.True(SmartTvPlugin.ShortWakeOnLanWindow < SmartTvPlugin.WakeOnLanWindow);
    }

    [Theory]
    [InlineData("F4:CA:E7:35:9E:A8", "f4-ca-e7-35-9e-a8", true)]
    [InlineData("F4:CA:E7:35:9E:A8", "F4:CA:E7:35:9E:A9", false)]
    [InlineData("", "", true)]
    public void A_new_mac_address_forgets_the_wake_on_lan_result(string a, string b, bool same) =>
        Assert.Equal(same, SmartTvDashboardViewModel.SameMac(a, b));

    [Fact]
    public void The_live_tv_hold_outlasts_the_chromecasts_reclaims()
    {
        // Seen: the idle Chromecast took the input back 1 s and 16 s after Live TV.
        Assert.True(SmartTvPlugin.LiveTvHoldWindow >= TimeSpan.FromSeconds(30));
        Assert.True(SmartTvPlugin.MaxLiveTvCorrections >= 3);
    }

    [Fact]
    public void The_cec_wake_takes_over_a_cast_only_when_the_denon_is_known_to_be_off()
    {
        var off = PluginReceiverSnapshot.Empty with { IsConnected = true, IsPoweredOn = false };
        var on = off with { IsPoweredOn = true, IsMainZoneOn = true };
        var zone2Only = off with { IsPoweredOn = true }; // the tuner in another room cannot play the cast
        var unknown = PluginReceiverSnapshot.Empty; // not connected: it may be playing the cast

        Assert.True(SmartTvPlugin.MayTakeOverCast(off));
        Assert.True(SmartTvPlugin.MayTakeOverCast(zone2Only));
        Assert.False(SmartTvPlugin.MayTakeOverCast(on));
        Assert.False(SmartTvPlugin.MayTakeOverCast(unknown));
    }
}
