using System.IO;
using System.Text.Json;
using System.Windows;
using Arkive.Core.Meshes;
using Arkive.Core.Mods;
using Arkive.Core.Outfits;
using Arkive.Core.Textures;

namespace Arkive.App;

// Edit mods tools for outfits made from an artist's own mesh and pictures: a picture's own transparency, and the
// choices that live in the outfit's item looks (see OutfitPieceOptions).
public partial class MainWindow : Window
{
    /// <summary>Whether the selected row is a picture that can carry transparency (normal maps store none).</summary>
    private static bool CanCarryTransparency(AuthoringAssetRow? row) =>
        row?.Edit?.Entry is GuidedTextureModProjectEntry texture &&
        !texture.Manifest.PixelFormat.Contains("BC5", StringComparison.OrdinalIgnoreCase) &&
        !texture.Manifest.PixelFormat.Contains("ATI2", StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether the selected row is a player outfit's mesh, the only kind item looks go with.</summary>
    private static bool IsOutfitMesh(AuthoringAssetRow? row) =>
        row?.Edit is { Entry: SkeletalMeshEditWorkspaceEntry } edit && edit.ObjectName.StartsWith("pc_", StringComparison.OrdinalIgnoreCase);

    private void UpdateOutfitToolActions(bool idle, AuthoringAssetRow? selected)
    {
        AuthoringTransparencyCheckBox.IsEnabled = idle && CanCarryTransparency(selected);
        AuthoringTransparencyCheckBox.IsChecked = selected?.Edit?.Entry is GuidedTextureModProjectEntry texture &&
                                                  texture.Manifest.AlphaPolicy == TextureImportAlphaPolicy.UseEdited;
        AuthoringOutfitButton.IsEnabled = idle && IsOutfitMesh(selected);
        AuthoringTextureSetButton.IsEnabled = idle && selected?.Edit is { Entry: GuidedTextureModProjectEntry } picture &&
                                              OutfitTextureSetTargets.Stem(picture.ObjectName) is not null;
    }

    private async void AuthoringTextureSetButton_Click(object sender, RoutedEventArgs e)
    {
        if (!AuthoringTextureSetButton.IsEnabled || _authoringDraft is null ||
            AuthoringAssetsGrid.SelectedItem is not AuthoringAssetRow { Edit: { Entry: GuidedTextureModProjectEntry } edit })
            return;
        // The material's pictures the mod has, found by the names the game gives a set (name_d, name_n, name_orm, name_cm).
        var pictures = AuthoringAssetsGrid.Items.OfType<AuthoringAssetRow>()
            .Where(row => row.Edit?.Entry is GuidedTextureModProjectEntry)
            .GroupBy(row => row.Edit!.ObjectName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => (GuidedTextureModProjectEntry)group.First().Edit!.Entry, StringComparer.OrdinalIgnoreCase);
        if (OutfitTextureSetTargets.For(edit.ObjectName, pictures.Keys) is not { } targets) return;
        var window = new TextureSetWindow(OutfitTextureSetTargets.Stem(edit.ObjectName)!, targets) { Owner = this };
        if (window.ShowDialog() != true) return;
        var source = window.Source;
        GuidedTextureModProjectEntry? Picture(string? name) => name is null ? null : pictures.GetValueOrDefault(name);
        await RunAuthoringOperationAsync(async () =>
        {
            var scratch = _arkiveModLibrary.CreateWorkingDirectory(Guid.NewGuid().ToString("N"), "texture", "set");
            try
            {
                var result = await Task.Run(() => OutfitTextureSet.ImportAsync(source, Picture(targets.Colour), Picture(targets.Normal),
                    Picture(targets.Combined), Picture(targets.DyeMask), _guidedTextureModWorkspace, PictureStoresWellAsync, scratch));
                AuthoringStatusText.Text = string.Join(" ", new[]
                {
                    result.Written.Count == 0 ? "Nothing was imported." : $"Imported into {string.Join(", ", result.Written)}.",
                    string.Join(" ", result.Notes),
                    result.Written.Count == 0 ? "" : "Use Preview with edits to look at it, then save the mod.",
                }.Where(text => text.Length > 0));
                Log($"Texture set imported: material={OutfitTextureSetTargets.Stem(edit.ObjectName)}, written={string.Join(",", result.Written)}, " +
                    $"normalSoftening={result.NormalSoftening:0.#}, openGl={source.NormalIsOpenGl}, occlusionInColour={source.OcclusionInColour:0.##}. " +
                    string.Join(" ", result.Notes));
            }
            finally { if (Directory.Exists(scratch)) Directory.Delete(scratch, recursive: true); }
        }, "Importing the texture set…");
    }

    /// <summary>
    /// Whether a picture file would pass the checks Apply makes for <paramref name="texture"/>: it is rebuilt in the
    /// game's format and compared with what comes back, in a scratch folder. True when this build cannot check.
    /// </summary>
    private async Task<bool> PictureStoresWellAsync(GuidedTextureModProjectEntry texture, string png)
    {
        if (_textureReplacementPayloadService is null) return true;
        var candidateFolder = _arkiveModLibrary.CreateWorkingDirectory(Guid.NewGuid().ToString("N"), "texture", "validate");
        var payloadFolder = _arkiveModLibrary.CreateWorkingDirectory(Guid.NewGuid().ToString("N"), "texture", "validate");
        try
        {
            var candidate = await new TextureImportCandidateService().CreateAsync(new TextureImportCandidateRequest(
                texture.Manifest.NativeTextureManifestPath, png, candidateFolder, texture.Manifest.AlphaPolicy));
            var payload = await _textureReplacementPayloadService.BuildAsync(
                new TextureReplacementPayloadRequest(candidate.ManifestPath, payloadFolder));
            return payload.Manifest.AllQualityGatesPassed;
        }
        catch (Exception exception) when (ArkiveModApplyService.IsOperational(exception))
        {
            Log($"Texture set check: {texture.Manifest.ObjectName} could not be checked: {exception.Message}");
            return false;
        }
        finally
        {
            foreach (var folder in new[] { candidateFolder, payloadFolder })
                if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
    }

    private async void AuthoringTransparencyCheckBox_Click(object sender, RoutedEventArgs e)
    {
        if (AuthoringAssetsGrid.SelectedItem is not AuthoringAssetRow { Edit: { Entry: GuidedTextureModProjectEntry texture } edit } row ||
            !CanCarryTransparency(row))
            return;
        var own = AuthoringTransparencyCheckBox.IsChecked == true;
        await RunAuthoringOperationAsync(async () =>
        {
            var (_, rewritten) = await _guidedTextureModWorkspace.SetOwnTransparencyAsync(texture.ManifestPath, own);
            AuthoringStatusText.Text = (own, rewritten) switch
            {
                (true, true) => $"{edit.ObjectName} now takes its transparency from your picture. Its working file was rewritten to show " +
                                "the game's real transparency, so what you leave see-through stays see-through.",
                (true, false) => $"{edit.ObjectName} now takes its transparency from your picture. A picture saved without " +
                                 "any transparency still keeps the game's.",
                (false, true) => $"{edit.ObjectName} keeps the game's transparency again. Its working file is solid again for painting.",
                _ => $"{edit.ObjectName} keeps the game's transparency again.",
            };
            Log($"Texture transparency source: object={edit.ObjectName}, usesWorkingPicture={own}, workingPictureRewritten={rewritten}.");
        });
    }

    private async void AuthoringOutfitButton_Click(object sender, RoutedEventArgs e)
    {
        if (!AuthoringOutfitButton.IsEnabled || _authoringDraft is null ||
            AuthoringAssetsGrid.SelectedItem is not AuthoringAssetRow { Edit: { Entry: SkeletalMeshEditWorkspaceEntry mesh } edit })
            return;
        var library = await _arkiveModLibrary.LoadAsync();
        if (_arkiveModContext.LooksFor(library) is not { } looks)
        {
            AuthoringStatusText.Text = "Arkive cannot find the game's data4.lpk, where the item looks are kept. Check the game folder in Settings.";
            return;
        }
        OutfitPieceLookInfo? info = null;
        IReadOnlyList<OutfitOptionsWindow.MaterialRow> rows = [];
        IReadOnlyList<OutfitSpareChoice> slotMaterials = [];
        var current = _authoringDraft.OutfitPieces.FirstOrDefault(piece =>
            piece.MeshObject.Equals(edit.ObjectName, StringComparison.OrdinalIgnoreCase));
        await RunAuthoringOperationAsync(async () =>
        {
            var (found, slots, others) = await Task.Run(() =>
            {
                var described = OutfitPieces.Describe(looks.Archive, edit.ObjectName);
                var own = described.Looks.Select(look => look.Entry).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var names = CleanMeshGlbPath(mesh) is { } clean && File.Exists(clean)
                    ? OutfitPieces.MaterialNames(File.ReadAllBytes(clean)) : [];
                var cloth = names.Where(slot => !OutfitPieces.IsBodySlot(slot)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                var drawnBy = cloth.ToDictionary(slot => slot, slot => (IReadOnlyList<string>)looks.Archive
                    .LooksDrawing(OutfitPieces.SlotObject(slot)).Where(entry => !own.Contains(entry))
                    .Select(LookDisplayName).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray(),
                    StringComparer.OrdinalIgnoreCase);
                return (described, cloth, drawnBy);
            });
            // Spare materials only matter where the piece has item looks to point at them.
            slotMaterials = found.Looks.Count == 0 ? [] : await FindSpareMaterialsAsync(edit.ObjectName, slots, looks.Archive);
            rows = slots.Select(slot =>
            {
                var material = slotMaterials.FirstOrDefault(item => item.Slot.Equals(slot, StringComparison.OrdinalIgnoreCase));
                var earlier = current?.OwnMaterials.FirstOrDefault(item => item.Slot.Equals(slot, StringComparison.OrdinalIgnoreCase));
                var note = earlier is not null
                    ? $"It is drawn with the spare material {earlier.Chain[^1].Name}, whose pictures are in this mod. Untick to go back to the game's material."
                    : material?.Spare is { } spare
                        ? $"Arkive would draw it with {spare.ObjectName}, the material of an outfit no item in the game uses, and put that " +
                          "material's pictures in this mod, filled from this one's. This outfit's shared pictures then leave the mod."
                        : material?.Own is null
                            ? "Arkive could not read this material from the library index, so it has no spare to offer. Check that the library is indexed."
                            : "The game has no spare material of this kind left.";
                return new OutfitOptionsWindow.MaterialRow(slot, OutfitPieces.SlotObject(slot), others[slot], earlier ?? material?.Material,
                    note, earlier is not null);
            }).ToArray();
            info = found;
        }, "Reading the outfit's item looks and looking for spare materials…");
        if (info is null || _authoringDraft is null) return;
        // A mod made before this window existed, or opened on another computer, carries the hair choice only in its
        // look changes: show it ticked, and let unticking take it out.
        if (current is null && _authoringDraft.ModId is { } modId && library.Find(modId)?.Manifest.Looks is { } modLooks)
        {
            var entries = info.Looks.Select(look => look.Entry).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var keys = modLooks.Edits.Where(item => item.Settings && entries.Contains(item.Entry) &&
                                                    item.Material == OutfitLooks.HeadwearReplacingHair).Select(item => item.Key).ToArray();
            if (keys.Length > 0) current = new OutfitPieceOptions(edit.ObjectName) { TakesPlaceOfHair = true, SavedLookKeys = keys };
        }
        var window = new OutfitOptionsWindow(edit.DisplayName, edit.ObjectName, info, current, rows) { Owner = this };
        if (window.ShowDialog() != true) return;
        var chosen = window.Result;
        // Slots given a spare just now get its pictures; ones that had theirs already keep them as they are.
        var spares = slotMaterials.Where(item => item.Spare is not null &&
                chosen.OwnMaterials.Any(material => material.Slot.Equals(item.Slot, StringComparison.OrdinalIgnoreCase)) &&
                current?.OwnMaterials.Any(material => material.Slot.Equals(item.Slot, StringComparison.OrdinalIgnoreCase)) != true)
            .ToArray();
        var dropped = (current?.OwnMaterials ?? []).Count(material =>
            !chosen.OwnMaterials.Any(item => item.Slot.Equals(material.Slot, StringComparison.OrdinalIgnoreCase)));
        await RunAuthoringOperationAsync(async () =>
        {
            var filled = await FillSpareMaterialsAsync(spares, slotMaterials, mesh, current);
            var pieces = _authoringDraft.OutfitPieces
                .Where(piece => !piece.MeshObject.Equals(edit.ObjectName, StringComparison.OrdinalIgnoreCase)).ToList();
            // A piece with nothing chosen is kept while a saved mod still carries its earlier changes, or its mesh a
            // link to undo, so that saving takes them out.
            if (chosen.Any || chosen.SavedLookKeys.Count > 0 || dropped > 0) pieces.Add(chosen);
            _authoringDraft = await _modAuthoringWorkspace.SaveAsync(_authoringDraft with { OutfitPieces = pieces });
            AuthoringStatusText.Text = string.Join(" ", new[]
            {
                chosen.Any ? $"Outfit options kept for {edit.ObjectName}." : $"{edit.ObjectName} has no outfit options now.",
                filled,
                dropped > 0 ? "The spare material's pictures are still in the mod; remove them if you no longer want them." : "",
                "Save the mod to put this in it.",
            }.Where(text => text.Length > 0));
        }, spares.Length > 0 ? "Filling the spare material's pictures…" : null);
    }

    // EFDLItem_PC_WR_F_AV_213D_Dress.PC_WR_F_AV_213D_Dress.loa -> PC_WR_F_AV_213D_Dress
    private static string LookDisplayName(string entry)
    {
        var name = entry.Split('/')[^1].Split('.')[0];
        return name.StartsWith("EFDLItem_", StringComparison.OrdinalIgnoreCase) ? name[9..] : name;
    }

    /// <summary>The untouched GLB a mesh edit started from, which still has every one of the game's material slots.</summary>
    private static string? CleanMeshGlbPath(SkeletalMeshEditWorkspaceEntry mesh)
    {
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(mesh.Manifest.SourceManifestPath));
            foreach (var property in document.RootElement.EnumerateObject())
                if (property.Name.Equals("GlbRelativePath", StringComparison.OrdinalIgnoreCase) && property.Value.GetString() is { } relative)
                    return Path.Combine(Path.GetDirectoryName(mesh.Manifest.SourceManifestPath)!, relative);
        }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException) { }
        return null;
    }

