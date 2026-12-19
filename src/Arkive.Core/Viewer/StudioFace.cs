using System.Buffers.Binary;
using System.Numerics;
using Arkive.Core.Archives;
using Arkive.Core.Assets;
using Arkive.Core.Discovery;
using Arkive.Core.Extraction;
using Arkive.Core.Meshes;
using Arkive.Core.Outfits;
using Arkive.Core.Proportions;

namespace Arkive.Core.Viewer;

internal static class StudioFace
{
    internal static byte[] Apply(byte[] original, ModelViewerRequest request, FaceShape shape,
        AssetCatalog catalog, IChunkProtectionProvider protection, ICollection<string> applied,
        ICollection<string> problems, CancellationToken token)
    {
        using var logical = new LogicalPackageStream(catalog.Summary, protection);
        byte[] Read(AssetCatalogEntry asset)
        {
            token.ThrowIfCancellationRequested();
            if (asset.SerialSize is <= 0 or > 16_777_216) throw new InvalidDataException("Invalid face object size.");
            var bytes = new byte[asset.SerialSize];
            logical.Position = asset.SerialOffset;
            logical.ReadExactly(bytes);
            return bytes;
        }

        var glb = GlbContainer.Parse(original);
        var attributes = glb.Json["meshes"]![0]!["primitives"]![0]!["attributes"]!;
        AccessorView View(string key) => glb.Accessor((int)attributes[key]!);
        var position = View("POSITION");
        var normal = View("NORMAL");
        var tangent = View("TANGENT");
        var joints = View("JOINTS_0");
        var weights = View("WEIGHTS_0");
        var size = position.Count;
        var moves = new Vector3[size];
        var normals = new Vector3[size];
        var used = 0;
        foreach (var set in catalog.Assets.Where(a => a.ClassName.Equals("morphtargetset", StringComparison.OrdinalIgnoreCase)))
        {
            if (!SkeletalMeshDeformationDependencyService.TryReadMorphSetProperties(Read(set), catalog.Names, out var parent, out var targets)
                || parent != request.ExportIndex + 1) continue;
            var ids = targets.ToHashSet();
            foreach (var target in catalog.Assets.Where(a => ids.Contains(a.ExportIndex) &&
                         a.ClassName.Equals("morphtarget", StringComparison.OrdinalIgnoreCase) &&
                         catalog.Exports[a.ExportIndex - 1].OuterIndex == set.ExportIndex))
            {
                if (!shape.Morphs.TryGetValue(target.ObjectName, out var weight)) continue;
                var data = Read(target);
                if (!SkeletalMeshDeformationDependencyService.TryParseMorphTarget(data, catalog.Names, out var lods, out _) ||
                    lods.Count == 0 || !lods[0].SourceIndicesInRange || lods[0].BaseMeshVertexCount != size) continue;
                var at = SkeletalMeshDeformationDependencyService.FindNoneTerminator(data, catalog.Names) + 8;
                Accumulate(data.AsSpan(at, lods[0].DeltaCount * 20), weight, moves, normals);
                used++;
            }
            break;
        }
        if (used != shape.Morphs.Count)
            problems.Add($"Face morphs: {used} of {shape.Morphs.Count} matched this mesh.");

        var animation = catalog.Assets.FirstOrDefault(a => a.ClassName.Equals("animset", StringComparison.OrdinalIgnoreCase)
            && a.ObjectName.Equals(shape.Animation, StringComparison.OrdinalIgnoreCase));
        var tracks = animation is not null && LevelProperties.Read(Read(animation), catalog.Names, out _) is { } props
            ? AnimationSetInfo.Names(props, "trackbonenames", catalog.Names) : [];
        var transforms = Pose(glb, tracks, shape.Offsets);
        if (transforms.Length == 0) problems.Add("Facial controls unavailable for this rig. Showing the base morphs.");

        Vector3 Get(AccessorView view, int i) => new(glb.ReadFloat(view, i, 0), glb.ReadFloat(view, i, 1), glb.ReadFloat(view, i, 2));
        void Set(AccessorView view, int i, Vector3 value)
        {
            if (!float.IsFinite(value.LengthSquared())) throw new InvalidDataException("Invalid face vertex.");
            for (var k = 0; k < 3; k++) glb.WriteFloat(view, i, k, value[k]);
        }
        var min = new Vector3(float.MaxValue);
        var max = new Vector3(float.MinValue);
        for (var i = 0; i < size; i++)
        {
            var point = Get(position, i) + moves[i];
            var n = Get(normal, i) + normals[i];
            var t = Get(tangent, i);
            if (transforms.Length > 0)
            {
                var skin = default(Matrix4x4);
                for (var k = 0; k < 4; k++)
                    skin += transforms[glb.ReadInt(joints, i, k)] * glb.ReadWeight(weights, i, k);
                point = Vector3.Transform(point, skin);
                n = Vector3.TransformNormal(n, skin);
                t = Vector3.TransformNormal(t, skin);
            }
            n = Vector3.Normalize(n);
            Set(position, i, point);
            Set(normal, i, n);
            Set(tangent, i, Vector3.Normalize(t - n * Vector3.Dot(n, t)));
            min = Vector3.Min(min, point);
            max = Vector3.Max(max, point);
        }
        position.Accessor["min"] = new System.Text.Json.Nodes.JsonArray(min.X, min.Y, min.Z);
        position.Accessor["max"] = new System.Text.Json.Nodes.JsonArray(max.X, max.Y, max.Z);
        applied.Add($"Face · {used} {(used == 1 ? "morph" : "morphs")} · {(transforms.Length > 0 ? shape.Controls : 0)} rig controls");
        return glb.ToBytes();
    }

