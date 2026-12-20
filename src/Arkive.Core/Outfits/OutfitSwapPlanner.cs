using System.Numerics;
using System.Text.RegularExpressions;
using Arkive.Core.Packages;
using Arkive.Core.Meshes;

namespace Arkive.Core.Outfits;

/// <summary>A material as the viewer read it: which pictures and values it uses and how it is drawn.</summary>
public sealed record OutfitSwapMaterial(
    int Slot,
    string Name,
    bool Translucent,
    IReadOnlyDictionary<string, string> Textures,
    IReadOnlyDictionary<string, float[]> Vectors,
    IReadOnlyDictionary<string, float> Scalars)
{
    public string? ShaderId { get; init; }
}

/// <summary>An outfit piece taking part in a swap.</summary>
public sealed record OutfitSwapPiece(string ObjectName, OutfitSwapMesh Mesh, IReadOnlyList<OutfitSwapMaterial> Materials);

/// <summary>Donor pictures that share one target picture, each in its own square of it.</summary>
public sealed record OutfitSwapCanvas(string Key, IReadOnlyList<(int Piece, int Material)> Tiles)
{
    // A diffuse map can be shared by masked and translucent slots with different shaders.
    internal IReadOnlySet<(int Piece, int Slot)> Slots { get; init; } = new HashSet<(int, int)>();
    internal IReadOnlySet<(int Piece, int Material)> Flattened { get; init; } = new HashSet<(int, int)>();
    public int Grid => Tiles.Count == 1 ? 1 : Tiles.Count <= 4 ? 2 : 4;

    /// <summary>Where a tile sits in the picture, as a UV rectangle (u0, v0, u1, v1); null for a picture of its own.</summary>
    public Vector4? Rect(int piece, int material)
    {
        if (Tiles.Count == 1) return null;
        var index = Tiles.ToList().IndexOf((piece, material));
        var n = Grid;
        return new Vector4((index % n) / (float)n, (index / n) / (float)n, (index % n + 1) / (float)n, (index / n + 1) / (float)n);
    }
}

/// <summary>A target piece's new geometry and what it says about the swap.</summary>
public sealed record OutfitSwapPieceResult(string ObjectName, OutfitSwapMesh Mesh, bool Hidden);

public sealed record OutfitSwapPlan(
    IReadOnlyList<OutfitSwapPieceResult> Pieces,
    IReadOnlyList<OutfitSwapCanvas> Canvases,
    IReadOnlyList<string> Notes)
{
    /// <summary>The donor pieces as planned (sections and materials can differ from the pieces read from the game).</summary>
    public IReadOnlyList<OutfitSwapPiece>? Donors { get; init; }
}

/// <summary>
/// Decides which target piece and material slot draws each part of the donor outfit, and builds the target pieces' new
/// geometry. Only the target's existing materials and skeleton are used; nothing new is added to the game files.
/// </summary>
public static partial class OutfitSwapPlanner
{
    [GeneratedRegex(@"thigh|calf|foot|toe|skirt|hip|knee|leg", RegexOptions.IgnoreCase)]
    private static partial Regex LegBone();



    private sealed record Slot(int Piece, OutfitSwapMaterial Material, string Key, bool Skin, bool LowerSkin, bool Own);