    /// <summary>
    /// Before a save: writes the pieces' own-material links into their working meshes. A modelling tool keeps the
    /// game's slot names when it exports but drops Arkive's links, so they are put back every time.
    /// </summary>
    private async Task LinkOutfitMaterialsAsync(ArkiveModAuthoringDraft draft)
    {
        if (draft.OutfitPieces.Count == 0) return;
        var snapshot = await ArkiveModEditSnapshot.LoadAsync(_arkiveModEdits);
        foreach (var edit in draft.EditIds.Select(snapshot.Find))
        {
            if (edit is not { Entry: SkeletalMeshEditWorkspaceEntry mesh } ||
                draft.OutfitPieces.FirstOrDefault(piece => piece.MeshObject.Equals(edit.ObjectName, StringComparison.OrdinalIgnoreCase)) is not { } piece ||
                !File.Exists(mesh.EditedGlbPath))
                continue;
            var linked = await Task.Run(() => OutfitPieces.LinkMaterials(File.ReadAllBytes(mesh.EditedGlbPath), piece));
            if (linked is null) continue;
            var temporary = mesh.EditedGlbPath + $".{Guid.NewGuid():N}.tmp";
            await File.WriteAllBytesAsync(temporary, linked);
            File.Move(temporary, mesh.EditedGlbPath, overwrite: true);
            Log($"Outfit own materials linked in the working mesh: object={edit.ObjectName}, slots={piece.OwnMaterials.Count}.");
        }
    }

