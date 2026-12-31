using System.Buffers.Binary;
using Arkive.Core.Meshes;
using System.Text.Json.Nodes;

namespace Arkive.Core.Physics;

public static partial class OutfitMotionTransfer
{
    // Topology compilation repeats LOD0 in each native slot. Keep its original joint indices and
    // geometry for preflight. Only the preview and compiler append new joints, never the editable file.
    public static byte[] AnatomicalSource(byte[] bytes)
    {
        var glb = Proportions.GlbContainer.Parse(bytes);
        var meshes = glb.Json["meshes"]!.AsArray();
        if (meshes.Count != 1 && glb.Json["asset"]?["extras"]?["arkiveSchema"] == null)
            throw new InvalidDataException("A custom replacement must have one mesh and LOD.");
        // Distinguish an otherwise byte-identical overlay from its unrigged source.
        var asset = glb.Json["asset"]!.AsObject();
        asset["extras"] ??= new JsonObject();
        asset["extras"]!["arkiveMotionRig"] = OutfitHelperRig.AnatomicalRoute;
        foreach (var node in glb.Json["nodes"]!.AsArray())
            if (node?["mesh"] is { } mesh && (int)mesh != 0)
            {
                node.AsObject().Remove("mesh");
                node.AsObject().Remove("skin");
            }
        while (meshes.Count > 1) meshes.RemoveAt(meshes.Count - 1);
        return glb.ToBytes();
    }

    public static bool UsesHelperRig(Mods.ArkiveModFileAsset asset) =>
        OutfitHelperRig.IsRoute(asset.Mesh?.ImportRoute) &&
        OutfitHelperRig.Supports(asset.Target.ObjectName, asset.Target.SourceExportSha256,
            asset.Mesh?.ImportRoute == OutfitHelperRig.AnatomicalRoute);

    public static bool StrongHelpers(Mods.ArkiveModFileAsset asset) =>
        UsesHelperRig(asset) && asset.Mesh?.ImportRoute == OutfitHelperRig.StrongRoute;

    public static bool UsesProbes(Mods.ArkiveModFileAsset asset) =>
        UsesHelperRig(asset) && asset.Mesh?.ImportRoute == OutfitHelperRig.ProbeRoute;

    public static bool ControlledProbes(Mods.ArkiveModFileAsset asset) =>
        UsesHelperRig(asset) && asset.Mesh?.ImportRoute == OutfitHelperRig.ControlledRoute;

    public static bool AnatomicalHelpers(Mods.ArkiveModFileAsset asset) =>
        UsesHelperRig(asset) && asset.Mesh?.ImportRoute == OutfitHelperRig.AnatomicalRoute;

    public static OutfitMotionBinding ControlledPreview() => new(0, "pc_dl_av_237a", OutfitMotionResolver.Hips,
        false, OutfitHelperRig.Controlled.Where((_, i) => i is not (3 or 6)).Select(h =>
            new OutfitSpring(h.Name, h.Travel, h.Stiffness, h.Damping, 256, true, true, true, false, false, false)).ToArray())
    {
        Drivers = [
            new(OutfitHelperRig.ReferenceDriver, 0, OutfitHelperRig.StrokeCm, OutfitHelperRig.PeriodSeconds),
            new(OutfitHelperRig.Controlled[3].Name, 2, OutfitHelperRig.StrokeCm, OutfitHelperRig.PeriodSeconds)
        ]
    };

    public static OutfitMotionBinding? SavedHelpers(Mods.ArkiveModFileAsset mesh, Mods.ArkiveModFileManifest mod)
    {
        if (CustomSwimwear(mesh) && mod.Assets.Any(a => a.Physics?.Fit?.Motion?.AnatomicalHelpers == true))
            return HelperPreview(anatomical: true) with { Part = mesh.Target.ObjectName.EndsWith("_upper_sk", StringComparison.OrdinalIgnoreCase) ? 1 : 0 };
        // The saved mesh viewer pairs an upper with the mod's matching lower (part 1).
        const string upper = "_upper_sk";
        if (mesh.Target.ObjectName.EndsWith(upper, StringComparison.OrdinalIgnoreCase))
        {
            var name = mesh.Target.ObjectName[..^upper.Length] + "_lower_sk";
            var lower = mod.Assets.FirstOrDefault(a => a.Target.ObjectName.Equals(name, StringComparison.OrdinalIgnoreCase) &&
                a.Target.PhysicalPackageName.Equals(mesh.Target.PhysicalPackageName, StringComparison.OrdinalIgnoreCase) &&
                AnatomicalHelpers(a));
            if (lower != null && SavedHelpers(lower, mod) is { } paired) return paired with { Part = 1 };
        }
        if (!UsesHelperRig(mesh)) return null;
        if (AnatomicalHelpers(mesh)) return mod.Assets.FirstOrDefault(a => a.Physics?.Fit?.Motion?.AnatomicalHelpers == true)
            ?.Physics?.Fit.Motion is { } recipe ? HelperPreview(anatomical: true) with
            { SupportsAnatomical = recipe.Independent != null } : null;
        if (ControlledProbes(mesh)) return mod.Assets.Any(a => a.Physics?.Fit?.Motion?.ProbeMode == MotionProbeMode.Controlled)
            ? ControlledPreview() : null;
        if (!UsesProbes(mesh)) return HelperPreview(StrongHelpers(mesh));
        return mod.Assets.Any(a => a.Physics?.Fit?.Motion?.ProbeMode == MotionProbeMode.Active)
            ? HelperPreview(probes: true) : null;
    }

