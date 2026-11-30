using Arkive.Core.Mods;
using Arkive.Core.Textures;

namespace Arkive.Core.Outfits;

/// <summary>
/// What kind of material an outfit material is: the material it is an instance of and the picture slots it fills
/// (texture_basecolor, texture_normal, ...), each with the picture it draws.
/// </summary>
public sealed record OutfitMaterialKind(string ObjectName, string Parent, IReadOnlyList<OutfitMaterialPicture> Pictures);

/// <param name="Slot">The material's name for the picture, such as texture_basecolor.</param>
/// <param name="Picture">The picture's object name, such as pc_dl_av_213d_dress_d.</param>
public sealed record OutfitMaterialPicture(string Slot, string Picture);

/// <summary>Where one picture of a spare material comes from when it stands in for an outfit's own material.</summary>
/// <param name="Picture">The spare material's picture, which the mod replaces.</param>
/// <param name="From">The outfit's own picture in the same slot, or null for a slot the outfit's material does not have.</param>
/// <param name="Off">For a slot the outfit's material does not have: the picture is filled so the slot does nothing.</param>
public sealed record OutfitSparePicture(string Slot, string Picture, string? From, bool Off);

/// <summary>
/// Choosing a spare material for an outfit piece. The game ships outfits no item uses; their materials are drawn by no
/// item look, so a mod can repaint them without changing anything a player can wear. A spare stands in for an outfit's
/// own material when it is the same kind: an instance of the same material, with a place for each of the outfit's
/// pictures. Slots only the spare has must be ones Arkive knows how to switch off.
/// </summary>
public static class OutfitSpareMaterials
{
    /// <summary>
    /// Picture slots a spare may have beyond the outfit's own, all switched off by a picture that is black with alpha
    /// 0: a part mask with nothing in it hides nothing whatever the game sets its visibility to (its alpha must be 0:
    /// a solid one hands the whole material's visibility to a switch the game leaves off), and a black glow map glows
    /// nowhere.
    /// </summary>
    public static readonly IReadOnlySet<string> SlotsSwitchedOffByBlack =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "texture_mask_variation", "texture_emissive" };

    /// <summary>Why <paramref name="candidate"/> cannot stand in for <paramref name="own"/>, or null when it can.</summary>
    public static string? Problem(OutfitMaterialKind own, OutfitMaterialKind candidate)
    {
        if (own.Parent.Length == 0 || !own.Parent.Equals(candidate.Parent, StringComparison.OrdinalIgnoreCase))
            return "it is a different kind of material";
        var slots = candidate.Pictures.Select(picture => picture.Slot).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (own.Pictures.FirstOrDefault(picture => !slots.Contains(picture.Slot)) is { } missing)
            return $"it has no place for the outfit's {missing.Slot} picture";
        var ownSlots = own.Pictures.Select(picture => picture.Slot).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (candidate.Pictures.FirstOrDefault(picture => !ownSlots.Contains(picture.Slot) && !SlotsSwitchedOffByBlack.Contains(picture.Slot)) is { } extra)
            return $"it has a {extra.Slot} picture Arkive does not know how to switch off";
        if (candidate.Pictures.GroupBy(picture => picture.Picture, StringComparer.OrdinalIgnoreCase).Any(group => group.Count() > 1))
            return "it draws one picture in two places";
        return null;
    }

    /// <summary>Each of the spare's pictures and what fills it. Call only when <see cref="Problem"/> is null.</summary>
    public static IReadOnlyList<OutfitSparePicture> Pictures(OutfitMaterialKind own, OutfitMaterialKind spare) =>
        spare.Pictures.Select(picture =>
        {
            var from = own.Pictures.FirstOrDefault(item => item.Slot.Equals(picture.Slot, StringComparison.OrdinalIgnoreCase));
            return new OutfitSparePicture(picture.Slot, picture.Picture, from?.Picture, from is null);
        }).ToArray();

    /// <summary>
    /// The class an outfit asset belongs to by its name: wr for pc_wr_f_av_213d_dress_sk and pc_wr_av_197_dress_mi. A
    /// spare from the same class is offered first; its package is one that class's outfits already come from.
    /// </summary>
    public static string ClassCode(string objectName)
    {
        var parts = objectName.Split('_');
        return parts.Length > 1 && parts[0].Equals("pc", StringComparison.OrdinalIgnoreCase) ? parts[1].ToLowerInvariant() : "";
    }

    /// <summary>
    /// A picture sized for a spare material's slot. A replacement picture must be the game picture's own size, twice
    /// it or four times it, so the source is resized to the largest of those that does not blow it up.
    /// </summary>
    public static RgbaImage Fit(RgbaImage source, int width, int height)
    {
        var levels = 0;
        for (var level = 2; level > 0 && levels == 0; level--)
            if (width << level <= source.Width && height << level <= source.Height &&
                Math.Max(width << level, height << level) <= TextureImportCandidateService.MaximumUpscaledSize)
                levels = level;
        return OutfitSwapPictures.Resize(source, width << levels, height << levels);
    }

    /// <summary>The picture that switches a slot off: black, alpha 0.</summary>
    public static RgbaImage Off(int width, int height) => new(width, height, new byte[checked(width * height * 4)]);

    /// <summary>
    /// Fills a spare material's pictures so the outfit looks as it did with its own material: each picture takes the
    /// outfit's own picture in the same slot, as the mod would put it in game (the artist's copy when the mod has one,
    /// the game's otherwise), sized to fit; a slot only the spare has is switched off. The spare's pictures then take
    /// their transparency from these files.
    /// </summary>
    /// <param name="spareCopy">The mod's working copy of one of the spare's pictures, added to the mod.</param>
    /// <param name="ownCopy">A working copy of one of the outfit's own pictures: the mod's when it has one.</param>
    /// <returns>How many pictures were filled.</returns>
    public static async Task<int> FillAsync(OutfitSpareChoice spare,
        Func<OutfitSparePicture, Task<GuidedTextureModProjectEntry>> spareCopy,
        Func<string, Task<GuidedTextureModProjectEntry>> ownCopy,
        GuidedTextureModWorkspace workspace, CancellationToken cancellationToken = default)
    {
        if (spare.Own is null || spare.SpareKind is null) throw new ArgumentException("The slot has no spare material.", nameof(spare));
        var filled = 0;
        foreach (var picture in Pictures(spare.Own, spare.SpareKind))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var target = await spareCopy(picture).ConfigureAwait(false);
            RgbaImage image;
            if (picture.Off)
                image = Off(target.Manifest.Width, target.Manifest.Height);
            else
            {
                var source = await GuidedTextureModWorkspace.ReadEffectivePictureAsync(
                    await ownCopy(picture.From!).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
                image = Fit(source, target.Manifest.Width, target.Manifest.Height);
            }
            await PngRgbaCodec.WriteAsync(target.Manifest.EditableImagePath, image, cancellationToken, overwrite: true).ConfigureAwait(false);
            await workspace.SetAlphaPolicyAsync(target.ManifestPath, TextureImportAlphaPolicy.UseEdited, cancellationToken).ConfigureAwait(false);
            filled++;
        }
        return filled;
    }

    /// <summary>
    /// The outfit's own pictures that should leave the mod once <paramref name="spares"/> stand in: those drawn only by
    /// slots given a spare. A picture stays when a slot that keeps the game's material draws it and the artist's mesh
    /// has triangles on that slot (<paramref name="drawn"/>, see <see cref="OutfitPieces.DrawnSlots"/>): an outfit's
    /// see-through slot often shares its cloth slot's pictures, and a mesh that leaves it empty no longer needs them.
    /// </summary>
    public static IReadOnlySet<string> PicturesLeaving(IReadOnlyList<OutfitSpareChoice> spares, IReadOnlyList<OutfitSpareChoice> all,
        IReadOnlySet<string> drawn)
    {
        var kept = all.Where(item => item.Own is not null && drawn.Contains(item.Slot) &&
                                     spares.All(spare => !spare.Slot.Equals(item.Slot, StringComparison.OrdinalIgnoreCase)))
            .SelectMany(item => item.Own!.Pictures).Select(picture => picture.Picture).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return spares.Where(spare => spare.Own is not null).SelectMany(spare => spare.Own!.Pictures).Select(picture => picture.Picture)
            .Where(picture => !kept.Contains(picture)).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>The dyed twin of a material (name_dye) is drawn through its plain one's looks; it is never offered itself.</summary>
    public static bool IsDyeTwin(string materialObject) => materialObject.EndsWith("_dye", StringComparison.OrdinalIgnoreCase);
}