    /// <param name="ownMaterials">When given, the outfit keeps its own materials: each donor material is drawn as the game draws
    /// it (the replaced pieces take its place in one of their slots, or gain a slot), and nothing is repainted. With
    /// <see cref="OutfitSwapMaterialSources.KeepOwn"/> false the swap is repainted and only the body's skin materials are used.</param>
    public static OutfitSwapPlan Plan(
        IReadOnlyList<OutfitSwapPiece> donors,
        IReadOnlyList<Vector3[]> fitted,
        IReadOnlyList<OutfitSwapPiece> targets,
        OutfitSwapBody? targetBody,
        OutfitSwapMaterialSources? ownMaterials = null,
        OutfitSwapMotion? motion = null)
    {
        var notes = new List<string>();
        // Which target piece draws which donor triangles.
        var assign = targets.Select(_ => new List<(int Piece, int Section, int[] Triangles)>()).ToArray();
        var sameParts = donors.Count == targets.Count && donors.Zip(targets).All(pair =>
            OutfitSwapBodies.Part(pair.First.ObjectName) == OutfitSwapBodies.Part(pair.Second.ObjectName));
        for (var k = 0; k < donors.Count; k++)
        {
            var mesh = donors[k].Mesh;
            for (var s = 0; s < mesh.Sections.Count; s++)
            {
                if (sameParts || targets.Count == 1) { assign[sameParts ? k : 0].Add((k, s, mesh.Sections[s].Triangles)); continue; }
                foreach (var (lower, triangles) in SplitByLegs(mesh, mesh.Sections[s]))
                {
                    var target = Enumerable.Range(0, targets.Count).FirstOrDefault(t => (OutfitSwapBodies.Part(targets[t].ObjectName) == "lower") == lower);
                    assign[target].Add((k, s, triangles));
                }
            }
        }

        if (ownMaterials is { KeepOwn: true }) return PlanOwnMaterials(donors, fitted, targets, targetBody, assign, ownMaterials, notes, motion);

        var slots = new List<Slot>();
        for (var t = 0; t < targets.Count; t++)
            foreach (var material in targets[t].Materials)
            {
                var colour = Texture(material, Role.Colour);
                slots.Add(new Slot(t, material, (colour ?? material.Name).ToLowerInvariant(), OutfitSwapBodies.IsSkin(material.Name),
                    OutfitSwapBodies.IsLowerSkin(material.Name), colour is not null && OutfitSwapBodies.OwnsPicture(targets[t].ObjectName, colour)));
            }

        // A piece with no picture of its own to repaint hands its part to one that has, and is hidden.
        var usable = Enumerable.Range(0, targets.Count).Where(t => slots.Any(slot => slot.Piece == t && !slot.Skin && slot.Own)).ToArray();
        if (usable.Length == 0)
            throw new InvalidDataException("None of the outfit you are replacing has pictures of its own that Arkive can repaint.");
        var hidden = new bool[targets.Count];
        for (var t = 0; t < targets.Count; t++)
        {
            if (usable.Contains(t)) continue;
            hidden[t] = true;
            assign[usable[0]].AddRange(assign[t]);
            assign[t].Clear();
            notes.Add($"{targets[t].ObjectName} only uses pictures shared with the whole game, so its part moves to {targets[usable[0]].ObjectName} and it is hidden.");
        }

        // Pictures: each donor material gets a square of a target picture; biggest first, so they get pictures of their own.
        var canvases = new Dictionary<string, List<(int Piece, int Material)>>(StringComparer.Ordinal);
        var where = new Dictionary<(int Target, int Piece, int Material), (Slot Slot, string? Canvas)>();
        var sizes = new Dictionary<(int Target, int Piece, int Material), int>();
        for (var t = 0; t < targets.Count; t++)
            foreach (var (piece, section, triangles) in assign[t])
            {
                var key = (t, piece, donors[piece].Mesh.Sections[section].Material);
                sizes[key] = sizes.GetValueOrDefault(key) + triangles.Length;
            }
        // A piece with no skin slot of its own gets the body's skin material for the skin it shows (one kind, laid out
        // like that body's skin), instead of skin painted into its cloth.
        var addedSkin = new Dictionary<int, List<(Slot Slot, PackageObjectReference Material)>>();
        Slot? AddSkin(int t, bool lower)
        {
            if (slots.Any(slot => slot.Piece == t && slot.Skin) || addedSkin.ContainsKey(t) ||
                (lower ? ownMaterials?.LowerSkin : ownMaterials?.UpperSkin) is not { } reference)
                return null;
            var name = $"{reference.ClassName}'{reference.Path}'";
            var slot = new Slot(t, new OutfitSwapMaterial(targets[t].Mesh.Materials.Count, name, false, new Dictionary<string, string>(),
                new Dictionary<string, float[]>(), new Dictionary<string, float>()), name.ToLowerInvariant(), true, lower, false);
            slots.Add(slot);
            addedSkin[t] = [(slot, reference)];
            notes.Add($"{targets[t].ObjectName} has no skin of its own, so it gains the body's skin material for the outfit's bare skin.");
            return slot;
        }
        foreach (var ((t, piece, material), _) in sizes.OrderByDescending(pair => pair.Value))
        {
            var donorMaterial = donors[piece].Mesh.Materials[material];
            if (OutfitSwapBodies.IsSkin(donorMaterial) && !donors[piece].Mesh.OwnPictureSkin.Contains(material))
            {
                var skin = slots.FirstOrDefault(slot => slot.Piece == t && slot.Skin && slot.LowerSkin == OutfitSwapBodies.IsLowerSkin(donorMaterial))
                           ?? AddSkin(t, OutfitSwapBodies.IsLowerSkin(donorMaterial));
                if (skin is not null) { where[(t, piece, material)] = (skin, null); continue; }
            }
            var source = donors[piece].Materials.FirstOrDefault(m => m.Slot == material);
            var translucent = source?.Translucent ?? false;
            var options = slots.Where(slot => slot.Piece == t && !slot.Skin && slot.Own).Select(slot => slot.Key).Distinct().ToArray();
            var tile = (piece, material);
            var canvas = options.FirstOrDefault(option => canvases.TryGetValue(option, out var tiles) && tiles.Contains(tile));
            if (canvas is null)
            {
                // A see-through slot for see-through cloth and a solid one for solid cloth, then the emptiest picture.
                canvas = options.OrderBy(option => !slots.Any(slot => slot.Piece == t && slot.Key == option && slot.Material.Translucent == translucent))
                    .ThenByDescending(option => slots.Where(s => s.Piece == t && s.Key == option && s.Material.Translucent == translucent)
                        .Select(s => OutfitSwapEffects.Score(source, s.Material, targets[t].ObjectName)).DefaultIfEmpty().Max())
                    .ThenBy(option => canvases.TryGetValue(option, out var tiles) ? tiles.Count : 0).First();
                if (!canvases.TryGetValue(canvas, out var list)) canvases[canvas] = list = [];
                if (list.Count >= 16) throw new InvalidDataException("The outfit has too many materials to fit into the one it replaces.");
                list.Add(tile);
            }
            var candidates = slots.Where(slot => slot.Piece == t && slot.Key == canvas && !slot.Skin && slot.Own).ToArray();
            var chosen = candidates.OrderBy(s => s.Material.Translucent != translucent)
                .ThenByDescending(s => OutfitSwapEffects.Score(source, s.Material, targets[t].ObjectName)).First();
            where[(t, piece, material)] = (chosen, canvas);
            if (source is not null && source.Translucent != chosen.Material.Translucent)
                notes.Add(source.Translucent ? $"{source.Name} loses partial transparency in {chosen.Material.Name}."
                    : $"{source.Name} uses a translucent shader in {chosen.Material.Name}.");
        }
        var finished = canvases.Select(pair => new OutfitSwapCanvas(pair.Key, pair.Value)
        {
            Slots = where.Values.Where(v => v.Canvas == pair.Key).Select(v => (v.Slot.Piece, v.Slot.Material.Slot)).ToHashSet(),
            Flattened = where.Where(v => v.Value.Canvas == pair.Key && !v.Value.Slot.Material.Translucent)
                .Select(v => (v.Key.Piece, v.Key.Material)).ToHashSet(),
        }).ToArray();
        foreach (var canvas in finished)
        {
            var layers = canvas.Tiles.Select(tile => donors[tile.Piece].Materials.FirstOrDefault(m => m.Slot == tile.Material))
                .OfType<OutfitSwapMaterial>().ToArray();
            foreach (var holder in where.Values.Where(v => v.Canvas == canvas.Key).Select(v => v.Slot).Distinct())
                OutfitSwapEffects.Check(layers, holder.Material, targets[holder.Piece].ObjectName, notes);
        }
        var byKey = finished.ToDictionary(canvas => canvas.Key, StringComparer.Ordinal);

        var results = new List<OutfitSwapPieceResult>();
        for (var t = 0; t < targets.Count; t++)
        {
            var mesh = hidden[t] || assign[t].Count == 0
                ? HiddenMesh(targets[t].Mesh)
                : Build(donors, fitted, targets[t].Mesh, assign[t], (piece, material) =>
                {
                    var (slot, canvas) = where[(t, piece, material)];
                    return (slot.Material.Slot, canvas is null ? null : byKey[canvas].Rect(piece, material), slot.Skin ? slot.LowerSkin : null);
                }, lower => slots.FirstOrDefault(slot => slot.Piece == t && slot.Skin && slot.LowerSkin == lower)?.Material.Slot, targetBody, motion, notes);
            if (!hidden[t] && assign[t].Count > 0 && addedSkin.TryGetValue(t, out var added))
                mesh = new OutfitSwapMesh
                {
                    Positions = mesh.Positions, Normals = mesh.Normals, Tangents = mesh.Tangents, Uv0 = mesh.Uv0, Uv1 = mesh.Uv1,
                    Colours = mesh.Colours, Joints = mesh.Joints, Weights = mesh.Weights, Sections = mesh.Sections,
                    Materials = [.. mesh.Materials, .. added.Select(item => item.Slot.Material.Name)],
                    BoneNames = mesh.BoneNames, BonePositions = mesh.BonePositions, BoneParents = mesh.BoneParents,
                    SkinVertices = mesh.SkinVertices,
                    MaterialReferences = added.ToDictionary(item => item.Slot.Material.Slot, item => new SkeletalMeshMaterialReference(item.Material, null)),
                };
            results.Add(new OutfitSwapPieceResult(targets[t].ObjectName, mesh, hidden[t] || assign[t].Count == 0));
        }
        return new OutfitSwapPlan(results, finished, notes) { Donors = donors };
    }

