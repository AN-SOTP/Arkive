using System.Diagnostics;
using System.Windows;
using Arkive.Core.GameData;
using Arkive.Core.Mods;
using Arkive.Core.Outfits;

namespace Arkive.App;

public partial class MainWindow
{
    // Immutable verification results for the displayed library. Never used for Preview or Apply.
    private sealed record SelectionBaseline(ArkiveModLibraryManifest Library,
        IReadOnlyDictionary<string, GuidedTexturePackageRevision?> Active, GameDataTarget? Tables,
        IReadOnlyList<OutfitLookEdit>? Looks, string[] Outside)
    {
        public IReadOnlyDictionary<string, ArkiveModStatus> Statuses { get; init; } = null!;
        public IReadOnlySet<string> Pending { get; init; } = null!;
        public int Issues { get; init; }
        public int Unlisted { get; init; }
        public bool OutsideUnverified { get; init; }
    }

    private SelectionBaseline? _selectionBaseline;
    private bool _savingSelection;
    private bool CanToggleMods => ModLibraryIdle || _savingSelection;
    private readonly Dictionary<string, ModSetting> _queuedSettings = new(StringComparer.OrdinalIgnoreCase);
    private string _selectionMessage = "";
    private Task _selectionSave = Task.CompletedTask;

    // Set checkboxes before the first await. Keep toggles live, but use the normal write/close
    // guard so Apply, edits and import cannot race the manifest or the working-file sync.
    private Task StageSelection(IEnumerable<ModSetting> settings, string message)
    {
        if (!CanToggleMods) return Task.CompletedTask;
        var rows = _modLibraryRows.ToDictionary(row => row.Entry.ModId, StringComparer.OrdinalIgnoreCase);
        var groups = new HashSet<ModListGroup>();
        foreach (var setting in settings)
        {
            if (!rows.TryGetValue(setting.ModId, out var row)) continue;
            _queuedSettings[setting.ModId] = setting;
            row.Stage(setting);
            if (row.Group.IsPack) groups.Add(row.Group);
        }
        if (_queuedSettings.Count == 0) return _selectionSave;
        foreach (var group in groups) group.NotifySelection();
        _selectionMessage = message;
        if (_savingSelection)
        {
            UpdateModInspector(SelectedModRows(), false);
            return _selectionSave;
        }

        ++_modListRefreshes; // a background read started before the click cannot overwrite it
        _savingSelection = _modLibraryBusy = true;
        _lastModApplyPlan = null;
        ModLibraryPlanGrid.ItemsSource = null;
        ModLibraryStatusText.Text = "Saving selection…";
        UpdateModLibraryActionState();
        return _selectionSave = SaveSelectionsAsync();
    }

