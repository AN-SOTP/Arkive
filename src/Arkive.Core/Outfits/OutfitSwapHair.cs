using System.Numerics;

namespace Arkive.Core.Outfits;

public sealed record OutfitSwapHairResult(OutfitSwapMesh Mesh, int Links, float MaxOffset);

/// <summary>Optional hair replacement on the receiving class's existing skeleton and class physics.</summary>
public static class OutfitSwapHair
{
    public static OutfitSwapHairResult Fit(OutfitSwapPiece donor, OutfitSwapPiece target, OutfitSwapMaterialSources materials,
        OutfitSwapMotion physics)
    {
        if (!donor.ObjectName.EndsWith("_hair_sk", StringComparison.OrdinalIgnoreCase) ||
            !target.ObjectName.EndsWith("_hair_sk", StringComparison.OrdinalIgnoreCase) || !materials.KeepOwn)
            throw new InvalidDataException("Select two hair meshes and their original materials.");
        var mesh = donor.Mesh;
        var onto = target.Mesh;
        var skeleton = new OutfitSwapSkeleton([onto]);
        var targetBones = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var b = 0; b < onto.BoneNames.Length; b++) targetBones.TryAdd(onto.BoneNames[b], b);
        if (!mesh.BoneNames.Contains("bip001-head") || !targetBones.ContainsKey("bip001-head"))
            throw new InvalidDataException("The head skeleton is incomplete.");

