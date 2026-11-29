using System.Collections.Concurrent;
using Denon.Plugin.AppleTv.Protocol.AirPlay;
using Denon.Plugin.AppleTv.Protocol.Companion;
using Denon.Plugin.AppleTv.Protocol.Hap;

namespace Denon.Plugin.AppleTv.Protocol.Mrp;

/// <summary>
/// MRP over the AirPlay remote-control tunnel (pyatv: mrp/protocol.MrpProtocol.start + airplay/mrp_connection).
/// Start: DEVICE_INFO (wait) → SET_CONNECTION_STATE Connected → CLIENT_UPDATES_CONFIG (wait) →
/// GET_KEYBOARD_SESSION (wait). Replies are matched by identifier (field 2). Everything else updates the
/// now-playing tracker.
/// </summary>
internal sealed class MrpClient : IAsyncDisposable
{
    private readonly RemoteControlSession _session;
    private readonly ConcurrentDictionary<string, TaskCompletionSource<ProtoReader>> _pending = new();
    private readonly SortedSet<int> _seenTypes = [];
    private int _closed;

    /// <summary>All MRP message types received so far, including during start-up (diagnostics).</summary>
    public IReadOnlyCollection<int> SeenTypes
    {
        get
        {
            lock (_seenTypes)
            {
                return [.. _seenTypes];
            }
        }
    }

    private MrpClient(RemoteControlSession session)
    {
        _session = session;
        _session.DataChannel.ProtobufReceived += OnProtobuf;
        _session.Closed += OnSessionClosed;
        if (_session.IsClosed)
        {
            OnSessionClosed(null); // it closed before we subscribed
        }
    }

    public MrpNowPlayingTracker NowPlaying { get; } = new();

    /// <summary>The now-playing state may have changed.</summary>
    public event Action<NowPlayingSnapshot>? NowPlayingChanged;

    /// <summary>Every received message type (for diagnostics).</summary>
    public event Action<int>? MessageReceived;

    /// <summary>The link closed. Fires at most once, and not on dispose.</summary>
    public event Action<Exception?>? Closed;

    /// <summary>
    /// True once the link has closed or the client was disposed. Subscribers to <see cref="Closed"/> check this
    /// right after subscribing: the link can drop before they subscribe, and that close is not raised again.
    /// </summary>
    public bool IsClosed => Volatile.Read(ref _closed) != 0;

    /// <summary>Every received message, parsed (diagnostics).</summary>
    public event Action<ProtoReader>? RawMessageReceived;

    /// <summary>The Apple TV's own DEVICE_INFO reply (name, model, OS build).</summary>
    public ProtoReader? DeviceInfo { get; private set; }

    /// <summary>The device's own output device id, for volume (a stereo pair's cluster id, else the device UID).</summary>
    public string? OutputDeviceUid => MrpVolume.OwnDeviceUid(DeviceInfo);

    /// <summary>The device's volume, 0–100, as it last said; null until it says.</summary>
    public double? Volume { get; private set; }

    /// <summary>The device said its volume (0–100).</summary>
    public event Action<double>? VolumeChanged;

    /// <summary>Asks the device for its volume (GET_VOLUME); null when it does not say.</summary>
    public async Task<double?> GetVolumeAsync(CancellationToken cancellationToken)
    {
        if (OutputDeviceUid is not { } uid)
        {
            return null;
        }

        var reply = await SendAndReceiveAsync(id => MrpMessages.GetVolume(id, uid), cancellationToken, TimeSpan.FromSeconds(3));
        if (MrpVolume.ReadResult(reply) is { } volume)
        {
            SetVolume(volume);
            return volume;
        }

        return null;
    }

    /// <summary>Sets the device's volume (0–100). The device confirms with a volume change, which updates <see cref="Volume"/>.</summary>
    public Task SetVolumeAsync(double percent, CancellationToken cancellationToken)
    {
        var uid = OutputDeviceUid ?? throw new CompanionProtocolException("The device did not say its output device id, so its volume cannot be set.");
        return _session.DataChannel.SendProtobufAsync(MrpMessages.SetVolume(uid, percent), cancellationToken);
    }

    private void SetVolume(double volume)
    {
        Volume = volume;
        try
        {
            VolumeChanged?.Invoke(volume);
        }
        catch
        {
        }
    }

    public static async Task<MrpClient> ConnectAsync(
        string host, int airPlayPort, HapCredentials credentials, CompanionIdentity identity, CancellationToken cancellationToken,
        Action<ProtoReader>? onRawMessage = null)
    {
        var session = await RemoteControlSession.ConnectAsync(host, airPlayPort, credentials, identity, cancellationToken);
        var client = new MrpClient(session);
        if (onRawMessage is not null)
        {
            client.RawMessageReceived += onRawMessage; // before start: state arrives during start-up
        }

        try
        {
            await client.StartAsync(identity, cancellationToken);
            return client;
        }
        catch
        {
            await client.DisposeAsync();
            throw;
        }
    }

    /// <summary>MRP over a transiently paired AirPlay session (HomePod).</summary>
    public static async Task<MrpClient> ConnectTransientAsync(
        string host, int airPlayPort, CompanionIdentity identity, CancellationToken cancellationToken,
        Action<ProtoReader>? onRawMessage = null)
    {
        var session = await RemoteControlSession.ConnectTransientAsync(host, airPlayPort, identity, cancellationToken);
        var client = new MrpClient(session);
        if (onRawMessage is not null)
        {
            client.RawMessageReceived += onRawMessage;
        }

        try
        {
            await client.StartAsync(identity, cancellationToken);
            return client;
        }
        catch
        {
            await client.DisposeAsync();
            throw;
        }
    }