    internal static void Accumulate(ReadOnlySpan<byte> data, float weight, Vector3[] moves, Vector3[] normals)
    {
        static float Float(ReadOnlySpan<byte> value) => BinaryPrimitives.ReadSingleLittleEndian(value);
        static float Packed(byte value) => value / 127.5f - 1;
        if (data.Length % 20 != 0 || moves.Length != normals.Length || weight is not (>= 0 and <= 1))
            throw new InvalidDataException("Invalid morph delta stream.");
        while (data.Length > 0)
        {
            var index = BinaryPrimitives.ReadInt32LittleEndian(data[16..]);
            var delta = new Vector3(Float(data), Float(data[8..]), Float(data[4..]));
            if ((uint)index >= moves.Length || !float.IsFinite(delta.LengthSquared()))
                throw new InvalidDataException("Invalid morph target vertex.");
            moves[index] += delta * (weight * 0.01f);
            normals[index] += new Vector3(Packed(data[12]), Packed(data[14]), Packed(data[13])) * weight;
            data = data[20..];
        }
    }

    private static Matrix4x4[] Pose(GlbContainer glb, string[] tracks, FaceShape.BoneOffset[] offsets)
    {
        if (tracks.Length == 0 || tracks.Length != offsets.Length) return [];
        var lookup = new Dictionary<string, FaceShape.BoneOffset>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < tracks.Length; i++)
            if (tracks[i].Length == 0 || !lookup.TryAdd(tracks[i], offsets[i])) return [];

        var nodes = glb.Json["nodes"]!.AsArray();
        var joints = glb.Json["skins"]![0]!["joints"]!.AsArray();
        var bind = new Matrix4x4[nodes.Count];
        var pose = new Matrix4x4[nodes.Count];
        var parents = Enumerable.Repeat(-1, nodes.Count).ToArray();
        var changed = 0;
        foreach (var id in joints)
        {
            var index = (int)id!;
            var node = nodes[index]!;
            var translation = node["translation"]!;
            var rotation = node["rotation"]!;
            var p = new Vector3((float)translation[0]!, (float)translation[1]!, (float)translation[2]!);
            var q = new Quaternion((float)rotation[0]!, (float)rotation[1]!, (float)rotation[2]!, (float)rotation[3]!);
            bind[index] = Matrix4x4.CreateFromQuaternion(q) * Matrix4x4.CreateTranslation(p);
            pose[index] = bind[index];
            if (lookup.TryGetValue((string)node["extras"]!["nativeBoneName"]!, out var delta))
            {
                changed++;
                pose[index] = Matrix4x4.CreateScale(delta.Scale) * Matrix4x4.CreateFromQuaternion(delta.Rotation * q)
                    * Matrix4x4.CreateTranslation(p + delta.Translation);
            }
            if (node["children"] is { } children)
                foreach (var child in children.AsArray()) parents[(int)child!] = index;
        }
        if (changed == 0) return [];
        var transforms = new Matrix4x4[joints.Count];
        for (var i = 0; i < joints.Count; i++)
        {
            var bone = (int)joints[i]!;
            var from = bind[bone];
            var to = pose[bone];
            var depth = 0;
            while ((bone = parents[bone]) >= 0)
            {
                if (++depth > joints.Count) throw new InvalidDataException("Cycle in face skeleton.");
                from *= bind[bone];
                to *= pose[bone];
            }
            if (!Matrix4x4.Invert(from, out var inverse)) return [];
            transforms[i] = inverse * to;
        }
        return transforms;
    }
}
