using System.Numerics;

namespace Arkive.Core.Outfits;

internal static class OutfitSwapDetails
{
    // Seat rigid fingertip ornaments after the clearance and layering passes. A glove, a connected sleeve
    // or a ring spanning more than one joint must never be pulled apart to make it fit a single finger.
    internal static int FinishHands(OutfitSwapMesh source, OutfitSwapMesh mesh, Vector3[] positions,
        OutfitSwapMesh reference, OutfitSwapSkeleton skeleton, List<string> notes)
    {
        var rest = OutfitSwapFitting.Retarget(source, OutfitSwapFitting.BoneMaps(source, skeleton));
        var skin = Skin(source);
        var hand = Skin(reference);
        var cloth = source.Sections.Where(s => !OutfitSwapBodies.IsSkin(source.Materials[s.Material]))
            .SelectMany(s => s.Triangles).ToArray();
        var native = mesh.Sections.Where(s => mesh.NativeSkin.Contains(s.Material)).SelectMany(s => s.Triangles).Distinct().ToArray();
        // Later layer passes operate on the donor vertices. Keep coincident wrist copies together.
        var arm = mesh.Sections.Where(s => !mesh.NativeSkin.Contains(s.Material) && OutfitSwapBodies.IsSkin(mesh.Materials[s.Material]))
            .SelectMany(s => s.Triangles).Distinct().Where(v => v < source.VertexCount).ToArray();
        var tree = new OutfitSwapKdTree(native.SelectMany(v => new[] { mesh.Positions[v].X, mesh.Positions[v].Y, mesh.Positions[v].Z }).ToArray(), 3);
        var index = new int[1];
        var distance = new float[1];
        foreach (var v in arm)
        {
            var p = mesh.Positions[v];
            if (tree.Nearest([p.X, p.Y, p.Z], 1, index, distance) == 0 || distance[0] > 0.0001f) continue;
            var match = native[index[0]];
            positions[v] = positions[match];
            Array.Copy(mesh.Joints, match * 4, mesh.Joints, v * 4, 4);
            Array.Copy(mesh.Weights, match * 4, mesh.Weights, v * 4, 4);
        }

        var seated = 0;
        var skipped = 0;
        foreach (var side in new[] { "l", "r" })
        for (var digit = 0; digit < 5; digit++)
        {
            var prefix = $"bip001-{side}-finger{digit}";
            var bone = Array.IndexOf(source.BoneNames, prefix + "2");
            if (bone < 0 || !skeleton.TryGet(prefix + "2", out var tip) || !skeleton.TryGet(prefix + "1", out var mid)
                || Vector3.DistanceSquared(tip, mid) < 1e-8f) continue;
            var vertices = cloth.Where(v => Rigid(source, v) == bone).ToHashSet();
            if (vertices.Count is < 3 or > 400) continue;
            var accessory = Triangles(cloth, vertices.Contains, true);
            if (accessory.Length == 0 || Triangles(cloth, vertices.Contains, false).Length != accessory.Length) continue;
            var axis = Vector3.Normalize(tip - mid);
            var target = Array.IndexOf(reference.BoneNames, prefix + "2");
            var surface = Triangles(hand, v => Dominant(reference, v) == target, false);
            var from = Tip(skin, source, rest, bone, axis);
            var to = Tip(hand, reference, reference.Positions, target, axis);
            if (from is null || to is null || surface.Length == 0) continue;
            var centre = vertices.Aggregate(Vector3.Zero, (sum, v) => sum + rest[v]) / vertices.Count;
            var radial = centre - from.Value;
            if (radial.Length() is < 0.001f or > 0.018f || Vector3.Distance(from.Value, to.Value) > 0.025f) continue;
            var direction = Vector3.Normalize(radial);
            var shift = to.Value - from.Value;
            var offset = Contact(reference.Positions, rest, vertices, accessory, surface, shift, direction);
            if (!float.IsFinite(offset) || Math.Abs(offset) > 0.00605f) { skipped++; continue; }
            shift += direction * offset;
            foreach (var v in vertices) positions[v] = rest[v] + shift;
            seated++;
        }
        if (seated > 0) notes.Add($"Fitted details on {seated} fingertips. Check neighboring fingers during gestures.");
        if (skipped > 0) notes.Add($"Check {skipped} finger details with uncertain skin contact.");
        return seated;
    }