    /// <summary>
    /// Each replaced piece draws the donor's cloth with the donor's own materials: a material takes the place of one of the
    /// piece's cloth slots while it has one free, and is added after them when it has none. Bare skin stays on the piece's
    /// skin slots, or on the replaced body's base body skin material when the piece has none, laid out like that body.
    /// </summary>
    private static OutfitSwapPlan PlanOwnMaterials(
        IReadOnlyList<OutfitSwapPiece> donors,
        IReadOnlyList<Vector3[]> fitted,
        IReadOnlyList<OutfitSwapPiece> targets,
        OutfitSwapBody? targetBody,
        IReadOnlyList<(int Piece, int Section, int[] Triangles)>[] assign,
        OutfitSwapMaterialSources sources,
        List<string> notes, OutfitSwapMotion? motion)
    {
        assign = KeepInnerAvatarsInTheirSlots(donors, targets, assign, sources, notes);
        var results = new List<OutfitSwapPieceResult>();
        for (var t = 0; t < targets.Count; t++)
        {
            var target = targets[t].Mesh;
            if (assign[t].Count == 0)
            {
                results.Add(new OutfitSwapPieceResult(targets[t].ObjectName, HiddenMesh(target), true));
                continue;
            }
            var materials = target.Materials.ToList();
            var references = new Dictionary<int, SkeletalMeshMaterialReference>();
            // The mesh compiler addresses replacements by name. Several meshes list "None"
            // repeatedly, so only the first occurrence can be replaced. Append the rest.
            var free = new Queue<string>(Replaceable(materials));
            var byPath = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            int SlotFor(PackageObjectReference material)
            {
                if (byPath.TryGetValue(material.Path, out var at)) return at;
                var replaces = free.Count > 0 ? free.Dequeue() : null;
                materials.Add($"{material.ClassName}'{material.Path}'");
                at = materials.Count - 1;
                references[at] = new SkeletalMeshMaterialReference(material, replaces);
                byPath[material.Path] = at;
                return at;
            }
            // A piece without any skin slot gets the body's own skin material for the skin it shows (only that kind, so the
            // skin is laid out as on a piece with one skin slot).
            (bool Lower, int Slot)? added = null;
            int? SkinSlot(bool lower)
            {
                var any = false;
                for (var slot = 0; slot < target.Materials.Count; slot++)
                {
                    if (!OutfitSwapBodies.IsSkin(target.Materials[slot])) continue;
                    if (OutfitSwapBodies.IsLowerSkin(target.Materials[slot]) == lower) return slot;
                    any = true;
                }
                if (added is { } skin) return skin.Lower == lower ? skin.Slot : null;
                if (any || (lower ? sources.LowerSkin : sources.UpperSkin) is not { } material) return null;
                added = (lower, SlotFor(material));
                return added.Value.Slot;
            }
            // An inner avatar's skin takes one of its own slots before its cloth can.
            if (sources.InnerAvatarPieces.Contains(targets[t].ObjectName) && !target.Materials.Any(OutfitSwapBodies.IsSkin) &&
                assign[t].FirstOrDefault(part => BodySkin(donors, part)) is { Triangles: not null } skinPart)
            {
                var skinMesh = donors[skinPart.Piece].Mesh;
                SkinSlot(OutfitSwapBodies.IsLowerSkin(skinMesh.Materials[skinMesh.Sections[skinPart.Section].Material]));
            }
            var mesh = Build(donors, fitted, target, assign[t], (piece, material) =>
            {
                var mesh = donors[piece].Mesh;
                var name = mesh.Materials[material];
                // Skin goes on the piece's skin (of the other kind when the piece only has that). Bare feet and hands keep
                // the outfit's own shape, so they keep its own skin material and picture, toes and nails included.
                var lower = OutfitSwapBodies.IsLowerSkin(name);
                var bodySkin = OutfitSwapBodies.IsSkin(name) && !mesh.OwnPictureSkin.Contains(material);
                if (bodySkin && SkinSlot(lower) is { } skin) return (skin, null, lower);
                if (bodySkin && SkinSlot(!lower) is { } other) return (other, null, !lower);
                // A slot the fit added (a copy of one of the piece's materials) is that material.
                var original = material < sources.Donors[piece].Count ? material
                    : Enumerable.Range(0, Math.Min(sources.Donors[piece].Count, mesh.Materials.Count))
                        .FirstOrDefault(slot => mesh.Materials[slot].Equals(name, StringComparison.OrdinalIgnoreCase), -1);
                var reference = original >= 0 ? sources.Donors[piece][original] : null;
                if (reference is null)
                    throw new InvalidDataException($"Arkive cannot tell which game material {donors[piece].ObjectName} draws {name} with.");
                return (SlotFor(reference), null, null);
            }, SkinSlot, targetBody, motion, notes);
            var replaced = references.Values.Count(reference => reference.Replaces is not null);
            if (references.Count > replaced)
                notes.Add($"{targets[t].ObjectName} gains {references.Count - replaced} material slot(s) for the outfit's own materials.");
            results.Add(new OutfitSwapPieceResult(targets[t].ObjectName, new OutfitSwapMesh
            {
                Positions = mesh.Positions, Normals = mesh.Normals, Tangents = mesh.Tangents, Uv0 = mesh.Uv0, Uv1 = mesh.Uv1,
                Colours = mesh.Colours, Joints = mesh.Joints, Weights = mesh.Weights, Sections = mesh.Sections, Materials = materials,
                BoneNames = mesh.BoneNames, BonePositions = mesh.BonePositions, BoneParents = mesh.BoneParents,
                SkinVertices = mesh.SkinVertices, MaterialReferences = references,
            }, false));
        }
        notes.Add("The outfit keeps its own materials, so nothing is repainted.");
        return new OutfitSwapPlan(results, [], notes) { Donors = donors };
    }

