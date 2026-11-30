using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Arkive.Core.Meshes;
using Arkive.Core.Mods;
using Arkive.Core.Packages;
using Arkive.Core.Proportions;

namespace Arkive.Core.Outfits;

/// <summary>
/// One material slot of an outfit piece drawn with a material of its own instead of the game's: <see cref="Slot"/> is
/// the game mesh's slot as an edited GLB names it (MaterialInstanceConstant'mat.pc_dl_av_213d_dress_mi'), and
/// <see cref="Chain"/> the material drawn instead, package first, as a package imports it.
/// </summary>
public sealed record OutfitOwnMaterial(string Slot, IReadOnlyList<PackageObjectLink> Chain)
{
    [JsonIgnore] public PackageObjectReference Reference => new(Chain);

    /// <summary>
    /// The material as an item look names it. Packages store names in lower case and the game's looks spell them their
    /// own way (PC_WR_AV_197.Mat.PC_WR_AV_197_Dress_MI); no look names a spare material, so it is spelled the same way:
    /// the package in capitals, groups capitalised, and in the object's name short parts and codes in capitals and
    /// words capitalised.
    /// </summary>
    [JsonIgnore]
    public string LookPath => OutfitLooks.MaterialPath(Chain[^1].ClassName, string.Join('.', Chain.Select((link, index) =>
        index == 0 ? link.Name.ToUpperInvariant()
        : string.Join('_', link.Name.Split('_').Select(part =>
            part.Length == 0 ? part
            : index == Chain.Count - 1 && (part.Length <= 3 || part.Any(char.IsAsciiDigit)) ? part.ToUpperInvariant()
            : char.ToUpperInvariant(part[0]) + part[1..].ToLowerInvariant())))));
}

/// <summary>
/// What an artist chose for one outfit piece of a mod, beyond its mesh and pictures: whether a headwear takes the place
/// of the character's hair, and which of its material slots are drawn with materials of their own so that other outfits
/// sharing the game's material keep their look. Both end up as changes to the piece's item looks; own materials also as
/// links in the piece's mesh.
/// </summary>
public sealed record OutfitPieceOptions(string MeshObject)
{
    public bool TakesPlaceOfHair { get; init; }

    public IReadOnlyList<OutfitOwnMaterial> OwnMaterials { get; init; } = [];

    /// <summary>The item look slots these options changed when the mod was last saved, so a later save can undo them.</summary>
    public IReadOnlyList<string> SavedLookKeys { get; init; } = [];

    [JsonIgnore] public bool Any => TakesPlaceOfHair || OwnMaterials.Count > 0;
}

/// <summary>What the game's item looks say about one outfit piece, for the Outfit options window.</summary>
public sealed record OutfitPieceLookInfo(
    IReadOnlyList<OutfitLook> Looks,
    bool Headwear,
    bool GameTakesPlaceOfHair);

public static class OutfitPieces
{
    /// <summary>The object a GLB slot name draws: pc_dl_av_213d_dress_mi for MaterialInstanceConstant'mat.pc_dl_av_213d_dress_mi'.</summary>
    public static string SlotObject(string slot)
    {
        var text = slot.Trim();
        // Blender numbers a repeated material (name.001); that is not part of the slot.
        if (text.Length > 4 && text[^4] == '.' && text[^3..].All(char.IsAsciiDigit)) text = text[..^4];
        return OutfitLooks.ObjectName(text);
    }

    /// <summary>The material slots of a mesh file, by the names its materials have (an edited GLB keeps the game's).</summary>
    public static IReadOnlyList<string> MaterialNames(byte[] glb) =>
        GlbContainer.Parse(glb).Json["materials"] is JsonArray materials
            ? materials.Select(material => (string?)material?["name"] ?? "").Where(name => name.Length > 0).ToArray()
            : [];

