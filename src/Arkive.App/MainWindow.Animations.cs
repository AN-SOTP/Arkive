using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Arkive.Core.Animations;
using Arkive.Core.Extraction;
using Arkive.Core.GameData;
using Arkive.Core.Mods;
using Arkive.Core.Proportions;
using Arkive.Core.Skills;
using Arkive.Core.Viewer;

namespace Arkive.App;

public partial class MainWindow
{
    private CancellationTokenSource? _motionLoad;
    private AnimationCatalogue? _motions;
    private string? _motionRoot;
    private bool _preparingMotion;
    private sealed record MotionClassOption(string Key, string Label)
    {
        public override string ToString() => Label;
    }
    private sealed record MotionChoice(string Display, MotionClip Clip)
    {
        public override string ToString() => Display;
    }
    private MotionRow? _motionRow;

    private void OpenAnimations()
    {
        if (MotionClass.ItemsSource == null)
        {
            MotionCategory.ItemsSource = new[] { "All actions", "Editable", "Editable emotes", "Emote", "Idle", "Movement", "Interaction", "Class", "Common", "Shared clips", "Other" };
            MotionLink.ItemsSource = new[] { "All links", "Direct", "Stance", "Disabled", "Ambiguous", "Unresolved", "No clip", "Set only" };
            MotionLink.SelectedIndex = 0;
            MotionCategory.SelectedIndex = 0;
            MotionClass.ItemsSource = new Dictionary<string, string>
            {
                ["ARCANA"] = "Arcanist",
                ["BARD"] = "Bard",
                ["BATTLEMASTER"] = "Wardancer",
                ["BATTLEMASTER_MALE"] = "Striker",
                ["BERSERKER"] = "Berserker",
                ["BERSERKER_FEMALE"] = "Slayer · Female Warrior",
                ["BLADE"] = "Deathblade",
                ["BLASTER"] = "Artillerist",
                ["DELAIN"] = "Delain",
                ["DEMONIC"] = "Shadowhunter",
                ["DESTROYER"] = "Destroyer",
                ["DIMENSIONMASTER"] = "Dimensionmaster",
                ["DRAGONHUMAN"] = "Dragonhuman",
                ["DRAGONKNIGHT"] = "GuardianKnight",
                ["DRUID"] = "Wildsoul",
                ["ELEMENTALMASTER"] = "Sorceress",
                ["FIGHTER"] = "Fighter",
                ["FIGHTER_MALE"] = "Male Fighter",
                ["GUNLANCER"] = "Gunlancer",
                ["GUNNER"] = "Gunner",
                ["GUNNER_FEMALE"] = "Female Gunner",
                ["HAWKEYE"] = "Sharpshooter",
                ["HOLYKNIGHT"] = "Paladin",
                ["HOLYKNIGHT_FEMALE"] = "Valkyrie",
                ["HUNTER"] = "Deadeye",
                ["HUNTER_FEMALE"] = "Gunslinger",
                ["INFIGHTER"] = "Scrapper",
                ["INFIGHTER_MALE"] = "Breaker",
                ["KIMASTER"] = "Soulfist",
                ["LANCEMASTER"] = "Glaivier",
                ["MAGICIAN"] = "Magician",
                ["REAPER"] = "Reaper",
                ["SCOUTER"] = "Machinist",
                ["SOULEATER"] = "Souleater",
                ["SPECIALIST"] = "Specialist",
                ["SPECIALIST_MALE"] = "Male Specialist",
                ["SUMMONER"] = "Summoner",
                ["WARRIOR"] = "Warrior",
                ["WARRIOR_FEMALE"] = "Female Warrior",
                ["WEATHERARTIST"] = "Aeromancer",
                ["YINYANGSHI"] = "Artist",
            }.OrderBy(p => p.Value).Select(p => new MotionClassOption(p.Key, p.Value)).ToArray();
            MotionClass.SelectedValue = "BERSERKER_FEMALE";
        }
        else if (_motions == null || _motionRoot != _libraryRootPath) _ = LoadMotionsAsync();
    }

    private void MotionClass_Changed(object sender, SelectionChangedEventArgs e) => _ = LoadMotionsAsync();
    private void MotionReload_Click(object sender, RoutedEventArgs e) => _ = LoadMotionsAsync();