    /// <summary>Splits a section into connected pieces of cloth; a piece mostly hanging from the legs and hips goes to the lower half.</summary>
    private static IEnumerable<(bool Lower, int[] Triangles)> SplitByLegs(OutfitSwapMesh mesh, OutfitSwapSection section)
    {
        if (OutfitSwapBodies.IsSkin(mesh.Materials[section.Material]))
        {
            yield return (OutfitSwapBodies.IsLowerSkin(mesh.Materials[section.Material]), section.Triangles);
            yield break;
        }
        var parent = Enumerable.Range(0, mesh.VertexCount).ToArray();
        int Find(int x)
        {
            while (parent[x] != x) x = parent[x] = parent[parent[x]];
            return x;
        }
        void Join(int a, int b)
        {
            a = Find(a);
            b = Find(b);
            if (a != b) parent[a] = b;
        }
        var t = section.Triangles;
        for (var i = 0; i + 2 < t.Length; i += 3)
        {
            Join(t[i], t[i + 1]);
            Join(t[i + 1], t[i + 2]);
        }
        var leg = mesh.BoneNames.Select(name => LegBone().IsMatch(name)).ToArray();
        foreach (var group in Enumerable.Range(0, t.Length / 3).GroupBy(triangle => Find(t[triangle * 3])))
        {
            var vertices = group.SelectMany(triangle => new[] { t[triangle * 3], t[triangle * 3 + 1], t[triangle * 3 + 2] }).Distinct().ToArray();
            var share = vertices.Average(v => Enumerable.Range(0, 4).Sum(k => leg[mesh.Joints[v * 4 + k]] ? mesh.Weights[v * 4 + k] : 0));
            yield return (share > 0.5, group.SelectMany(triangle => new[] { t[triangle * 3], t[triangle * 3 + 1], t[triangle * 3 + 2] }).ToArray());
        }
    }

    /// <summary>
    /// The open world misdraws an inner avatar piece whose material list grew (see <see cref="OutfitInnerAvatars"/>), so one
    /// whose cloth needs more materials than it has slots for hands that cloth to another replaced piece with the slots to
    /// spare, keeping only the body's skin.
    /// </summary>
    public static IReadOnlyList<(int Piece, int Section, int[] Triangles)>[] KeepInnerAvatarsInTheirSlots(
        IReadOnlyList<OutfitSwapPiece> donors,
        IReadOnlyList<OutfitSwapPiece> targets,
        IReadOnlyList<(int Piece, int Section, int[] Triangles)>[] assign,
        OutfitSwapMaterialSources sources,
        List<string> notes)
    {
        var result = assign.ToArray();
        int Free(int t) => Replaceable(targets[t].Mesh.Materials).Count();
        // The cloth materials a piece's slots must hold, and a slot for the body's skin when it has none of its own.
        int Need(int t, IEnumerable<(int Piece, int Section, int[] Triangles)> parts)
        {
            var list = parts.ToArray();
            var cloth = list.Where(part => !BodySkin(donors, part))
                .Select(part => donors[part.Piece].Mesh.Materials[donors[part.Piece].Mesh.Sections[part.Section].Material].ToLowerInvariant())
                .Distinct().Count();
            return cloth + (!targets[t].Mesh.Materials.Any(OutfitSwapBodies.IsSkin) && list.Any(part => BodySkin(donors, part)) ? 1 : 0);
        }
        for (var t = 0; t < targets.Count; t++)
        {
            if (!sources.InnerAvatarPieces.Contains(targets[t].ObjectName) || Need(t, result[t]) <= Free(t)) continue;
            var cloth = result[t].Where(part => !BodySkin(donors, part)).ToArray();
            var home = Enumerable.Range(0, targets.Count)
                .Where(other => other != t && Need(other, result[other].Concat(cloth)) <= Free(other))
                .OrderByDescending(other => Free(other) - Need(other, result[other].Concat(cloth)))
                .Select(other => (int?)other).FirstOrDefault();
            if (home is not { } other)
            {
                notes.Add($"{targets[t].ObjectName} is an inner avatar and needs more material slots than the replaced pieces have; " +
                          "the open world may draw it with the wrong materials.");
                continue;
            }
            result[t] = result[t].Where(part => !cloth.Contains(part)).ToArray();
            result[other] = result[other].Concat(cloth).ToArray();
            notes.Add($"{targets[t].ObjectName} is an inner avatar, which the open world misdraws with added material slots, " +
                      $"so its cloth is drawn by {targets[other].ObjectName}.");
        }
        return result;
    }

    internal static IEnumerable<string> Replaceable(IEnumerable<string> materials) =>
        materials.Where(m => !OutfitSwapBodies.IsSkin(m)).Distinct(StringComparer.OrdinalIgnoreCase);