    /// <summary>
    /// A slot that draws the character's own body, which every outfit of the class shares on purpose (its skin colour
    /// and tattoos come from the character), so it is never given a material of its own.
    /// </summary>
    public static bool IsBodySlot(string slot)
    {
        var name = SlotObject(slot);
        // pc_wr_f_basebody_upper_mi, pc_wr_f_av_basebody_lower_mi, and the bodies outfits name pc_dl_av_237a_base_upper_mi.
        return name.Contains("basebody", StringComparison.OrdinalIgnoreCase) || name.Contains("_base_", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A look whose settings mark it as headwear (the first number is 3 on every headwear look read so far).</summary>
    public static bool IsHeadwear(OutfitLook look) => OutfitLooks.ParseSettings(look.Settings) is { Length: > 0 } values && values[0] == 3;

    public static OutfitPieceLookInfo Describe(OutfitLookArchive archive, string meshObject, CancellationToken cancellationToken = default)
    {
        var looks = archive.GameLooks(meshObject, cancellationToken);
        var headwear = looks.Count > 0 && looks.All(IsHeadwear);
        return new OutfitPieceLookInfo(looks, headwear,
            headwear && looks.All(look => look.Settings.Equals(OutfitLooks.HeadwearReplacingHair, StringComparison.Ordinal)));
    }

    /// <summary>
    /// The item look changes the pieces' options need, against the game's own looks. A piece's colour variants draw the
    /// same mesh, so each of its looks gets the changes; an own material goes in the slot the piece's own look draws the
    /// game's material in, with itself as the dyed version (a dye tints through the material's own colour mask).
    /// </summary>
    public static IReadOnlyList<OutfitLookEdit> LookEdits(OutfitLookArchive archive, IEnumerable<OutfitPieceOptions> pieces,
        ICollection<string> notes, CancellationToken cancellationToken = default)
    {
        var edits = new List<OutfitLookEdit>();
        foreach (var piece in pieces.Where(piece => piece.Any))
        {
            var looks = archive.GameLooks(piece.MeshObject, cancellationToken);
            if (looks.Count == 0)
            {
                notes.Add($"The game has no item look for {piece.MeshObject}, so its outfit options change nothing in game.");
                continue;
            }
            var own = looks.FirstOrDefault(look => OutfitLooks.Variant(look.Entry, piece.MeshObject).Length == 0) ?? looks[0];
            foreach (var look in looks)
            {
                var name = Path.GetFileNameWithoutExtension(look.Entry.Split('/')[^1]);
                if (piece.TakesPlaceOfHair)
                {
                    if (!IsHeadwear(look))
                        notes.Add($"The item look {name} is not a headwear look, so it was left as it is.");
                    else if (!look.Settings.Equals(OutfitLooks.HeadwearReplacingHair, StringComparison.Ordinal))
                        edits.Add(new OutfitLookEdit(look.Entry, OutfitLooks.SettingsSlot, OutfitLooks.HeadwearReplacingHair, "", look.Settings, ""));
                }
                foreach (var material in piece.OwnMaterials)
                {
                    var slot = own.Materials.ToList().FindIndex(item =>
                        OutfitLooks.ObjectName(item).Equals(SlotObject(material.Slot), StringComparison.OrdinalIgnoreCase));
                    if (slot < 0 || slot >= look.Materials.Count || look.Materials.Count != own.Materials.Count)
                    {
                        notes.Add($"The item look {name} does not draw {SlotObject(material.Slot)}, so it was left as it is.");
                        continue;
                    }
                    var path = material.LookPath;
                    if (path.Equals(look.Materials[slot], StringComparison.OrdinalIgnoreCase) &&
                        path.Equals(look.DyeMaterials[slot], StringComparison.OrdinalIgnoreCase))
                        continue;
                    edits.Add(new OutfitLookEdit(look.Entry, slot, path, path, look.Materials[slot], look.DyeMaterials[slot]));
                }
            }
        }
        return edits;
    }

    /// <summary>The name an edited GLB's material has once it is linked to an own material: the material's full path.</summary>
    public static string LinkName(OutfitOwnMaterial material) => $"MaterialInstanceConstant'{material.Reference.Path}'";

    private const string OwnMaterialMark = "arkiveOwnMaterial";

    /// <summary>
    /// The edited GLB with the piece's own materials linked in place of their slots, and nothing left of a link this
    /// method wrote for a slot that went back to the game's material; null when it is already so. A linked material is
    /// renamed after the own material (a material still named as the game's slot would count as drawing that slot too)
    /// and marked as Arkive's. An artist's modelling tool keeps material names when it exports but drops the links, so
    /// this runs each time the mod is saved and finds the material again by either name.
    /// </summary>
    public static byte[]? LinkMaterials(byte[] glb, OutfitPieceOptions piece)
    {
        var container = GlbContainer.Parse(glb);
        if (container.Json["materials"] is not JsonArray materials) return null;
        static bool Same(string left, string right) => left.Trim().Equals(right.Trim(), StringComparison.OrdinalIgnoreCase);
        var changed = false;
        foreach (var node in materials)
        {
            if (node is not JsonObject material || (string?)material["name"] is not { } name) continue;
            var extras = material["extras"] as JsonObject;
            var own = piece.OwnMaterials.FirstOrDefault(item => Same(item.Slot, name) || Same(LinkName(item), name));
            if (own is null)
            {
                // A slot that went back to the game's material: the material takes the slot's name again.
                if (extras?[OwnMaterialMark] is not null && extras[SkeletalMeshMaterialReferences.ExtrasKey] is JsonObject link &&
                    (string?)link["replaces"] is { Length: > 0 } slot)
                {
                    material["name"] = slot;
                    extras.Remove(SkeletalMeshMaterialReferences.ExtrasKey);
                    extras.Remove(OwnMaterialMark);
                    changed = true;
                }
                continue;
            }
            var wanted = SkeletalMeshMaterialReferences.ToJson(new SkeletalMeshMaterialReference(own.Reference, own.Slot));
            if (!name.Equals(LinkName(own), StringComparison.Ordinal))
            {
                material["name"] = LinkName(own);
                changed = true;
            }
            if (extras?[SkeletalMeshMaterialReferences.ExtrasKey] is { } current && JsonNode.DeepEquals(current, wanted) &&
                extras[OwnMaterialMark] is not null && extras["arkiveMaterialSlot"] is null)
                continue;
            if (extras is null) material["extras"] = extras = new JsonObject();
            // The slot's own number would keep the game's material on it; the link takes the slot's place instead.
            extras.Remove("arkiveMaterialSlot");
            extras[SkeletalMeshMaterialReferences.ExtrasKey] = wanted;
            extras[OwnMaterialMark] = true;
            changed = true;
        }
        return changed ? container.ToBytes() : null;
    }

    /// <summary>
    /// The game slots an edited GLB's triangles draw: the materials its primitives use, with a material linked to one
    /// of the piece's own materials counted as the slot it stands in for.
    /// </summary>
    public static IReadOnlySet<string> DrawnSlots(byte[] glb, OutfitPieceOptions? piece = null)
    {
        var json = GlbContainer.Parse(glb).Json;
        var names = json["materials"] is JsonArray materials
            ? materials.Select(material => (string?)material?["name"] ?? "").ToArray() : [];
        var drawn = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var mesh in json["meshes"] as JsonArray ?? [])
            foreach (var primitive in mesh?["primitives"] as JsonArray ?? [])
                if (primitive?["material"] is { } index && (int)index is var at && at >= 0 && at < names.Length && names[at].Length > 0)
                    drawn.Add(piece?.OwnMaterials.FirstOrDefault(item =>
                        LinkName(item).Equals(names[at].Trim(), StringComparison.OrdinalIgnoreCase))?.Slot ?? names[at].Trim());
        return drawn;
    }

    /// <summary>
    /// A mod's item look changes with the pieces' options applied: the slots the options changed at the last save are
    /// taken out, the new ones put in, and changes that came from elsewhere (an outfit swap) are kept.
    /// </summary>
    public static ArkiveModLooks? Merge(ArkiveModLooks? current, IEnumerable<string> savedKeys, IReadOnlyList<OutfitLookEdit> edits)
    {
        var drop = savedKeys.Concat(edits.Select(edit => edit.Key)).ToHashSet(StringComparer.Ordinal);
        var merged = (current?.Edits ?? []).Where(edit => !drop.Contains(edit.Key)).Concat(edits).ToArray();
        return merged.Length == 0 ? null : new ArkiveModLooks(merged);
    }
}
