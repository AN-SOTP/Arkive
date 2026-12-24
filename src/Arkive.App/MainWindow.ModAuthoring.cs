using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Arkive.Core.Discovery;
using Arkive.Core.Interface;
using Arkive.Core.Materials;
using Arkive.Core.Meshes;
using Arkive.Core.Mods;
using Arkive.Core.Proportions;
using Arkive.Core.StaticMeshes;
using Arkive.Core.Textures;
using Microsoft.Win32;

namespace Arkive.App;

public partial class MainWindow : Window
{
    private readonly ArkiveModAuthoringWorkspace _modAuthoringWorkspace;
    private readonly ArkiveModMaterializationService _modMaterializer;
    private readonly DispatcherTimer _authoringMetadataTimer = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private ArkiveModAuthoringDraft? _authoringDraft;
    private bool _authoringBusy;
    private bool _authoringLoading;
    private bool _authoringCloseApproved;
    private readonly Dictionary<string, string> _modsNeedingGameUpdate = new(StringComparer.OrdinalIgnoreCase);

    private sealed record AuthoringChoice(string Id, string DisplayName, ArkiveModAuthoringDraft? Draft, ArkiveModLibraryEntry? Mod)
    {
        public override string ToString() => DisplayName;
    }

    private sealed record AuthoringAssetRow(
        string Name, string Kind, string Package, string ObjectName, string State,
        bool Included, ArkiveModLocalEdit? Edit, string? AssetId, string? WorkingEditId = null)
    {
        public string WorkingFile => Edit is null ? string.Empty : EditablePath(Edit) ?? "Edited in Arkive";
    }

    // Filtering changes the projection, never the inputs to mesh checks, previews or whole-mod actions.
    private IEnumerable<AuthoringAssetRow> AllWorkingAssets =>
        AuthoringAssetsGrid.ItemsSource as IEnumerable<AuthoringAssetRow> ?? [];

    private string? _filteredDraftId;

    private void WorkingFilter_Changed(object sender, TextChangedEventArgs e)
    {
        if (AuthoringAssetsGrid is null) return;
        ApplyWorkingFilter();
        UpdateAuthoringActions();
    }

