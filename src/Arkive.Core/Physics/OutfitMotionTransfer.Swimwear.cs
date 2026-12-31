using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Nodes;
using Arkive.Core.Archives;
using Arkive.Core.Assets;
using Arkive.Core.Meshes;
using Arkive.Core.Proportions;

namespace Arkive.Core.Physics;

public static partial class OutfitMotionTransfer
{
    public static bool UsesSwimwearRig(Mods.ArkiveModFileAsset asset) =>
        SwimwearRig.IsRoute(asset.Mesh?.ImportRoute) &&
        SwimwearRig.Supports(asset.Target.ObjectName, asset.Target.SourceExportSha256);

    public static bool CustomSwimwear(Mods.ArkiveModFileAsset asset) => asset.Mesh?.ImportRoute == SwimwearRig.CustomRoute;

    public static string SwimwearDonor => SwimwearRig.Donor;

    // Project the same local donor, skin weights and quantisation as the package compiler
    // onto a private preview copy. Don't change the editable GLB or renumber stock bones.
    public static byte[] PreviewSwimwear(byte[] source, string mesh, string donorPath, IChunkProtectionProvider provider, bool custom = false)
    {
        var skin = new Skin(source, true);
        if (skin.Names.Length != 242) throw new InvalidDataException("Unexpected Swimwear reference rig.");
        var container = skin.Glb;
        var json = container.Json;
        var nodes = json["nodes"]!.AsArray();
        var skeleton = json["skins"]![0]!;
        var joints = skeleton["joints"]!.AsArray();
        var uv = container.Accessor((int)json["meshes"]![0]!["primitives"]![0]!["attributes"]!["TEXCOORD_0"]!);
        if (uv is not { ComponentType: 5126, Components: 2 } || uv.Count != skin.Positions.Length)
            throw new InvalidDataException("Expected original skin UVs.");
        var (data, layout) = SwimwearRig.ReadDonor(mesh, new AssetCatalogReader(protectionProvider: provider).Read(donorPath), provider);
        var names = SwimwearRig.Names(mesh);
        var vertices = new Dictionary<uint, SkeletalMeshGlbVertex>();
        for (int i = 0; i < uv.Count; i++)
        {
            var row = skin.Read(i);
            vertices[(uint)i] = new(skin.Positions[i], null, null,
                [new(container.ReadFloat(uv, i, 0), container.ReadFloat(uv, i, 1))],
                row.ToDictionary(v => v.Bone, v => v.Weight), null, row.Length, 1);
        }
        var helpers = SwimwearRig.Helpers(mesh, custom);
        if (custom) SwimwearRig.TransferSpatial(mesh, data, layout, vertices, skin.Names);
        else SwimwearRig.Transfer(mesh, data, layout, vertices);
        foreach (var (id, v) in vertices)
            skin.Write((int)id, SkeletalMeshTopologyCompilerService.QuantizeWeights(v.SkinWeights)
                .Select(q => new Influence(q.Bone, q.Weight / 255f)).ToArray());

        var (rig, matrices, _) = ArkiveSkeletalMeshGlbWriter.BuildSkeleton(layout.Bones, 0);
        var bind = container.Accessor((int)skeleton["inverseBindMatrices"]!);
        var inverse = new byte[(joints.Count + names.Length + helpers.Length) * 64];
        var indices = skin.Names.ToList();
        for (int i = 0; i < joints.Count; i++)
            container.Bin.AsSpan(bind.Offset + i * bind.Stride, 64).CopyTo(inverse.AsSpan(i * 64));
        foreach (var name in names)
        {
            int index = joints.Count;
            var joint = layout.Bones.Single(b => b.Name == name);
            int p = indices.IndexOf(layout.Bones[joint.ParentIndex].Name);
            if (p < 0) throw new InvalidDataException("Missing motion parent.");
            var parent = nodes[(int)joints[p]!]!;
            (parent["children"] ??= new JsonArray()).AsArray().Add(nodes.Count);
            var node = JsonSerializer.SerializeToNode(rig[joint.BoneIndex])!;
            node["children"] = null;
            node["name"] = $"{name}__ARKIVE_{index:D4}";
            node["extras"]!["arkiveBoneIndex"] = index;
            indices.Add(name);
            joints.Add(nodes.Count);
            nodes.Add(node);
            matrices.AsSpan(joint.BoneIndex * 64, 64).CopyTo(inverse.AsSpan(index * 64));
        }
        foreach (var (h, t) in helpers)
        {
            int index = joints.Count, p = indices.IndexOf(h.Parent);
            var parent = nodes[(int)joints[p]!]!;
            (parent["children"] ??= new JsonArray()).AsArray().Add(nodes.Count);
            joints.Add(nodes.Count);
            nodes.Add(new JsonObject { ["name"] = $"{h.Name}__ARKIVE_{index:D4}",
                ["translation"] = new JsonArray(t.X, t.Y, t.Z),
                ["extras"] = new JsonObject { ["nativeBoneName"] = h.Name, ["arkiveBoneIndex"] = index } });
            inverse.AsSpan(p*64, 64).CopyTo(inverse.AsSpan(index*64));
            for (int k = 0; k < 3; k++)
                BinaryPrimitives.WriteSingleLittleEndian(inverse.AsSpan(index*64+48+4*k),
                    BinaryPrimitives.ReadSingleLittleEndian(inverse.AsSpan(p*64+48+4*k))-t[k]);
        }
        var views = json["bufferViews"]!.AsArray();
        var accessors = json["accessors"]!.AsArray();
        skeleton["inverseBindMatrices"] = accessors.Count;
        accessors.Add(new JsonObject { ["bufferView"] = views.Count, ["type"] = "MAT4",
            ["componentType"] = 5126, ["count"] = joints.Count });
        views.Add(new JsonObject { ["buffer"] = 0, ["byteOffset"] = container.Bin.Length, ["byteLength"] = inverse.Length });
        json["buffers"]![0]!["byteLength"] = container.Bin.Length + inverse.Length;
        return new GlbContainer(json, [.. container.Bin, .. inverse]).ToBytes();
    }
}
