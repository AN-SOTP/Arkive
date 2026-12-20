using System.Numerics;
using Arkive.Core.Physics;

namespace Arkive.Core.Outfits;

/// <summary>Class physics read from the clean packages. Missing data leaves normal skeleton fitting intact.</summary>
public sealed record OutfitSwapMotion(IReadOnlySet<string> Source, IReadOnlySet<string> Target)
{
    // Only set by the single-piece hair planner, after validating every moving joint.
    internal int[]? HairBones { get; init; }

    // Several classes share a body profile but select different physics assets in their item looks.
    public static string ClassCode(string name, string fallback)
    {
        var target = BodyPhysicsTargets.ForPiece(OutfitSwapBodies.StripLocale(name));
        return target == null ? fallback : target.PackageAlias[3..^3];
    }

    public static async Task<OutfitSwapMotion?> LoadAsync(IOutfitSwapLibrary library, string from, string to, CancellationToken token)
    {
        var source = await library.MovingBonesAsync(from, token).ConfigureAwait(false);
        var target = await library.MovingBonesAsync(to, token).ConfigureAwait(false);
        return source == null || target == null ? null : new(source, target);
    }

    private static string Family(string bone)
    {
        if (bone.StartsWith("b_add_tail_", StringComparison.Ordinal)) return "tail";
        if (bone.Contains("skirt", StringComparison.Ordinal) || bone.Contains("pelat", StringComparison.Ordinal)) return "skirt";
        if (bone.StartsWith("b_add_capatcloth_", StringComparison.Ordinal) || bone.StartsWith("b_capatcloth_", StringComparison.Ordinal) || bone.StartsWith("b_cape_", StringComparison.Ordinal)) return "cape";
        if (bone.StartsWith("b_armwing_", StringComparison.Ordinal)) return "sleeve";
        return "other";
    }