    // Donor triangles drawn with the body's own skin (not the outfit's own skin picture that bare feet and hands keep).
    private static bool BodySkin(IReadOnlyList<OutfitSwapPiece> donors, (int Piece, int Section, int[] Triangles) part)
    {
        var mesh = donors[part.Piece].Mesh;
        var material = mesh.Sections[part.Section].Material;
        return OutfitSwapBodies.IsSkin(mesh.Materials[material]) && !mesh.OwnPictureSkin.Contains(material);
    }

    private static OutfitSwapMesh Build(
        IReadOnlyList<OutfitSwapPiece> donors,
        IReadOnlyList<Vector3[]> fitted,
        OutfitSwapMesh target,
        IReadOnlyList<(int Piece, int Section, int[] Triangles)> parts,
        Func<int, int, (int Slot, Vector4? Rect, bool? SkinLower)> placement,
        Func<bool, int?> skinSlot,
        OutfitSwapBody? targetBody, OutfitSwapMotion? motion, List<string> notes)
    {
        // Variant tells copies of one donor vertex apart: -1 as it is, 0/1 on upper/lower skin, 2+ a corner of one triangle.
        var index = new Dictionary<(int Piece, int Vertex, Vector4? Rect, Vector2 Tile, int Variant), int>();
        var positions = new List<Vector3>();
        var normals = new List<Vector3>();
        var tangents = new List<Vector4>();
        var uv0 = new List<Vector2>();
        var uv1 = new List<Vector2>();
        var colours = new List<byte>();
        var joints = new List<int>();
        var weights = new List<float>();
        var sections = new Dictionary<int, List<int>>();
        var targetBones = new Dictionary<string, int>(StringComparer.Ordinal);
        var boneTargets = new Dictionary<int, int[]>();
        var arms = new Dictionary<int, ArmSkin?>();
        var skinUnder = new Dictionary<int, SleeveSkin?>();
        for (var i = 0; i < target.BoneNames.Length; i++) targetBones.TryAdd(target.BoneNames[i], i);

        var replacements = new Dictionary<int, Dictionary<int, int>>();
        var skinVertices = new HashSet<int>();
        foreach (var (piece, section, triangles) in parts)
        {
            var donor = donors[piece].Mesh;
            var bareSkin = OutfitSwapBodies.IsSkin(donor.Materials[donor.Sections[section].Material]);
            var (slot, rect, skinLower) = placement(piece, donor.Sections[section].Material);
            var skin = skinLower is not null && targetBody is { Native: true } && !donor.NativeSkin.Contains(donor.Sections[section].Material)
                ? SkinUvs(fitted[piece], triangles, skinLower.Value, skinSlot, targetBody) : null;
            for (var i = 0; i < triangles.Length; i++)
            {
                var vertex = triangles[i];
                var variant = -1;
                var triangleSlot = slot;
                if (skin is not null) (triangleSlot, variant) = (skin.Slots[i / 3], skin.Variants[i]);
                if (!sections.TryGetValue(triangleSlot, out var list)) sections[triangleSlot] = list = [];
                // A picture squeezed into a square of a shared one no longer repeats, so a triangle laid out on a later
                // repeat of it (UVs past 0..1) is moved back by whole repeats first.
                var tile = Vector2.Zero;
                if (rect is not null)
                {
                    var first = i - i % 3;
                    var centre = (donor.Uv0[triangles[first]] + donor.Uv0[triangles[first + 1]] + donor.Uv0[triangles[first + 2]]) / 3;
                    tile = new Vector2(MathF.Floor(centre.X), MathF.Floor(centre.Y));
                }
                if (!index.TryGetValue((piece, vertex, rect, tile, variant), out var at))
                {
                    at = positions.Count;
                    index[(piece, vertex, rect, tile, variant)] = at;
                    var position = fitted[piece][vertex];
                    positions.Add(position);
                    normals.Add(donor.Normals[vertex]);
                    tangents.Add(donor.Tangents[vertex]);
                    var uv = skin is not null ? skin.Uvs[i] : donor.Uv0[vertex] - tile;
                    if (rect is { } r) uv = new Vector2(r.X + Math.Clamp(uv.X, 0, 1) * (r.Z - r.X), r.Y + Math.Clamp(uv.Y, 0, 1) * (r.W - r.Y));
                    uv0.Add(uv);
                    uv1.Add(donor.Uv1[vertex]);
                    for (var c = 0; c < 4; c++) colours.Add(donor.Colours[vertex * 4 + c]);
                    if (!boneTargets.TryGetValue(piece, out var boneFor))
                    {
                        boneTargets[piece] = boneFor = motion?.HairBones ?? BoneTargets(donor, target, targetBones);
                        if (motion is { HairBones: null })
                            replacements[piece] = motion.Match(donors[piece], fitted[piece], target, boneFor,
                                parts.Where(p => p.Piece == piece).Select(p => (p.Section, p.Triangles)), notes);
                    }
                    if (!bareSkin && replacements.TryGetValue(piece, out var weightsFrom) && weightsFrom.TryGetValue(vertex, out var native))
                    {
                        for (var j = native * 4; j < native * 4 + 4; j++)
                        {
                            joints.Add(target.Joints[j]);
                            weights.Add(target.Weights[j]);
                        }
                        list.Add(at);
                        continue;
                    }
                    if (!arms.TryGetValue(piece, out var arm)) arms[piece] = arm = ArmSkin.Of(target);
                    var bones = RemapWeights(donor, vertex, position, target, targetBones, boneFor, targetBody, arm);
                    if (!skinUnder.TryGetValue(piece, out var under))
                        skinUnder[piece] = under = SleeveSkin.Of(donor, fitted[piece], v => RemapWeights(donor, v, fitted[piece][v], target, targetBones, boneFor, targetBody, arm), target);
                    if (under is not null && !OutfitSwapBodies.IsSkin(donor.Materials[donor.Sections[section].Material])) bones = under.Blend(position, bones);
                    joints.AddRange(bones.Select(item => item.Bone));
                    weights.AddRange(bones.Select(item => item.Weight));
                }
                list.Add(at);
                if (bareSkin) skinVertices.Add(at);
            }
        }
        return new OutfitSwapMesh
        {
            Positions = positions.ToArray(), Normals = normals.ToArray(), Tangents = tangents.ToArray(),
            Uv0 = uv0.ToArray(), Uv1 = uv1.ToArray(), Colours = colours.ToArray(), Joints = joints.ToArray(), Weights = weights.ToArray(),
            Sections = sections.OrderBy(pair => pair.Key).Select(pair => new OutfitSwapSection(pair.Key, WithArea(pair.Value, positions))).ToArray(),
            Materials = target.Materials, BoneNames = target.BoneNames, BonePositions = target.BonePositions, BoneParents = target.BoneParents,
            SkinVertices = skinVertices,
        };
    }

