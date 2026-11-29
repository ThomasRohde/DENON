namespace Denon.Plugin.SmartTv;

/// <summary>
/// Decides the TV's on/standby events from the stream of live states. With Quick Start+ an LG TV stays connected in
/// "Active Standby", and a Wake-on-LAN boot reports "Unknown" (just connected), then "Suspend", then "Active". So:
/// <list type="bullet">
/// <item>"Unknown" decides nothing: the last reported value stands until the TV says what it is.</item>
/// <item>A wake from a standby seen on the same connection is a power-on (the remote's power button), but only once
/// per power-on: a reconnect's first app already counted as one.</item>
/// </list>
/// </summary>
internal sealed class TvPowerTracker
{
    private bool _reportedOn;
    private bool _powerOnReported;
    private DateTimeOffset _offAt = DateTimeOffset.MinValue;
    private bool _offWasDrop;

    /// <summary>The last on/standby value reported.</summary>
    public bool ReportedOn => _reportedOn;

    /// <summary>
    /// The last "on" was a real power-on: the TV came out of a standby it reported on its connection, or it was gone
    /// for at least <paramref name="gap"/>. A short network drop while the TV stayed on is not one.
    /// </summary>
    public bool WasPowerOn(DateTimeOffset now, TimeSpan gap) =>
        _reportedOn && (!_offWasDrop || now - _offAt >= gap);

    /// <summary>One state change. Returns the new on value when it changed (else null), and whether this step woke
    /// the TV on the same connection, so the next app counts as a power-on.</summary>
    public (bool? PowerChangedTo, bool WokeOnSameConnection) Step(LgTvLiveState prev, LgTvLiveState state, DateTimeOffset now)
    {
        bool? known = !state.IsConnected ? false
            : IsUnknown(state.PowerState) ? null
            : !SmartTvPlugin.IsStandbyPowerState(state.PowerState);

        if (!state.IsConnected ||
            (prev.IsConnected && IsKnownOn(prev) && SmartTvPlugin.IsStandbyPowerState(state.PowerState)))
        {
            _powerOnReported = false; // Went down: the next wake is a new power-on.
        }

        var woke = !_powerOnReported && prev.IsConnected && state.IsConnected &&
                   SmartTvPlugin.IsStandbyPowerState(prev.PowerState) && known == true;

        if (known == false && state.IsConnected)
        {
            // The TV says it is in standby (also after a drop already counted as off): a wake from here is a
            // real power-on, however soon it comes.
            _offWasDrop = false;
        }

        bool? changedTo = null;
        if (known is { } on && on != _reportedOn)
        {
            _reportedOn = on;
            changedTo = on;
            if (!on)
            {
                _offAt = now;
                _offWasDrop = !state.IsConnected; // gone from the network, not a standby the TV reported
            }
        }

        return (changedTo, woke);
    }

    /// <summary>An app.changed with fromAppId "" (a power-on) went out on this connection.</summary>
    public void MarkPowerOnReported() => _powerOnReported = true;

    private static bool IsKnownOn(LgTvLiveState s) =>
        s.IsConnected && !IsUnknown(s.PowerState) && !SmartTvPlugin.IsStandbyPowerState(s.PowerState);

    private static bool IsUnknown(string? powerState) =>
        string.IsNullOrWhiteSpace(powerState) || powerState.Equals("Unknown", StringComparison.OrdinalIgnoreCase);
}
