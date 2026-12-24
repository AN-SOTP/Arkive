using System.IO;
using System.Windows;
using System.Windows.Controls;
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
    private sealed record MotionChoice(string Display, MotionClip Clip);

    private void OpenAnimations()
    {
        if (MotionClass.ItemsSource == null)
        {
            MotionCategory.ItemsSource = new[] { "All actions", "Emote", "Idle", "Movement", "Interaction", "Class", "Common", "Shared clips" };
            MotionLink.ItemsSource = new[] { "All links", "Direct", "Stance", "Disabled", "Ambiguous", "Unresolved", "No clip" };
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
            }.OrderBy(p => p.Value).ToArray();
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
        MotionTable.ItemsSource = filtered;
        MotionTable.SelectedItem = selected != null && filtered.Contains(selected) ? selected : filtered.FirstOrDefault();
        MotionStatus.Text = $"{filtered.Length:N0} links · {_motions.Clips.Count:N0} clips in the selected body and class sets. Search by name, command, ID or sequence.";
    }

    private void MotionTable_Changed(object sender, SelectionChangedEventArgs e)
    {
        MotionDonor.ItemsSource = null;
        MotionTitle.Text = MotionSummary.Text = MotionReuse.Text = MotionStages.Text = MotionMatchHint.Text = "";
        UpdateMotionButtons();
        if (MotionTable.SelectedItem is not MotionRow row || _motions == null) return;
        var a = row.Action;
        MotionTitle.Text = a.Title;
        var lines = new List<string> { $"{a.File} · {a.Data.Id} · {row.Status}" };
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
            MotionMatchHint.Text = "Comparison needs a direct, unambiguous clip reference.";
            return;
        }
        var choices = _motions.Rows.Where(r => r.CanCompare && r.Kind == row.Kind && r.Clip is { } clip &&
                MotionPreview.Compatible(target, clip))
            .DistinctBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
            .Select(r => new MotionChoice($"{r.Action.Title} · {r.Name}", r.Clip!)).OrderBy(c => c.Display).ToArray();
        MotionMatchHint.Text = $"{choices.Length} other {row.Kind.ToLowerInvariant()} clips with matching set and timing and no sequence events.";
        MotionDonor.ItemsSource = choices;
        if (choices.Length == 1) MotionDonor.SelectedIndex = 0;
        UpdateMotionButtons();
    }

    private void MotionDonor_Changed(object sender, SelectionChangedEventArgs e) => UpdateMotionButtons();

    private void UpdateMotionButtons()
    {
        var row = MotionTable.SelectedItem as MotionRow;
        MotionOriginal.IsEnabled = !_preparingMotion && row?.Clip?.Sequence.Frames > 0;
        MotionDonor.IsEnabled = MotionDonor.Items.Count > 0;
        MotionCompare.IsEnabled = !_preparingMotion && row?.CanCompare == true && MotionDonor.SelectedItem != null;
        var eligible = row != null && AnimationWorkshop.CanAuthor(row);
        MotionSave.IsEnabled = eligible && MotionCompare.IsEnabled;
        MotionCustom.IsEnabled = eligible && !_preparingMotion && File.Exists(Path.Combine(AppContext.BaseDirectory, "Arkive.MotionCodec.exe"));
        MotionSaveHint.Text = eligible
            ? (row!.Action.Label.Props > 0 ? $"Also changes the motion for {row.Action.Label.Props} world interactions. " : "") +
              "Experimental · Import the saved file under Mods to apply. Custom clips need the full reference rig, baked at the original frame rate and length."
            : "Preview only · Saving requires a direct emote with one known action and no sequence events.";
    }

    private async void MotionSave_Click(object sender, RoutedEventArgs e)
    {
        if (_preparingMotion || MotionTable.SelectedItem is not MotionRow { Clip: { } target } row ||
            !AnimationWorkshop.CanAuthor(row) || _motions == null || _libraryRootPath != _motionRoot) return;
        var donor = sender == MotionSave ? (MotionDonor.SelectedItem as MotionChoice)?.Clip : null;
        string? glb = null;
        if (sender == MotionCustom)
        {
            var open = new Microsoft.Win32.OpenFileDialog { Filter = "Baked animation (*.glb)|*.glb" };
            if (open.ShowDialog(this) != true) return;
            glb = open.FileName;
        }
        var save = new Microsoft.Win32.SaveFileDialog
        {
            Filter = "Arkive mod (*.arkive)|*.arkive",
            FileName = $"{target.Sequence.Name} - {donor?.Sequence.Name ?? "custom"}.arkive"
        };
        if (save.ShowDialog(this) != true) return;
        var output = save.FileName;
        using var loading = _motionLoad = new CancellationTokenSource();
        var token = loading.Token;
        _preparingMotion = true;
        UpdateMotionButtons();
        MotionStatus.Text = "Checking the reference package and motion…";
        try
        {
            var clean = await _arkiveModApply.ResolveCleanPackageAsync(target.Set.Path, token);
            await Task.Run(() => AnimationWorkshop.SaveAsync(clean, row, donor, glb, output, token), token);
            if (!token.IsCancellationRequested) MotionStatus.Text = $"Saved {output} · Import under Mods to test.";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!token.IsCancellationRequested) MotionStatus.Text = $"Could not create animation mod: {ex.Message}";
        }
        finally
        {
            if (_motionLoad == loading) _motionLoad = null;
            _preparingMotion = false;
            UpdateMotionButtons();
        }
    }

    private async void MotionPreview_Click(object sender, RoutedEventArgs e)
    {
        if (_preparingMotion || MotionTable.SelectedItem is not MotionRow { Clip: { } target } ||
            _motions == null || _libraryRootPath != _motionRoot || _motionRoot == null) return;
        var root = _motionRoot;
        var look = _motions.Look;
        var donor = sender == MotionCompare ? (MotionDonor.SelectedItem as MotionChoice)?.Clip : null;
        if (_umodelBridge == null)
        {
            MotionStatus.Text = "Set up UModel before previewing animations.";
            return;
        }
        _preparingMotion = true;
        UpdateMotionButtons();
        MotionStatus.Text = "Preparing the character and motion. The first preview of a set may take a while…";
        using var loading = _motionLoad = new CancellationTokenSource();
        var token = loading.Token;
        ModelViewerWindow? window = null;
        try
        {
            var scenes = ModelViewerService();
            var animations = ViewerAnimations();
            var (request, json) = await Task.Run(() => PrepareMotionBodyAsync(scenes, look, root, token), token);
            var all = ModelViewerAnimationService.GroupOf(target.Sequence.Name) == null ||
                      (donor != null && ModelViewerAnimationService.GroupOf(donor.Sequence.Name) == null);
            var set = await animations.PrepareAsync(target.Set.Path, target.Set.Info.Name, all, token);
            var rest = await animations.PrepareRestPoseAsync(set, request.PackagePath, request.ObjectName, token);
            var offer = MotionPreview.Create(set, rest, target, donor);
            token.ThrowIfCancellationRequested();
            window = new ModelViewerWindow(scenes, _umodelBridge, Path.Combine(_projectRoot, "cache", "webview2"),
                _effectiveAppearanceTheme, _ => null, Log)
            {
                Owner = this, RememberViewSettings = false, ParticleAssetRoot = ParticleTextureRoot,
                Animations = (_, _) => Task.FromResult<ModelViewerAnimationOffer?>(offer),
                Environments = FindViewerEnvironmentsAsync
            };
            window.Show();
            var name = donor == null ? target.Sequence.Name : $"{target.Sequence.Name} → {donor.Sequence.Name}";
            await window.ShowSavedModAsync(name, request, json, token, motionPreview: true);
            MotionStatus.Text = donor == null ? $"Previewing {name}" : "Switch between Original and Replacement in the viewer’s Animation list.";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested || window is { IsLoaded: false })
        {
            if (window?.IsLoaded == true) window.Close();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (window?.IsLoaded == true) window.Close();
            if (!token.IsCancellationRequested) MotionStatus.Text = $"Could not preview animation: {ex.Message}";
        }
        finally
        {
            if (_motionLoad == loading) _motionLoad = null;
            _preparingMotion = false;
            UpdateMotionButtons();
        }
    }

    private static async Task<(ModelViewerRequest, string)> PrepareMotionBodyAsync(ModelViewerSceneService scenes,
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
        return (anchor, BodyProportionSceneCombiner.Combine(parts, scenes.Cache.RootDirectory).SceneJson);
    }
}
