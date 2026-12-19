using System.Numerics;
using System.Text.Json.Nodes;

namespace Arkive.Core.Proportions;

public static partial class BodyProportionEngine
{
    private sealed record RearSurface(Vector3 Pelvis, Vertex[] Points, float[] Field, List<(int, int, int)> Surface);

    private static RearSurface?[] LowerSurfaces(byte[] bytes, BodyProportionModel model)
    {
        var glb = GlbContainer.Parse(bytes);
        var (bones, joints) = RestBones(glb);
        if (!bones.TryGetValue("bip001-pelvis", out var pelvis) || !bones.TryGetValue("bip001-head", out var head)) return [];
        var result = new RearSurface?[model.Meshes.Count];
        for (var i = 0; i < model.Meshes.Count; i++)
        {
            var basis = model.Meshes[i];
            if (!basis.Offsets.TryGetValue("thighs", out var field)) continue;
            var mesh = glb.Json["meshes"]![basis.MeshIndex]!.AsObject();
            var sets = VertexSets(glb, mesh);
            var vertices = sets.SelectMany(set => ReadVertices(glb, set.Attributes, joints)).ToArray();
            var surface = new List<(int, int, int)>();
            foreach (var primitive in mesh["primitives"]!.AsArray())
            {
                if (primitive?["indices"] is null || VertexStart(sets, primitive) is not { } start) continue;
                var indices = glb.Accessor((int)primitive["indices"]!);
                for (var j = 0; j + 2 < indices.Count; j += 3)
                {
                    var a = start + glb.ReadInt(indices, j, 0);
                    var b = start + glb.ReadInt(indices, j + 1, 0);
                    var c = start + glb.ReadInt(indices, j + 2, 0);
                    var p = vertices[a].Position;
                    var q = vertices[b].Position;
                    var r = vertices[c].Position;
                    if (AtSeat(p, q, r, pelvis, head.Y) && Vector3.Cross(q - p, r - p).X < -1e-10f)
                        surface.Add((a, b, c));
                }
            }
            if (surface.Count > 0) result[i] = new(pelvis, vertices, field, surface);
        }
        return result;
    }

    private static bool AtSeat(Vector3 p, Vector3 q, Vector3 r, Vector3 pelvis, float height) =>
        MathF.Max(p.Y, MathF.Max(q.Y, r.Y)) >= pelvis.Y - .062f * height &&
        MathF.Min(p.Y, MathF.Min(q.Y, r.Y)) <= pelvis.Y + .080f * height &&
        MathF.Min(p.X, MathF.Min(q.X, r.X)) < pelvis.X;