    private sealed record SkinLayout(Vector2[] Uvs, int[] Variants, int[] Slots);

    /// <summary>
    /// Bare skin drawn with the target's own skin material takes its picture coordinates from the target's base body at the
    /// same spot, since each class lays its skin picture out differently. A triangle goes to the upper or lower skin
    /// material by where it lies on the body, when the piece has both; a triangle across a seam of the body's layout
    /// takes all three corners from the piece of the layout its middle lies on.
    /// </summary>
    private static SkinLayout SkinUvs(Vector3[] positions, int[] triangles, bool lower, Func<bool, int?> skinSlot, OutfitSwapBody body)
    {
        var both = skinSlot(!lower) is not null;
        var uvs = new Vector2[triangles.Length];
        var variants = new int[triangles.Length];
        var slots = new int[triangles.Length / 3];
        var perVertex = new Dictionary<(int Vertex, bool Lower), (Vector2 Uv, int Chart)>();
        for (var t = 0; t * 3 < triangles.Length; t++)
        {
            var corners = new[] { triangles[t * 3], triangles[t * 3 + 1], triangles[t * 3 + 2] };
            var centre = (positions[corners[0]] + positions[corners[1]] + positions[corners[2]]) / 3;
            var home = body.ClosestPreferringLarge(centre, both ? null : lower);
            var kind = home.Triangle < 0 ? lower : home.Lower;
            slots[t] = skinSlot(kind) ?? skinSlot(lower)!.Value;
            var split = false;
            for (var c = 0; c < 3; c++)
            {
                var vertex = corners[c];
                if (!perVertex.TryGetValue((vertex, kind), out var found))
                {
                    var surface = body.Closest(positions[vertex], kind);
                    found = surface.Triangle < 0 ? (Vector2.Zero, -1) : (body.UvAt(surface.Triangle, surface.Position), surface.Chart);
                    perVertex[(vertex, kind)] = found;
                }
                uvs[t * 3 + c] = found.Uv;
                if (home.Triangle >= 0 && found.Chart != home.Chart) split = true;
            }
            // A triangle stretched across the picture spans a seam inside one piece of the layout (around a leg).
            var uvSpan = MathF.Max(Vector2.Distance(uvs[t * 3], uvs[t * 3 + 1]), MathF.Max(Vector2.Distance(uvs[t * 3 + 1], uvs[t * 3 + 2]), Vector2.Distance(uvs[t * 3 + 2], uvs[t * 3])));
            var size = MathF.Max(Vector3.Distance(positions[corners[0]], positions[corners[1]]),
                MathF.Max(Vector3.Distance(positions[corners[1]], positions[corners[2]]), Vector3.Distance(positions[corners[2]], positions[corners[0]])));
            var across = home.Triangle >= 0 && uvSpan > 4 * body.PictureScale * size + 0.01f;
            for (var c = 0; c < 3; c++)
            {
                if (across)
                {
                    // Every corner takes the nearest spot on the side of the seam the triangle's middle lies on.
                    var near = body.UvAt(home.Triangle, home.Position);
                    var surface = body.Closest(positions[corners[c]], kind, home.Chart, near);
                    uvs[t * 3 + c] = surface.Triangle < 0 ? near : body.UvAt(surface.Triangle, surface.Position);
                }
                else if (split)
                {
                    // Corners nearest another piece of the layout take the nearest spot on the triangle's own piece.
                    var surface = body.Closest(positions[corners[c]], kind, home.Chart);
                    uvs[t * 3 + c] = surface.Triangle < 0 ? body.UvAt(home.Triangle, home.Position) : body.UvAt(surface.Triangle, surface.Position);
                }
                variants[t * 3 + c] = split || across ? 2 + t : kind ? 1 : 0;
            }
        }
        return new SkinLayout(uvs, variants, slots);
    }