    /// <summary>
    /// After a save: puts the pieces' item look changes in the saved mod, taking out the ones an earlier save put there,
    /// and remembers which slots they changed. Look changes from elsewhere (an outfit swap) stay.
    /// </summary>
    private async Task<ArkiveModLibraryEntry> AttachOutfitOptionsAsync(ArkiveModLibraryEntry saved)
    {
        if (_authoringDraft is not { OutfitPieces.Count: > 0 } draft) return saved;
        var library = await _arkiveModLibrary.LoadAsync();
        if (_arkiveModContext.LooksFor(library) is not { } looks)
        {
            Log("Outfit options: the game folder has no data4.lpk, so the item looks were left as they are.");
            return saved;
        }
        var notes = new List<string>();
        var pieces = new List<OutfitPieceOptions>();
        var edits = new List<OutfitLookEdit>();
        await Task.Run(() =>
        {
            foreach (var piece in draft.OutfitPieces)
            {
                var own = OutfitPieces.LookEdits(looks.Archive, [piece], notes);
                edits.AddRange(own);
                if (piece.Any) pieces.Add(piece with { SavedLookKeys = own.Select(edit => edit.Key).ToArray() });
            }
        });
        var mod = library.Find(saved.ModId) ?? saved;
        var merged = OutfitPieces.Merge(mod.Manifest.Looks, draft.OutfitPieces.SelectMany(piece => piece.SavedLookKeys), edits);
        if (merged is not null || mod.Manifest.Looks is not null)
            saved = await OutfitSwapLooks.AttachAsync(_arkiveModLibrary, saved.ModId, merged?.Edits ?? []);
        _authoringDraft = await _modAuthoringWorkspace.SaveAsync(_authoringDraft with { OutfitPieces = pieces });
        Log($"Outfit options saved in the mod: {edits.Count} item look change(s) for {pieces.Count} piece(s). {string.Join(" ", notes)}");
        return saved;
    }
}
