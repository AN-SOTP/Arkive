using System.Buffers.Binary;
using System.Numerics;
using System.Text.Json.Nodes;
using Arkive.Core.Extraction;
using Arkive.Core.Proportions;

namespace Arkive.Core.Animations;

/// <summary>
/// A full, baked local-space motion in ActorX coordinates. The track order comes from the
/// reference skeleton, never the order of nodes in the artist's file. No game encoding here.
/// </summary>
public sealed record BakedMotion(int Frames, float Hz, IReadOnlyList<MotionTrack> Tracks);
public sealed record MotionTrack(string Bone, Quaternion[] Rotations, Vector3[] Positions);

public static class BakedMotionReader
{
    public static BakedMotion Read(byte[] glb, AnimationSkeleton skeleton, AnimationTranslationRule rule, int frames, float hz)
    {
        if (frames < 2 || !float.IsFinite(hz) || hz <= 0 || (long)frames * skeleton.Bones.Count > 4_000_000)
            throw new InvalidDataException("Invalid or excessively large target schedule.");
        if (glb.Length < 28 || glb.Length > 128 * 1024 * 1024 ||
            BinaryPrimitives.ReadUInt32LittleEndian(glb.AsSpan(4)) != 2 ||
            BinaryPrimitives.ReadUInt32LittleEndian(glb.AsSpan(8)) != glb.Length)
            throw new InvalidDataException("Expected a self-contained GLB 2.0 file.");
        try
        {
            return ReadClip(GlbContainer.Parse(glb), skeleton, rule, frames, hz);
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or FormatException or
                                  System.Text.Json.JsonException or OverflowException or IndexOutOfRangeException)
        {
            throw new InvalidDataException("Invalid motion document or accessor.", e);
        }
    }

    private static BakedMotion ReadClip(GlbContainer glb, AnimationSkeleton skeleton, AnimationTranslationRule rule, int frames, float hz)
    {
        var json = glb.Json;
        if (json["asset"]?["version"]?.GetValue<string>() != "2.0" ||
            json["buffers"] is not JsonArray { Count: 1 } buffers || buffers[0]?["uri"] != null ||
            (int?)buffers[0]?["byteLength"] is not int size || size <= 0 || size > glb.Bin.Length ||
            json["animations"] is not JsonArray { Count: 1 } animations ||
            animations[0]?["channels"] is not JsonArray { Count: > 0 } channels ||
            animations[0]?["samplers"] is not JsonArray samplers ||
            json["nodes"] is not JsonArray nodes || nodes.Count != skeleton.Bones.Count ||
            json["extensionsRequired"] is JsonArray { Count: > 0 })
            throw new InvalidDataException("Provide one baked clip on the unmodified skeleton, with an embedded buffer.");

        var map = CheckSkeleton(nodes, skeleton);
        var tracks = skeleton.Bones.Select(b => new MotionTrack(b.Name,
            Enumerable.Repeat(b.Rotation, frames).ToArray(), Enumerable.Repeat(b.Position, frames).ToArray())).ToArray();
        var seen = new HashSet<(int Bone, string Path)>();
        foreach (var channel in channels)
        {
            int node = Index(channel?["target"]?["node"], map.Length);
            int bone = map[node];
            var track = tracks[bone];
            string? path = (string?)channel?["target"]?["path"];
            if (path is not ("translation" or "rotation") || !seen.Add((bone, path)))
                throw new InvalidDataException("Only one rotation and one translation curve per bone are supported.");
            var sampler = samplers[Index(channel?["sampler"], samplers.Count)];
            if ((string?)sampler?["interpolation"] is not (null or "LINEAR"))
                throw new InvalidDataException("Bake curves to linear samples first.");
            var time = Accessor(sampler?["input"], 1);
            var data = Accessor(sampler?["output"], path == "rotation" ? 4 : 3);
            float previous = -1;
            for (int i = 0; i < frames; i++)
            {
                float t = glb.ReadFloat(time, i, 0);
                if (!float.IsFinite(t) || t < 0 || t <= previous || Math.Abs(t - i / hz) > .0001f)
                    throw new InvalidDataException("The animation must use the target's exact frame times.");
                previous = t;
                float V(int component) => glb.ReadFloat(data, i, component);
                if (path == "rotation")
                {
                    // Inverse of AnimationGltfWriter.Rotation, including its root convention.
                    var q = bone == 0 ? new Quaternion(V(0), -V(2), V(1), V(3)) :
                        new Quaternion(-V(0), V(2), -V(1), V(3));
                    q = Unit(q);
                    if (i > 0 && Quaternion.Dot(q, track.Rotations[i - 1]) < 0) q = -q;
                    track.Rotations[i] = q;
                }
                else
                {
                    var pos = new Vector3(V(0), -V(2), V(1)) * 100;
                    if (!float.IsFinite(pos.LengthSquared()) || (!rule.Animates(track.Bone, bone == 0) &&
                        Vector3.Distance(pos, skeleton.Bones[bone].Position) > .001f))
                        throw new InvalidDataException($"Invalid or locked translation on {track.Bone}.");
                    track.Positions[i] = pos;
                }
            }
        }
        return new(frames, hz, tracks);

        AccessorView Accessor(JsonNode? id, int components) => FloatView(glb, id, components, size, frames);
    }