    private async Task StartAsync(CompanionIdentity identity, CancellationToken cancellationToken)
    {
        var deviceInfo = await SendAndReceiveAsync(
            id => MrpMessages.DeviceInformation(id, Guid.NewGuid().ToString().ToUpperInvariant(), identity.Name), cancellationToken);
        DeviceInfo = deviceInfo.Message(MrpExtension.DeviceInfo);

        await _session.DataChannel.SendProtobufAsync(MrpMessages.SetConnectionState(), cancellationToken);
        await SendAndReceiveAsync(MrpMessages.ClientUpdatesConfig, cancellationToken);
        await SendAndReceiveAsync(MrpMessages.GetKeyboardSession, cancellationToken);
    }

    /// <summary>
    /// Sends a remote command to the app that plays and waits for SEND_COMMAND_RESULT. Throws when the
    /// Apple TV reports an error (sendError, field 1) or the app refuses it (handlerReturnStatus, field 2).
    /// </summary>
    public async Task SendCommandAsync(MrpCommand command, CancellationToken cancellationToken)
    {
        var reply = await SendAndReceiveAsync(id => MrpMessages.SendCommand(id, command), cancellationToken);
        var result = reply.Message(MrpExtension.SendCommandResult);
        var sendError = result?.Uint(1) ?? 0;
        var handlerStatus = result?.Uint(2) ?? 0;
        if (sendError != 0 || handlerStatus != 0)
        {
            throw new CompanionProtocolException(
                $"The app refused {command}{StatusHint(handlerStatus)} (status {sendError}/{handlerStatus}).");
        }
    }

    /// <summary>
    /// Asks for the playing item of the playback queue (with its artwork) and applies the reply to the
    /// now-playing tracker. Returns the artwork when the reply has one.
    /// </summary>
    public async Task<MrpArtwork?> RequestPlaybackQueueAsync(int location, CancellationToken cancellationToken)
    {
        var reply = await SendAndReceiveAsync(id => MrpMessages.PlaybackQueueRequest(id, location), cancellationToken);
        bool changed;
        try
        {
            changed = NowPlaying.ApplyQueueReply(reply);
        }
        catch (FormatException)
        {
            return null;
        }

        if (changed)
        {
            try
            {
                NowPlayingChanged?.Invoke(NowPlaying.Current);
            }
            catch
            {
            }
        }

        return MrpArtwork.FromQueueReply(reply);
    }

    private static string StatusHint(ulong status) => status switch
    {
        1 => ": no such content",
        2 => " for this program (live programs often cannot pause)",
        10 => ": nothing plays",
        20 => ": device not found",
        _ => string.Empty,
    };

    public async Task<ProtoReader> SendAndReceiveAsync(Func<string, byte[]> build, CancellationToken cancellationToken, TimeSpan? timeout = null)
    {
        var identifier = Guid.NewGuid().ToString().ToUpperInvariant();
        var tcs = new TaskCompletionSource<ProtoReader>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[identifier] = tcs;
        if (IsClosed)
        {
            FailPending(); // closed before or while we registered: do not wait for a reply that cannot come
        }

        try
        {
            await _session.DataChannel.SendProtobufAsync(build(identifier), cancellationToken);
            return await tcs.Task.WaitAsync(timeout ?? TimeSpan.FromSeconds(5), cancellationToken);
        }
        catch (TimeoutException)
        {
            throw new CompanionProtocolException("The Apple TV did not answer an MRP request.");
        }
        finally
        {
            _pending.TryRemove(identifier, out _);
        }
    }

    private void OnProtobuf(byte[] raw)
    {
        ProtoReader message;
        try
        {
            message = new ProtoReader(raw);
        }
        catch (FormatException)
        {
            return;
        }

        var type = (int)(message.Uint(1) ?? 0);
        lock (_seenTypes)
        {
            _seenTypes.Add(type);
        }

        MessageReceived?.Invoke(type);
        try
        {
            RawMessageReceived?.Invoke(message);
        }
        catch
        {
        }

        if (message.String(2) is { } identifier && _pending.TryRemove(identifier, out var waiter))
        {
            waiter.TrySetResult(message);
            return;
        }

        try
        {
            if (MrpVolume.TryReadChange(message, OutputDeviceUid, out var volume))
            {
                SetVolume(volume);
                return;
            }
        }
        catch (FormatException)
        {
            return;
        }

        bool changed;
        try
        {
            changed = NowPlaying.Apply(message);
        }
        catch (FormatException)
        {
            return;
        }

        if (changed)
        {
            try
            {
                NowPlayingChanged?.Invoke(NowPlaying.Current);
            }
            catch
            {
            }
        }
    }

    private void OnSessionClosed(Exception? reason)
    {
        // The flag is set before the event is read, so a late subscriber either sees IsClosed or gets the event.
        if (Interlocked.Exchange(ref _closed, 1) != 0)
        {
            return;
        }

        FailPending();
        try
        {
            Closed?.Invoke(reason);
        }
        catch
        {
        }
    }

    /// <summary>Fails every request still waiting for a reply (the link is gone).</summary>
    private void FailPending()
    {
        foreach (var identifier in _pending.Keys)
        {
            if (_pending.TryRemove(identifier, out var waiter))
            {
                waiter.TrySetException(new CompanionProtocolException("The MRP connection closed."));
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        Interlocked.Exchange(ref _closed, 1); // a dispose is not reported as a close
        FailPending();
        return _session.DisposeAsync();
    }
}
