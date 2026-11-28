namespace Denon.Plugin.SmartTv;

/// <summary>
/// Shipped logo overrides: channel names that the name rules cannot match to their tv-logos file, because the file has
/// another name or lies in another country's folder. Each value is a file's path in the collection. It counts only
/// when the name rules find no logo in the region's folders, and a pin in the user's own <c>ChannelLogoOverrides</c>
/// wins over this table.
/// <para>
/// Danish cable names with no logo in tv-logos at all (checked 2026-11-29): Infokanalen, Lokal infokanal,
/// Eventkanalen, Kanal Hovedstaden/Tegnsprog (local and info channels).
/// </para>
/// </summary>
public static class ChannelLogoPins
{
    public static IReadOnlyDictionary<string, string> Shipped { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        // Danish cable (YouSee/Norlys) names. The Viaplay Sport channels share the Nordic brand logo (no numbered file).
        ["Viaplay Sport 1"] = "countries/nordic/sweden/viaplay-sport-se.png",
        ["Viaplay Sport 2"] = "countries/nordic/sweden/viaplay-sport-se.png",
        ["Viaplay Sport 3"] = "countries/nordic/sweden/viaplay-sport-se.png",
        ["Discovery ID"] = "countries/nordic/denmark/investigation-discovery-dk.png",
        ["MyZen TV"] = "countries/netherlands/my-zen-tv-nl.png",
        ["HISTORY2"] = "countries/united-states/history-channel-2-us.png",
        ["CNBC"] = "countries/world-europe/cnbc-eu.png",
        ["Bloomberg News"] = "countries/united-states/bloomberg-television-us.png",
        ["Mezzo"] = "countries/france/mezzo-fr.png",
        ["France 2"] = "countries/france/france-2-fr.png",
        ["Rai 1"] = "countries/italy/rai-1-it.png",
        ["Blue Hustler"] = "countries/poland/blue-hustler-pl.png",
    };

    /// <summary>The shipped logo file for a channel name, or null.</summary>
    public static ChannelLogoMatcher.LogoFile? Find(string channelName)
    {
        if (!Shipped.TryGetValue(channelName.Trim(), out var path))
        {
            return null;
        }

        var slash = path.LastIndexOf('/');
        return new ChannelLogoMatcher.LogoFile(path[..slash], path[(slash + 1)..]);
    }
}
