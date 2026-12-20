using System.Numerics;
using System.Text.Json;
using Arkive.Core.Viewer;

namespace Arkive.Core.Outfits;

/// <summary>Read-only samples from the viewer's prepared clips. Apply a single rigid offset per detail.</summary>
public static class OutfitSwapGestures
{
    private static readonly string[] Clips = ["idle_normal_1", "act_armheart_1p_start_1", "sc_handkiss_1", "sc_pray_2",
        "sc_flex_1", "act_kick_1", "act_kick_2", "act_carry_h_throw_1"];

    public static string? Refine(OutfitSwapMesh mesh, ModelViewerAnimationOffer offer, CancellationToken token)
    {
        if (mesh.SkinVertices is not { Count: > 0 } skin) return null;
        var vertices = new HashSet<int>();
        var details = new List<int>();
        var hands = new List<int>();
        var share = OutfitSwapHands.Shares(mesh);
        foreach (var section in mesh.Sections)
        {
            var t = section.Triangles;
            for (var i = 0; i < t.Length; i += 3)
            {
                int a = t[i], b = t[i + 1], c = t[i + 2];
                if (Math.Max(share[a], Math.Max(share[b], share[c])) < 0.4f) continue;
                if (skin.Contains(a) && skin.Contains(b) && skin.Contains(c))
                {
                    hands.AddRange([a, b, c]);
                    vertices.UnionWith([a, b, c]);
                }
                else details.AddRange([a, b, c]);
            }
        }
        if (details.Count == 0 || hands.Count == 0) return null;
        var poses = ReadPoses(mesh, offer, token);
        if (poses.Count < 3) return "Too few matching gestures to check fingertip contact.";
        var p = mesh.Positions;
        var frames = poses.Select(maps =>
        {
            var points = new Vector3[p.Length];
            foreach (var v in vertices)
                for (var k = 4 * v; k < 4 * v + 4; k++)
                    points[v] += Vector3.Transform(p[v], maps[mesh.Joints[k]]) * mesh.Weights[k];
            return points;
        }).ToArray();
        var changes = new Dictionary<int, Vector3>();
        int before = 0, after = 0, tested = 0;
        foreach (var side in new[] { "l", "r" })
        for (var digit = 0; digit < 5; digit++)
        {
            token.ThrowIfCancellationRequested();
            var prefix = $"bip001-{side}-finger{digit}";
            int j = Array.IndexOf(mesh.BoneNames, prefix + "2"), parent = Array.IndexOf(mesh.BoneNames, prefix + "1");
            if (j < 0 || parent < 0) continue;
            var set = details.Where(v => OutfitSwapDetails.Rigid(mesh, v) == j).ToHashSet();
            if (set.Count is < 3 or > 400) continue;
            var item = OutfitSwapDetails.Triangles([.. details], set.Contains, false);
            if (item.Length == 0 || !item.All(set.Contains)) continue;
            if (Vector3.DistanceSquared(mesh.BonePositions[j], mesh.BonePositions[parent]) < 1e-8f) continue;
            var axis = Vector3.Normalize(mesh.BonePositions[j] - mesh.BonePositions[parent]);
            var at = OutfitSwapDetails.Tip([.. hands], mesh, p, j, axis);
            if (at == null) continue;
            var surface = OutfitSwapDetails.Triangles([.. hands], v => OutfitSwapDetails.Dominant(mesh, v) == j, false);
            var centre = set.Aggregate(Vector3.Zero, (sum, v) => sum + p[v]) / set.Count;
            var radial = centre - at.Value;
            if (radial.Length() > 0.018f) continue;
            radial -= axis * Vector3.Dot(axis, radial);
            if (radial.Length() < 0.001f) continue;
            var outward = Vector3.Normalize(radial);
            var across = Vector3.Normalize(Vector3.Cross(axis, outward));
            var cache = new Vector3[p.Length];
            bool Hits(int frame, Vector3 offset)
            {
                var lo = new Vector3(float.MaxValue);
                var hi = new Vector3(float.MinValue);
                foreach (var v in set)
                {
                    var point = cache[v] = frame < 0 ? p[v] + offset : Vector3.Transform(p[v] + offset, poses[frame][j]);
                    lo = Vector3.Min(lo, point);
                    hi = Vector3.Max(hi, point);
                }
                var body = frame < 0 ? p : frames[frame];
                for (var t = 0; t < hands.Count; t += 3)
                {
                    var a = body[hands[t]];
                    var b = body[hands[t + 1]];
                    var c = body[hands[t + 2]];
                    var min = Vector3.Min(a, Vector3.Min(b, c));
                    var max = Vector3.Max(a, Vector3.Max(b, c));
                    if (min.X > hi.X || min.Y > hi.Y || min.Z > hi.Z || max.X < lo.X || max.Y < lo.Y || max.Z < lo.Z) continue;
                    for (var k = 0; k < item.Length; k += 3)
                    {
                        var x = cache[item[k]];
                        var y = cache[item[k + 1]];
                        var z = cache[item[k + 2]];
                        if (Crosses(a,b,c,x,y,z) || Crosses(x,y,z,a,b,c)) return true;
                    }
                }
                return false;
            }
            var crossed = Enumerable.Range(0, poses.Count).Select(i => Hits(i, Vector3.Zero)).ToArray();
            var best = crossed.Count(hit => hit);
            before += best;
            tested++;
            var shift = Vector3.Zero;
            if (best > 0)
            {
                var length = set.Max(v => Vector3.Dot(axis, p[v])) - set.Min(v => Vector3.Dot(axis, p[v]));
                foreach (var slide in new[] { 0f, 0.001f, 0.002f, 0.003f, 0.004f })
                foreach (var lateral in new[] { 0f, -0.0007f, 0.0007f })
                {
                    if (slide > length * 0.4f || slide == 0 && lateral == 0) continue;
                    var move = across * lateral - axis * slide;
                    var contact = OutfitSwapDetails.Contact(p, p, set, item, surface, move, outward);
                    if (!float.IsFinite(contact) || Math.Abs(contact) > 0.0025f) continue;
                    move += contact * outward;
                    if (Hits(-1, move)) continue;
                    var score = 0;
                    for (var i = 0; i < poses.Count; i++)
                        if (Hits(i, move))
                        {
                            if (!crossed[i]) { score = int.MaxValue; break; }
                            score++;
                        }
                    if (score > best || score == best && move.LengthSquared() >= shift.LengthSquared()) continue;
                    best = score;
                    shift = move;
                }
            }
            after += best;
            if (shift != Vector3.Zero) foreach (var v in set) changes[v] = shift;
        }
        if (tested == 0) return null;
        foreach (var (v, delta) in changes) p[v] += delta;
        return $"Checked {tested} fingertip details in {poses.Count} poses. " +
            (after < before ? $"Hand intersections fell from {before} to {after}." : $"Found {after} hand intersections.");
    }

