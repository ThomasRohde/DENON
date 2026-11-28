using System.Net;
using Denon.Plugin.Shared.Discovery;

namespace Denon.Plugin.Chromecast.Cast;

/// <summary>A Cast device or speaker group found by mDNS.</summary>
internal sealed record DiscoveredCastDevice(string Id, string Name, string Model, string Host, int Port)
{
    /// <summary>A speaker group: it runs on one member speaker (the leader), on its own port.</summary>
    public bool IsGroup => MdnsCastDiscovery.IsGroupModel(Model);
}

/// <summary>
/// Finds Google Cast devices ("_googlecast._tcp.local") with the shared DNS-SD browser, and turns the answers into
/// Cast devices. A speaker group ("md=Google Cast Group") is a Cast target of its own: it answers at its leader's
/// address on its own port (not 8009), so a group is kept only with its SRV port. Devices off the LAN are left out.
/// </summary>
internal static class MdnsCastDiscovery
{
    internal const string ServiceName = "_googlecast._tcp.local";

    /// <summary>The model ("md") a speaker group announces.</summary>
    internal const string GroupModel = "Google Cast Group";

    internal static readonly IReadOnlyList<string> ServiceTypes = [ServiceName];

    /// <summary>
    /// Browses for <paramref name="duration"/>. <paramref name="unicastHosts"/> (known Cast hosts) also get the query
    /// straight on port 5353, for a network that drops multicast.
    /// </summary>
    public static async Task<IReadOnlyList<DiscoveredCastDevice>> DiscoverAsync(
        TimeSpan duration,
        CancellationToken cancellationToken,
        IReadOnlyList<IPAddress>? unicastHosts = null) =>
        ToCastDevices(await DnsSdBrowser.BrowseAsync(ServiceTypes, duration, unicastHosts, cancellationToken, CastChannel.IsPrivateLanAddress));

    /// <summary>A record set for Cast answers (link-local addresses count as LAN, as for the Cast channel).</summary>
    internal static DnsSdBrowser.RecordSet NewRecordSet() => new(ServiceTypes, CastChannel.IsPrivateLanAddress);

    internal static bool IsGroupModel(string? model) => string.Equals(model, GroupModel, StringComparison.OrdinalIgnoreCase);

    internal static IReadOnlyList<DiscoveredCastDevice> ToCastDevices(IEnumerable<DnsSdService> services)
    {
        var result = new List<DiscoveredCastDevice>();
        foreach (var service in services)
        {
            var model = service.Txt.GetValueOrDefault("md", "");
            if (service.Address is null)
            {
                continue;
            }

            if (IsGroupModel(model) && service.Port <= 0)
            {
                continue; // Without its SRV port a group cannot be reached: port 8009 is the leader speaker itself.
            }

            var id = service.Txt.GetValueOrDefault("id") is { Length: > 0 } txtId ? txtId : service.Instance;
            var name = service.Txt.GetValueOrDefault("fn") is { Length: > 0 } fn ? fn : service.Instance.Split('.')[0];
            var port = service.Port > 0 ? service.Port : 8009;
            result.Add(new DiscoveredCastDevice(id, name, model, service.Address.ToString(), port));
        }

        return result;
    }
}
