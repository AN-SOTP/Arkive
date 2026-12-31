using System.IO;
using System.Windows;
using Arkive.Core.Mods;
using Arkive.Core.Viewer;
using Arkive.Core.Proportions;
using Arkive.Core.Physics;
using Arkive.Core.Outfits;
using Arkive.Core.Textures;

namespace Arkive.App;

public partial class MainWindow
{
    private CancellationTokenSource? _modRender;

    private string RenderPath(ArkiveModLibraryEntry mod) => Path.Combine(_projectRoot, "cache", "mod-stills",
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes($"v1:{ModelViewerSceneService.CurrentSchemaVersion}:{mod.FileSha256}"))) + ".jpg");

    private void CancelModRender_Click(object sender, RoutedEventArgs e) => _modRender?.Cancel();

    private static bool CanOpenSavedAsset(ArkiveModFileAsset asset) => asset.Kind switch
    {
        UnifiedPackageAssetKind.SkeletalMesh or UnifiedPackageAssetKind.StaticMesh =>
            asset.Files.Any(f => f.Role == ArkiveModFileFormat.GlbRole && f.Bytes > 0),
        UnifiedPackageAssetKind.Texture2D =>
            asset.Files.Any(f => f.Role == ArkiveModFileFormat.ImageRole && f.Bytes > 0),
        _ => false,
    };

    private static ArkiveModFileAsset? DefaultViewerAsset(ArkiveModLibraryEntry entry) =>
        entry.Manifest.Assets.Where(CanOpenSavedAsset).MinBy(a => a.Kind == UnifiedPackageAssetKind.Texture2D ? 4 :
            a.Kind == UnifiedPackageAssetKind.StaticMesh ? 3 : MeshRank(a));

    private static int MeshRank(ArkiveModFileAsset asset) =>
        asset.Target.ObjectName.Contains("_dress", StringComparison.OrdinalIgnoreCase) ? 0 :
        asset.Target.ObjectName.Contains("_upper", StringComparison.OrdinalIgnoreCase) ? 1 : 2;

    private async void OpenModViewer_Click(object sender, RoutedEventArgs e)
    {
        if (_modRender != null || !ModLibraryIdle || SelectedModRows() is not [{ Status.FileMissing: false } row]) return;
        var entry = row.Entry;
        var selected = ModSavedAssetsTab.IsSelected && ModLibraryAssetsGrid.SelectedItems.Count == 1
            ? (ModLibraryAssetsGrid.SelectedItem as ModAssetRow)?.Status.Asset : null;
        var asset = selected == null ? DefaultViewerAsset(entry) :
            entry.Manifest.Assets.FirstOrDefault(a => a.AssetId == selected.AssetId && CanOpenSavedAsset(a));
        if (asset == null)
        {
            StatusText.Text = "Select a saved mesh or texture in Assets to preview it.";
            return;
        }
        using var job = _modRender = new CancellationTokenSource();
        ModRenderText.Text = $"Opening {entry.Manifest.Name} · {asset.Target.ObjectName}…";
        ModRenderProgress.Visibility = Visibility.Visible;
        UpdateModLibraryActionState();
        try
        {
            var packages = _arkiveModLibraryManifest.GamePackagesDirectory ?? _libraryRootPath;
            if (asset.Kind == UnifiedPackageAssetKind.Texture2D)
                await ShowSavedTextureAsync(entry, asset, packages, job.Token);
            else
            {
                if (!Directory.Exists(packages))
                    throw new InvalidOperationException("Choose the game Packages folder in Library setup to preview meshes.");
                await ShowSavedMeshAsync(entry, asset, packages, job.Token);
            }
            StatusText.Text = $"Previewing {entry.Manifest.Name} · {asset.Target.ObjectName} (saved version).";
        }
        catch (OperationCanceledException) when (job.IsCancellationRequested || !IsLoaded)
        {
            StatusText.Text = "Mod preview cancelled.";
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log($"Opening saved mod {entry.Manifest.Name} failed: {ex}");
            StatusText.Text = $"Could not preview {asset.Target.ObjectName}: {ex.Message}";
            ArkiveDialog.Show(this, StatusText.Text, "Arkive Asset Viewer", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _modRender = null;
            ModRenderProgress.Visibility = Visibility.Collapsed;
            UpdateModLibraryActionState();
        }
    }

    private async Task ShowSavedTextureAsync(ArkiveModLibraryEntry entry, ArkiveModFileAsset asset,
        string? packages, CancellationToken token)
    {
        var scratch = Path.Combine(_projectRoot, "cache", "mod-preview-" + Guid.NewGuid().ToString("N"));
        try
        {
            var image = await Task.Run(async () =>
            {
                var files = await ArkiveModFileService.ExtractAssetFilesAsync(
                    _arkiveModLibrary.GetModFilePath(entry), asset, scratch, token);
                return (await TextureEditableImageService.LoadAsync(files[ArkiveModFileFormat.ImageRole], token)).Image;
            }, token);
            token.ThrowIfCancellationRequested();
            var target = asset.Target;
            var package = Path.Combine(packages ?? "", Path.GetFileName(target.PhysicalPackageName));
            var viewer = ShowTextureViewer($"{entry.Manifest.Name} · {target.ObjectName}", image, null,
                () => Task.FromResult(image.DeepCopy()), package, target.ObjectName);
            viewer.HintText.Text = "Saved mod texture · read-only. Use Edit mod to change the working file.";
        }
        finally { await RemoveModPreviewAsync(scratch); }
    }

    private async void RenderMod_Click(object sender, RoutedEventArgs e)
    {
        if (_modRender != null || !ModLibraryIdle) return;
        var packages = _arkiveModLibraryManifest.GamePackagesDirectory ?? _libraryRootPath;
        if (!Directory.Exists(packages))
        {
            StatusText.Text = "Choose the game Packages folder in Library setup before rendering mod previews.";
            return;
        }
        var entries = SelectedModRows().Where(r => !r.Status.FileMissing && PreviewMesh(r.Entry) != null)
            .Select(r => r.Entry).ToArray();
        if (entries.Length == 0) return;
        using var batch = _modRender = new CancellationTokenSource();
        UpdateModLibraryActionState();
        ModRenderProgress.Visibility = Visibility.Visible;
        var completed = 0;
        var skipped = 0;
        try
        {
            for (var i = 0; i < entries.Length && !batch.IsCancellationRequested; ++i)
            {
                var entry = entries[i];
                ModRenderText.Text = $"Rendering mesh {i + 1} of {entries.Length} · {entry.Manifest.Name}";
                try
                {
                    if (File.Exists(CoverPath(entry.ModId))) { skipped++; continue; }
                    using var job = CancellationTokenSource.CreateLinkedTokenSource(batch.Token);
                    job.CancelAfter(TimeSpan.FromSeconds(100));
                    var image = await RenderMeshAsync(entry, packages, job.Token);
                    await StoreRenderAsync(entry, image, job.Token);
                    completed++;
                }
                catch (OperationCanceledException) when (batch.IsCancellationRequested) { break; }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    Log($"Mesh preview unavailable for {entry.Manifest.Name}: {ex.Message}");
                }
            }
            var outcome = batch.IsCancellationRequested ? "Cancelled" : "Finished";
            StatusText.Text = $"{outcome} · {completed} mesh previews rendered, {skipped} local covers kept." +
                (!batch.IsCancellationRequested && completed + skipped < entries.Length ? " Some previews were unavailable. See Diagnostics." : "");
        }
        finally
        {
            _modRender = null;
            ModRenderProgress.Visibility = Visibility.Collapsed;
            UpdateModLibraryActionState();
        }
    }

    private async Task StoreRenderAsync(ArkiveModLibraryEntry entry, byte[] jpeg, CancellationToken token)
    {
        var path = RenderPath(entry);
        await Task.Run(async () =>
        {
            using var input = new MemoryStream(jpeg, false);
            _ = DecodeCover(input);
            var folder = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + "." + Guid.NewGuid().ToString("N");
            try
            {
                await File.WriteAllBytesAsync(temp, jpeg, token);
                File.Move(temp, path, true);
            }
            finally { File.Delete(temp); }
            // Keep only small final stills, not working scenes. Old mod revisions age out too.
            foreach (var old in folder.EnumerateFiles("*.jpg").OrderByDescending(f => f.LastWriteTimeUtc).Skip(192))
                try { old.Delete(); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }, token);
        if (!token.IsCancellationRequested) RefreshModArtwork(entry.ModId);
    }

    private static ArkiveModFileAsset? PreviewMesh(ArkiveModLibraryEntry entry) =>
        entry.Manifest.Assets.Where(a => a.Kind == UnifiedPackageAssetKind.SkeletalMesh &&
            a.Files.Any(f => f.Role == ArkiveModFileFormat.GlbRole && f.Bytes is > 0 and <= 64 * 1024 * 1024))
            .MinBy(MeshRank);

    private async Task<ModelViewerRequest?[]?> PreviewSlotsAsync(StudioPreview preview, ArkiveModAssetTarget target,
        string packages, CancellationToken token)
    {
        var edits = preview.MaterialSlots(target.ObjectName);
        if (edits.Count == 0) return null;
        if (edits.Any(e => e.Slot is < 0 or >= 128) || edits.Select(e => e.Slot).Distinct().Count() != edits.Count)
            throw new InvalidDataException("Invalid or ambiguous material slots.");
        var slots = new ModelViewerRequest?[edits.Max(e => e.Slot) + 1];
        foreach (var edit in edits)
            slots[edit.Slot] = await StudioResourceAsync(packages, edit.Material, token)
                ?? throw new InvalidDataException($"Item material not indexed: {OutfitLooks.ObjectName(edit.Material)}");
        return slots;
    }

    // Some regional outfits reference body materials with unavailable texture imports.
    // Only replace unresolved skin, never a slot explicitly set by the mod.
    private async Task<ModelViewerRequest?[]?> MissingSkinAsync(ModelViewerScene scene, ModelViewerRequest?[]? look,
        string packages, CancellationToken token)
    {
        if (OutfitSwapBodies.ClassOf(scene.Object.ObjectName) is not { } prefix) return null;
        ModelViewerRequest?[]? repaired = null;
        foreach (var material in scene.Materials)
        {
            if (material.GameShader != null || material.TextureUrls.Count != 0 ||
                look?.ElementAtOrDefault(material.Slot) != null || !OutfitSwapBodies.IsSkin(material.Name)) continue;
            var part = OutfitSwapBodies.IsLowerSkin(material.Name) ? "lower" : "upper";
            var files = await _packageIndexStore.PackageFilesByAliasAsync(packages, null, token);
            if (files == null) break;
            foreach (var alias in new[] { prefix + "basebody", prefix + "av_basebody" })
            {
                if (!files.TryGetValue(alias, out var path)) continue;
                var clean = await _arkiveModApply.ResolveCleanPackageAsync(path, token);
                var catalog = _catalogReader.Read(clean);
                var candidates = catalog.Assets.Where(a => a.ClassName.Equals("MaterialInstanceConstant", StringComparison.OrdinalIgnoreCase)
                    && (a.ObjectName.Equals(prefix + "basebody_" + part + "_mi", StringComparison.OrdinalIgnoreCase) ||
                        a.ObjectName.Equals(prefix + "av_basebody_" + part + "_mi", StringComparison.OrdinalIgnoreCase))).ToList();
                if (candidates.Count != 1) continue;
                var m = candidates[0];
                repaired ??= scene.Materials.Select(s => look?.ElementAtOrDefault(s.Slot)).ToArray();
                repaired[material.Slot] = new(clean, alias, packages, m.ExportIndex - 1, m.SerialOffset, m.SerialSize, m.ClassName, m.ObjectName);
                break;
            }
        }
        return repaired;
    }

    private static Task RemoveModPreviewAsync(string scratch) => Task.Run(() =>
    {
        try { if (Directory.Exists(scratch)) Directory.Delete(scratch, true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    });

    private async Task ShowSavedMeshAsync(ArkiveModLibraryEntry entry, ArkiveModFileAsset mesh,
        string packages, CancellationToken token)
    {
        if (_umodelBridge == null) throw new InvalidOperationException("UModel is unavailable.");
        var root = ModelViewerService().Cache.RootDirectory;
        var scratch = Path.Combine(root, "mod-preview-" + Guid.NewGuid().ToString("N")[..12]);
        ModelViewerWindow? window = null;
        var handedOff = false;
        try
        {
            var scenes = new ModelViewerSceneService(_umodelBridge, new ModelViewerCache(scratch) { CompactKeys = true },
                protectionProvider: _protectionProvider);
            var (request, scene, motionParts) = await PrepareSavedMeshAsync(entry, mesh, packages, scenes, root, token);
            token.ThrowIfCancellationRequested();
            window = CreateModelViewerWindow(_ => null);
            window.Owner = this;
            window.Show();
            await window.ShowSavedModAsync(entry.Manifest.Name, request, scene, token, response: SavedSprings(entry.Manifest),
                body: motionParts, helperRig: OutfitMotionTransfer.SavedHelpers(mesh, entry.Manifest));
            if (!window.IsLoaded) return;
            window.Closed += async (_, _) => await RemoveModPreviewAsync(scratch);
            handedOff = true;
        }
        catch (OperationCanceledException) when (window is { IsLoaded: false } && !token.IsCancellationRequested)
        {
            _modRender?.Cancel();
            throw;
        }
        finally
        {
            if (!handedOff)
            {
                if (window?.IsLoaded == true) window.Close();
                await RemoveModPreviewAsync(scratch);
            }
        }
    }

    // A restoration overlay is not an editable stock upscale. Read actual recipes,
    // not descriptive tags, so viewing it before Apply uses its own tuning too.
    private static BodyMotionSettings SavedSprings(ArkiveModFileManifest manifest)
    {
        var settings = new BodyMotionSettings();
        static int Percent(float factor) => (int)Math.Round(factor * 100);
        foreach (var asset in manifest.Assets)
        {
            if (asset.Physics?.Fit.Motion is not { Valid: true } recipe) continue;
            if (asset.Target.ObjectName == OutfitMotionResolver.Chest)
                settings = settings with { Chest = Percent(recipe.Response), ChestStiffness = Percent(recipe.Stiffness) };
            if (asset.Target.ObjectName == OutfitMotionResolver.Hips)
                settings = settings with { Hips = Percent(recipe.Response), HipsStiffness = Percent(recipe.Stiffness),
                    HipsDamping = Percent(recipe.Damping), Belly = recipe.Independent?.Belly ?? 0,
                    Thighs = recipe.Independent?.Thighs ?? 0 };
        }
        return settings;
    }

    private async Task<(ModelViewerRequest Request, ModelViewerEdits Edits)> SavedMeshInputsAsync(
        StudioPreview preview, ArkiveModAssetTarget target, ModelViewerRequest request, string? objectPath,
        string packages, ModelViewerSceneService scenes, string scratch, List<string> problems, CancellationToken token)
    {
        var look = await PreviewSlotsAsync(preview, target, packages, token);
        if (look != null) request = request with { LookMaterials = look, PartialLook = true };
        var original = await scenes.PrepareAsync(request, null, token);
        if (await MissingSkinAsync(original.Scene, look, packages, token) is { } skin)
        {
            look = skin;
            request = request with { LookMaterials = skin, PartialLook = true };
            original = await scenes.PrepareAsync(request, null, token);
        }
        if (look != null && look.Where((m, i) => m != null && (i >= original.Scene.Materials.Count ||
            !original.Scene.Materials[i].Name.Equals(m.ObjectName, StringComparison.OrdinalIgnoreCase))).Any())
            throw new InvalidDataException("Missing item material: " + string.Join(", ", look.Select(x => x?.ObjectName))
                + ". " + string.Join("; ", original.Scene.Diagnostics.Take(6)));
        var bindings = preview.Bind(original.Scene, objectPath);
        var edits = await preview.ReadAsync(_arkiveModLibrary, bindings, Path.Combine(scratch, "mod"), null, problems, token);
        if (edits.MeshGlbPath == null) throw new InvalidDataException("The saved mesh did not match its target.");
        return (request, edits);
    }

    // Both previews bind the archive against clean game packages, never against live Workshop files.
    private Task<(ModelViewerRequest Request, string Scene, IReadOnlyList<ModelViewerObject>? MotionParts)> PrepareSavedMeshAsync(
        ArkiveModLibraryEntry entry, ArkiveModFileAsset mesh, string packages, ModelViewerSceneService scenes,
        string? viewerRoot, CancellationToken token) => Task.Run(async () =>
    {
        var scratch = scenes.Cache.RootDirectory;
        var package = mesh.Target.PhysicalPackageName;
        if (Path.GetFileName(package) != package || !package.EndsWith(".upk", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Invalid mesh package.");
        var clean = await _arkiveModApply.ResolveCleanPackageAsync(Path.Combine(packages, package), token);
        var still = viewerRoot == null;
        // A cached still belongs to one archive; interactive mesh overlays also
        // show the currently enabled outfit materials, without changing the mod.
        var preview = still || mesh.Kind != UnifiedPackageAssetKind.SkeletalMesh
            ? new StudioPreview([entry], StudioSource.Isolated, entry.ModId)
            : StudioPreview.ForSavedMesh(entry, _arkiveModLibraryManifest.Mods);
        var meshName = mesh.Target.ObjectName;
        var pieces = new List<ArkiveModFileAsset> { mesh };
        const string upper = "_upper_sk";
        if (meshName.EndsWith(upper, StringComparison.OrdinalIgnoreCase))
        {
            var lowerName = meshName[..^upper.Length] + "_lower_sk";
            var lower = entry.Manifest.Assets.FirstOrDefault(a => a.Kind == UnifiedPackageAssetKind.SkeletalMesh &&
                a.Target.PhysicalPackageName.Equals(mesh.Target.PhysicalPackageName, StringComparison.OrdinalIgnoreCase) &&
                a.Target.ObjectName.Equals(lowerName, StringComparison.OrdinalIgnoreCase) &&
                CanOpenSavedAsset(a) && (!still || a.Files.All(f => f.Bytes <= 64 * 1024 * 1024)));
            if (lower != null) pieces.Add(lower);
        }
        var scenesToRender = new List<ModelViewerSceneResult>();
        var motionParts = pieces.Any(OutfitMotionTransfer.UsesSwimwearRig) ? new List<ModelViewerObject>() : null;
        ModelViewerRequest? anchor = null;
        var catalog = _catalogReader.Read(clean);
        foreach (var piece in pieces)
        {
            token.ThrowIfCancellationRequested();
            var target = piece.Target;
            var matches = catalog.Assets.Where(a => a.ClassName.Equals(piece.Kind.ToString(), StringComparison.OrdinalIgnoreCase)
                && a.ObjectName.Equals(target.ObjectName, StringComparison.OrdinalIgnoreCase)).ToArray();
            var export = matches.Length == 1 ? matches[0] : matches.SingleOrDefault(a => a.ExportIndex - 1 == target.NativeExportIndex);
            if (export is null) throw new InvalidDataException("The mesh was not found in the source package.");
            var request = new ModelViewerRequest(clean, target.PackageAlias, packages, export.ExportIndex - 1,
                export.SerialOffset, export.SerialSize, export.ClassName, export.ObjectName);
            var problems = new List<string>();
            var (resolved, edits) = await SavedMeshInputsAsync(preview, target, request,
                ArkiveModObjectPath.IfAmbiguous(catalog.Assets, export), packages, scenes, scratch, problems, token);
            request = resolved;
            if (OutfitMotionTransfer.UsesSwimwearRig(piece) && edits.MeshGlbPath is { } originalGlb)
            {
                var alias = OutfitMotionTransfer.SwimwearDonor;
                var donor = await _arkiveModApply.ResolveCleanPackageAsync(OutfitMotionResolver.PackagePath(packages, alias), token);
                var rigged = OutfitMotionTransfer.PreviewSwimwear(await File.ReadAllBytesAsync(originalGlb, token),
                    target.ObjectName, donor, _protectionProvider, OutfitMotionTransfer.CustomSwimwear(piece));
                var path = Path.Combine(scratch, "donor-" + piece.AssetId + ".glb");
                await File.WriteAllBytesAsync(path, rigged, token);
                edits = edits with { MeshGlbPath = path };
                // Only resolve the motion from Naturewear. Keep the original materials and animation lookup.
                motionParts!.Add(new(donor, Path.GetFileName(donor), alias, export.ClassName,
                    alias + target.ObjectName[target.PackageAlias.Length..], 0, export.Kind));
            }
            else
                motionParts?.Add(new(clean, package, target.PackageAlias, export.ClassName,
                    export.ObjectName, export.ExportIndex - 1, export.Kind));
            if (OutfitMotionTransfer.UsesHelperRig(piece) && edits.MeshGlbPath is { } sourceGlb)
            {
                var path = Path.Combine(scratch, "helper-" + piece.AssetId + ".glb");
                var rigged = OutfitMotionTransfer.PreviewHelpers(await File.ReadAllBytesAsync(sourceGlb, token),
                    OutfitMotionTransfer.StrongHelpers(piece), OutfitMotionTransfer.UsesProbes(piece),
                    OutfitMotionTransfer.ControlledProbes(piece), OutfitMotionTransfer.AnatomicalHelpers(piece),
                    lower: target.ObjectName.EndsWith("_lower_sk", StringComparison.OrdinalIgnoreCase));
                await File.WriteAllBytesAsync(path, rigged, token);
                edits = edits with { MeshGlbPath = path };
            }
            var result = await scenes.PrepareAsync(request, edits, null, token);
            if (result.Scene.GeometrySource != "edited" ||
                (still && (result.Scene.Materials.Count == 0 || result.Scene.Textures.Count == 0)))
                throw new InvalidDataException("Missing edited mesh, materials or textures.");
            problems.AddRange(result.Scene.Edits?.Problems ?? []);
            Log($"Mod preview {request.ObjectName}: {result.Scene.Textures.Count} textures, {result.Scene.Materials.Count} materials. " +
                string.Join("|", result.Scene.Materials.Select(m => $"{m.Name}:{m.TextureUrls.Count}")) + " " +
                string.Join("; ", result.Scene.Edits?.Applied ?? []) + " " + string.Join("; ", problems));
            if (problems.Count > 0) throw new InvalidDataException(problems[0]);
            anchor ??= request;
            scenesToRender.Add(result);
        }
        return (anchor!, BodyProportionSceneCombiner.Combine(scenesToRender, viewerRoot ?? scratch).SceneJson,
            (IReadOnlyList<ModelViewerObject>?)motionParts);
    }, token);

    private async Task<byte[]> RenderMeshAsync(ArkiveModLibraryEntry entry, string packages, CancellationToken token)
    {
        if (_umodelBridge is null) throw new InvalidOperationException("UModel is unavailable.");
        var mesh = PreviewMesh(entry) ?? throw new InvalidOperationException("No suitable mesh.");
        var scratch = Path.Combine(_projectRoot, "cache", "mod-preview-" + Guid.NewGuid().ToString("N"));
        var scenes = new ModelViewerSceneService(_umodelBridge, new ModelViewerCache(scratch) { CompactKeys = true },
            protectionProvider: _protectionProvider);
        ModelViewerWindow? viewer = null;
        try
        {
            var (request, scene, _) = await PrepareSavedMeshAsync(entry, mesh, packages, scenes, viewerRoot: null, token);
            token.ThrowIfCancellationRequested();
            viewer = new ModelViewerWindow(scenes, _umodelBridge, Path.Combine(_projectRoot, "cache", "webview2"),
                _effectiveAppearanceTheme, _ => null, Log)
            {
                WindowStartupLocation = WindowStartupLocation.Manual, Left = -10000, Top = -10000,
                Width = 1090, Height = 840, ShowInTaskbar = false, ShowActivated = false, RememberViewSettings = false,
            };
            viewer.Show();
            return await viewer.CaptureModAsync(request, scene, token);
        }
        finally
        {
            viewer?.Close();
            await RemoveModPreviewAsync(scratch);
        }
    }
}