    public static OutfitMotionBinding HelperPreview(bool strong = false, bool probes = false, bool anatomical = false) => new(0, "pc_dl_av_237a", OutfitMotionResolver.Hips,
        false, (anatomical ? OutfitHelperRig.Anatomical : OutfitHelperRig.Profile(strong, probes)).Select(h => new OutfitSpring(h.Name, h.Travel, h.Stiffness, h.Damping,
            256, true, true, true, false, false, false)).ToArray());

    // The editable file intentionally stays on the original skeleton for normal preflight.
    // Apply the same helper field to a private viewer copy, without touching that file.
    public static byte[] PreviewHelpers(byte[] source, bool strong = false, bool probes = false, bool controlled = false,
        bool anatomical = false, bool lower = false)
    {
        var skin = new Skin(source, true);
        var container = skin.Glb;
        var json = container.Json;
        var nodes = json["nodes"]!.AsArray();
        var skeleton = json["skins"]![0]!;
        var joints = skeleton["joints"]!.AsArray();
        int count = joints.Count;
        if ((anatomical ? count is < 100 or > 4090 : count is not (261 or 300)) || container.Bin.Length % 4 != 0 ||
            json["buffers"]!.AsArray().Count != 1 || json["skins"]!.AsArray().Count != 1)
            throw new InvalidDataException("Expected one Wavewear reference rig.");
        var bind = container.Accessor((int)skeleton["inverseBindMatrices"]!);
        var helpers = anatomical ? OutfitHelperRig.ForPiece(lower) : controlled ? OutfitHelperRig.Controlled : OutfitHelperRig.Profile(strong, probes);
        int total = count + helpers.Length;
        var inverse = new byte[total * 64];
        for (int i = 0; i < count; i++)
            container.Bin.AsSpan(bind.Offset + i * bind.Stride, 64).CopyTo(inverse.AsSpan(i * 64));

        var regions = new List<OutfitHelperRig.Region>();
        var rows = skin.Positions.Select((_, i) => skin.Read(i)).ToArray();
        if (anatomical)
        {
            var field = new OutfitHelperRig.AnatomicalField(container, lower);
            for (int i = 0; i < rows.Length; i++)
                if (field.Split(skin.Positions[i], rows[i].ToDictionary(v => v.Bone, v => v.Weight)) is { } split)
                    skin.Write(i, split.Select(k => new Influence(k.Key, k.Value)).ToArray());
            field.Validate();
        }
        foreach (var h in helpers)
        {
            int index = count + regions.Count;
            var region = OutfitHelperRig.MotionRegion(container, h, anatomical ? [] : skin.Positions.Where((_, i) => rows[i].Length == 4), anatomical);
            regions.Add(region);
            if (anatomical) continue;
            if (probes || controlled)
            {
                int marker = OutfitHelperRig.Carrier(skin.Names, index - count);
                for (int i = 0; i < rows.Length; i++)
                    if (rows[i].Length == 1 && rows[i][0].Bone == marker) skin.Write(i, [new(index, 1)]);
                continue;
            }
            int p = region.Parent;
            for (int i = 0; i < rows.Length; i++)
            {
                var row = rows[i];
                if (row.Length == 4) continue;
                int slot = Array.FindIndex(row, x => x.Bone == p);
                if (slot < 0) continue;
                float amount = region.Weight(skin.Positions[i], row[slot].Weight);
                if (amount <= 0) continue;
                row[slot] = new(p, row[slot].Weight - amount);
                rows[i] = [..row, new(index, amount)];
                skin.Write(i, rows[i]);
            }
        }
        for (int j = 0; j < regions.Count; j++)
        {
            var h = helpers[j];
            int index = joints.Count, p = regions[j].Parent;
            var t = regions[j].Local;
            if (OutfitHelperRig.Follower(h))
            {
                p = count + 3;
                t = new(.01f, 0, 0);
            }
            var parent = nodes[(int)joints[p]!]!;
            (parent["children"] ??= new JsonArray()).AsArray().Add(nodes.Count);
            joints.Add(nodes.Count);
            nodes.Add(new JsonObject
            {
                ["name"] = $"{h.Name}__ARKIVE_{index:D4}",
                ["translation"] = new JsonArray(t.X, t.Y, t.Z),
                ["extras"] = new JsonObject { ["nativeBoneName"] = h.Name, ["arkiveBoneIndex"] = index }
            });
            inverse.AsSpan(p * 64, 64).CopyTo(inverse.AsSpan(index * 64));
            for (int k = 0; k < 3; k++)
                BinaryPrimitives.WriteSingleLittleEndian(inverse.AsSpan(index * 64 + 48 + 4 * k),
                    BinaryPrimitives.ReadSingleLittleEndian(inverse.AsSpan(p * 64 + 48 + 4 * k)) - t[k]);
        }
        var views = json["bufferViews"]!.AsArray();
        var accessors = json["accessors"]!.AsArray();
        skeleton["inverseBindMatrices"] = accessors.Count;
        accessors.Add(new JsonObject { ["bufferView"] = views.Count, ["type"] = "MAT4",
            ["componentType"] = 5126, ["count"] = total });
        views.Add(new JsonObject { ["buffer"] = 0, ["byteOffset"] = container.Bin.Length, ["byteLength"] = inverse.Length });
        json["buffers"]![0]!["byteLength"] = container.Bin.Length + inverse.Length;
        return new Proportions.GlbContainer(json, [..container.Bin, ..inverse]).ToBytes();
    }
}
