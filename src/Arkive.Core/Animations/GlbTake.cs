using System.Buffers.Binary;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Arkive.Core.Proportions;
using static Arkive.Core.Animations.BakedMotionReader;

namespace Arkive.Core.Animations;

/// <summary>Sample a single humanoid action in model space. Does not load meshes, images, or external files.</summary>
internal static class GlbTake
{
    internal static HumanoidTake Read(byte[] bytes, int frames, int repeats, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (frames is < 2 or > 3600 || repeats is < 1 or > 16 || frames - 1 < repeats * 2)
            throw new InvalidDataException("Choose fewer repeats or a longer target animation.");
        if (bytes.Length is < 28 or > 128 * 1024 * 1024 ||
            BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4)) != 2 ||
            BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(8)) != bytes.Length)
            throw new InvalidDataException("Expected a self-contained GLB 2.0 file.");
        try { return Sample(GlbContainer.Parse(bytes), frames, repeats, token); }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or FormatException or
            OverflowException or JsonException or IndexOutOfRangeException)
        {
            throw new InvalidDataException("Invalid GLB motion data.", ex);
        }
    }

    private readonly record struct Transform(Vector3 Position, Quaternion Rotation, float Scale)
    {
        public Transform Child(Transform local) => new(
            Position + Vector3.Transform(local.Position * Scale, Rotation),
            Quaternion.Normalize(Rotation * local.Rotation), Scale * local.Scale);

        public JointPose Pose()
        {
            if (!float.IsFinite(Position.LengthSquared()) || !float.IsFinite(Rotation.LengthSquared()) ||
                !float.IsFinite(Scale) || Scale <= 0)
                throw new InvalidDataException("Invalid GLB joint transform.");
            return new(Position, Rotation);
        }
    }

    private static float Uniform(Vector3 scale)
    {
        if (!float.IsFinite(scale.LengthSquared()) || scale.X <= 0 ||
            MathF.Abs(scale.Y - scale.X) > scale.X * 1e-4f || MathF.Abs(scale.Z - scale.X) > scale.X * 1e-4f)
            throw new InvalidDataException("Apply mirrored or non-uniform skeleton scales before exporting the GLB.");
        return scale.X;
    }

    private static Quaternion Rotation(Vector4 v)
    {
        if (!(Math.Abs(v.LengthSquared() - 1) < .001f)) throw new InvalidDataException("Invalid GLB rotation.");
        return Quaternion.Normalize(new(v.X, v.Y, v.Z, v.W));
    }

    private static Transform Decompose(Matrix4x4 matrix)
    {
        if (matrix.M14 != 0 || matrix.M24 != 0 || matrix.M34 != 0 || !(Math.Abs(matrix.M44 - 1) < 1e-5f) ||
            !Matrix4x4.Decompose(matrix, out var scale, out var rotation, out var position))
            throw new InvalidDataException("Unsupported GLB joint matrix.");
        return new(position, Quaternion.Normalize(rotation), Uniform(scale));
    }

    private static Matrix4x4 Matrix(Func<int, float> v) =>
        new(v(0), v(1), v(2), v(3), v(4), v(5), v(6), v(7),
            v(8), v(9), v(10), v(11), v(12), v(13), v(14), v(15));

    private static Transform Local(JsonNode node)
    {
        static float F(JsonNode a, int k, int n) =>
            a is JsonArray list && list.Count == n && (float?)list[k] is float v && float.IsFinite(v)
                ? v : throw new InvalidDataException("Invalid GLB node transform.");
        static Vector3 XYZ(JsonNode a) => new(F(a, 0, 3), F(a, 1, 3), F(a, 2, 3));
        if (node["matrix"] is { } matrix)
        {
            if (node["rotation"] != null || node["scale"] != null || node["translation"] != null)
                throw new InvalidDataException("A GLB joint cannot specify both a matrix and separate transforms.");
            return Decompose(Matrix(i => F(matrix, i, 16)));
        }
        return new(node["translation"] is { } t ? XYZ(t) : Vector3.Zero,
            node["rotation"] is { } r ? Rotation(new(F(r, 0, 4), F(r, 1, 4), F(r, 2, 4), F(r, 3, 4))) : Quaternion.Identity,
            node["scale"] is { } s ? Uniform(XYZ(s)) : 1);
    }

    private sealed record Curve(int Node, string Path, string Mode, float[] Times, Vector4[] Values)
    {
        public Transform Apply(Transform local, float t)
        {
            var v = At(t);
            var xyz = new Vector3(v.X, v.Y, v.Z);
            return Path switch
            {
                "translation" => local with { Position = xyz },
                "scale" => local with { Scale = Uniform(xyz) },
                _ => local with { Rotation = Rotation(v) }
            };
        }

        private Vector4 At(float t)
        {
            int key = Array.BinarySearch(Times, t);
            int Value(int i) => Mode == "CUBICSPLINE" ? i * 3 + 1 : i;
            if (key >= 0) return Values[Value(key)];
            int hi = ~key;
            if (hi == 0) return Values[Value(0)];
            int lo = hi - 1;
            var a = Values[Value(lo)];
            if (hi == Times.Length || Mode == "STEP") return a;
            var b = Values[Value(hi)];
            float dt = Times[hi] - Times[lo], u = (t - Times[lo]) / dt;
            if (Mode == "LINEAR")
            {
                if (Path != "rotation") return Vector4.Lerp(a, b, u);
                var q = Quaternion.Slerp(Rotation(a), Rotation(b), u);
                return new(q.X, q.Y, q.Z, q.W);
            }
            // glTF stores [incoming derivative, value, outgoing derivative] per cubic key.
            float s = 1 - u;
            var v = a * (s * s * (1 + 2 * u)) + b * (u * u * (1 + 2 * s)) +
                (Values[Value(lo) + 1] * s - Values[Value(hi) - 1] * u) * (dt * s * u);
            return Path == "rotation" ? Vector4.Normalize(v) : v;
        }
    }

    private static List<Curve> Curves(GlbContainer glb, JsonArray nodes, int size, CancellationToken token)
    {
        if (glb.Json["animations"] is not JsonArray { Count: 1 } animations ||
            animations[0]?["channels"] is not JsonArray { Count: > 0 and <= 3072 } channels ||
            animations[0]?["samplers"] is not JsonArray samplers)
            throw new InvalidDataException("Export one GLB animation with skeletal motion.");
        var curves = new List<Curve>();
        var seen = new HashSet<(int, string)>();
        int remaining = 1_500_000;
        foreach (var channel in channels)
        {
            token.ThrowIfCancellationRequested();
            var target = channel?["target"];
            string? path = (string?)target?["path"];
            if (path == "weights") continue;
            int node = Index(target?["node"], nodes.Count);
            if (path is not ("translation" or "rotation" or "scale") || !seen.Add((node, path)) ||
                nodes[node]?["matrix"] != null)
                throw new InvalidDataException("Unsupported or duplicate GLB animation channel.");
            var sampler = samplers[Index(channel?["sampler"], samplers.Count)];
            string mode = (string?)sampler?["interpolation"] ?? "LINEAR";
            if (mode is not ("LINEAR" or "STEP" or "CUBICSPLINE"))
                throw new InvalidDataException("Unsupported GLB interpolation.");
            var input = FloatView(glb, sampler?["input"], 1, size);
            int n = path == "rotation" ? 4 : 3;
            int stride = mode == "CUBICSPLINE" ? 3 : 1;
            if (stride == 3 && input.Count < 2)
                throw new InvalidDataException("Cubic GLB curves need at least two keys.");
            var output = FloatView(glb, sampler?["output"], n, size, input.Count * stride);
            if ((remaining -= output.Count) < 0) throw new InvalidDataException("Too many GLB keyframes.");
            var times = new float[input.Count];
            var values = new Vector4[output.Count];
            for (int i = 0; i < times.Length; i++)
            {
                float time = glb.ReadFloat(input, i, 0);
                if (!float.IsFinite(time) || time < 0 || i > 0 && time <= times[i - 1])
                    throw new InvalidDataException("GLB key times must be finite, non-negative and increasing.");
                times[i] = time;
            }
            for (int i = 0; i < values.Length; i++)
            {
                float V(int k) => glb.ReadFloat(output, i, k);
                Vector4 v = new(V(0), V(1), V(2), n == 4 ? V(3) : 0);
                if (!float.IsFinite(v.LengthSquared())) throw new InvalidDataException("Invalid GLB key.");
                if (stride == 1 || i % 3 == 1)
                {
                    if (path == "rotation") Rotation(v);
                    if (path == "scale") Uniform(new(v.X, v.Y, v.Z));
                }
                values[i] = v;
            }
            curves.Add(new(node, path, mode, times, values));
        }
        if (curves.Count == 0) throw new InvalidDataException("No GLB joint motion found.");
        return curves;
    }

    private static HumanoidTake Sample(GlbContainer glb, int frames, int repeats, CancellationToken token)
    {
        var doc = glb.Json;
        if ((string?)doc["asset"]?["version"] != "2.0" || doc["buffers"] is not JsonArray { Count: 1 } buffers ||
            buffers[0]?["uri"] != null || (int?)buffers[0]?["byteLength"] is not int size || size <= 0 ||
            glb.Bin.Length - size is < 0 or > 3 || doc["extensionsRequired"]?.AsArray().Count > 0)
            throw new InvalidDataException("Use a self-contained GLB 2.0 file without required extensions.");
        if (doc["nodes"] is not JsonArray { Count: > 0 and <= 1024 } nodes || nodes.Count * frames > 1_500_000)
            throw new InvalidDataException("Missing or oversized GLB skeleton. Export only the animated character.");
        int count = nodes.Count;
        var parents = Enumerable.Repeat(-1, count).ToArray();
        var children = new int[count][];
        var rest = new Transform[count];
        for (int i = 0; i < count; i++)
        {
            var node = nodes[i]?.AsObject() ?? throw new InvalidDataException("Missing GLB node.");
            rest[i] = Local(node);
            children[i] = node["children"]?.AsArray().Select(c => Index(c, count)).ToArray() ?? [];
            foreach (int j in children[i])
            {
                if (parents[j] != -1) throw new InvalidDataException("A GLB joint has multiple parents.");
                parents[j] = i;
            }
        }

        var order = Enumerable.Range(0, count).Where(i => parents[i] < 0).ToList();
        for (int j = 0; j < order.Count; j++) order.AddRange(children[order[j]]);
        if (order.Count != count) throw new InvalidDataException("Cycle in GLB skeleton.");

        var world = new Transform[count];
        JointPose[] Evaluate(Transform[] locals)
        {
            var result = new JointPose[count];
            foreach (int i in order)
            {
                world[i] = parents[i] < 0 ? locals[i] : world[parents[i]].Child(locals[i]);
                result[i] = world[i].Pose();
            }
            return result;
        }

        var bind = Evaluate(rest);
        var skinned = new HashSet<int>();
        if (doc["skins"] is { } skins)
        {
            foreach (var skin in skins.AsArray())
            {
                if (skin?["joints"] is not JsonArray joints || joints.Count < 1 || joints.Count > count)
                    throw new InvalidDataException("Invalid GLB skin.");
                AccessorView? matrices;
                try { matrices = skin["inverseBindMatrices"] is { } id ? FloatView(glb, id, 16, size) : null; }
                catch (InvalidDataException ex)
                {
                    throw new InvalidDataException("Invalid GLB bind matrices. Re-export the skeleton with a valid rest pose.", ex);
                }
                if (matrices?.Count < joints.Count) throw new InvalidDataException("Missing GLB bind matrices.");
                for (int k = 0; k < joints.Count; k++)
                {
                    int i = Index(joints[k], count);
                    if (!skinned.Add(i)) throw new InvalidDataException("Export a single GLB skin without duplicate joints.");
                    if (matrices == null) continue;
                    var inverse = Matrix(c => glb.ReadFloat(matrices, k, c));
                    // Matrix4x4.Invert may round a rigid transform's homogeneous 1 by a few ulps.
                    if (inverse.M14 != 0 || inverse.M24 != 0 || inverse.M34 != 0 || !(Math.Abs(inverse.M44 - 1) < 1e-5f) ||
                        !Matrix4x4.Invert(inverse, out var matrix))
                        throw new InvalidDataException("Invalid inverse bind matrix.");
                    bind[i] = Decompose(matrix).Pose();
                }
            }
        }

        // Keep helper nodes in the transform chain, without matching unskinned mesh names to body parts.
        var bones = Enumerable.Range(0, count).Select(i => new SourceJoint(
            skinned.Count == 0 || skinned.Contains(i) ? (string?)nodes[i]!["name"] ?? "" : "",
            i, parents[i], bind[i])).ToArray();
        var curves = Curves(glb, nodes, size, token);
        // glTF starts at t=0, including any hold before the earliest sampler key.
        double seconds = curves.Max(c => c.Times[^1]);
        if (seconds is <= 0 or > 600) throw new InvalidDataException("Expected a GLB animation up to ten minutes long.");
        var samples = new JointPose[frames][];
        var locals = new Transform[count];
        for (int f = 0; f < frames; f++)
        {
            token.ThrowIfCancellationRequested();
            int phase = repeats == 1 ? f : f * repeats % (frames - 1);
            float time = (float)(seconds * phase / (frames - 1));
            rest.CopyTo(locals, 0);
            foreach (var curve in curves)
                locals[curve.Node] = curve.Apply(locals[curve.Node], time);
            samples[f] = Evaluate(locals);
        }
        return new(bones, samples, seconds);
    }
}
