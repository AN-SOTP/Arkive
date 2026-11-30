using System.IO;
using System.Windows;
using Arkive.Core.Assets;
using Arkive.Core.Discovery;
using Arkive.Core.Materials;
using Arkive.Core.Meshes;
using Arkive.Core.Mods;
using Arkive.Core.Outfits;
using Arkive.Core.Textures;

namespace Arkive.App;

// "Give this outfit its own material": finds a spare material for a slot of an outfit piece, and fills the spare's
// pictures so the outfit looks the same while the material other outfits share is left alone.
public partial class MainWindow : Window
{
    /// <summary>
    /// For each cloth slot of a piece: what kind of material it is, and a spare of the same kind when the game has one
    /// (see <see cref="OutfitSpareFinder"/>), looked for among the outfit materials in the library index.
    /// </summary>
    private async Task<IReadOnlyList<OutfitSpareChoice>> FindSpareMaterialsAsync(string meshObject, IReadOnlyList<string> slots,
        OutfitLookArchive archive)
    {
        if (string.IsNullOrWhiteSpace(_libraryRootPath)) return slots.Select(slot => new OutfitSpareChoice(slot, null, null, null, null)).ToArray();
        // Player outfit ("avatar") materials only: other player materials (faces, hair, base bodies) are drawn by the
        // character itself, not by item looks, and must never be taken for spares.
        var found = await _packageIndexStore.SearchAsync(_libraryRootPath, "pc_", AssetTypes.Material.SearchCategory,
            _gameMetadataIndex, PackageIndexSearchScope.ObjectName, null, resultLimit: 500_000);
        var materials = found.Matches.Where(match => match.ObjectName.StartsWith("pc_", StringComparison.OrdinalIgnoreCase) &&
                                                     match.ObjectName.Contains("_av_", StringComparison.OrdinalIgnoreCase) &&
                                                     match.ClassName.Equals("MaterialInstanceConstant", StringComparison.OrdinalIgnoreCase))
            .Select(match => new OutfitMaterialAsset(match.SourcePath, match.PackageAlias, match.ExportIndex, match.Kind, match.ClassName,
                match.ObjectName, match.SerialOffset, match.SerialSize)).ToArray();
        // Spares the mod's other pieces already draw with are not offered again.
        var inUse = (_authoringDraft?.OutfitPieces ?? [])
            .Where(piece => !piece.MeshObject.Equals(meshObject, StringComparison.OrdinalIgnoreCase))
            .SelectMany(piece => piece.OwnMaterials).Select(material => material.Chain[^1].Name).ToArray();
        return await Task.Run(() => OutfitSpareFinder.FindAsync(meshObject, slots, materials, archive, _materialReconnaissanceService,
            _catalogReader, message => Log("Outfit spare materials: " + message), pictures: _textureReconnaissanceService, inUse: inUse));
    }

    private static LibraryAssetRow IndexAssetRow(PackageIndexMatch match) => new(match.SourcePath, match.PackageAlias, match.PhysicalPackageName,
        match.PackageAssetCount, match.ExportIndex, match.Kind, match.ClassName, match.ObjectName, match.SerialSize, match.SerialOffset,
        match.GameMetadata);

    /// <summary>A picture by its object name, from <paramref name="packagePath"/> when it is there.</summary>
    private async Task<PackageIndexMatch?> FindPictureAsync(string objectName, string packagePath)
    {
        var found = await _packageIndexStore.SearchAsync(_libraryRootPath!, objectName, AssetTypes.Texture.SearchCategory, _gameMetadataIndex,
            PackageIndexSearchScope.ObjectName, null, resultLimit: 2_000);
        return found.Matches.Where(match => match.ObjectName.Equals(objectName, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(match => match.SourcePath.Equals(packagePath, StringComparison.OrdinalIgnoreCase)).FirstOrDefault();
    }

    /// <summary>
    /// Puts the spares' pictures in the mod, each filled from the outfit's own picture in the same slot (the artist's
    /// copy when the mod has one, the game's otherwise) or switched off, and takes out of the mod the outfit's own
    /// pictures that only the slots now given a spare draw, so other outfits keep theirs.
    /// </summary>
    private async Task<string> FillSpareMaterialsAsync(IReadOnlyList<OutfitSpareChoice> spares, IReadOnlyList<OutfitSpareChoice> all,
        SkeletalMeshEditWorkspaceEntry mesh, OutfitPieceOptions? earlier)
    {
        if (_authoringDraft is null || spares.Count == 0) return string.Empty;
        var session = await CreateAuthoringAddSessionAsync(CancellationToken.None);
        var borrowed = new List<string>();
        var filled = 0;
        foreach (var spare in spares)
        {
            filled += await OutfitSpareMaterials.FillAsync(spare,
                async picture =>
                {
                    var target = await FindPictureAsync(picture.Picture, spare.Spare!.PackagePath)
                                 ?? throw new InvalidDataException($"The spare material's picture {picture.Picture} is not in the library index.");
                    return (await AddAuthoringAssetAsync(IndexAssetRow(target), session)).Entry as GuidedTextureModProjectEntry
                           ?? throw new InvalidDataException($"{picture.Picture} is not a picture Arkive can replace.");
                },
                async name =>
                {
                    // The artist's copy when the mod has one; otherwise the game's, borrowed only to read it.
                    var own = session.Existing.Values.FirstOrDefault(edit => edit.Entry is GuidedTextureModProjectEntry &&
                        edit.ObjectName.Equals(name, StringComparison.OrdinalIgnoreCase));
                    if (own is null)
                    {
                        var source = await FindPictureAsync(name, spare.Spare!.PackagePath)
                                     ?? throw new InvalidDataException($"The outfit's picture {name} is not in the library index.");
                        own = await AddAuthoringAssetAsync(IndexAssetRow(source), session, reference: true);
                        borrowed.Add(own.EditId);
                    }
                    return (GuidedTextureModProjectEntry)own.Entry;
                },
                _guidedTextureModWorkspace);
        }
        var drawn = File.Exists(mesh.EditedGlbPath)
            ? await Task.Run(() => OutfitPieces.DrawnSlots(File.ReadAllBytes(mesh.EditedGlbPath), earlier))
            : all.Select(item => item.Slot).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var leaving = OutfitSpareMaterials.PicturesLeaving(spares, all, drawn);
        var removed = session.Existing.Values.Where(edit => edit.Entry is GuidedTextureModProjectEntry && leaving.Contains(edit.ObjectName) &&
                                                            _authoringDraft.EditIds.Contains(edit.EditId)).Select(edit => edit.EditId).ToArray();
        var draft = removed.Length > 0 ? _authoringDraft.RemoveAssets(removed, []) : _authoringDraft;
        _authoringDraft = await _modAuthoringWorkspace.SaveAsync(draft with
        {
            ReferenceEditIds = draft.ReferenceEditIds.Where(id => !borrowed.Contains(id)).ToArray(),
        });
        Log($"Outfit own materials: {string.Join(", ", spares.Select(spare => $"{OutfitPieces.SlotObject(spare.Slot)}->{spare.Spare!.ObjectName}"))}; " +
            $"pictures filled={filled}, shared pictures taken out of the mod={removed.Length}.");
        return $"{filled:N0} picture(s) of the spare material{(spares.Count == 1 ? "" : "s")} are in the mod, filled from the outfit's own" +
               (removed.Length > 0 ? $", and {removed.Length:N0} shared picture(s) were taken out of it" : "") + ".";
    }
}
