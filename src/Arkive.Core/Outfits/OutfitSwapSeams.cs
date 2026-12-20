using System.Numerics;

namespace Arkive.Core.Outfits;

/// <summary>Match the actual boundaries of a replacement and its host, including UV splits.</summary>
internal static class OutfitSwapSeams
{
    private record Edge(int A, int B, int Section, int Triangle, int Corner);

    // Only a complete opposing pair of loops is safe. Never cap a sleeve, shoe opening or intentional cutout.
    internal static bool Join(List<OutfitSwapSection> sections, IReadOnlyList<string> materials,
        OutfitSwapHands.Attributes mesh, int split, Func<int, bool> eligible, bool wrist)
    {
        var p = mesh.Positions;
        var id = OutfitSwapFitting.Weld(p.ToArray(), out _);
        var copies = new Dictionary<(int, bool), HashSet<int>>();
        var edges = new Dictionary<(int, int, bool), Edge?>();
        for (var s = 0; s < sections.Count; s++)
        {
            if (!OutfitSwapBodies.IsSkin(materials[sections[s].Material])) continue;
            var t = sections[s].Triangles;
            for (var i = 0; i < t.Length; i += 3)
            for (var k = 0; k < 3; k++)
            {
                int a = t[i + k], b = t[i + (k + 1) % 3];
                if (!eligible(a)) continue;
                var group = (id[a], a >= split);
                if (!copies.TryGetValue(group, out var list)) copies[group] = list = [];
                list.Add(a);
                if (!eligible(b) || id[a] == id[b] || (a >= split) != (b >= split)) continue;
                var key = (Math.Min(id[a], id[b]), Math.Max(id[a], id[b]), a >= split);
                if (!edges.TryAdd(key, new(a, b, s, i, k))) edges[key] = null;
            }
        }
        Edge[]? Ring(int side, bool added)
        {
            var ring = edges.Values.OfType<Edge>().Where(e => (e.A >= split) == added &&
                Math.Sign(p[e.A].Z) == side && Math.Sign(p[e.B].Z) == side).ToArray();
            if (ring.Length is < 6 or > 40) return null;
            var byStart = new Dictionary<int, Edge>();
            foreach (var e in ring)
                if (!byStart.TryAdd(id[e.A], e)) return null;
            var at = id[ring[0].A];
            for (var i = 0; i < ring.Length; i++)
            {
                if (!byStart.Remove(at, out var e)) return null;
                ring[i] = e;
                at = id[e.B];
            }
            return at == id[ring[0].A] ? ring : null;
        }

        // Select a cyclic correspondence first. If either side is ambiguous, leave both untouched.
        var pairs = new List<(Edge Host, Edge Added, bool SplitHost, bool SplitAdded, Vector3 Point)>();
        foreach (var side in new[] { -1, 1 })
        {
            var host = Ring(side, false);
            var part = Ring(side, true);
            if (host is null || part is null || Math.Abs(host.Length - part.Length) > 1) return false;
            if (wrist && host.Length == part.Length) return false; // already handled by the regular hand fitter
            var small = host.Length < part.Length ? host : part;
            var large = small == host ? part : host;
            var n = large.Length;
            float best = float.MaxValue;
            int shift = 0, insert = -1;
            Vector3 Mid(Edge e) => (p[e.A] + p[e.B]) * 0.5f;
            for (var j = 0; j < n; j++)
            for (var cut = 0; cut < (n == small.Length ? 1 : small.Length); cut++)
            {
                var cost = 0f;
                for (var i = 0; i < n; i++)
                {
                    var at = n == small.Length || i <= cut ? p[small[i].A]
                        : i == cut + 1 ? Mid(small[cut]) : p[small[i - 1].A];
                    cost += Vector3.DistanceSquared(at, p[large[(j - i + n) % n].A]);
                }
                if (cost < best) { best = cost; shift = j; insert = n == small.Length ? -1 : cut + 1; }
            }
            for (var i = 0; i < n; i++)
            {
                var a = small[insert >= 0 && i >= insert ? i - 1 : i];
                var b = large[(shift - i + n) % n];
                var x = i == insert ? Mid(a) : p[a.A];
                var y = p[b.A];
                if (Vector3.Distance(x, y) > (wrist ? 0.025f : 0.032f)) return false;
                var point = (x + y) * 0.5f;
                pairs.Add(small == host ? (a, b, i == insert, false, point) : (b, a, false, i == insert, point));
            }
        }

        // Insert on the existing triangle, retaining its winding and texture island.
        int[] Vertices(Edge e, bool bisect)
        {
            if (!bisect) return copies[(id[e.A], e.A >= split)].ToArray();
            var section = sections[e.Section];
            var t = section.Triangles;
            var c = t[e.Triangle + (e.Corner + 2) % 3];
            var v = mesh.Copy(e.A, (mesh.Uv0[e.A] + mesh.Uv0[e.B]) * 0.5f);
            mesh.Uv1[v] = (mesh.Uv1[e.A] + mesh.Uv1[e.B]) * 0.5f;
            p[v] = (p[e.A] + p[e.B]) * 0.5f;
            var expanded = new int[t.Length + 3];
            t.CopyTo(expanded, 0);
            expanded[e.Triangle + (e.Corner + 1) % 3] = v;
            expanded[^3] = v; expanded[^2] = e.B; expanded[^1] = c;
            sections[e.Section] = section with { Triangles = expanded };
            return [v];
        }
        var moved = new Dictionary<int, Vector3>();
        foreach (var (a, b, cutA, cutB, point) in pairs)
        {
            var left = Vertices(a, cutA);
            var right = Vertices(b, cutB);
            var source = wrist ? right[0] : left[0];
            foreach (var v in left.Concat(right))
            {
                moved[v] = point;
                mesh.Normals[v] = mesh.Normals[source];
                mesh.Tangents[v] = mesh.Tangents[source];
                mesh.CopyWeights(source, v);
            }
        }
        if (!wrist)
        {
            // An overlap can be wider than one row of skin. Pick a shared height band that
            // keeps every incident triangle facing out, including the split edge's new faces.
            var faces = new List<(int A, int B, int C, Vector3 Normal)>();
            foreach (var section in sections)
            {
                var t = section.Triangles;
                for (var i = 0; i < t.Length; i += 3)
                {
                    int a = t[i], b = t[i + 1], c = t[i + 2];
                    if (!moved.ContainsKey(a) && !moved.ContainsKey(b) && !moved.ContainsKey(c)) continue;
                    var n = Vector3.Cross(p[b] - p[a], p[c] - p[a]);
                    if (n.LengthSquared() > 1e-14f) faces.Add((a, b, c, Vector3.Normalize(n)));
                }
            }
            var centre = moved.Values.Average(q => q.Y);
            float best = 0.1f, bias = 0, scale = 1;
            for (var step = 0; step <= 20; step++)
            foreach (var factor in new[] { 1f, 0.75f, 0.5f, 0.25f })
            {
                var delta = (step % 2 == 0 ? step / 2 : -(step + 1) / 2) * 0.001f;
                Vector3 At(int v) => moved.TryGetValue(v, out var q)
                    ? q with { Y = centre + delta + (q.Y - centre) * factor } : p[v];
                var score = 1f - 12 * Math.Abs(delta) - (1 - factor) * 0.05f;
                foreach (var (a, b, c, normal) in faces)
                {
                    var face = Vector3.Cross(At(b) - At(a), At(c) - At(a));
                    score = Math.Min(score, Vector3.Dot(normal, face) / Math.Max(face.Length(), 1e-6f));
                    if (score <= best) break;
                }
                if (score > best) { best = score; bias = delta; scale = factor; }
            }
            if (best <= 0.1f) return false;
            foreach (var (v, point) in moved)
                p[v] = point with { Y = centre + bias + (point.Y - centre) * scale };
        }
        else foreach (var (v, point) in moved) p[v] = point;
        return true;
    }