        // One verified helper correspondence. Never change the cached skeleton or alias an entire class blindly.
        if (donor.ObjectName.StartsWith("pc_mg_", StringComparison.OrdinalIgnoreCase) &&
            target.ObjectName.StartsWith("pc_wr_f_", StringComparison.OrdinalIgnoreCase) &&
            Array.IndexOf(mesh.BoneNames, "b_neck_01") is var neck and >= 0 && !mesh.BoneNames.Contains("b_necktwist_01") &&
            skeleton.TryGet("b_necktwist_01", out var helper))
        {
            var at = OutfitSwapFitting.BoneMaps(mesh, skeleton)[neck].Apply(mesh.BonePositions[neck]);
            if (Vector3.Distance(at, helper) < 0.005f)
            {
                var names = (string[])mesh.BoneNames.Clone();
                names[neck] = "b_necktwist_01";
                mesh = new OutfitSwapMesh
                {
                    Positions = mesh.Positions, Normals = mesh.Normals, Tangents = mesh.Tangents, Uv0 = mesh.Uv0, Uv1 = mesh.Uv1,
                    Colours = mesh.Colours, Joints = mesh.Joints, Weights = mesh.Weights, Sections = mesh.Sections,
                    Materials = mesh.Materials, BoneNames = names, BonePositions = mesh.BonePositions, BoneParents = mesh.BoneParents,
                };
            }
        }
        var maps = OutfitSwapFitting.BoneMaps(mesh, skeleton);
        var bones = OutfitSwapPlanner.BoneTargets(mesh, onto, targetBones);
        var used = mesh.Joints.Where((_, i) => mesh.Weights[i] > 0).Distinct().ToHashSet();
        if (used.Any(i => bones[i] < 0)) throw new InvalidDataException("Some hair weights have no matching joint.");
        var moving = used.Where(i => physics.Source.Contains(mesh.BoneNames[i])).ToHashSet();
        float offset;
        try { offset = Validate(mesh, onto, maps, bones, moving, physics.Target); }
        catch (InvalidDataException)
        {
            if (!TryMapStrands(mesh, onto, maps, bones, moving, physics.Target)) throw;
            offset = Validate(mesh, onto, maps, bones, moving, physics.Target);
        }
        var (normals, tangents) = OutfitSwapFitting.RetargetFrames(mesh, maps);
        var positions = OutfitSwapFitting.Retarget(mesh, maps);
        var plan = OutfitSwapPlanner.Plan([donor with { Mesh = mesh.WithFrames(normals, tangents) }],
            [positions], [target], null, materials, physics with { HairBones = bones });
        if (plan.Pieces[0].Hidden || plan.Pieces[0].Mesh.Sections.All(s => s.Triangles.Length == 0))
            throw new InvalidDataException("The fitted hair has no visible sections.");
        return new(plan.Pieces[0].Mesh, moving.Count, offset);
    }

    // Per-joint nearest matches can collapse a strand. Search contiguous active strands instead,
    // preserving front/back and side, and reject competing placements of similar quality.
    internal static bool TryMapStrands(OutfitSwapMesh source, OutfitSwapMesh target, OutfitSwapFitting.BoneMap[] maps,
        int[] bones, IReadOnlySet<int> moving, IReadOnlySet<string> active)
    {
        static string Region(string name)
        {
            var parts = name.Split('_');
            return parts.Length >= 4 && (name.StartsWith("b_hair", StringComparison.Ordinal) ||
                name.StartsWith("b_add_hair", StringComparison.Ordinal)) ? parts[^2] : "";
        }
        var candidates = Enumerable.Range(0, target.BoneNames.Length)
            .Where(j => active.Contains(target.BoneNames[j]) && Region(target.BoneNames[j]) != "").ToArray();
        var plan = new Dictionary<int, int>();
        var used = new HashSet<int>();
        foreach (var root in moving.Where(i => !moving.Contains(source.BoneParents[i])))
        {
            var chain = new List<int> { root };
            while (true)
            {
                var next = moving.Where(i => source.BoneParents[i] == chain[^1]).ToArray();
                if (next.Length == 0) break;
                if (next.Length != 1 || chain.Contains(next[0])) return false;
                chain.Add(next[0]);
            }
            var points = chain.Select(i => maps[i].Apply(source.BonePositions[i])).ToArray();
            var options = new List<(int[] Links, float Error)>();
            foreach (var start in candidates)
            {
                var links = new int[chain.Count];
                links[0] = start;
                var error = 0f;
                var valid = true;
                for (var k = 0; k < chain.Count; k++)
                {
                    if (k > 0)
                    {
                        var children = candidates.Where(j => target.BoneParents[j] == links[k - 1]).ToArray();
                        if (children.Length != 1) { valid = false; break; }
                        links[k] = children[0];
                        var a = points[k] - points[k - 1];
                        var b = target.BonePositions[links[k]] - target.BonePositions[links[k - 1]];
                        if (!(Vector3.Dot(Vector3.Normalize(a), Vector3.Normalize(b)) >= 0.6f)) { valid = false; break; }
                    }
                    var distance = Vector3.Distance(points[k], target.BonePositions[links[k]]);
                    if (!(distance <= 0.04f) || Region(source.BoneNames[chain[k]]) != Region(target.BoneNames[links[k]]))
                    { valid = false; break; }
                    error += distance;
                }
                if (valid) options.Add((links, error / chain.Count));
            }
            var ranked = options.OrderBy(o => o.Error).ToArray();
            if (ranked.Length == 0 || ranked.Length > 1 && ranked[1].Error - ranked[0].Error < 0.005f) return false;
            for (var k = 0; k < chain.Count; k++)
            {
                if (!used.Add(ranked[0].Links[k])) return false;
                plan[chain[k]] = ranked[0].Links[k];
            }
        }
        if (plan.Count != moving.Count) return false;
        foreach (var (i, j) in plan) bones[i] = j;
        return true;
    }

    internal static float Validate(OutfitSwapMesh source, OutfitSwapMesh target, OutfitSwapFitting.BoneMap[] maps,
        int[] bones, IReadOnlySet<int> moving, IReadOnlySet<string> active)
    {
        var seen = new HashSet<int>();
        var largest = 0f;
        foreach (var i in moving)
        {
            int joint = bones[i], parent = source.BoneParents[i];
            if (joint < 0 || !(target.BoneNames[joint].StartsWith("b_hair", StringComparison.Ordinal) ||
                target.BoneNames[joint].StartsWith("b_add_hair", StringComparison.Ordinal)) ||
                !active.Contains(target.BoneNames[joint]) || !seen.Add(joint))
                throw new InvalidDataException("A hair chain becomes fixed or collapses onto another joint.");
            var point = maps[i].Apply(source.BonePositions[i]);
            var error = Vector3.Distance(point, target.BonePositions[joint]);
            if (!float.IsFinite(error) || error > 0.04f)
                throw new InvalidDataException("A hair joint is over 40 mm from its receiving pivot.");
            largest = Math.Max(largest, error);
            if (!moving.Contains(parent)) continue;
            var a = point - maps[parent].Apply(source.BonePositions[parent]);
            var b = target.BonePositions[joint] - target.BonePositions[bones[parent]];
            if (target.BoneParents[joint] != bones[parent] || Vector3.Dot(a, b) <= 0)
                throw new InvalidDataException("A moving hair strand changes order or direction.");
        }
        return largest;
    }
}