    internal static float Contact(Vector3[] skin, Vector3[] rest, HashSet<int> vertices, int[] accessory,
        int[] surface, Vector3 shift, Vector3 direction)
    {
        // Project both surfaces. Contact may occur at a skin vertex under the middle of a large ornament face.
        var skinCaster = new OutfitSwapFeet.Caster(skin, [new(0, surface)]);
        var detailCaster = new OutfitSwapFeet.Caster(rest, [new(0, accessory)]);
        const float reach = 0.012f;
        var travel = float.PositiveInfinity;
        foreach (var v in vertices)
            if (skinCaster.Hit(rest[v] + shift + direction * reach, -direction, 2 * reach) is { } hit)
                travel = Math.Min(travel, hit);
        foreach (var v in surface.Distinct())
            if (detailCaster.Hit(skin[v] - shift - direction * reach, direction, 2 * reach) is { } hit)
                travel = Math.Min(travel, hit);
        // The first contact can also be between two crossing edges, with neither vertex over the opposite face.
        var edges = Edges(surface);
        foreach (var (a, b) in Edges(accessory))
        {
            var start = rest[a] + shift + direction * reach;
            var u = rest[b] - rest[a];
            foreach (var (c, d) in edges)
            {
                var v = skin[d] - skin[c];
                var denominator = Vector3.Dot(Vector3.Cross(u, v), direction);
                if (Math.Abs(denominator) < 1e-12f) continue;
                var gap = skin[c] - start;
                var along = Vector3.Dot(Vector3.Cross(gap, v), direction) / denominator;
                var across = Vector3.Dot(Vector3.Cross(gap, u), direction) / denominator;
                if (along is < 0 or > 1 || across is < 0 or > 1) continue;
                var hit = Vector3.Dot(along * u - gap - across * v, direction);
                if (hit >= 0) travel = Math.Min(travel, hit);
            }
        }
        return reach - travel + 0.00005f;
    }

    private static HashSet<(int, int)> Edges(int[] triangles)
    {
        var edges = new HashSet<(int, int)>();
        for (var i = 0; i < triangles.Length; i += 3)
            for (var k = 0; k < 3; k++)
            {
                int a = triangles[i + k], b = triangles[i + (k + 1) % 3];
                edges.Add((Math.Min(a, b), Math.Max(a, b)));
            }
        return edges;
    }

    private static int[] Skin(OutfitSwapMesh mesh) => mesh.Sections.Where(s => OutfitSwapBodies.IsSkin(mesh.Materials[s.Material]))
        .SelectMany(s => s.Triangles).ToArray();

    internal static int Dominant(OutfitSwapMesh m, int vertex)
    {
        int first = vertex * 4, at = first;
        for (var k = first + 1; k < first + 4; k++) if (m.Weights[k] > m.Weights[at]) at = k;
        return m.Joints[at];
    }

    internal static int Rigid(OutfitSwapMesh m, int vertex)
    {
        for (var k = vertex * 4; k < vertex * 4 + 4; k++) if (m.Weights[k] > 0.999f) return m.Joints[k];
        return -1;
    }

    internal static int[] Triangles(int[] f, Func<int, bool> selected, bool all)
    {
        var result = new List<int>();
        for (var i = 0; i < f.Length; i += 3)
        {
            bool a = selected(f[i]), b = selected(f[i + 1]), c = selected(f[i + 2]);
            if (all ? a && b && c : a || b || c) result.AddRange([f[i], f[i + 1], f[i + 2]]);
        }
        return result.ToArray();
    }

    internal static Vector3? Tip(int[] skin, OutfitSwapMesh m, Vector3[] points, int bone, Vector3 axis)
    {
        var values = skin.Distinct().Where(v => Dominant(m, v) == bone).Select(v => points[v]).ToArray();
        if (values.Length < 3) return null;
        var end = values.Max(v => Vector3.Dot(v, axis));
        var cap = values.Where(v => Vector3.Dot(v, axis) > end - 0.0035f).ToArray();
        return cap.Aggregate(Vector3.Zero, (sum, p) => sum + p) / cap.Length;
    }

    internal static int WristEdges(OutfitSwapMesh m, Vector3[] points, OutfitSwapSkeleton skeleton)
    {
        if (!skeleton.TryGet("bip001-l-hand", out var l) || !skeleton.TryGet("bip001-r-hand", out var r)) return 0;
        bool Near(int v) => Math.Min(Vector3.DistanceSquared(l, points[v]), Vector3.DistanceSquared(r, points[v])) < 0.035f * 0.035f;
        var edges = new Dictionary<(int, int), int>();
        var ids = OutfitSwapFitting.Weld(points, out _);
        var t = Skin(m);
        for (var i = 0; i < t.Length; i += 3)
        {
            if (ids[t[i]] == ids[t[i + 1]] || ids[t[i + 1]] == ids[t[i + 2]] || ids[t[i]] == ids[t[i + 2]]) continue;
            for (var k = 0; k < 3; k++)
            {
                int a = t[i + k], b = t[i + (k + 1) % 3];
                if (!Near(a) || !Near(b)) continue;
                var key = (Math.Min(ids[a], ids[b]), Math.Max(ids[a], ids[b]));
                edges[key] = edges.GetValueOrDefault(key) + 1;
            }
        }
        return edges.Values.Count(n => n == 1);
    }
}