    internal static OutfitSwapMesh? Ankles(OutfitSwapMesh mesh, Vector3[] fitted, int firstFoot, float ankle)
    {
        var sections = mesh.Sections.ToList();
        var a = new OutfitSwapHands.Attributes([.. fitted], [.. mesh.Normals], [.. mesh.Tangents], [.. mesh.Uv0],
            [.. mesh.Uv1], [.. mesh.Colours], [.. mesh.Joints], [.. mesh.Weights]);
        bool Near(int i) => fitted[i].Y - ankle >= (i >= firstFoot ? 0.045f : 0.028f) && fitted[i].Y - ankle <= 0.073f;
        if (!Join(sections, mesh.Materials, a, firstFoot, Near, false)) return null;
        return new OutfitSwapMesh
        {
            Positions = [.. a.Positions], Normals = [.. a.Normals], Tangents = [.. a.Tangents],
            Uv0 = [.. a.Uv0], Uv1 = [.. a.Uv1], Colours = [.. a.Colours], Joints = [.. a.Joints], Weights = [.. a.Weights],
            Sections = sections, Materials = mesh.Materials, BoneNames = mesh.BoneNames, BonePositions = mesh.BonePositions,
            BoneParents = mesh.BoneParents, OwnPictureSkin = mesh.OwnPictureSkin, NativeSkin = mesh.NativeSkin,
            MaterialReferences = mesh.MaterialReferences, SkinVertices = mesh.SkinVertices,
        };
    }
}