    /// <summary>
    /// The target bone each donor bone's vertices hang from: a body bone by name; an outfit bone (skirt, sleeve and cape
    /// chains) by name only when the target's bone of that name sits where the donor's lands on the new body. Another
    /// outfit's chain of the same name hangs elsewhere, and in game the target's own cloth physics and animation swing it
    /// around its own pivot, which stretches the cloth into flat sheets. Otherwise a link of the target's own chain that
    /// hangs from the same body bone and lies where the donor's link lands (so the target's cloth physics swings it), or
    /// the nearest ancestor that qualifies. Chains hanging from the arm (sleeves) follow the arm under them instead
    /// (<see cref="FollowArm"/>): held rigidly by the upper arm, a sleeve's cuff stays put while the forearm bends and
    /// twists, opening a hole at the wrist. -1 for the body's own weights.
    /// </summary>
    internal static int[] BoneTargets(OutfitSwapMesh donor, OutfitSwapMesh target, Dictionary<string, int> targetBones, float reach = 0.03f,
        float borrow = 0.04f)
    {
        var maps = OutfitSwapFitting.BoneMaps(donor, new OutfitSwapSkeleton([target]));
        bool Body(string name) => name.StartsWith("bip001", StringComparison.Ordinal) || name.Contains("twist", StringComparison.Ordinal);
        var landed = Enumerable.Range(0, donor.BoneNames.Length).Select(i => maps[i].Apply(donor.BonePositions[i])).ToArray();
        // The body bone each outfit bone hangs from, on either skeleton.
        static string? Anchor(string[] names, int[] parents, int bone)
        {
            for (var at = parents[bone]; at >= 0; at = parents[at])
                if (names[at].StartsWith("bip001", StringComparison.Ordinal) || names[at].Contains("twist", StringComparison.Ordinal)) return names[at];
            return null;
        }
        var targetChains = Enumerable.Range(0, target.BoneNames.Length).Where(b => !Body(target.BoneNames[b]))
            .GroupBy(b => Anchor(target.BoneNames, target.BoneParents, b)).Where(group => group.Key is not null)
            .ToDictionary(group => group.Key!, group => group.ToArray(), StringComparer.Ordinal);
        // A chain borrows link by link from its root down, and stops at the first link with no target link near it (its
        // rest then hangs from the last borrowed one): skipping a link would leave cloth between two swinging pivots.
        var borrowed = new int?[donor.BoneNames.Length];
        int Borrowed(int bone)
        {
            if (borrowed[bone] is { } known) return known;
            var parent = donor.BoneParents[bone];
            var link = -1;
            if (!Body(donor.BoneNames[bone]) && (parent < 0 || Body(donor.BoneNames[parent]) || Borrowed(parent) >= 0) &&
                Anchor(donor.BoneNames, donor.BoneParents, bone) is { } anchor && !OutfitSwapBody.IsArmBone(anchor) &&
                targetChains.GetValueOrDefault(anchor) is { } links)
            {
                var nearest = links.MinBy(candidate => Vector3.Distance(landed[bone], target.BonePositions[candidate]));
                if (Vector3.Distance(landed[bone], target.BonePositions[nearest]) < borrow) link = nearest;
            }
            borrowed[bone] = link;
            return link;
        }
        var result = new int[donor.BoneNames.Length];
        for (var i = 0; i < result.Length; i++)
        {
            result[i] = -1;
            for (var candidate = i; candidate >= 0; candidate = donor.BoneParents[candidate])
            {
                var name = donor.BoneNames[candidate];
                var body = Body(name);
                if (targetBones.TryGetValue(name, out var bone) &&
                    (body || Vector3.Distance(landed[candidate], target.BonePositions[bone]) < reach))
                {
                    result[i] = bone;
                    break;
                }
                if (body) continue;
                if (Anchor(donor.BoneNames, donor.BoneParents, candidate) is not { } anchor) continue;
                if (OutfitSwapBody.IsArmBone(anchor))
                {
                    result[i] = FollowArm;
                    break;
                }
                if (Borrowed(candidate) is var link and >= 0)
                {
                    result[i] = link;
                    break;
                }
            }
        }
        return result;
    }

    /// <summary>A <see cref="BoneTargets"/> result: the vertex takes the weights of the replaced outfit's arm nearest it.</summary>
    private const int FollowArm = -2;

    /// <summary>
    /// The outfit's own bare arm skin, to bend the cloth lying on it with: a sleeve over a forearm weighted differently
    /// from the skin under it (to the arm's other twist bone, say) lets the skin through when the game twists the wrist.
    /// </summary>
    private sealed class SleeveSkin(Vector3[] positions, int[] vertices, (int Bone, float Weight)[][] weights)
    {
        private readonly OutfitSwapKdTree _tree = new(vertices.SelectMany(v => new[] { positions[v].X, positions[v].Y, positions[v].Z }).ToArray(), 3);

        public static SleeveSkin? Of(OutfitSwapMesh donor, Vector3[] positions, Func<int, (int Bone, float Weight)[]> remap, OutfitSwapMesh target)
        {
            var arm = target.BoneNames.Select(OutfitSwapBody.IsArmBone).ToArray();
            var vertices = new List<int>();
            var weights = new List<(int, float)[]>();
            foreach (var section in donor.Sections.Where(section => OutfitSwapBodies.IsSkin(donor.Materials[section.Material])))
                foreach (var v in section.Triangles.Distinct())
                {
                    var bones = remap(v);
                    if (bones.Where(item => arm[item.Bone]).Sum(item => item.Weight) < 0.5f) continue;
                    vertices.Add(v);
                    weights.Add(bones);
                }
            return vertices.Count > 0 ? new SleeveSkin(positions, vertices.ToArray(), weights.ToArray()) : null;
        }

        /// <summary>A cloth point's weights, taken over by the skin's where it lies on the arm skin (fully within 5 mm).</summary>
        public (int Bone, float Weight)[] Blend(Vector3 point, (int Bone, float Weight)[] own, float near = 0.005f, float far = 0.015f)
        {
            Span<int> index = stackalloc int[1];
            Span<float> distance = stackalloc float[1];
            if (_tree.Nearest([point.X, point.Y, point.Z], 1, index, distance) == 0 || distance[0] >= far) return own;
            var share = Math.Clamp((far - distance[0]) / (far - near), 0, 1);
            var sum = new Dictionary<int, float>();
            foreach (var (bone, weight) in own) if (weight > 0) sum[bone] = sum.GetValueOrDefault(bone) + weight * (1 - share);
            foreach (var (bone, weight) in weights[index[0]]) if (weight > 0) sum[bone] = sum.GetValueOrDefault(bone) + weight * share;
            var best = sum.OrderByDescending(pair => pair.Value).Take(4).ToArray();
            var total = best.Sum(pair => pair.Value);
            var result = new (int, float)[4];
            for (var i = 0; i < 4; i++) result[i] = i < best.Length ? (best[i].Key, best[i].Value / total) : (0, 0);
            return result;
        }
    }

    /// <summary>The replaced piece's own arm (sleeves and skin weighted to the arm's bones), to bend sleeves with.</summary>
    private sealed class ArmSkin(OutfitSwapMesh target, int[] vertices)
    {
        private readonly OutfitSwapKdTree _tree = new(vertices.SelectMany(v => new[] { target.Positions[v].X, target.Positions[v].Y, target.Positions[v].Z }).ToArray(), 3);

        public static ArmSkin? Of(OutfitSwapMesh target)
        {
            // Not the hand: a sleeve's wing hanging below it, bent with the hand's small turns, would swing far.
            var arm = target.BoneNames.Select(name => OutfitSwapBody.IsArmBone(name) && !name.EndsWith("-hand", StringComparison.Ordinal)).ToArray();
            var vertices = Enumerable.Range(0, target.VertexCount).Where(v =>
                Enumerable.Range(0, 4).Sum(k => arm[target.Joints[v * 4 + k]] ? target.Weights[v * 4 + k] : 0) >= 0.99f).ToArray();
            return vertices.Length > 0 ? new ArmSkin(target, vertices) : null;
        }