    // Same designs have corresponding UV islands even on bodies whose clothing joints are named differently.
    // Compare the unpainted material and UV. Mirrored islands also have to agree in fitted space.
    internal Dictionary<int, int> Match(OutfitSwapPiece piece, Vector3[] fitted, OutfitSwapMesh target, int[] mapping,
        IEnumerable<(int Section, int[] Triangles)> parts, List<string> notes)
    {
        var donor = piece.Mesh;
        var result = new Dictionary<int, int>();
        var targets = new Dictionary<(string Material, Vector2 Uv, string Family), HashSet<int>>();
        static IEnumerable<int> Moving(OutfitSwapMesh m, int v, IReadOnlySet<string> moving)
        {
            for (var j = v * 4; j < v * 4 + 4; j++)
                if (m.Weights[j] > 0 && moving.Contains(m.BoneNames[m.Joints[j]])) yield return m.Joints[j];
        }
        foreach (var section in target.Sections)
        {
            var material = OutfitSwapMesh.ShortMaterialName(target.Materials[section.Material]);
            if (OutfitSwapBodies.IsSkin(material)) continue;
            foreach (var v in section.Triangles.Distinct())
                foreach (var bone in Moving(target, v, Target))
                {
                    var key = (material, target.Uv0[v], Family(target.BoneNames[bone]));
                    if (!targets.TryGetValue(key, out var list)) targets[key] = list = [];
                    list.Add(v);
                }
        }

        // Two layers can have the same UV at the same location, or be mirror images. Check the
        // ordered UVs of adjoining faces first, then compare their edge directions in the bind pose.
        var donorFaces = new Lazy<Dictionary<int, List<(int A, int B)>>>(() => Neighbours(donor));
        var targetFaces = new Lazy<Dictionary<int, List<(int A, int B)>>>(() => Neighbours(target));
        var groups = new Dictionary<(string Material, string Family), HashSet<int>>();
        foreach (var (section, triangles) in parts)
        {
            var material = OutfitSwapMesh.ShortMaterialName(donor.Materials[donor.Sections[section].Material]);
            if (OutfitSwapBodies.IsSkin(material)) continue;
            foreach (var v in triangles.Distinct())
                foreach (var bone in Moving(donor, v, Source))
                {
                    var key = (material, Family(donor.BoneNames[bone]));
                    if (!groups.TryGetValue(key, out var set)) groups[key] = set = [];
                    set.Add(v);
                }
        }
        foreach (var ((material, family), vertices) in groups)
        {
            var before = vertices.SelectMany(v => Moving(donor, v, Source)).Where(b => Family(donor.BoneNames[b]) == family).Distinct().ToArray();
            var mapped = before.Select(b => mapping[b]).Where(b => b >= 0 && Target.Contains(target.BoneNames[b]) &&
                Family(target.BoneNames[b]) == family).Distinct().Count();
            if (mapped == before.Length) continue;
            var proposed = new Dictionary<int, int>();
            if (family != "other")
                foreach (var v in vertices)
                {
                    if (!targets.TryGetValue((material, donor.Uv0[v], family), out var matches)) continue;
                    var nearest = matches.Select(i => (Index: i, Distance: Vector3.Distance(fitted[v], target.Positions[i])))
                        .OrderBy(x => x.Distance).ToArray();
                    if (nearest[0].Distance > 0.08f) continue;
                    if (nearest.Length == 1) { proposed[v] = nearest[0].Index; continue; }
                    List<(int, int)> ConnectedFaces(int i)
                    {
                        var adjacent = targetFaces.Value[i];
                        // The receiver may split the same vertex across material sections.
                        if (adjacent.Count < donorFaces.Value[v].Count)
                            return matches.Where(u => target.Positions[u] == target.Positions[i] && SameWeights(target, u, i))
                                .SelectMany(u => targetFaces.Value[u]).ToList();
                        return adjacent;
                    }
                    var ranked = nearest.Where(c => c.Distance <= 0.08f)
                        .Select(c => (c.Index, Error: NeighbourError(donor, v, donorFaces.Value[v],
                            target, c.Index, ConnectedFaces(c.Index))))
                        .Where(c => float.IsFinite(c.Error)).OrderBy(c => c.Error).ToArray();
                    if (ranked.Length > 0 && ranked[0].Error <= 0.004f &&
                        ranked.All(c => c.Error - ranked[0].Error > 0.0005f || SameWeights(target, ranked[0].Index, c.Index)))
                        proposed[v] = ranked[0].Index;
                    else if (nearest[1].Distance - nearest[0].Distance >= 0.005f ||
                             nearest.Where(c => c.Distance - nearest[0].Distance < 0.005f)
                                 .All(c => SameWeights(target, nearest[0].Index, c.Index)))
                        proposed[v] = nearest[0].Index;
                }
            var restored = proposed.Values.SelectMany(v => Moving(target, v, Target)).Where(b => Family(target.BoneNames[b]) == family)
                .Distinct().Count();
            // A partial transfer leaves seams between fixed and simulated vertices.
            if (proposed.Count == vertices.Count && restored >= before.Length &&
                proposed.All(p => !result.TryGetValue(p.Key, out var old) || old == p.Value))
            {
                foreach (var (v, index) in proposed) result[v] = index;
                notes.Add($"{material} uses {restored} native {family} joints on {proposed.Count} matched vertices.");
            }
            else notes.Add($"{material} retains {mapped} of {before.Length} moving {family} joints. Check motion.");
        }
        return result;
    }

    private static bool SameWeights(OutfitSwapMesh m, int a, int b) =>
        m.Joints.AsSpan(a * 4, 4).SequenceEqual(m.Joints.AsSpan(b * 4, 4)) &&
        m.Weights.AsSpan(a * 4, 4).SequenceEqual(m.Weights.AsSpan(b * 4, 4));

    private static Dictionary<int, List<(int, int)>> Neighbours(OutfitSwapMesh mesh)
    {
        var result = new Dictionary<int, List<(int, int)>>();
        foreach (var section in mesh.Sections)
        {
            var t = section.Triangles;
            for (var i = 0; i < t.Length; i += 3)
            for (var k = 0; k < 3; k++)
            {
                if (!result.TryGetValue(t[i + k], out var list)) result[t[i + k]] = list = [];
                list.Add((t[i + (k + 1) % 3], t[i + (k + 2) % 3]));
            }
        }
        return result;
    }

    internal static float NeighbourError(OutfitSwapMesh donor, int vertex, List<(int, int)> from,
        OutfitSwapMesh target, int candidate, List<(int, int)> onto)
    {
        if (from.Count != onto.Count || from.Count == 0) return float.PositiveInfinity;
        var difference = donor.Positions[vertex] - target.Positions[candidate];
        var error = 0f;
        foreach (var (a, b) in from)
        {
            var best = float.PositiveInfinity;
            foreach (var (x, y) in onto)
                if (donor.Uv0[a] == target.Uv0[x] && donor.Uv0[b] == target.Uv0[y])
                    best = Math.Min(best, Vector3.Distance(donor.Positions[a] - difference, target.Positions[x]) +
                        Vector3.Distance(donor.Positions[b] - difference, target.Positions[y]));
            error += best;
        }
        return error / (2 * from.Count);
    }
}
