using System.Net;
using System.Net.Sockets;

namespace Denon.Plugin.Shared.Discovery;

/// <summary>A TXT record that a device sent on the mDNS group (an announcement, or an answer to someone's query).</summary>
/// <param name="Instance">The full instance name, for example <c>Living Room._airplay._tcp.local</c>.</param>
/// <param name="Type">The service type, for example <c>_airplay._tcp.local</c>.</param>
internal sealed record DnsSdTxtUpdate(string Instance, string Type, IReadOnlyDictionary<string, string> Txt, IPAddress Sender);

/// <summary>
/// Listens to the mDNS group (224.0.0.251:5353) without asking anything, and reports each TXT record of the wanted
/// service types. A device announces its records again when one changes (RFC 6762 8.4), so a plugin hears a change
/// (a stereo pair's new leader) within seconds instead of at its next discovery pass.
/// The port is shared with the Windows mDNS responder and other apps (address reuse). A network that drops
/// multicast brings nothing: the plugin's discovery passes stay the fallback.
/// </summary>
internal sealed class DnsSdListener : IDisposable
{
    private static readonly IPAddress Group = IPAddress.Parse("224.0.0.251");

    private readonly Socket _socket;
    private readonly IReadOnlyList<string> _types;
    private readonly Action<DnsSdTxtUpdate> _onTxt;
    private readonly Func<IPAddress, bool> _isLanAddress;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;

    private DnsSdListener(Socket socket, IReadOnlyList<string> types, Action<DnsSdTxtUpdate> onTxt, Func<IPAddress, bool> isLanAddress)
    {
        _socket = socket;
        _types = types;
        _onTxt = onTxt;
        _isLanAddress = isLanAddress;
        _loop = Task.Run(ReceiveLoopAsync);
    }

    /// <summary>
    /// Starts listening on every active private IPv4 interface, or returns null (and the reason) when the port or the
    /// group cannot be joined. <paramref name="onTxt"/> runs on the receive loop: keep it short.
    /// </summary>
    public static DnsSdListener? Start(
        IReadOnlyList<string> serviceTypes,
        Action<DnsSdTxtUpdate> onTxt,
        out string? error,
        Func<IPAddress, bool>? isLanAddress = null)
    {
        isLanAddress ??= DnsSdBrowser.IsPrivateLanAddress;
        error = null;
        Socket? socket = null;
        try
        {
            socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { ExclusiveAddressUse = false };
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            socket.Bind(new IPEndPoint(IPAddress.Any, 5353));
            var joined = 0;
            foreach (var address in DnsSdBrowser.GetLocalIPv4Addresses(isLanAddress))
            {
                try
                {
                    socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership, new MulticastOption(Group, address));
                    joined++;
                }
                catch (SocketException)
                {
                    // Another interface may still work.
                }
            }

            if (joined == 0)
            {
                error = "no private LAN interface joined the mDNS group";
                socket.Dispose();
                return null;
            }

            return new DnsSdListener(socket, serviceTypes, onTxt, isLanAddress);
        }
        catch (SocketException ex)
        {
            error = ex.Message;
            socket?.Dispose();
            return null;
        }
    }

    /// <summary>The TXT records of <paramref name="serviceTypes"/> in one mDNS packet.</summary>
    internal static IReadOnlyList<DnsSdTxtUpdate> ReadTxtUpdates(byte[] packet, IPAddress sender, IReadOnlyList<string> serviceTypes)
    {
        var records = new DnsSdBrowser.RecordSet(serviceTypes, static _ => true);
        DnsSdBrowser.ParsePacket(packet, sender, records);
        var updates = new List<DnsSdTxtUpdate>();
        foreach (var (instance, txt) in records.Texts)
        {
            if (serviceTypes.FirstOrDefault(t => instance.EndsWith("." + t, StringComparison.OrdinalIgnoreCase)) is { } type)
            {
                updates.Add(new DnsSdTxtUpdate(instance, type, txt, sender));
            }
        }

        return updates;
    }

    public void Dispose()
    {
        _stop.Cancel();
        _socket.Dispose();
        try
        {
            _loop.Wait(TimeSpan.FromSeconds(1));
        }
        catch
        {
        }

        _stop.Dispose();
    }

    private async Task ReceiveLoopAsync()
    {
        var buffer = new byte[9000];
        EndPoint any = new IPEndPoint(IPAddress.Any, 0);
        while (!_stop.IsCancellationRequested)
        {
            SocketReceiveFromResult result;
            try
            {
                result = await _socket.ReceiveFromAsync(buffer, SocketFlags.None, any, _stop.Token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
            {
                return;
            }
            catch (SocketException)
            {
                // A reset from one send of someone else's; the next packet still comes.
                continue;
            }

            if (result.RemoteEndPoint is not IPEndPoint { Address: var sender } || !_isLanAddress(sender))
            {
                continue;
            }

            foreach (var update in ReadTxtUpdates(buffer[..result.ReceivedBytes], sender, _types))
            {
                try
                {
                    _onTxt(update);
                }
                catch
                {
                    // The plugin's handler must not stop the listener.
                }
            }
        }
    }
}
