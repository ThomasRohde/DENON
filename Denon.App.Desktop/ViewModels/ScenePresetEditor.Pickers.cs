using System.Collections.ObjectModel;
using Denon.App.Core.Models;
using Denon.App.Desktop.Infrastructure;

namespace Denon.App.Desktop.ViewModels;

/// <summary>One row of a scene editor picker. An empty <see cref="Code"/> is "No change".</summary>
public sealed record ScenePickerOption(string Code, string DisplayName);

/// <summary>A HEOS player chip in the scene editor: lit when the scene groups it with this receiver.</summary>
public sealed class SceneHeosPlayerChoice : ObservableObject
{
    private readonly Action<SceneHeosPlayerChoice, bool> _onToggled;
    private bool _isSelected;

    internal SceneHeosPlayerChoice(
        string name,
        int? playerId,
        string defaultValue,
        string? savedValue,
        Action<SceneHeosPlayerChoice, bool> onToggled)
    {
        Name = name;
        PlayerId = playerId;
        DefaultValue = defaultValue;
        Value = savedValue ?? defaultValue;
        var isSelected = savedValue is not null;
        _isSelected = isSelected;
        _onToggled = onToggled;
        ToggleCommand = new RelayCommand(_ => IsSelected = !IsSelected);
    }

    public string Name { get; }

    /// <summary>The HEOS player id, or null for a saved name that no player on the network has now.</summary>
    public int? PlayerId { get; }

    /// <summary>False for a saved name that no player on the network has now. The scene still asks for it.</summary>
    public bool IsKnown => PlayerId is not null;

    /// <summary>What the scene saves for this player: the saved text (a name or an id), or <see cref="DefaultValue"/> when picked here.</summary>
    internal string Value { get; set; }

    /// <summary>The name, or the player id when another player has the same name (a name would group the first one).</summary>
    internal string DefaultValue { get; }

    public RelayCommand ToggleCommand { get; }

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (SetProperty(ref _isSelected, value))
            {
                OnPropertyChanged(nameof(AccessibleName));
                _onToggled(this, value);
            }
        }
    }

    public string AccessibleName => (IsSelected, IsKnown) switch
    {
        (true, true) => $"{Name}: the scene groups it with this receiver. Select to leave it out.",
        (true, false) => $"{Name}: the scene groups it, but no HEOS player has this name now. Select to leave it out.",
        (false, _) => $"{Name}: select to group it with this receiver in the scene.",
    };
}

/// <summary>
/// The scene editor's pickers for the Zone 2 source and the HEOS group. The saved values
/// (<see cref="Zone2Source"/> and the group members) stay the truth: the pickers only show them, so a scene that is not
/// open in the editor saves the same as before.
/// </summary>
public sealed partial class ScenePresetEditor
{
    private const string NoChange = "No change";

    private readonly List<string> _heosGroupMembers = [];
    private IReadOnlyList<ScenePickerOption> _zone2SourceOptions = [new(string.Empty, NoChange)];
    private IReadOnlyList<(string Code, string Name)> _zone2Sources = [];
    private IReadOnlyList<(int PlayerId, string Name)> _heosPlayers = [];
    private string? _ownPlayerName;
    private bool _isRebuildingChoices;

    /// <summary>"No change", the receiver's Zone 2 sources, and a saved code the list does not have.</summary>
    public IReadOnlyList<ScenePickerOption> Zone2SourceOptions
    {
        get => _zone2SourceOptions;
        private set => SetProperty(ref _zone2SourceOptions, value);
    }

    /// <summary>The other HEOS players as chips, and the saved names no player has now.</summary>
    public ObservableCollection<SceneHeosPlayerChoice> HeosPlayerChoices { get; } = [];

    public bool HasHeosPlayerChoices => HeosPlayerChoices.Count > 0;

    /// <summary>The HEOS players the scene groups with this receiver, as saved (names or ids).</summary>
    public IReadOnlyList<string> HeosGroupMembers => _heosGroupMembers;

