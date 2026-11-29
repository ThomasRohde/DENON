using Denon.App.Core.Models;

namespace Denon.App.Desktop.ViewModels;

/// <summary>
/// The input lists follow the receiver's own names and hidden inputs (<see cref="DenonCatalog.Inputs"/>): the
/// Control deck's input buttons, the tray flyout's quick inputs, the Zone 2 picker and the scene editor's Zone 2
/// picker. Ctrl+K reads <see cref="InputSources"/> each time it opens.
/// </summary>
public sealed partial class MainViewModel
{
    private IReadOnlyList<InputSourceItem> _quickInputSources;

    internal static IReadOnlyList<InputSourceItem> ToInputItems(IEnumerable<AvrInputOption> options) =>
        options.Select(static o => new InputSourceItem(o.Code, o.DisplayName, o.ShortLabel)).ToList();

    /// <summary>Rebuilds the input lists from <see cref="DenonCatalog.Inputs"/> and shows the state again. UI thread.</summary>
    private void ApplyInputCatalog()
    {
        InputSources.Clear();
        foreach (var item in ToInputItems(DenonCatalog.InputSources))
        {
            InputSources.Add(item);
        }

        QuickInputSources = SelectQuickInputs(InputSources);

        // The Zone 2 picker drops its selection when its list changes: that is no choice of the user's.
        _isApplyingZone2Status = true;
        try
        {
            Zone2Sources = ToInputItems(DenonCatalog.Zone2Sources);
        }
        finally
        {
            _isApplyingZone2Status = false;
        }

        SelectedScene?.SetPickerSources(Zone2Sources, HeosPlayerChips, _ownHeosPlayerName);

        // The lit input button, the source label, the Zone 2 selection and the now-playing line use the new names.
        ApplyStateSnapshot(_stateStore.Snapshot);
    }
}