    // The seat of a garment can be weighted mainly to the pelvis while the skin
    // under it is weighted to the thigh. Sample that skin in the rest pose and
    // correct only the missing rearward part of the two thigh-depth offsets.
    // Changing the basis keeps preview, export and batch edits in agreement.
    private static void FitRearClothing(GlbContainer glb, JsonObject mesh, VertexSet[] sets, Vertex[] vertices,
        Dictionary<string, float[]> offsets, Vector3 pelvis, float height, BodyProportionFollow follow,
        Lazy<RearSurface?[]>? reference, int meshIndex)
    {
        if (height <= 0 || glb.Json["materials"] is not JsonArray materials) return;
        var fields = offsets.Where(pair => pair.Key is "thighs" or "thighDepth").Select(pair => pair.Value).ToArray();
        if (fields.Length == 0 && reference is null) return;

        var skin = new bool[vertices.Length];
        var cloth = new bool[vertices.Length];
        var surface = new List<(int A, int B, int C)>();
        var fabric = new List<(int A, int B, int C)>();
        foreach (var primitive in mesh["primitives"]!.AsArray())
        {
            if (primitive?["indices"] is null || primitive["material"] is not { } material ||
                (uint)(int)material >= materials.Count || VertexStart(sets, primitive) is not { } start) continue;
            var name = ((string?)materials[(int)material]?["name"])?.ToLowerInvariant();
            if (string.IsNullOrWhiteSpace(name)) continue;
            var lower = name.Contains("_basebody_lower") || name.Contains("_base_lower");
            var body = lower || name.Contains("_basebody_") || name.Contains("_base_upper");
            var group = body ? skin : cloth;
            var indices = glb.Accessor((int)primitive["indices"]!);
            for (var i = 0; i + 2 < indices.Count; i += 3)
            {
                var a = start + glb.ReadInt(indices, i, 0);
                var b = start + glb.ReadInt(indices, i + 1, 0);
                var c = start + glb.ReadInt(indices, i + 2, 0);
                group[a] = group[b] = group[c] = true;
                if (body && !lower) continue;
                var p = vertices[a].Position;
                var q = vertices[b].Position;
                var r = vertices[c].Position;
                if (!AtSeat(p, q, r, pelvis, height)) continue;
                if (!body) fabric.Add((a, b, c));
                else if (Vector3.Cross(q - p, r - p).X < -1e-10f) surface.Add((a, b, c));
            }
        }
        if (fabric.Count == 0) return;
        var points = vertices;
        float[] anchorField;
        if (surface.Count != 0)
        {
            if (fields.Length == 0) return;
            anchorField = fields[0];
        }
        else
        {
            if (reference?.Value is not { Length: > 0 } lods ||
                lods[Math.Min(meshIndex, lods.Length - 1)] is not { } lowerBody ||
                Vector3.Distance(pelvis, lowerBody.Pelvis) > .002f) return;
            points = lowerBody.Points;
            surface = lowerBody.Surface;
            anchorField = lowerBody.Field;
            foreach (var key in new[] { "thighs", "thighDepth" })
                if (!offsets.ContainsKey(key)) offsets[key] = new float[3 * vertices.Length];
            fields = [offsets["thighs"], offsets["thighDepth"]];
        }

        // Use the fold guard's position tolerance. Anchor a whole split group
        // if any copy belongs to skin, hair or excluded hanging clothing.
        var groups = new Dictionary<(int, int, int), int>();
        var ids = new int[vertices.Length];
        var allowed = new bool[vertices.Length];
        for (var i = 0; i < vertices.Length; i++)
        {
            var v = vertices[i];
            var p = v.Position;
            var key = ((int)MathF.Round(p.X * 1e5f), (int)MathF.Round(p.Y * 1e5f), (int)MathF.Round(p.Z * 1e5f));
            if (!groups.TryGetValue(key, out var id))
            {
                groups[key] = id = groups.Count;
                allowed[id] = true;
            }
            ids[i] = id;
            if (!cloth[i] || skin[i] || v.Hair > .01f || (!follow.LooseClothing && v.Loose > .01f)) allowed[id] = false;
        }

        var shift = new float[groups.Count];
        // Thigh size and depth have the same X component (Thighs, then an axis mask).
        var field = fields[0];
        for (var i = 0; i < vertices.Length; i++)
        {
            var id = ids[i];
            if (!allowed[id]) continue;
            var p = vertices[i].Position;
            var local = (p - pelvis) / height;
            // Stay behind the inner-thigh crease. It can cross the rear
            // projection without actually lying under the garment.
            var blend = Fade(-local.X, .030f, .050f) * Fade(local.Y, -.062f, -.034f)
                * Fade(-local.Y, -.080f, -.052f) * Fade(-MathF.Abs(local.Z), -.107f, -.066f);
            // Do not bridge the split between the upper legs. Surface
            // correspondence changes sides there as soon as a leg swings.
            blend *= 1 - Fade(-local.Y, .010f, .025f) * Fade(-MathF.Abs(local.Z), -.022f, -.014f);
            if (blend <= 0) continue;
            // Cast along X. Using the rearmost skin triangle avoids sampling
            // the opposite side of the body or an arbitrary nearby accessory.
            var rear = float.MaxValue;
            var anchor = 0f;
            foreach (var (a, b, c) in surface)
            {
                var origin = points[a].Position;
                var d = p - origin;
                var s = points[b].Position - origin;
                var t = points[c].Position - origin;
                var det = s.Y * t.Z - s.Z * t.Y;
                var u = (d.Y * t.Z - d.Z * t.Y) / det;
                var v = (s.Y * d.Z - s.Z * d.Y) / det;
                if (u < -1e-5f || v < -1e-5f || u + v > 1.00001f) continue;
                var depth = origin.X + u * s.X + v * t.X;
                if (depth >= rear) continue;
                rear = depth;
                anchor = (1 - u - v) * anchorField[a * 3] + u * anchorField[b * 3] + v * anchorField[c * 3];
            }
            if (rear == float.MaxValue) continue;
            // Fade on either side of a close fit. Leave far drapes and buried
            // layers alone. Allow a small margin for differently tessellated surfaces.
            var gap = (rear - p.X) / height;
            blend *= Fade(gap, -.007f, -.002f) * Fade(-gap, -.024f, -.006f);
            var missing = Math.Clamp(1.15f * (field[i * 3] - anchor), 0, .012f * height);
            shift[id] = Math.Max(shift[id], blend * missing * Fade(missing / height, .00018f, .00050f));
        }
        if (!shift.Any(value => value > 0)) return;

        // A sudden correction across a short edge can pinch piping or split a seam.
        // Bound the change between neighbours by edge length, propagating only
        // smaller values so that an anchored point can never be pulled along.
        var links = new List<(int To, float Cost)>?[groups.Count];
        void Link(int a, int b)
        {
            var u = ids[a];
            var v = ids[b];
            if (u == v || (shift[u] == 0 && shift[v] == 0)) return;
            var cost = .42f * Vector3.Distance(vertices[a].Position, vertices[b].Position);
            (links[u] ??= []).Add((v, cost));
            (links[v] ??= []).Add((u, cost));
        }
        foreach (var (a, b, c) in fabric)
        {
            Link(a, b);
            Link(b, c);
            Link(c, a);
        }
        var queue = new PriorityQueue<int, float>();
        for (var i = 0; i < links.Length; i++)
            if (links[i] != null) queue.Enqueue(i, shift[i]);
        while (queue.TryDequeue(out var i, out var current))
        {
            if (current > shift[i]) continue;
            foreach (var (to, cost) in links[i]!)
            {
                if (shift[to] <= current + cost) continue;
                shift[to] = current + cost;
                queue.Enqueue(to, shift[to]);
            }
        }
        foreach (var values in fields)
            for (var i = 0; i < vertices.Length; i++)
                if (shift[ids[i]] > 0) values[i * 3] -= shift[ids[i]];

        static float Fade(float value, float start, float end)
        {
            var t = Math.Clamp((value - start) / (end - start), 0, 1);
            return t * t * (3 - 2 * t);
        }
    }
}