    private async Task LoadMotionsAsync()
    {
        _motionLoad?.Cancel();
        _motions = null;
        MotionTable.ItemsSource = null;
        if (MotionClass.SelectedValue is not string file) return;
        if (_libraryRootPath is not { Length: > 0 } root || !Directory.Exists(root))
        {
            MotionStatus.Text = "Choose your game packages in Library setup first.";
            return;
        }
        using var loading = _motionLoad = new CancellationTokenSource();
        var token = loading.Token;
        MotionStatus.Text = "Reading actions and animation sets…";
        try
        {
            string? warning = null;
            var result = await Task.Run(async () =>
            {
                MotionLabels? labels = null;
                try
                {
                    var game = Path.GetFullPath(Path.Combine(root, "..", ".."));
                    labels = await MotionLabels.OpenAsync(new GameDataArchive(game, _projectRoot, new LostArkProcessGuard()), token);
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or Microsoft.Data.Sqlite.SqliteException)
                {
                    warning = ex.Message;
                }
                using (labels) return AnimationCatalogue.Load(root, file, labels, token);
            }, token);
            if (token.IsCancellationRequested || root != _libraryRootPath) return;
            _motions = result;
            _motionRoot = root;
            FilterMotions();
            if (warning != null) MotionStatus.Text += " · Labels unavailable: " + warning;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!token.IsCancellationRequested) MotionStatus.Text = $"Could not read animations: {ex.Message}";
        }
        finally
        {
            if (_motionLoad == loading) _motionLoad = null;
        }
    }

    private void MotionFilter_Changed(object sender, RoutedEventArgs e) => FilterMotions();

    private void FilterMotions()
    {
        if (_motions == null) return;
        var words = MotionQuery.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var filtered = _motions.Rows.Where(r => MotionLink.SelectedIndex == 0 || r.Status == MotionLink.SelectedItem as string)
            .Where(r => MotionCategory.SelectedItem switch
        {
            "Shared clips" => r.Callers.Count > 1,
            "Editable" => AnimationWorkshop.CanAuthor(r),
            "Editable emotes" => r.Kind == "Emote" && AnimationWorkshop.CanAuthor(r),
            "All actions" => true,
            _ => r.Kind == MotionCategory.SelectedItem as string
        }).Where(r =>
        {
            if (words.Length == 0) return true;
            var fields = $"{r.Action.Display} {r.Action.Data.Name} {r.Action.Label.Command} {r.Name} {r.SetName} {r.Kind} {r.Status} " +
                string.Join(" ", r.Matches.Select(c => c.Set.Info.Name));
            return words.All(w => fields.Contains(w, StringComparison.OrdinalIgnoreCase));
        }).ToArray();
        var selected = MotionTable.SelectedItem as MotionRow;
        // Rebinding clears the grid's selection temporarily. Keep the imported take and name
        // when a search refinement leaves us on the same target.
        MotionTable.SelectionChanged -= MotionTable_Changed;
        try
        {
            MotionTable.ItemsSource = filtered;
            MotionTable.SelectedItem = selected != null && filtered.Contains(selected) ? selected : filtered.FirstOrDefault();
        }
        finally { MotionTable.SelectionChanged += MotionTable_Changed; }
        if (!ReferenceEquals(selected, MotionTable.SelectedItem)) ShowMotionSelection();
        MotionStatus.Text = $"{filtered.Length:N0} links · {_motions.Clips.Count:N0} clips in the selected body and class sets. Search by name, command, ID or sequence.";
    }

    private void MotionTable_Changed(object sender, SelectionChangedEventArgs e) => ShowMotionSelection();

    private void ShowMotionSelection()
    {
        var row = MotionTable.SelectedItem as MotionRow;
        MotionSetPicker.SelectedIndex = -1;
        MotionSetPicker.ItemsSource = row?.Matches.Count > 1
            ? row.Matches.Select(m => new MotionChoice(m.Set.Info.Name, m)).ToArray() : null;
        MotionSetPicker.Visibility = row?.Matches.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        ShowMotionClip(row);
    }

    private void MotionSetChanged(object sender, SelectionChangedEventArgs e)
    {
        if (MotionSetPicker.SelectedItem is MotionChoice choice && MotionTable.SelectedItem is MotionRow row)
            ShowMotionClip(row with { Matches = [choice.Clip] });
    }

    private void MotionVariantChanged(object sender, SelectionChangedEventArgs e)
    {
        if (MotionOrder != null) MotionOrder.Text = (MotionVariant.SelectedItem as MotionPath)?.Order ?? "";
    }

    private void ShowMotionClip(MotionRow? row)
    {
        _motionRow = row;
        MotionVariant.ItemsSource = row == null || _motions == null ? null : MotionPath.For(row, _motions.Rows);
        MotionVariant.SelectedIndex = MotionVariant.Items.Count > 0 ? 0 : -1;
        MotionPathPanel.Visibility = MotionVariant.Items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        _import = null;
        MotionPlays.SelectedIndex = 0;
        _suggestedMotionName = MotionName.Text = MotionFile.Text = "";
        MotionDonor.ItemsSource = null;
        MotionTitle.Text = MotionSummary.Text = MotionReuse.Text = MotionStages.Text = MotionMatchHint.Text = "";
        UpdateMotionButtons();
        if (row == null || _motions == null) return;
        var a = row.Action;
        MotionTitle.Text = a.Title;
        var lines = new List<string> { row.Uses.Count == 0 ? "Animation set · no linked action" : $"{a.File} · {a.Data.Id} · {row.Status}" };
        if (a.Label.Command.Length > 0) lines.Add(a.Label.Command.Replace("|", " · "));
        if (a.Label.Props > 0) lines.Add($"{a.Label.Props:N0} interaction records");
        if (row.Uses.Any(u => u.Selector)) lines.Add("The active stance determines which candidate plays.");
        if (row.Matches.Count > 1) lines.Add("More than one set contains this sequence. The active set is unknown.");
        foreach (var c in row.Matches)
            lines.Add($"{c.Set.Info.Name} · {c.Sequence.Name}\n{c.Sequence.Frames} frames · {c.Sequence.LengthSeconds:0.###} s · {c.Set.Info.TrackBones.Count} tracks · {c.Sequence.Notifies.Count} sequence events");
        MotionSummary.Text = string.Join("\n", lines);
        MotionReuse.Text = row.Callers.Count == 0 ? "No sequence reference." :
            string.Join("\n", row.Callers.Select(c => c.Display));
        MotionStages.Text = string.Join("\n\n", row.Uses.Select(u =>
        {
            var stage = a.Data.Stages[u.Stage - 1];
            var kinds = stage.Notifies.Where(n => n.Kind is not ("Anim" or "Stance_Anim")).Select(n => n.Kind).Distinct();
            return $"Variant {u.Variant} · stage {u.Stage} · {stage.Name}\n" +
                $"At {u.Start:0.###} s · stage {stage.Duration:0.###} s · {stage.Rate:0.##}×" +
                (u.Selector ? " · stance candidate" : "") + (u.Disabled ? " · disabled" : "") + "\n" + string.Join(", ", kinds);
        }));

        if (!row.CanCompare || row.Clip is not { } target)
        {
            MotionMatchHint.Text = AnimationWorkshop.Blocker(row) ?? "";
            return;
        }
        var titles = _motions.Rows.Where(r => r.Uses.Count > 0).ToLookup(r => r.Name, StringComparer.OrdinalIgnoreCase);
        var choices = _motions.Clips.Where(clip => MotionPreview.Compatible(target, clip))
            .GroupBy(c => c.Sequence.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() == 1)
            .Select(g => new MotionChoice(titles[g.Key].FirstOrDefault() is { } link ? $"{link.Action.Title} · {g.Key}" : g.Key, g.First()))
            .OrderBy(c => c.Display).ToArray();
        MotionMatchHint.Text = $"{choices.Length} clips with matching set and timing. Target events are retained.";
        MotionDonor.ItemsSource = choices;
        if (choices.Length == 1) MotionDonor.SelectedIndex = 0;
        UpdateMotionButtons();
    }

    private MotionImport? _import;
    private string _suggestedMotionName = "";

    private bool SelectMotionAt(object source)
    {
        if (source is not DependencyObject element ||
            ItemsControl.ContainerFromElement(MotionTable, element) is not DataGridRow { Item: MotionRow row }) return false;
        MotionTable.SelectedItem = row;
        return true;
    }

    private void MotionDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || !SelectMotionAt(e.OriginalSource)) return;
        e.Handled = true;
        OpenMotionSelection();
    }

    private void MotionKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        OpenMotionSelection();
    }

    private void OpenMotionSelection()
    {
        if (MotionOriginal.IsEnabled) MotionPreview_Click(MotionOriginal, new RoutedEventArgs());
        else if (MotionSetPicker.IsVisible) MotionSetPicker.IsDropDownOpen = true;
    }

    private void MotionRightClick(object sender, MouseButtonEventArgs e) => SelectMotionAt(e.OriginalSource);

    private void MotionMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (_motionRow == null || e.CursorLeft >= 0 && !SelectMotionAt(e.OriginalSource))
        {
            e.Handled = true;
            return;
        }
        BuildMotionMenu();
    }

    private void BuildMotionMenu()
    {
        var items = MotionTable.ContextMenu.Items;
        items.Clear();
        void Command(Button button, RoutedEventHandler handler)
        {
            var entry = new MenuItem { Header = button.Content, IsEnabled = button.IsEnabled };
            entry.Click += (_, args) => { if (button.IsEnabled) handler(button, args); };
            items.Add(entry);
        }
        Command(MotionOriginal, MotionPreview_Click);
        if (MotionVariant.Items.Count > 0) Command(MotionFull, MotionPreview_Click);
        Command(MotionCompare, MotionPreview_Click);
        items.Add(new Separator());
        Command(MotionTemplate, MotionTemplate_Click);
        Command(MotionCustom, MotionCustom_Click);
        Command(MotionRetargetGlb, MotionCustom_Click);
        Command(MotionFbx, MotionCustom_Click);
        if (_import != null) Command(MotionClear, MotionClear_Click);
        items.Add(new Separator());
        Command(MotionLibrary, MotionSave_Click);
        Command(MotionSave, MotionSave_Click);
    }

    private void MotionDonor_Changed(object sender, SelectionChangedEventArgs e) => SuggestMotionName();
    private void MotionName_Changed(object sender, TextChangedEventArgs e) => UpdateMotionButtons();
    private void MotionCancel_Click(object sender, RoutedEventArgs e) => _motionLoad?.Cancel();

    private void MotionClear_Click(object sender, RoutedEventArgs e)
    {
        _import = null;
        MotionFile.Text = "";
        SuggestMotionName();
    }

    private void SuggestMotionName()
    {
        if (MotionName.Text == _suggestedMotionName || string.IsNullOrWhiteSpace(MotionName.Text))
        {
            var row = _motionRow;
            string? source = _import != null ? "Custom" : (MotionDonor.SelectedItem as MotionChoice)?.Clip.Sequence.Name;
            _suggestedMotionName = source != null && row != null ? $"{row.Action.Title} - {source}" : "";
            MotionName.Text = _suggestedMotionName;
        }
        UpdateMotionButtons();
    }

    private void UpdateMotionButtons()
    {
        if (MotionSaveHint == null) return;
        var row = _motionRow;
        var blocker = row == null ? "Select an animation to get started." : AnimationWorkshop.Blocker(row);
        var eligible = blocker == null;
        bool active = !_preparingMotion;
        MotionToolbar.IsEnabled = MotionTable.IsEnabled = active;
        MotionVariant.IsEnabled = MotionSetPicker.IsEnabled = active;
        MotionEquipment.IsEnabled = active;
        MotionFull.IsEnabled = active && MotionVariant.SelectedItem != null;
        MotionCancel.Visibility = active ? Visibility.Collapsed : Visibility.Visible;
        MotionOriginal.IsEnabled = active && row?.Clip?.Sequence.Frames > 0;
        MotionDonor.Visibility = _import == null ? Visibility.Visible : Visibility.Collapsed;
        MotionFile.Visibility = MotionClear.Visibility = _import == null ? Visibility.Collapsed : Visibility.Visible;
        MotionClear.IsEnabled = active;
        MotionDonor.IsEnabled = active && MotionDonor.Items.Count > 0;
        MotionCompare.IsEnabled = active && row?.CanCompare == true && (_import != null || MotionDonor.SelectedItem != null);
        var codec = File.Exists(Path.Combine(AppContext.BaseDirectory, "Arkive.MotionCodec.exe"));
        MotionCustom.IsEnabled = MotionTemplate.IsEnabled = eligible && active;
        MotionFbx.IsEnabled = eligible && active && AnimationWorkshop.FbxAvailable;
        MotionRetargetGlb.IsEnabled = eligible && active;
        MotionPlays.IsEnabled = MotionRetargetGlb.IsEnabled && _import?.Fit == null;
        MotionName.IsEnabled = eligible && active;
        MotionSave.IsEnabled = eligible && MotionCompare.IsEnabled && !string.IsNullOrWhiteSpace(MotionName.Text) &&
            (_import == null || codec);
        MotionLibrary.IsEnabled = MotionSave.IsEnabled && ModLibraryIdle;
        MotionRigHint.Text = eligible && row?.Clip is { } clip
            ? $"{clip.Sequence.Frames} frames · {clip.Sequence.LengthSeconds:0.##} s · {AnimationWorkshop.DisplayRate(clip):0.###} fps. " +
              (_import?.Fit is { } fit
                  ? $"{fit.Format} · {fit.Mapped} joints · {fit.Seconds:0.##} s × {fit.Repeats} fitted at {fit.Seconds * fit.Repeats / clip.Sequence.LengthSeconds:0.##}× speed." +
                    (fit.PelvisMotion ? "" : " This set locks pelvis movement.")
                  : "Load GLB: one linear clip baked on the exported rig. Retarget: one humanoid clip. Set Plays before importing a loop." +
                    (AnimationWorkshop.FbxAvailable ? "" : " FBX reader missing in this build.")) +
              (codec ? "" : " This build lacks the encoder. Custom clips can only be previewed.")
            : "";
        MotionSaveHint.Text = eligible
            ? (row!.Callers.Count > 1 ? $"Shared by {row.Callers.Count} actions. " : "") +
              (row.Action.Label.Props > 0 ? $"Also used by {row.Action.Label.Props} world interactions. " : "") +
              "This changes the sequence for every class using this set. New mods start disabled. Enable one replacement at a time, then Apply changes." +
              (!ModLibraryIdle ? " Wait for the mod library to finish before adding." : "")
            : "Preview only · " + blocker;
    }

    private async Task RunMotionAsync(string message, Func<MotionRow, string, CancellationToken, Task> action)
    {
        if (_preparingMotion || _motionRow is not MotionRow { Clip: { } target } row ||
            _motions == null || _libraryRootPath != _motionRoot || _motionRoot == null) return;
        using var loading = _motionLoad = new CancellationTokenSource();
        var token = loading.Token;
        _preparingMotion = true;
        UpdateMotionButtons();
        MotionStatus.Text = message;
        try
        {
            var clean = await _arkiveModApply.ResolveCleanPackageAsync(target.Set.Path, token);
            token.ThrowIfCancellationRequested();
            await action(row, clean, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { MotionStatus.Text = "Cancelled."; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            MotionStatus.Text = $"Animation: {ex.Message}";
            Log($"Animation operation failed: {ex}");
        }
        finally
        {
            if (_motionLoad == loading) _motionLoad = null;
            _preparingMotion = false;
            UpdateMotionButtons();
        }
    }

    private async void MotionTemplate_Click(object sender, RoutedEventArgs e)
    {
        if (_motionRow is not MotionRow { Clip: { } target }) return;
        var save = new Microsoft.Win32.SaveFileDialog
        {
            Filter = "Reference animation (*.glb)|*.glb", FileName = $"{target.Sequence.Name} - rig.glb"
        };
        if (save.ShowDialog(this) != true) return;
        await RunMotionAsync("Reading the clean reference rig…", async (row, clean, token) =>
        {
            var bytes = await Task.Run(() => AnimationWorkshop.Template(clean, row, token), token);
            string temp = save.FileName + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await File.WriteAllBytesAsync(temp, bytes, token);
                token.ThrowIfCancellationRequested();
                File.Move(temp, save.FileName, overwrite: true);
            }
            finally { File.Delete(temp); }
            MotionStatus.Text = $"Saved {save.FileName}. Edit the neutral take, bake it and choose Load GLB.";
        });
    }

    private async void MotionCustom_Click(object sender, RoutedEventArgs e)
    {
        bool fbx = sender == MotionFbx;
        bool retargetGlb = sender == MotionRetargetGlb;
        int repeats = fbx || retargetGlb ? MotionPlays.SelectedIndex + 1 : 1;
        var open = new Microsoft.Win32.OpenFileDialog
        {
            Filter = fbx ? "Humanoid animation (*.fbx)|*.fbx" : retargetGlb
                ? "Humanoid animation (*.glb)|*.glb" : "Baked animation (*.glb)|*.glb"
        };
        if (open.ShowDialog(this) != true) return;
        await RunMotionAsync(fbx || retargetGlb ? "Mapping joints and fitting the motion…" : "Checking the reference rig, timing and curves…", async (row, clean, token) =>
        {
            var result = await Task.Run(() => AnimationWorkshop.ImportAsync(clean, row, open.FileName, token, repeats, retargetGlb), token);
            token.ThrowIfCancellationRequested();
            MotionDonor.SelectedIndex = -1;
            _import = result;
            MotionFile.Text = $"{open.SafeFileName} · {result.Curves.Tracks.Count} animated tracks";
            SuggestMotionName();
            MotionStatus.Text = "Custom motion validated. Compare it in 3D or save it as a mod.";
        });
    }

    private async void MotionSave_Click(object sender, RoutedEventArgs e)
    {
        var library = sender == MotionLibrary;
        if (!MotionSave.IsEnabled || library && !ModLibraryIdle) return;
        var donor = _import == null ? (MotionDonor.SelectedItem as MotionChoice)?.Clip : null;
        var custom = _import;
        var name = MotionName.Text.Trim();
        var save = new Microsoft.Win32.SaveFileDialog
        {
            Filter = "Arkive mod (*.arkive)|*.arkive", FileName = ArkiveModLibrary.SuggestFileName(name)
        };
        if (!library && save.ShowDialog(this) != true) return;
        await RunMotionAsync("Checking the reference package and verifying the replacement…", async (row, clean, token) =>
        {
            var manifest = await Task.Run(() => AnimationWorkshop.PrepareAsync(clean, row, donor, custom, name, token), token);
            token.ThrowIfCancellationRequested();
            if (!library)
            {
                await AnimationWorkshop.WriteAsync(save.FileName, manifest, token);
                MotionStatus.Text = $"Saved {save.FileName}.";
                return;
            }
            if (!ModLibraryIdle)
            {
                MotionStatus.Text = "The mod library is busy. Try Add to Mods again when it finishes.";
                return;
            }
            MotionCancel.Visibility = Visibility.Collapsed;
            MotionStatus.Text = "Adding to the mod library…";
            await RunModLibraryOperationAsync("Create animation mod", async () =>
            {
                var entry = await AnimationWorkshop.AddAsync(_arkiveModLibrary, manifest);
                return MotionStatus.Text = $"Added {entry.Manifest.Name} to Mods (disabled). No game files changed.";
            }, manifest.ModId);
        });
    }

    private async void MotionPreview_Click(object sender, RoutedEventArgs e)
    {
        if (_preparingMotion || _motionRow is not MotionRow { Clip: { } target } ||
            _motions == null || _libraryRootPath != _motionRoot || _motionRoot == null) return;
        var root = _motionRoot;
        var look = _motions.Look;
        var donor = sender == MotionCompare && _import == null ? (MotionDonor.SelectedItem as MotionChoice)?.Clip : null;
        if (_umodelBridge == null)
        {
            MotionStatus.Text = "Set up UModel before previewing animations.";
            return;
        }
        var imported = sender == MotionCompare ? _import : null;
        var path = sender == MotionFull ? MotionVariant.SelectedItem as MotionPath : null;
        await RunMotionAsync("Preparing the character and motion. The first preview of a set may take a while…", async (_, clean, token) =>
        {
            ModelViewerWindow? window = null;
            IDisposable? preview = null;
            try
            {
                var scenes = ModelViewerService();
                var animations = ViewerAnimations();
                var (request, body) = await Task.Run(() => PrepareMotionBodyAsync(scenes, look, root, token), token);
                SkillPlayback? action = null;
                if (path != null && MotionEquipment.IsChecked == true)
                {
                    var selected = _motionRow.Action;
                    IProgress<string> progress = new Progress<string>(text => { if (_motionLoad?.Token == token) MotionStatus.Text = text; });
                    try
                    {
                        await EnsureGameDatabaseAsync("animation effects");
                        action = await SkillPreview().PrepareAsync(request, selected.File, selected.Data.Id, 0, null,
                            (text, _) => progress.Report(text), token, fullAction: new(selected, path, look, body));
                    }
                    catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
                    {
                        Log($"Full action preview: {ex}");
                        MotionStatus.Text = "Showing animation only: " + ex.Message;
                    }
                }
                var json = action?.SceneJson ?? BodyProportionSceneCombiner.Combine(body, scenes.Cache.RootDirectory).SceneJson;
                var required = path?.Parts.Select(p => p.Clip).ToList() ?? [target];
                if (donor != null) required.Add(donor);
                var caches = new Dictionary<MotionSet, ModelViewerAnimationSet>();
                foreach (var group in required.GroupBy(c => c.Set))
                {
                    string original = group.Key == target.Set ? clean :
                        await _arkiveModApply.ResolveCleanPackageAsync(group.Key.Path, token);
                    bool skills = group.All(c => c.Sequence.Name.StartsWith("sk_", StringComparison.OrdinalIgnoreCase));
                    bool all = !skills && group.Any(c => ModelViewerAnimationService.GroupOf(c.Sequence.Name) == null);
                    caches.Add(group.Key, await animations.PrepareAsync(original, group.Key.Info.Name, all, token, skills));
                }
                var set = caches[target.Set];
                var rest = await animations.PrepareRestPoseAsync(set, request.PackagePath, request.ObjectName, token);
                ModelViewerAnimationOffer offer;
                if (path != null)
                {
                    var sequence = await Task.Run(() => new ActionPreview(path, caches, rest, token, set), token);
                    preview = sequence;
                    offer = sequence.Offer;
                }
                else if (imported != null)
                {
                    var take = new MotionPreview.Custom(set, rest, target, imported);
                    preview = take;
                    offer = take.Offer;
                }
                else offer = MotionPreview.Create(set, rest, target, donor);
                token.ThrowIfCancellationRequested();
                window = new ModelViewerWindow(scenes, _umodelBridge, Path.Combine(_projectRoot, "cache", "webview2"),
                    _effectiveAppearanceTheme, _ => null, Log)
                {
                    Owner = this, RememberViewSettings = false, ParticleAssetRoot = ParticleTextureRoot,
                    BodySprings = LiveMotionResolver(),
                    Animations = (_, _) => Task.FromResult<ModelViewerAnimationOffer?>(offer),
                    Environments = FindViewerEnvironmentsAsync
                };
                if (preview != null) window.Closed += (_, _) => preview.Dispose();
                window.Show();
                var name = path != null ? $"{_motionRow.Action.Title} · {path.Label}" :
                    imported != null ? $"{target.Sequence.Name} → Custom" : donor == null ? target.Sequence.Name : $"{target.Sequence.Name} → {donor.Sequence.Name}";
                await window.ShowSavedModAsync(name, request, json, token, motionPreview: true, action,
                    body: body.Select(p => p.Scene.Object).ToArray());
                if (path != null && MotionEquipment.IsChecked == true && action == null) return;
                MotionStatus.Text = donor == null && imported == null ? $"Previewing {name}" : "Switch between Original and Replacement in the viewer’s Animation list.";
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested && window is { IsLoaded: false })
            {
                preview?.Dispose();
                MotionStatus.Text = "Preview closed.";
            }
            catch
            {
                if (window?.IsLoaded == true) window.Close();
                preview?.Dispose();
                throw;
            }
        });
    }

    internal static async Task<(ModelViewerRequest, List<ModelViewerSceneResult>)> PrepareMotionBodyAsync(ModelViewerSceneService scenes,
        ClassLook look, string root, CancellationToken token)
    {
        var game = ExportGame.Open(root);
        var parts = new List<ModelViewerSceneResult>();
        ModelViewerRequest? anchor = null;
        foreach (var slot in new[] { "Upper", "Lower", "Arm", "Face", "Hair", "Shoulder" })
        {
            token.ThrowIfCancellationRequested();
            if (!look.Parts.TryGetValue(slot, out var mesh)) continue;
            using var package = game.OpenPackage(mesh.Package);
            var asset = package?.Catalog.Assets.SingleOrDefault(a =>
                a.ClassName.Equals("SkeletalMesh", StringComparison.OrdinalIgnoreCase) &&
                a.ObjectName.Equals(mesh.Object, StringComparison.OrdinalIgnoreCase));
            if (package == null || asset == null) throw new InvalidDataException($"Missing {slot} mesh: {mesh.Object}.");
            var request = new ModelViewerRequest(package.Path, mesh.Package, root, asset.ExportIndex - 1,
                asset.SerialOffset, asset.SerialSize, asset.ClassName, asset.ObjectName);
            if (slot == "Upper") anchor = request;
            parts.Add(await scenes.PrepareAsync(request, null, token));
        }
        if (anchor == null) throw new InvalidDataException("No upper body for this class.");
        return (anchor, parts);
    }
}