    // Test all three segments against the open interior of the opposing triangle.
    internal static bool Crosses(Vector3 a, Vector3 b, Vector3 c, Vector3 x, Vector3 y, Vector3 z)
    {
        var u = b - a;
        var v = c - a;
        bool Hit(Vector3 p, Vector3 q)
        {
            var d = q - p;
            var h = Vector3.Cross(d, v);
            var det = Vector3.Dot(u, h);
            if (Math.Abs(det) < 1e-14f) return false;
            var r = Vector3.Cross(p - a, u);
            float i = Vector3.Dot(p - a, h) / det, j = Vector3.Dot(d, r) / det, t = Vector3.Dot(v, r) / det;
            return i >= 0 && j >= 0 && i + j <= 1 && t > 0 && t < 1;
        }
        return Hit(x, y) || Hit(y, z) || Hit(z, x);
    }

    internal static List<Matrix4x4[]> ReadPoses(OutfitSwapMesh m, ModelViewerAnimationOffer offer, CancellationToken token)
    {
        var set = offer.Set;
        string FileInSet(string name) => name.Length > 0 && name == Path.GetFileName(name)
            ? Path.Combine(set.Directory, name) : throw new InvalidDataException("Invalid animation file name.");
        var rest = JsonSerializer.Deserialize<Dictionary<string, float[]>>(File.ReadAllText(FileInSet(offer.RestPoseFile)));
        if (rest == null || m.BoneNames.Any(n => !rest.TryGetValue(n, out var values) || values is not { Length: 7 } || !values.All(float.IsFinite))) return [];
        var tracks = set.Bones.Select((name, i) => (name, i)).ToDictionary(x => x.name, x => x.i, StringComparer.OrdinalIgnoreCase);
        if (m.BoneNames.Any(n => !tracks.ContainsKey(n))) return [];
        var indices = m.BoneNames.Select(n => tracks[n]).ToArray();
        static Matrix4x4 Local(Quaternion q, Vector3 p) => Matrix4x4.CreateFromQuaternion(Quaternion.Normalize(q)) * Matrix4x4.CreateTranslation(p);
        Matrix4x4[] World(Func<int, Matrix4x4> local)
        {
            var world = new Matrix4x4[m.BoneNames.Length];
            var state = new byte[world.Length];
            Matrix4x4 At(int i)
            {
                if (state[i] == 2) return world[i];
                if (state[i] == 1) throw new InvalidDataException("Invalid skeleton hierarchy.");
                state[i] = 1;
                int parent = m.BoneParents[i];
                world[i] = parent < 0 ? local(i) : local(i) * At(parent);
                state[i] = 2;
                return world[i];
            }
            for (var i = 0; i < world.Length; i++) At(i);
            return world;
        }
        var inverse = World(i =>
        {
            var r = rest[m.BoneNames[i]];
            return Local(new(r[0], r[1], r[2], r[3]), new(r[4], r[5], r[6]));
        });
        for (var i = 0; i < inverse.Length; i++)
        {
            if (m.BoneNames[i].Contains("-finger", StringComparison.Ordinal) &&
                Vector3.Distance(m.BonePositions[i], inverse[i].Translation) > 0.002f) return [];
            if (!float.IsFinite(inverse[i].GetDeterminant()) || !Matrix4x4.Invert(inverse[i], out inverse[i])) return [];
        }
        var poses = new List<Matrix4x4[]>();
        foreach (var clip in set.Animations.Where(c => Clips.Contains(c.Name, StringComparer.OrdinalIgnoreCase)))
        {
            token.ThrowIfCancellationRequested();
            using var reader = new BinaryReader(File.OpenRead(FileInSet(clip.File)));
            var count = reader.ReadInt32();
            if (count < 4 || count > 100000 || count != clip.Frames || reader.ReadInt32() != set.Bones.Count) continue;
            int[] frames = [count / 4, count / 2, 3 * count / 4];
            var keys = new Matrix4x4[3, set.Bones.Count];
            for (var b = 0; b < set.Bones.Count; b++)
            {
                var flags = reader.ReadByte();
                var start = reader.BaseStream.Position;
                var translations = start + ((flags & 1) != 0 ? count : 1) * 8;
                for (var f = 0; f < frames.Length; f++)
                {
                    reader.BaseStream.Position = start + ((flags & 1) != 0 ? frames[f] * 8 : 0);
                    var q = new Quaternion(reader.ReadInt16(), reader.ReadInt16(), reader.ReadInt16(), reader.ReadInt16());
                    reader.BaseStream.Position = translations + ((flags & 2) != 0 ? frames[f] * 12 : 0);
                    var t = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
                    if (q.LengthSquared() == 0 || !float.IsFinite(t.LengthSquared())) throw new InvalidDataException("Invalid animation track.");
                    keys[f,b] = Local(q,t);
                }
                reader.BaseStream.Position = translations + ((flags & 2) != 0 ? count : 1) * 12;
            }
            for (var f = 0; f < frames.Length; f++)
            {
                var pose = World(i => keys[f, indices[i]]);
                for (var i = 0; i < pose.Length; i++) pose[i] = inverse[i] * pose[i];
                poses.Add(pose);
            }
        }
        return poses;
    }
}