    private async Task SaveSelectionsAsync()
    {
        var clock = Stopwatch.StartNew();
        var baseline = _selectionBaseline;
        var expected = baseline?.Library ?? _arkiveModLibraryManifest;
        var snapshot = _lastEditSnapshot;
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            do
            {
                await Task.Delay(85);
                var batch = _queuedSettings.Values.ToArray();
                _queuedSettings.Clear();
                ids.UnionWith(batch.Select(s => s.ModId));
                expected = await Task.Run(() => _arkiveModLibrary.SetSelectionAsync(expected, batch));
                var writeMs = clock.ElapsedMilliseconds;
                if (_queuedSettings.Count != 0) continue;
                var synced = await Task.Run(() => snapshot is not null
                    ? ArkiveModSelectionService.SynchronizeChangedAsync(_arkiveModLibrary, _arkiveModEdits, snapshot, ids)
                    : ArkiveModSelectionService.SynchronizeWithSnapshotAsync(_arkiveModLibrary, _arkiveModEdits));
                snapshot = synced.Snapshot;
                var syncMs = clock.ElapsedMilliseconds;
                if (synced.Changes.Count > 0) MarkPackageWorkspaceStale();
                if (_queuedSettings.Count != 0) continue;
                if (baseline is null || !ReferenceEquals(_installStates, baseline.Active) ||
                    !ReferenceEquals(baseline.Library, _arkiveModLibraryManifest)) break;
                var statuses = await Task.Run(() => ArkiveModApplyService.DescribeAsync(
                    _arkiveModLibrary, expected, snapshot, baseline.Active, outsideChangedPackages: baseline.Outside,
                    installedGameData: baseline.Tables, installedLooks: baseline.Looks,
                    warningsInstalled: baseline.Statuses.Values.Any(s => s.WarningsInstalled),
                    previousSelection: baseline.Statuses));
                if (_queuedSettings.Count != 0) continue;
                if (!ReferenceEquals(_installStates, baseline.Active)) break;
                if (baseline.OutsideUnverified)
                    statuses = statuses.Select(s => baseline.Statuses.GetValueOrDefault(s.Mod.ModId)?.OutsideChange == true
                        ? s with { OutsideChange = true } : s).ToArray();
                _arkiveModLibraryManifest = expected;
                _lastEditSnapshot = snapshot;
                _selectionBaseline = baseline with { Library = expected,
                    Statuses = statuses.ToDictionary(s => s.Mod.ModId, StringComparer.OrdinalIgnoreCase) };
                var describeMs = clock.ElapsedMilliseconds;
                CommitModRows(_selectionBaseline);
                ModLibraryStatusText.Text = StatusText.Text = _selectionMessage + " Choose Apply changes to update the game.";
                Log($"Mod selection saved: {ids.Count} mods, {synced.Changes.Count} working file changes, {clock.ElapsedMilliseconds} ms (through save {writeMs}, sync +{syncMs - writeMs}, status +{describeMs - syncMs}, UI +{clock.ElapsedMilliseconds - describeMs}).");
            } while (_queuedSettings.Count > 0);
            if (!ReferenceEquals(_selectionBaseline?.Library, expected))
            {
                _savingSelection = false;
                await RefreshArkiveModsAsync("selection needs verification");
            }
        }
        catch (Exception ex) when (ArkiveModApplyService.IsOperational(ex))
        {
            Log($"Saving mod selection failed: {ex}");
            _queuedSettings.Clear();
            _savingSelection = false;
            _selectionBaseline = null;
            _lastEditSnapshot = null;
            MarkPackageWorkspaceStale();
            foreach (var row in _modLibraryRows) row.Stage(null);
            await RefreshArkiveModsAsync("selection recovery");
            ArkiveDialog.Show(this, $"Could not finish saving the selection. Check the refreshed list before applying.\n\n{ex.Message}",
                "Mod selection", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _savingSelection = _modLibraryBusy = false;
            UpdateModLibraryActionState();
        }
    }

    private void CommitModRows(SelectionBaseline baseline)
    {
        // Keep the same containers and scroll offset when changes don't affect a filter
        // or explicit sort. In particular, don't move a newly disabled mod under the mouse.
        _shownModListSignature = null;
        foreach (var row in _modLibraryRows) row.Commit(baseline.Statuses[row.Entry.ModId]);
        UpdatePackWarnings(_modLibraryRows.Select(r => r.Group).Where(g => g.IsPack).Distinct(),
            ResolveModLibrary(baseline.Library));
        UpdateFilterCounts();
        ShowModOverlapWarning();
        if (_modFilter is "Enabled" or "Disabled" or "Conflicts" || _modStatus != null || ModSort.SelectedIndex is 1 or -1)
            ApplyModSearch();
        else
            ShowModSearchCount(ModLibraryGrid.Items.Count);
        ApplySelectedModLibraryRow(keepDetails: true);
        ShowModSummary(_modLibraryRows, _lastOutsideCount, baseline.Issues, baseline.Unlisted, baseline.OutsideUnverified);
    }
}
