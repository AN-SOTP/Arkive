using System.Numerics;
using Arkive.Core.Outfits;

namespace Arkive.Core.Physics;

/// <summary>Borrow a matching lower body's hip field, not its bone indices. Match skin
/// by UV and rest position, then project the result onto close layers of the outfit.</summary>
internal static class HipMotionSurface
{
    private static readonly string[] Hips = ["b_hipmorphing_l_01", "b_hipmorphing_r_01"];

    internal static float[]? Project(byte[] reference, byte[] replacement, CancellationToken token)
    {
        var src = OutfitSwapMesh.Read(reference);
        var dst = OutfitSwapMesh.Read(replacement);
        foreach (var name in Hips.Concat(["bip001-pelvis", "bip001-l-thigh", "bip001-r-thigh"]))
        {
            int a = Array.IndexOf(src.BoneNames, name), b = Array.IndexOf(dst.BoneNames, name);
            if (a < 0 || b < 0 || !(Vector3.Distance(src.BonePositions[a], dst.BonePositions[b]) < .001f))
                throw new InvalidDataException($"Lower-body reference does not match {name}.");
        }
        var field = new float[src.VertexCount];
        for (int i = 0; i < src.Weights.Length; i++)
            if (src.Weights[i] > 0 && Hips.Contains(src.BoneNames[src.Joints[i]]))
                field[i / 4] += src.Weights[i];

        // Some cooked lower meshes have no material names. The bare-body section
        // has the densest set of matching UVs on the target skin.
        bool Lower(OutfitSwapSection s) => OutfitSwapBodies.IsSkin(dst.Materials[s.Material]) &&
            OutfitSwapBodies.IsLowerSkin(dst.Materials[s.Material]);
        var skin = dst.Sections.Where(Lower).SelectMany(s => s.Triangles).ToArray();
        if (skin.Length == 0) return null;
        var uv = skin.Select(i => dst.Uv0[i]).ToHashSet();
        var origin = src.Sections.Where(s => s.Triangles.Any(i => field[i] > 0))
            .MaxBy(s => s.Triangles.Distinct().Count(i => uv.Contains(src.Uv0[i])));
        if (origin is null) return null;
        var donors = origin.Triangles.Distinct().ToLookup(i => src.Uv0[i]);
        var surface = MakeSurface(src, origin.Triangles);
        var values = new float[dst.VertexCount];
        var body = skin.Distinct().Where(Candidate).ToHashSet();
        foreach (int i in body)
        {
            token.ThrowIfCancellationRequested();
            var p = dst.Positions[i];
            var match = donors[dst.Uv0[i]].Where(j => Math.Sign(src.Positions[j].Z) == Math.Sign(p.Z) &&
                Vector3.Distance(src.Positions[j], p) < .026f).OrderBy(j => Vector3.DistanceSquared(src.Positions[j], p)).FirstOrDefault(-1);
            values[i] = match >= 0 ? field[match] : Sample(surface, origin.Triangles, field, p, .032f, .012f);
        }
        var active = body.Where(i => values[i] > 0).ToArray();
        if (active.Length < 10) return null;
        var floor = active.Min(i => dst.Positions[i].Y) - .018f;
        var cloth = dst.Sections.Where(s => !Lower(s)).SelectMany(s => s.Triangles).Distinct()
            .Where(i => !body.Contains(i) && Candidate(i)).ToArray();
        var fitted = MakeSurface(dst, skin);
        foreach (int i in cloth)
        {
            token.ThrowIfCancellationRequested();
            var p = dst.Positions[i];
            values[i] = Sample(fitted, skin, values, p, .044f, .017f) * Math.Clamp((p.Y - floor) / .018f, 0, 1);
        }
        for (int i = 0; i < values.Length; i++)
            values[i] *= Math.Clamp(Math.Abs(dst.Positions[i].Z) / .009f, 0, 1);
        Smooth(dst, values);
        return values;

        bool Candidate(int i)
        {
            var p = dst.Positions[i];
            if (p.X is >= -.035f or <= -.18f || p.Y is <= .54f or >= .836f || Math.Abs(p.Z) >= .175f) return false;
            for (int j = i * 4; j < i * 4 + 4; j++)
                if (dst.Weights[j] > 0 && dst.BoneNames[dst.Joints[j]] is not
                    ("bip001-pelvis" or "bip001-spine" or "bip001-spine1" or "b_hip_l_01" or "b_hip_r_01" or
                     "b_thightwist_l_01" or "b_thightwist_r_01" or "bip001-l-thigh" or "bip001-r-thigh")) return false;
            return true;
        }
    }