    private void ApplyWorkingFilter()
    {
        var query = WorkingFilter.Text.Trim();
        var parsed = new AssetQuery(query);
        AuthoringAssetsGrid.Items.Filter = query.Length == 0 ? null : item =>
            item is AuthoringAssetRow row && parsed.Matches(row.Name, row.ObjectName,
                row.Kind, row.Package, row.State, row.WorkingFile);
        WorkingFilterCount.Text = query.Length == 0 ? string.Empty : $"{AuthoringAssetsGrid.Items.Count:N0} shown";
        ClearWorkingFilter.Visibility = query.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void WorkingFilter_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || WorkingFilter.Text.Length == 0) return;
        ClearWorkingFilter_Click(sender, e);
        e.Handled = true;
    }

    private void ClearWorkingFilter_Click(object sender, RoutedEventArgs e)
    {
        WorkingFilter.Clear();
        WorkingFilter.Focus();
    }

    private static string? EditablePath(ArkiveModLocalEdit edit) => edit.Entry switch
    {
        GuidedTextureModProjectEntry texture => texture.Manifest.EditableImagePath,
        SkeletalMeshEditWorkspaceEntry mesh => mesh.EditedGlbPath,
        StaticMeshEditEntry mesh => mesh.Manifest.EditedGlbPath,
        InterfaceMovieEditEntry movie => movie.Manifest.EditedMoviePath,
        _ => null,
    };

    // A refresh asked for while one runs: the one running reads the drafts again when it ends, with these.
    private Task? _authoringRefresh;
    private bool _authoringRefreshAgain;
    private string? _authoringRefreshSelection;
    private ArkiveModEditSnapshot? _authoringRefreshSnapshot;

    /// <summary>
    /// Lists the drafts and mods in Edit mods. A call while a refresh runs (the Mods list's, say, read before a save)
    /// does not return at once, leaving that older list on screen: the running refresh reads everything again when it
    /// ends, with the newest call's working files and the selection any call asked for, and every caller waits for that.
    /// </summary>
    private async Task RefreshModAuthoringAsync(string? selectId = null, ArkiveModEditSnapshot? snapshot = null)
    {
        if (AuthoringModComboBox is null || _authoringBusy) return;
        if (_authoringRefresh is { } running)
        {
            _authoringRefreshAgain = true;
            _authoringRefreshSelection = selectId ?? _authoringRefreshSelection;
            _authoringRefreshSnapshot = snapshot;
            await running;
            return;
        }
        var refresh = RunModAuthoringRefreshesAsync(selectId, snapshot);
        _authoringRefresh = refresh;
        try { await refresh; }
        finally { if (ReferenceEquals(_authoringRefresh, refresh)) _authoringRefresh = null; }
    }

    private async Task RunModAuthoringRefreshesAsync(string? selectId, ArkiveModEditSnapshot? snapshot)
    {
        while (true)
        {
            await RefreshModAuthoringOnceAsync(selectId, snapshot);
            if (!_authoringRefreshAgain || _authoringBusy) break;
            _authoringRefreshAgain = false;
            selectId = _authoringRefreshSelection;
            snapshot = _authoringRefreshSnapshot;
            _authoringRefreshSelection = null;
            _authoringRefreshSnapshot = null;
        }
        _authoringRefreshAgain = false;
        _authoringRefreshSelection = null;
        _authoringRefreshSnapshot = null;
    }

    private async Task RefreshModAuthoringOnceAsync(string? selectId, ArkiveModEditSnapshot? snapshot)
    {
        if (AuthoringModComboBox is null || _authoringBusy || _authoringLoading) return;
        _authoringLoading = true;
        AuthoringModComboBox.IsEnabled = false;
        UpdateLibraryProjectActions();
        try
        {
            var drafts = await _modAuthoringWorkspace.LoadAsync();
            foreach (var issue in _modAuthoringWorkspace.LoadIssues) Log($"Authoring draft could not be read: {issue}");
            var library = await _arkiveModLibrary.LoadAsync();
            var reconciled = new List<ArkiveModAuthoringDraft>();
            foreach (var draft in drafts)
            {
                var updated = draft.ModId is { } modId && library.Find(modId) is { } mod
                    ? await _modAuthoringWorkspace.ReconcileAsync(draft, mod) : draft;
                reconciled.Add(updated);
                if (_authoringDraft?.DraftId == updated.DraftId) _authoringDraft = updated;
            }
            drafts = reconciled;
            var choices = drafts.Where(draft => draft.ModId is null || library.Find(draft.ModId) is not null)
                .Select(draft => new AuthoringChoice(draft.DraftId,
                    draft.Metadata.Name + (draft.ModId is null ? " · draft" : string.Empty), draft,
                    draft.ModId is null ? null : library.Find(draft.ModId)))
                .Concat(library.Mods.Where(mod => drafts.All(draft => draft.ModId != mod.ModId))
                    .Select(mod => new AuthoringChoice(mod.ModId, mod.Manifest.Name, null, mod)))
                .OrderBy(choice => choice.DisplayName, StringComparer.OrdinalIgnoreCase).ToArray();
            var id = selectId ?? _authoringDraft?.DraftId;
            AuthoringModComboBox.ItemsSource = choices;
            AuthoringModComboBox.SelectedItem = choices.FirstOrDefault(choice => choice.Id == id);
            if (_authoringDraft is not null) await LoadAuthoringAssetsAsync(snapshot, library);
            UpdateAuthoringActions();
        }
        catch (Exception exception) when (ArkiveModApplyService.IsOperational(exception))
        {
            AuthoringStatusText.Text = exception is ArkiveModRefusalException refusal
                ? refusal.Message[(refusal.Code.Length + 2)..] : exception.Message;
            Log($"Authoring refresh failed: {exception}");
        }
        finally { _authoringLoading = false; UpdateAuthoringActions(); }
    }

    /// <param name="snapshot">The working files just read by the caller, if nothing has changed them since.</param>
    /// <param name="library">The library read for this refresh.</param>
    private async Task LoadAuthoringAssetsAsync(ArkiveModEditSnapshot? snapshot = null, ArkiveModLibraryManifest? library = null)
    {
        if (_filteredDraftId != _authoringDraft?.DraftId)
        {
            _filteredDraftId = _authoringDraft?.DraftId;
            WorkingFilter.Clear();
        }
        if (_authoringDraft is null) { AuthoringAssetsGrid.ItemsSource = null; return; }
        snapshot ??= await ArkiveModEditSnapshot.LoadAsync(_arkiveModEdits);
        library ??= await _arkiveModLibrary.LoadAsync();
        var mod = _authoringDraft.ModId is null ? null : library.Find(_authoringDraft.ModId);
        var selectedIds = AuthoringAssetsGrid.SelectedItems.OfType<AuthoringAssetRow>()
            .Select(AuthoringRowKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var rows = new List<AuthoringAssetRow>();
        foreach (var id in _authoringDraft.EditIds.Concat(_authoringDraft.ReferenceEditIds).Distinct())
        {
            var edit = snapshot.Find(id);
            var asset = mod?.Manifest.Assets.FirstOrDefault(asset => mod.BindingFor(asset.AssetId)?.EditId == id ||
                edit is not null && ArkiveModTargetKey.From(asset) == edit.TargetKey);
            var changed = edit is not null && asset is not null && mod?.BindingFor(asset.AssetId) is { } binding &&
                (binding.EditId != id || await ArkiveModAuthoringService.IsModifiedAsync(edit, binding));
            var check = edit is null ? null : AuthoringCheck(edit);
            rows.Add(new AuthoringAssetRow(edit?.DisplayName ?? asset?.DisplayName ?? "Missing working asset",
                edit?.Kind.ToString() ?? asset?.Kind.ToString() ?? "—",
                asset?.Target.PackageAlias ?? Path.GetFileNameWithoutExtension(edit?.SourcePackagePath ?? string.Empty),
                edit?.ObjectPath ?? edit?.ObjectName ?? asset?.Target.ObjectPath ?? asset?.Target.ObjectName ?? "—",
                edit is null ? "Prepare for editing" : check is { Passed: false } ? "Fails mesh check"
                    : changed ? "Unsaved edits" : asset is null ? "Draft" : "Saved",
                _authoringDraft.EditIds.Contains(id), edit, asset?.AssetId, id));
        }
        if (mod is not null)
            foreach (var asset in mod.Manifest.Assets.Where(asset => !rows.Any(row => row.AssetId == asset.AssetId) &&
                         !_authoringDraft.RemovedAssetIds.Contains(asset.AssetId)))
                rows.Add(new AuthoringAssetRow(asset.DisplayName, asset.Kind.ToString(), asset.Target.PackageAlias,
                    asset.Target.ObjectName, "Prepare for editing", true, null, asset.AssetId));
        AuthoringAssetsGrid.ItemsSource = rows;
        ApplyWorkingFilter();
        foreach (var row in AuthoringAssetsGrid.Items.OfType<AuthoringAssetRow>().Where(row => selectedIds.Contains(AuthoringRowKey(row))))
            AuthoringAssetsGrid.SelectedItems.Add(row);
        if (AuthoringAssetsGrid.SelectedItems.Count == 0 && AuthoringAssetsGrid.Items.Count > 0)
            AuthoringAssetsGrid.SelectedIndex = 0;
        var included = rows.Count(row => row.Included);
        var packages = rows.Select(row => row.Package).Distinct().Count();
        AuthoringSummaryText.Text = $"{included:N0} {(included == 1 ? "asset" : "assets")} included  ·  " +
                                    $"{packages:N0} {(packages == 1 ? "package" : "packages")}";
        UpdateAuthoringActions();
        ShowAuthoringCheck();
        _ = CheckChangedAuthoringMeshesAsync();
    }

    protected override void OnActivated(EventArgs e)
    {
        base.OnActivated(e);
        if (WorkshopTab?.IsSelected == true) _ = CheckChangedAuthoringMeshesAsync();
    }

    // Mesh checks in place: a working mesh saved again outside Arkive (Blender) is checked as soon as Edit mods shows
    // it or Arkive gets focus back, and its problems show under the list instead of only when the mod is saved.
    private bool _authoringMeshCheckRunning;
    private readonly Dictionary<string, string> _authoringMeshCheckedHashes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _authoringMeshCheckFailures = new(StringComparer.OrdinalIgnoreCase);

    private ArkiveModEditCheckResult? AuthoringCheck(ArkiveModLocalEdit edit) =>
        ArkiveModEditCheck.CheckedFile(edit) is { } file && _authoringMeshCheckFailures.TryGetValue(file.Path, out var failure)
            ? new ArkiveModEditCheckResult(false, [$"Arkive could not check the edited file: {failure}"])
            : ArkiveModEditCheck.Read(edit);

    private async Task CheckChangedAuthoringMeshesAsync()
    {
        if (_authoringMeshCheckRunning || _authoringBusy || _authoringDraft is null || AuthoringAssetsGrid is null) return;
        _authoringMeshCheckRunning = true;
        try
        {
            var changed = new List<(ArkiveModLocalEdit Edit, string Path, string Hash)>();
            foreach (var edit in AllWorkingAssets.Select(row => row.Edit).OfType<ArkiveModLocalEdit>())
            {
                if (ArkiveModEditCheck.CheckedFile(edit) is not { } file || !File.Exists(file.Path)) continue;
                var hash = await ArkiveModEditCheck.Sha256Async(file.Path);
                if (hash.Equals(file.CheckedSha256, StringComparison.OrdinalIgnoreCase) ||
                    _authoringMeshCheckedHashes.GetValueOrDefault(file.Path) == hash) continue;
                changed.Add((edit, file.Path, hash));
            }
            if (changed.Count == 0) return;
            await RunAuthoringOperationAsync(async () =>
            {
                foreach (var (edit, path, hash) in changed)
                {
                    _authoringMeshCheckedHashes[path] = hash;
                    AuthoringStatusText.Text = $"Checking the changed {edit.DisplayName}…";
                    try
                    {
                        var checkedEdit = await Task.Run(() => _arkiveModAuthoring.ValidateEditAsync(edit));
                        _authoringMeshCheckFailures.Remove(path);
                        var result = ArkiveModEditCheck.Read(checkedEdit);
                        Log($"Changed mesh checked: {edit.DisplayName}, passed={result?.Passed}, problems={string.Join(" | ", result?.Problems ?? [])}.");
                    }
                    catch (Exception exception) when (ArkiveModApplyService.IsOperational(exception))
                    {
                        _authoringMeshCheckFailures[path] = exception.Message;
                        Log($"Changed mesh could not be checked: {edit.DisplayName}, error={exception}");
                    }
                }
                AuthoringStatusText.Text = changed.Count == 1
                    ? $"Checked the changed {changed[0].Edit.DisplayName}."
                    : $"Checked {changed.Count:N0} changed meshes.";
            });
        }
        catch (Exception exception) when (ArkiveModApplyService.IsOperational(exception))
        {
            Log($"Mesh check of the changed working files failed: {exception}");
        }
        finally { _authoringMeshCheckRunning = false; }
    }

    /// <summary>Shows the selected working meshes' check problems, with what to do about them.</summary>
    private void ShowAuthoringCheck()
    {
        if (AuthoringCheckPanel is null) return;
        var failing = AuthoringAssetsGrid.SelectedItems.OfType<AuthoringAssetRow>()
            .Select(row => (row, check: row.Edit is null ? null : AuthoringCheck(row.Edit)))
            .Where(item => item.check is { Passed: false }).ToArray();
        AuthoringCheckPanel.Visibility = failing.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        AuthoringCheckText.Text = string.Join(Environment.NewLine + Environment.NewLine, failing.Select(item =>
            $"{item.row.Name} fails the mesh check and cannot be saved into the mod until this is fixed:" + Environment.NewLine +
            string.Join(Environment.NewLine, item.check!.Problems.DefaultIfEmpty("The check found a problem; see the session log.")
                .Select(problem => "• " + problem))));
    }

    private ArkiveModMetadata AuthoringMetadata() => new(
        AuthoringNameTextBox.Text, AuthoringVersionTextBox.Text, AuthoringAuthorTextBox.Text,
        AuthoringDescriptionTextBox.Text, _authoringDraft?.Metadata.Website, _authoringDraft?.Metadata.Tags);

    private async Task PersistAuthoringDraftAsync()
    {
        _authoringMetadataTimer.Stop();
        if (_authoringDraft is not null)
            _authoringDraft = await _modAuthoringWorkspace.SaveAsync(_authoringDraft with { Metadata = AuthoringMetadata() });
        UpdateBannerContext();
    }

    private void LoadAuthoringMetadata()
    {
        _authoringLoading = true;
        AuthoringNameTextBox.Text = _authoringDraft?.Metadata.Name ?? string.Empty;
        AuthoringVersionTextBox.Text = _authoringDraft?.Metadata.Version ?? "1.0.0";
        AuthoringAuthorTextBox.Text = _authoringDraft?.Metadata.Author ?? string.Empty;
        AuthoringDescriptionTextBox.Text = _authoringDraft?.Metadata.Description ?? string.Empty;
        _authoringLoading = false;
        UpdateBannerContext();
    }

    private void AuthoringMetadata_Changed(object sender, TextChangedEventArgs e)
    {
        if (_authoringLoading || _authoringDraft is null) return;
        _authoringMetadataTimer.Stop();
        _authoringMetadataTimer.Start();
        AuthoringStatusText.Text = "Details changed. Save mod to update its .arkive file.";
    }

    private async void AuthoringMetadataTimer_Tick(object? sender, EventArgs e)
    {
        _authoringMetadataTimer.Stop();
        if (_authoringBusy) return;
        try { await PersistAuthoringDraftAsync(); }
        catch (Exception exception) when (ArkiveModApplyService.IsOperational(exception))
        { AuthoringStatusText.Text = $"Draft could not be saved: {exception.Message}"; }
    }

    private async void AuthoringModComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_authoringLoading || _authoringBusy || AuthoringModComboBox.SelectedItem is not AuthoringChoice choice) return;
        await RunAuthoringOperationAsync(async () =>
        {
            await PersistAuthoringDraftAsync();
            _authoringDraft = choice.Draft ?? await _modAuthoringWorkspace.BeginEditAsync(choice.Mod!);
            LoadAuthoringMetadata();
            AuthoringStatusText.Text = "Choose an asset to edit, or add assets to this mod.";
        });
    }

    /// <param name="busyTitle">
    /// The wait card shown over the tabs if this takes more than a moment; null for operations that show their own
    /// progress and Stop button (adding assets, Simple upscale batches).
    /// </param>
    private async Task RunAuthoringOperationAsync(Func<Task> operation, string? busyTitle = "Working on the mod…")
    {
        if (_modsChecking || _authoringBusy || _modLibraryBusy || _guidedTextureModInProgress || _modSetBusy || _workshopBusy) return;
        using var busy = busyTitle is null ? null
            : ShowBusy(busyTitle, "Arkive is updating the mod's working files. Please wait until it finishes.");
        _authoringBusy = true;
        _guidedTextureModInProgress = true;
        UpdateAuthoringActions();
        UpdateModLibraryActionState();
        UpdateGuidedTextureModActionState();
        try { await operation(); }
        catch (Exception exception) when (ArkiveModApplyService.IsOperational(exception) ||
                                              exception is System.ComponentModel.Win32Exception)
        {
            AuthoringStatusText.Text = exception is ArkiveModRefusalException refusal
                ? refusal.Message[(refusal.Code.Length + 2)..] : exception.Message;
            if (CreateModTab.IsSelected) CreateModStatusText.Text = AuthoringStatusText.Text;
            Log($"Mod authoring failed: {exception}");
        }
        finally
        {
            _authoringBusy = false;
            _guidedTextureModInProgress = false;
            await RefreshModAuthoringAsync();
            UpdateGuidedTextureModActionState();
            UpdateModLibraryActionState();
            UpdateWorkshopActionState();
        }
    }

    private void UpdateAuthoringActions()
    {
        if (AuthoringSaveButton is null) return;
        // Launch checks the mods' working files first; until then nothing here can change them.
        var idle = !_modsChecking && !_authoringBusy && !_modLibraryBusy && !_guidedTextureModInProgress && !_workshopBusy;
        var hasMod = _authoringDraft is not null;
        var selectionCount = AuthoringAssetsGrid.SelectedItems.OfType<AuthoringAssetRow>().Count();
        var selected = selectionCount == 1 ? AuthoringAssetsGrid.SelectedItem as AuthoringAssetRow : null;
        WorkingSelection.Text = selected?.Name ?? (selectionCount > 1 ? $"{selectionCount:N0} assets selected" : "No asset selected");
        WorkingMetadata.Text = selected is null ? string.Empty : $"{selected.Kind}  ·  {selected.Package}";
        CreateModButton.IsEnabled = idle;
        CreateModNameTextBox.IsEnabled = idle;
        CreateModVersionTextBox.IsEnabled = idle;
        CreateModAuthorTextBox.IsEnabled = idle;
        CreateModDescriptionTextBox.IsEnabled = idle;
        AuthoringModComboBox.IsEnabled = idle && !_authoringLoading;
        UpdateLibraryProjectActions();
        AuthoringNameTextBox.IsEnabled = idle && hasMod;
        AuthoringVersionTextBox.IsEnabled = idle && hasMod;
        AuthoringAuthorTextBox.IsEnabled = idle && hasMod;
        AuthoringDescriptionTextBox.IsEnabled = idle && hasMod;
        AuthoringNewButton.IsEnabled = idle;
        AuthoringSaveButton.IsEnabled = idle && hasMod;
        AuthoringApplyButton.IsEnabled = idle && hasMod;
        AuthoringPreviewChangesButton.IsEnabled = idle && hasMod;
        AuthoringShareButton.IsEnabled = idle && _authoringDraft?.ModId is not null;
        AuthoringPrepareButton.IsEnabled = idle && _authoringDraft?.ModId is not null;
        AuthoringPrepareButton.Visibility = _authoringDraft?.ModId is not null &&
            AllWorkingAssets.Any(row => row.Edit is null)
                ? Visibility.Visible : Visibility.Collapsed;
        AuthoringRemoveButton.IsEnabled = idle && hasMod && selectionCount > 0;
        AuthoringRemoveButton.Content = selectionCount > 0 ? $"Remove selected ({selectionCount:N0})" : "Remove selected assets";
        // Matched physics have no file to open; Simple upscale's editor changes them with the mod's sliders.
        AuthoringOpenButton.IsEnabled = idle && selected?.Edit is { Kind: not (UnifiedPackageAssetKind.PhysicsAsset or UnifiedPackageAssetKind.Animation) };
        AuthoringColoursButton.IsEnabled = idle && selected?.Edit?.Entry is GuidedTextureModProjectEntry;
        var tintable = (selectionCount > 0 ? AuthoringAssetsGrid.SelectedItems.OfType<AuthoringAssetRow>()
                : AuthoringAssetsGrid.Items.OfType<AuthoringAssetRow>())
            .Count(row => row.Edit?.Entry is GuidedTextureModProjectEntry or MaterialInstanceEditEntry or Arkive.Core.Particles.ParticleEffectEditEntry);
        AuthoringRecolourButton.IsEnabled = idle && hasMod && tintable > 0;
        AuthoringRecolourButton.Content = selectionCount > 0 && tintable > 0 ? $"Recolour selected ({tintable:N0})…"
            : WorkingFilter.Text.Trim().Length > 0 ? "Recolour visible…" : "Recolour all…";
        AuthoringReplaceButton.IsEnabled = idle && selected?.Edit is { } edit && EditablePath(edit) is not null;
        AuthoringFolderButton.IsEnabled = idle && selected?.Edit is not null;
        UpdateOutfitToolActions(idle, selected);
        AuthoringCompareButton.IsEnabled = idle && selected?.Edit is not null;
        AuthoringAssetsGrid.IsEnabled = idle || _authoringExtractionCancellation is not null;
        AuthoringAssetsGrid.Tag = idle;
        WorkingFilter.IsEnabled = idle && hasMod;
        AuthoringPreviewButton.IsEnabled = (idle || _authoringExtractionCancellation is not null) &&
            _umodelBridge is not null && selected?.Edit is not null;
        AuthoringViewButton.IsEnabled = idle && _umodelBridge is not null &&
            AllWorkingAssets.Any(row =>
                row.Edit?.Kind is UnifiedPackageAssetKind.SkeletalMesh or UnifiedPackageAssetKind.StaticMesh or
                    UnifiedPackageAssetKind.Texture2D or UnifiedPackageAssetKind.MaterialInstanceConstant);
        AuthoringProportionsButton.Visibility = _authoringDraft?.ModId is not null &&
            BodyProportionModTags.Read(_authoringDraft.Metadata.Tags, _authoringDraft.Metadata.Description) is not null
                ? Visibility.Visible : Visibility.Collapsed;
        AuthoringProportionsButton.IsEnabled = idle && _umodelBridge is not null && !_proportionBusy &&
                                               !string.IsNullOrWhiteSpace(_libraryRootPath);
        AuthoringOpenButton.Content = selected?.Edit?.Kind switch
        {
            UnifiedPackageAssetKind.MaterialInstanceConstant => "Edit material",
            UnifiedPackageAssetKind.ParticleSystem => "Edit effect",
            _ => "Open edited file",
        };
    }

    private void AuthoringAssetsGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateAuthoringActions();
        ShowAuthoringCheck();
    }

    /// <param name="objectPath">Picks one of several same-named objects in the package; see ArkiveModObjectPath.</param>
    private async Task<ArkiveModLocalEdit> AddAuthoringAssetAsync(LibraryAssetRow row, AuthoringAddSession session,
        bool reference = false, string? objectPath = null)
    {
        if (_authoringDraft is null) throw new InvalidOperationException("Create or select a mod first.");
        session.CancellationToken.ThrowIfCancellationRequested();
        // A same-named object already in the mod is kept under its path in the package. Find this row's own path, so
        // adding the same export again reuses its copy (two copies of one asset cannot be saved) while a different
        // export of that name is still added.
        if (objectPath is null && session.Existing.Values.Any(edit => edit.ObjectPath is not null &&
                edit.ObjectName.Equals(row.ObjectName, StringComparison.OrdinalIgnoreCase) &&
                Path.GetFileName(edit.SourcePackagePath).Equals(Path.GetFileName(row.SourcePath), StringComparison.OrdinalIgnoreCase)))
        {
            var catalogue = await Task.Run(() => _catalogReader.Read(row.SourcePath), session.CancellationToken);
            if (catalogue.Assets.FirstOrDefault(asset => asset.ExportIndex == row.ExportIndex) is { } export)
                objectPath = ArkiveModObjectPath.IfAmbiguous(catalogue.Assets, export);
        }
        var key = AuthoringAssetKey(row.SourcePath, objectPath ?? row.ObjectName);
        if (session.Existing.TryGetValue(key, out var duplicate))
        {
            if (!reference && _authoringDraft.ReferenceEditIds.Contains(duplicate.EditId))
                _authoringDraft = await _modAuthoringWorkspace.SaveAsync(_authoringDraft with
                {
                    EditIds = _authoringDraft.EditIds.Append(duplicate.EditId).Distinct().ToArray(),
                    ReferenceEditIds = _authoringDraft.ReferenceEditIds.Where(id => id != duplicate.EditId).ToArray(),
                });
            return duplicate;
        }
        if (!session.CleanPackages.TryGetValue(row.SourcePath, out var clean))
        {
            clean = await _arkiveModApply.ResolveCleanPackageAsync(row.SourcePath, session.CancellationToken);
            session.CleanPackages.Add(row.SourcePath, clean);
        }
        var progress = new Progress<ArkiveModAssetProgress>(item =>
        {
            if (_authoringExtractionCancellation is not null && !session.CancellationToken.IsCancellationRequested)
                ReportAuthoringExtraction($"{item.Stage}: {item.ObjectName}");
        });
        var created = await Task.Run(() => _modMaterializer.CreateEditableAsync(
            new ArkiveModAssetSelection(clean, row.PackageAlias, row.ClassName, row.ObjectName, objectPath, row.SerialOffset,
                row.ExportIndex),
            session.CancellationToken, progress), session.CancellationToken);
        _authoringDraft = await _modAuthoringWorkspace.SaveAsync(reference
            ? _authoringDraft with { ReferenceEditIds = _authoringDraft.ReferenceEditIds.Append(created.EditId).ToArray() }
            : _authoringDraft with { EditIds = _authoringDraft.EditIds.Append(created.EditId).ToArray() });
        session.Existing.TryAdd(AuthoringAssetKey(row.SourcePath, created.ObjectPath ?? created.ObjectName), created);
        AuthoringStatusText.Text = $"Added {row.ObjectName}. Open its working file to edit it, then save the mod.";
        if (CanPreviewInArkive(row.Kind) && EditablePath(created) is { } glb &&
            Path.GetExtension(glb).Equals(".glb", StringComparison.OrdinalIgnoreCase))
            _ = BakeAuthoringColoursAsync(row, glb);
        return created;
    }

    private async Task PrepareAuthoringAsync()
    {
        if (_authoringDraft?.ModId is not { } modId) return;
        await _arkiveModApply.PrepareModForEditingAsync(modId);
        var mod = (await _arkiveModLibrary.LoadAsync()).Find(modId)!;
        var snapshot = await ArkiveModEditSnapshot.LoadAsync(_arkiveModEdits);
        var targets = _authoringDraft.EditIds.Select(snapshot.Find).Where(edit => edit is not null)
            .Select(edit => edit!.TargetKey).ToHashSet();
        var added = mod.Bindings.Where(binding => !_authoringDraft.RemovedAssetIds.Contains(binding.AssetId))
            .Select(binding => snapshot.Find(binding.EditId))
            .Where(edit => edit is not null && !targets.Contains(edit.TargetKey)).Select(edit => edit!.EditId);
        _authoringDraft = await _modAuthoringWorkspace.SaveAsync(_authoringDraft with
        {
            EditIds = _authoringDraft.EditIds.Concat(added).Distinct().ToArray(),
            SavedBindings = mod.Bindings.ToDictionary(binding => binding.AssetId, binding => binding.EditId),
        });
        AuthoringStatusText.Text = "Working assets are ready. No game files were changed.";
    }

    private async void AuthoringPrepareButton_Click(object sender, RoutedEventArgs e) =>
        await RunAuthoringOperationAsync(PrepareAuthoringAsync);

    private async Task<ArkiveModLibraryEntry> SaveAuthoringAsync(ICollection<string>? skippedMeshes = null, int parallelism = 1,
        IProgress<ArkiveModSaveProgress>? progress = null)
    {
        await PersistAuthoringDraftAsync();
        if (_authoringDraft is null) throw new InvalidOperationException("Create or select a mod first.");
        var draft = _authoringDraft;
        await LinkOutfitMaterialsAsync(draft);
        var saved = await Task.Run(() => _arkiveModAuthoring.SaveDraftAsync(draft, skippedMeshes: skippedMeshes, parallelism: parallelism,
            progress: progress));
        _authoringDraft = await _modAuthoringWorkspace.SaveAsync(_authoringDraft with
        {
            ModId = saved.ModId,
            EditIds = saved.Bindings.Select(binding => binding.EditId).ToArray(),
            RemovedAssetIds = [],
            SavedBindings = saved.Bindings.ToDictionary(binding => binding.AssetId, binding => binding.EditId),
        });
        saved = await AttachOutfitOptionsAsync(saved);
        await ArkiveModSelectionService.SynchronizeAsync(_arkiveModLibrary, _arkiveModEdits);
        AuthoringStatusText.Text = $"Saved {saved.FileName}. Enable the mod in Mods to apply it.";
        return saved;
    }

    private async void AuthoringSaveButton_Click(object sender, RoutedEventArgs e) =>
        await RunAuthoringOperationAsync(async () => { await SaveAuthoringAsync(); await RefreshArkiveModsAsync("mod saved"); });

    private async void AuthoringApplyButton_Click(object sender, RoutedEventArgs e)
    {
        string? modId = null;
        await RunAuthoringOperationAsync(async () =>
        {
            var saved = await SaveAuthoringAsync();
            modId = saved.ModId;
            await _arkiveModLibrary.SetEnabledAsync(saved.ModId, true);
        });
        if (modId is null) return;
        await RefreshGuidedTextureModsAsync("authoring saved");
        await RefreshArkiveModsAsync("authoring saved", modId);
        ModifiedUpksTab.IsSelected = true;
        ModLibraryTab.IsSelected = true;
        await RunModApplyAsync(previewOnly: false);
    }

    private async void AuthoringPreviewChangesButton_Click(object sender, RoutedEventArgs e)
    {
        string? modId = null;
        await RunAuthoringOperationAsync(async () => { modId = (await SaveAuthoringAsync()).ModId; });
        if (modId is null) return;
        await RefreshArkiveModsAsync("authoring preview", modId);
        ModifiedUpksTab.IsSelected = true;
        ModLibraryTab.IsSelected = true;
        await RunModApplyAsync(previewOnly: true, previewModId: modId);
    }

    private async void AuthoringShareButton_Click(object sender, RoutedEventArgs e)
    {
        string? modId = null;
        await RunAuthoringOperationAsync(async () => { modId = (await SaveAuthoringAsync()).ModId; });
        if (modId is null) return;
        await RefreshArkiveModsAsync("authoring share", modId);
        ModLibraryExportButton_Click(sender, e);
    }

    private async void AuthoringIncludeCheckBox_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox { DataContext: AuthoringAssetRow row, IsChecked: { } include } || _authoringDraft is null) return;
        await RunAuthoringOperationAsync(async () =>
        {
            var edits = _authoringDraft.EditIds.ToHashSet();
            var references = _authoringDraft.ReferenceEditIds.ToHashSet();
            var removed = _authoringDraft.RemovedAssetIds.ToHashSet();
            if (row.Edit is { } edit)
            {
                if (include) { edits.Add(edit.EditId); references.Remove(edit.EditId); }
                else { edits.Remove(edit.EditId); references.Add(edit.EditId); }
            }
            if (row.AssetId is { } assetId) { if (include) removed.Remove(assetId); else removed.Add(assetId); }
            _authoringDraft = await _modAuthoringWorkspace.SaveAsync(_authoringDraft with
            { EditIds = edits.ToArray(), ReferenceEditIds = references.ToArray(), RemovedAssetIds = removed.ToArray() });
            AuthoringStatusText.Text = "Asset selection changed. Save mod to update its contents.";
        });
    }

    private async void AuthoringRemoveButton_Click(object sender, RoutedEventArgs e)
    {
        var rows = AuthoringAssetsGrid.SelectedItems.OfType<AuthoringAssetRow>().ToArray();
        if (rows.Length == 0 || _authoringDraft is null) return;
        await RunAuthoringOperationAsync(async () =>
        {
            await RemoveAuthoringAssetsAsync(rows);
        });
    }

    private static string AuthoringRowKey(AuthoringAssetRow row) => row.Edit?.EditId ?? row.WorkingEditId ?? row.AssetId ?? row.ObjectName;

    private async Task RemoveAuthoringAssetsAsync(IReadOnlyList<AuthoringAssetRow> rows)
    {
        _authoringDraft = await _modAuthoringWorkspace.SaveAsync(_authoringDraft!.RemoveAssets(
            rows.Select(row => row.Edit?.EditId ?? row.WorkingEditId).OfType<string>(),
            rows.Where(row => row.AssetId is not null).Select(row => row.AssetId!)));
        await LoadAuthoringAssetsAsync();
        AuthoringStatusText.Text = !AllWorkingAssets.Any()
            ? "All assets removed from the draft. Add new assets before saving. Working files and the saved mod are unchanged."
            : $"Removed {rows.Count:N0} asset(s) from the draft. Save mod to confirm; working files are retained.";
    }


}