    internal static AccessorView FloatView(GlbContainer glb, JsonNode? id, int components, int size, int? expected = null)
    {
        var json = glb.Json;
        if (json["accessors"] is not JsonArray accessors || json["bufferViews"] is not JsonArray views)
            throw new InvalidDataException("Missing animation buffers.");
        int index = Index(id, accessors.Count);
        var accessor = accessors[index];
        var view = views[Index(accessor?["bufferView"], views.Count)];
        int start = (int?)view?["byteOffset"] ?? 0, length = (int?)view?["byteLength"] ?? -1;
        int offset = (int?)accessor?["byteOffset"] ?? 0;
        int stride = (int?)view?["byteStride"] ?? components * 4;
        if ((int?)view?["buffer"] != 0 || accessor?["sparse"] != null || (bool?)accessor?["normalized"] == true ||
            (int?)accessor?["componentType"] != 5126 || (int?)accessor?["count"] is not int count || count <= 0 || expected.HasValue && count != expected.Value ||
            (string?)accessor?["type"] != (components switch { 1 => "SCALAR", 16 => "MAT4", _ => $"VEC{components}" }) ||
            start < 0 || offset < 0 || length < 0 || (long)start + length > size ||
            stride < components * 4 || stride > 252 || ((start | offset | stride) % 4) != 0 ||
            offset + (long)(count - 1) * stride + components * 4 > length)
            throw new InvalidDataException("Expected a complete float curve inside its declared buffer view.");
        return glb.Accessor(index);
    }

    internal static int Index(JsonNode? value, int count) =>
        (int?)value is int index && (uint)index < count ? index : throw new InvalidDataException("Invalid motion index.");

    private static Quaternion Unit(Quaternion q) =>
        float.IsFinite(q.LengthSquared()) && Math.Abs(q.LengthSquared() - 1) < .001f
            ? Quaternion.Normalize(q) : throw new InvalidDataException("Non-unit or invalid rotation.");

    private static int[] CheckSkeleton(JsonArray nodes, AnimationSkeleton skeleton)
    {
        var map = new int[nodes.Count];
        var parents = Enumerable.Repeat(-1, nodes.Count).ToArray();
        var seen = new HashSet<int>();
        for (int i = 0; i < nodes.Count; i++)
        {
            var node = nodes[i];
            int index = skeleton.IndexOf((string?)node?["name"] ?? "");
            if (index < 0 || !seen.Add(index) || node?["matrix"] != null)
                throw new InvalidDataException("Unknown, duplicate or matrix-based bone.");
            map[i] = index;
            var bone = skeleton.Bones[index];
            var pos = Vector3.Zero;
            var rot = Quaternion.Identity;
            if (node?["translation"] is { } p) pos = new Vector3(F(p, 0, 3), F(p, 1, 3), F(p, 2, 3));
            if (node?["rotation"] is { } r) rot = Unit(new Quaternion(F(r, 0, 4), F(r, 1, 4), F(r, 2, 4), F(r, 3, 4)));
            if (node?["scale"] is { } s && (F(s, 0, 3) != 1 || F(s, 1, 3) != 1 || F(s, 2, 3) != 1) ||
                Vector3.Distance(pos, AnimationGltfWriter.Position(bone.Position)) > .00001f ||
                Math.Abs(Quaternion.Dot(rot, AnimationGltfWriter.Rotation(bone.Rotation, index == 0))) < .999999f)
                throw new InvalidDataException($"Reference pose changed on {bone.Name}.");
            if (node?["children"] is not { } children) continue;
            foreach (var child in children.AsArray())
            {
                int id = Index(child, nodes.Count);
                if (parents[id] != -1) throw new InvalidDataException("A bone has multiple parents.");
                parents[id] = i;
            }
        }
        for (int i = 0; i < map.Length; i++)
            if (skeleton.Bones[map[i]].ParentIndex != (parents[i] < 0 ? -1 : map[parents[i]]))
                throw new InvalidDataException("The rig hierarchy changed.");
        return map;

        static float F(JsonNode item, int i, int count) =>
            item is JsonArray array && array.Count == count && (float?)array[i] is float value && float.IsFinite(value)
                ? value : throw new InvalidDataException("Invalid local transform.");
    }
}
