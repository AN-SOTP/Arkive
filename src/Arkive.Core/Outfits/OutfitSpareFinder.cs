using Arkive.Core.Assets;
using Arkive.Core.Discovery;
using Arkive.Core.Inspection;
using Arkive.Core.Materials;

namespace Arkive.Core.Outfits;

/// <summary>An outfit material as the library index (or a package's catalogue) lists it.</summary>
public sealed record OutfitMaterialAsset(
    string PackagePath, string PackageAlias, int ExportIndex, AssetKind Kind, string ClassName, string ObjectName,
    long SerialOffset, long SerialSize);

/// <summary>
/// One cloth slot of an outfit piece: what kind of material the game draws it with (null when it could not be read),
/// and the spare material that can stand in for it when the game has one.
/// </summary>
public sealed record OutfitSpareChoice(
    string Slot, OutfitMaterialKind? Own, OutfitMaterialAsset? Spare, OutfitMaterialKind? SpareKind, OutfitOwnMaterial? Material);

/// <summary>
/// Finds spare materials for an outfit piece's slots among the game's outfit materials. A spare is a material in a
/// package none of whose outfit materials any look draws, an item's or an NPC's (the materials of an outfit nothing in
/// the game wears), that is the
/// same kind as the slot's own (see <see cref="OutfitSpareMaterials.Problem"/>) and draws only its own package's
/// pictures, each able to hold transparency where the outfit's own picture does (a hair texture's cut-out needs it).
/// Slots get spares that share no picture with each other or with a spare the mod already uses. A spare of the piece's
/// own class comes first, and an outfit's plain material before its colour variants (name-1), which draw the plain
/// one's pictures.
/// </summary>
public static class OutfitSpareFinder
{
    public static async Task<IReadOnlyList<OutfitSpareChoice>> FindAsync(
        string meshObject, IReadOnlyList<string> slots, IReadOnlyList<OutfitMaterialAsset> materials, OutfitLookArchive archive,
        MaterialInstanceReconnaissanceService inspector, AssetCatalogReader catalogues, Action<string>? log = null,
        CancellationToken cancellationToken = default, TextureReconnaissanceService? pictures = null,
        IReadOnlyCollection<string>? inUse = null)
    {
        var candidates = materials.GroupBy(material => material.PackagePath, StringComparer.OrdinalIgnoreCase)
            .Where(package => package.All(material => !archive.DrawnByAnyLook(material.ObjectName, cancellationToken)))
            .SelectMany(package => package)
            .Where(material => !OutfitSpareMaterials.IsDyeTwin(material.ObjectName))
            .OrderByDescending(material => OutfitSpareMaterials.ClassCode(material.ObjectName) == OutfitSpareMaterials.ClassCode(meshObject))
            .ThenBy(material => material.ObjectName.Contains('-'))
            .ThenBy(material => material.ObjectName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var kinds = new Dictionary<string, OutfitMaterialKind?>(StringComparer.OrdinalIgnoreCase);
        async Task<OutfitMaterialKind?> KindAsync(OutfitMaterialAsset material, bool spare)
        {
            var key = material.PackagePath + "\0" + material.ObjectName;
            if (kinds.TryGetValue(key, out var known)) return known;
            OutfitMaterialKind? kind = null;
            try
            {
                var report = await inspector.InspectAsync(new MaterialInstanceReconnaissanceRequest(
                    material.PackagePath, material.PackageAlias, material.ExportIndex, material.Kind, material.ClassName,
                    material.ObjectName, material.SerialOffset, material.SerialSize), cancellationToken).ConfigureAwait(false);
                // A spare's pictures must be its own package's: pictures brought in from elsewhere may be shared.
                if (report.Readiness != MaterialInstanceReadiness.Refused && report.ParentObject is { Length: > 0 } parent &&
                    (!spare || report.TextureParameters.All(texture => texture.ObjectReference > 0)))
                    kind = new OutfitMaterialKind(report.ObjectName, OutfitLooks.ObjectName(parent),
                        report.TextureParameters.Select(texture =>
                            new OutfitMaterialPicture(texture.Name, OutfitLooks.ObjectName(texture.ResolvedObject))).ToArray());
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or NotSupportedException or UnauthorizedAccessException)
            {
                log?.Invoke($"{material.ObjectName} could not be read: {exception.Message}");
            }
            return kinds[key] = kind;
        }

        // Whether a picture's format has an alpha channel; null when the picture could not be read.
        var alpha = new Dictionary<string, bool?>(StringComparer.OrdinalIgnoreCase);
        async Task<bool?> HoldsTransparencyAsync(OutfitMaterialAsset material, string picture)
        {
            var key = material.PackagePath + "\0" + picture;
            if (alpha.TryGetValue(key, out var known)) return known;
            bool? holds = null;
            try
            {
                if (pictures is not null && catalogues.Read(material.PackagePath).Assets.FirstOrDefault(asset =>
                        asset.ObjectName.Equals(picture, StringComparison.OrdinalIgnoreCase) &&
                        asset.ClassName.Contains("Texture2D", StringComparison.OrdinalIgnoreCase)) is { } asset)
                {
                    var report = await pictures.InspectAsync(new TextureReconnaissanceRequest(material.PackagePath, material.PackageAlias,
                        asset.ExportIndex - 1, AssetKind.Texture, asset.ClassName, asset.ObjectName, asset.SerialOffset, asset.SerialSize),
                        cancellationToken).ConfigureAwait(false);
                    var format = report.Properties.FirstOrDefault(property => property.Name.Equals("Format", StringComparison.OrdinalIgnoreCase))?.ValuePreview;
                    if (!string.IsNullOrWhiteSpace(format))
                        holds = format.Contains("DXT5", StringComparison.OrdinalIgnoreCase) || format.Contains("DXT3", StringComparison.OrdinalIgnoreCase) ||
                                format.Contains("A8R8G8B8", StringComparison.OrdinalIgnoreCase);
                }
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or NotSupportedException or UnauthorizedAccessException)
            {
                log?.Invoke($"{picture} could not be read: {exception.Message}");
            }
            return alpha[key] = holds;
        }

        var result = new List<OutfitSpareChoice>();
        var taken = new HashSet<string>(inUse ?? [], StringComparer.OrdinalIgnoreCase);
        var takenPictures = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var used in materials.Where(material => taken.Contains(material.ObjectName)).ToArray())
            if (await KindAsync(used, spare: false).ConfigureAwait(false) is { } usedKind)
                takenPictures.UnionWith(usedKind.Pictures.Select(picture => picture.Picture));
        foreach (var slot in slots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = OutfitPieces.SlotObject(slot);
            var ownAsset = materials.FirstOrDefault(material => material.ObjectName.Equals(name, StringComparison.OrdinalIgnoreCase));
            var own = ownAsset is null ? null : await KindAsync(ownAsset, spare: false).ConfigureAwait(false);
            OutfitSpareChoice? chosen = null;
            foreach (var candidate in own is null ? [] : candidates)
            {
                if (taken.Contains(candidate.ObjectName) || await KindAsync(candidate, spare: true).ConfigureAwait(false) is not { } kind ||
                    OutfitSpareMaterials.Problem(own!, kind) is not null || kind.Pictures.Any(picture => takenPictures.Contains(picture.Picture)))
                    continue;
                // Where the outfit's picture has an alpha channel (a cut-out, hair strands), the spare's must have one too.
                var holds = true;
                foreach (var picture in OutfitSpareMaterials.Pictures(own!, kind).Where(picture => picture.From is not null))
                    if (await HoldsTransparencyAsync(ownAsset!, picture.From!).ConfigureAwait(false) == true &&
                        await HoldsTransparencyAsync(candidate, picture.Picture).ConfigureAwait(false) == false)
                    {
                        holds = false;
                        break;
                    }
                if (!holds) continue;
                // The package's real name, which other packages import it by; its file name is that name encoded.
                var alias = LostArkPackageName.TryDecodeFileName(candidate.PackagePath, out var decoded) ? decoded : candidate.PackageAlias;
                if (OutfitSwapMaterialSources.Resolve(catalogues.Read(candidate.PackagePath), alias,
                        $"{candidate.ClassName}'{candidate.ObjectName}'") is not { } reference)
                    continue;
                chosen = new OutfitSpareChoice(slot, own, candidate, kind, new OutfitOwnMaterial(slot, reference.Chain));
                taken.Add(candidate.ObjectName);
                takenPictures.UnionWith(kind.Pictures.Select(picture => picture.Picture));
                break;
            }
            result.Add(chosen ?? new OutfitSpareChoice(slot, own, null, null, null));
        }
        log?.Invoke($"mesh={meshObject}, outfit materials={materials.Count}, in unused packages={candidates.Length}, read={kinds.Count}, " +
                    string.Join(", ", result.Select(item => $"{OutfitPieces.SlotObject(item.Slot)}->{item.Spare?.ObjectName ?? "none"}")) + ".");
        return result;
    }
}