        public Dictionary<int, float> At(Vector3 point, out float away)
        {
            Span<int> index = stackalloc int[4];
            Span<float> distance = stackalloc float[4];
            var found = _tree.Nearest([point.X, point.Y, point.Z], 4, index, distance);
            away = found > 0 ? distance[0] : float.MaxValue;
            var result = new Dictionary<int, float>();
            for (var n = 0; n < found; n++)
                for (var k = 0; k < 4; k++)
                    if (target.Weights[vertices[index[n]] * 4 + k] is var weight and > 0)
                        result[target.Joints[vertices[index[n]] * 4 + k]] = result.GetValueOrDefault(target.Joints[vertices[index[n]] * 4 + k]) + weight / (distance[n] + 1e-3f);
            var total = result.Values.Sum();
            foreach (var bone in result.Keys.ToArray()) result[bone] /= total;
            return result;
        }
    }

    /// <summary>
    /// A donor vertex's skin on the target skeleton, by <see cref="BoneTargets"/>; bones with no target take the target
    /// body's own skin weights at that spot. At most four bones, normalised.
    /// </summary>
    private static (int Bone, float Weight)[] RemapWeights(OutfitSwapMesh donor, int vertex, Vector3 position, OutfitSwapMesh target,
        Dictionary<string, int> targetBones, int[] boneFor, OutfitSwapBody? body, ArmSkin? arm)
    {
        var sum = new Dictionary<int, float>();
        for (var k = 0; k < 4; k++)
        {
            var weight = donor.Weights[vertex * 4 + k];
            if (weight <= 0) continue;
            var bone = boneFor[donor.Joints[vertex * 4 + k]];
            if (bone < 0)
            {
                if (body is null) continue;
                if (bone == FollowArm && arm?.At(position, out var away) is { Count: > 0 } onArm)
                {
                    // The sleeve around the arm bends with it; panels hanging well away from it (down the back) hang from
                    // the upper back instead, as a cape would: held by the arm they swing out with every arm movement.
                    var back = targetBones.TryGetValue("bip001-spine2", out var spine) ? Math.Clamp((away - 0.04f) / 0.06f, 0, 1) : 0;
                    foreach (var (armBone, share) in onArm) sum[armBone] = sum.GetValueOrDefault(armBone) + weight * share * (1 - back);
                    if (back > 0) sum[spine] = sum.GetValueOrDefault(spine) + weight * back;
                    continue;
                }
                foreach (var (bodyBone, share) in body.WeightsAt(position, targetBones.ContainsKey))
                    sum[targetBones[bodyBone]] = sum.GetValueOrDefault(targetBones[bodyBone]) + weight * share;
                continue;
            }
            sum[bone] = sum.GetValueOrDefault(bone) + weight;
        }
        var best = sum.OrderByDescending(pair => pair.Value).Take(4).ToArray();
        var total = best.Sum(pair => pair.Value);
        if (total <= 0)
        {
            var root = Math.Max(0, Array.IndexOf(target.BoneNames, "bip001-pelvis"));
            return [(root, 1), (0, 0), (0, 0), (0, 0)];
        }
        var result = new (int, float)[4];
        for (var i = 0; i < 4; i++) result[i] = i < best.Length ? (best[i].Key, best[i].Value / total) : (0, 0);
        return result;
    }


    /// <summary>The triangles that have an area: ones squeezed to a line or a point by the fit draw nothing and are dropped.</summary>
    private static int[] WithArea(List<int> triangles, List<Vector3> positions)
    {
        var kept = new List<int>(triangles.Count);
        for (var i = 0; i + 2 < triangles.Count; i += 3)
        {
            var face = Vector3.Cross(positions[triangles[i + 1]] - positions[triangles[i]], positions[triangles[i + 2]] - positions[triangles[i]]);
            if (face.LengthSquared() > 1e-14f) kept.AddRange([triangles[i], triangles[i + 1], triangles[i + 2]]);
        }
        return kept.ToArray();
    }

    /// <summary>A piece left with nothing to show: one tiny triangle tucked inside the pelvis.</summary>
    private static OutfitSwapMesh HiddenMesh(OutfitSwapMesh target)
    {
        var pelvis = Math.Max(0, Array.IndexOf(target.BoneNames, "bip001-pelvis"));
        var at = target.BonePositions[pelvis];
        Vector3[] positions = [at, at + new Vector3(0.001f, 0, 0), at + new Vector3(0, 0.001f, 0)];
        return new OutfitSwapMesh
        {
            Positions = positions, Normals = [Vector3.UnitZ, Vector3.UnitZ, Vector3.UnitZ],
            Tangents = [new(1, 0, 0, 1), new(1, 0, 0, 1), new(1, 0, 0, 1)], Uv0 = new Vector2[3], Uv1 = new Vector2[3],
            Colours = Enumerable.Repeat((byte)255, 12).ToArray(), Joints = [pelvis, 0, 0, 0, pelvis, 0, 0, 0, pelvis, 0, 0, 0],
            Weights = [1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0], Sections = [new OutfitSwapSection(0, [0, 1, 2])],
            Materials = target.Materials, BoneNames = target.BoneNames, BonePositions = target.BonePositions, BoneParents = target.BoneParents,
        };
    }

    internal enum Role { Colour, Normal, Mask, Orm, Specular, Emissive, Panning }

    internal static string? Texture(OutfitSwapMaterial material, Role role)
    {
        string[] names = role switch
        {
            Role.Colour => ["texture_basecolor", "texture_diffuse"],
            Role.Normal => ["texture_normal"],
            Role.Mask => ["texture_color_fx_skin"],
            Role.Orm => ["texture_orm"],
            Role.Specular => ["texture_specular"],
            Role.Panning => ["texture_fx_panning", "texutre_rimlight_panning", "texture_rimlight_panning"],
            _ => ["texture_emissive"],
        };
        foreach (var name in names)
            if (material.Textures.TryGetValue(name, out var texture) && !string.IsNullOrWhiteSpace(texture) &&
                !texture.Equals("null", StringComparison.OrdinalIgnoreCase))
                return texture;
        return null;
    }
}