    private static OutfitSwapBody MakeSurface(OutfitSwapMesh mesh, int[] triangles) => new([new OutfitSwapMesh
    {
        Positions = mesh.Positions, Normals = mesh.Normals, Uv0 = mesh.Uv0, Uv1 = mesh.Uv1,
        Colours = mesh.Colours, Tangents = mesh.Tangents, Weights = mesh.Weights, Joints = mesh.Joints,
        BoneNames = mesh.BoneNames, BonePositions = mesh.BonePositions, BoneParents = mesh.BoneParents,
        Materials = ["lower"], Sections = [new(0, triangles)]
    }]);

    private static float Sample(OutfitSwapBody body, int[] triangles, float[] values, Vector3 p, float radius, float fade)
    {
        var point = body.Closest(p);
        float d = Vector3.Distance(point.Position, p);
        if (point.Triangle < 0 || d >= radius) return 0;
        int i = 3 * point.Triangle;
        var (a, b, c) = body.Barycentric(point.Triangle, point.Position);
        float value = a * values[triangles[i]] + b * values[triangles[i + 1]] + c * values[triangles[i + 2]];
        return Math.Clamp(value, 0, 1) * Math.Clamp((radius - d) / fade, 0, 1);
    }

    private static void Smooth(OutfitSwapMesh mesh, float[] values)
    {
        // Weld UV splits and average along triangle edges only. Never cross the
        // centre seam or spread weight onto an unweighted hanging panel.
        var points = mesh.Positions;
        var groups = Enumerable.Range(0, points.Length).GroupBy(i => points[i]).ToArray();
        var rep = new int[points.Length];
        foreach (var group in groups)
        {
            int first = group.First();
            foreach (var i in group) rep[i] = first;
            values[first] = group.Min(i => values[i]);
        }
        var neighbours = new Dictionary<int, HashSet<int>>();
        foreach (var section in mesh.Sections)
        {
            var t = section.Triangles;
            for (int i = 0; i + 2 < t.Length; i += 3)
            for (int k = 0; k < 3; k++)
            {
                int a = rep[t[i + k]], b = rep[t[i + (k + 1) % 3]];
                if (a == b || Math.Sign(points[a].Z) != Math.Sign(points[b].Z)) continue;
                Add(a, b);
                Add(b, a);
            }
        }

        var peak = values.Max();
        for (int pass = 0; pass < 2; pass++)
        {
            var old = values.ToArray();
            foreach (var (i, edges) in neighbours)
            {
                float sum = 0, mass = 0;
                foreach (int j in edges)
                {
                    float w = 1 / Math.Max(.006f, Vector3.Distance(points[i], points[j]));
                    sum += old[j] * w;
                    mass += w;
                }
                values[i] = .72f * old[i] + .28f * sum / mass;
            }
        }
        float scale = Math.Min(.96f, .84f * peak / Math.Max(.0001f, rep.Max(i => values[i])));
        for (int i = values.Length - 1; i >= 0; i--)
            values[i] = values[rep[i]] * scale;

        void Add(int i, int j)
        {
            if (values[i] <= 0) return;
            if (!neighbours.TryGetValue(i, out var list)) neighbours[i] = list = [];
            list.Add(j);
        }
    }
}