    /// <summary>
    /// Gives the pickers their lists: the Zone 2 sources the Control deck shows and the other HEOS players. Nothing
    /// changes when the lists are the same as last time, so a status read never rebuilds the chips under the mouse.
    /// </summary>
    /// <param name="ownPlayerName">
    /// This receiver's HEOS name. It has no chip, but a player with the same name is saved by id: the scene resolves a
    /// name over every player, so the name would find this receiver.
    /// </param>
    public void SetPickerSources(IEnumerable<InputSourceItem> zone2Sources, IEnumerable<HeosPlayerChip> heosPlayers, string? ownPlayerName = null)
    {
        ArgumentNullException.ThrowIfNull(zone2Sources);
        ArgumentNullException.ThrowIfNull(heosPlayers);

        var sources = zone2Sources.Select(static s => (s.Code, s.DisplayName)).ToList();
        var players = heosPlayers.Select(static p => (p.PlayerId, p.Name)).ToList();
        if (!sources.SequenceEqual(_zone2Sources))
        {
            _zone2Sources = sources;
            RebuildZone2SourceOptions();
        }

        var own = string.IsNullOrWhiteSpace(ownPlayerName) ? null : ownPlayerName.Trim();
        if (!players.SequenceEqual(_heosPlayers) || !string.Equals(own, _ownPlayerName, StringComparison.OrdinalIgnoreCase))
        {
            _heosPlayers = players;
            _ownPlayerName = own;
            RebuildHeosPlayerChoices();
        }
    }

    private void SetHeosGroupMembers(IEnumerable<string> members)
    {
        _heosGroupMembers.Clear();
        foreach (var member in members)
        {
            var trimmed = member?.Trim();
            if (!string.IsNullOrEmpty(trimmed) && !_heosGroupMembers.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
            {
                _heosGroupMembers.Add(trimmed);
            }
        }

        RebuildHeosPlayerChoices();
    }

    private void RebuildZone2SourceOptions()
    {
        var options = new List<ScenePickerOption> { new(string.Empty, NoChange) };
        options.AddRange(_zone2Sources.Select(static s => new ScenePickerOption(s.Code, s.Name)));

        var saved = _zone2Source.Trim();
        if (saved.Length > 0)
        {
            var match = options.FirstOrDefault(o => string.Equals(o.Code, saved, StringComparison.OrdinalIgnoreCase));
            if (match is null)
            {
                // A code from the MCP tool or a hand-edited file: keep it, so opening the scene never drops it.
                options.Add(new ScenePickerOption(saved, DenonCatalog.GetFriendlyZone2SourceName(saved)));
            }
            else if (!string.Equals(match.Code, _zone2Source, StringComparison.Ordinal))
            {
                // The picker selects by the exact code ("tv" would select nothing).
                SetProperty(ref _zone2Source, match.Code, nameof(Zone2Source));
            }
        }

        Zone2SourceOptions = options;
    }

    private void RebuildHeosPlayerChoices()
    {
        _isRebuildingChoices = true;
        try
        {
            HeosPlayerChoices.Clear();
            var unmatched = new List<string>(_heosGroupMembers);
            var sharedNames = _heosPlayers
                .Select(static p => p.Name.Trim())
                .Concat(_ownPlayerName is null ? [] : [_ownPlayerName])
                .GroupBy(static name => name, StringComparer.OrdinalIgnoreCase)
                .Where(static g => g.Count() > 1)
                .Select(static g => g.Key)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var (playerId, name) in _heosPlayers)
            {
                var id = playerId.ToString(System.Globalization.CultureInfo.InvariantCulture);
                var saved = unmatched.FirstOrDefault(m =>
                    string.Equals(m, name.Trim(), StringComparison.OrdinalIgnoreCase) || string.Equals(m, id, StringComparison.Ordinal));
                if (saved is not null)
                {
                    unmatched.Remove(saved);
                }

                var defaultValue = sharedNames.Contains(name.Trim()) ? id : name;
                HeosPlayerChoices.Add(new SceneHeosPlayerChoice(name, playerId, defaultValue, saved, OnHeosPlayerToggled));
            }

            foreach (var name in unmatched)
            {
                HeosPlayerChoices.Add(new SceneHeosPlayerChoice(name, null, name, name, OnHeosPlayerToggled));
            }
        }
        finally
        {
            _isRebuildingChoices = false;
        }

        OnPropertyChanged(nameof(HasHeosPlayerChoices));
    }

    private void OnHeosPlayerToggled(SceneHeosPlayerChoice choice, bool isSelected)
    {
        if (_isRebuildingChoices)
        {
            return;
        }

        if (isSelected)
        {
            if (!_heosGroupMembers.Contains(choice.Value, StringComparer.OrdinalIgnoreCase))
            {
                _heosGroupMembers.Add(choice.Value);
            }
        }
        else
        {
            _heosGroupMembers.RemoveAll(m => string.Equals(m, choice.Value, StringComparison.OrdinalIgnoreCase));
            choice.Value = choice.DefaultValue; // picked again later, the scene saves the name (or the id)
        }

        OnPropertyChanged(nameof(HeosGroupMembers));
    }
}
