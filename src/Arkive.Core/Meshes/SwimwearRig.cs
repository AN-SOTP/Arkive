using System.Buffers.Binary;
using System.Numerics;
using Arkive.Core.Archives;
using Arkive.Core.Assets;
using Arkive.Core.Inspection;
using Arkive.Core.Outfits;
using Arkive.Core.Particles;

namespace Arkive.Core.Meshes;

// Opt-in, pinned pilot. Only the local game's Naturewear exports provide pose and motion data.
// A mod supplies neither skeleton bytes nor controller definitions.
internal static partial class SwimwearRig
{
    internal const string Route = "SwimwearNaturewearV1";
    internal const string CustomRoute = "SwimwearBodyV1";
    internal static bool IsRoute(string? route) => route is Route or CustomRoute;
    internal const string Donor = "pc_wr_f_av_237b";
    private const string Upper = "pc_wr_f_av_142a_upper_sk";
    private const string Lower = "pc_wr_f_av_142a_lower_sk";
    private static readonly string[] Chest = ["b_bust", .. new[] { "l", "r" }
        .SelectMany(side => Enumerable.Range(0, 5).Select(i => $"b_{side}_bust_0{i}"))];
    private static readonly string[] Hips = ["b_hipmorphing_r_00", "b_hipmorphing_r_01", "b_hipmorphing_l_00", "b_hipmorphing_l_01"];

    internal static string[] Names(string mesh) => mesh switch
    {
        Upper => Chest, Lower => Hips, _ => throw new InvalidDataException("Unexpected donor target.")
    };
    internal static bool Supports(string mesh, string hash) => (mesh, hash) is
        (Upper, "3E295D76B82CCE8B96A6F51F95209A425CC050519C354876D79BFF75E096618A") or
        (Lower, "0A3B7176ADF3AE41A9F571B33768620A1DEA32B8D27E792425A49F82C099129D");

    internal static bool ValidLink(OutfitLookEdit edit, string? mesh = null)
    {
        if (!edit.Controller || edit.OriginalMaterial != "" || edit.DyeMaterial != "" || edit.OriginalDyeMaterial != "") return false;
        foreach (var part in new[] { "Upper", "Lower" })
        {
            var name = "PC_WR_F_AV_142A_" + part;
            if (mesh != null && !mesh.Equals(name + "_SK", StringComparison.OrdinalIgnoreCase)) continue;
            if (edit.Entry == $"{OutfitLooks.Folder}EFDLItem_{name}.{name}.loa" &&
                edit.Material == $"EFData_SkelControlGroup'PC_WR_F_AV_237B.Mesh.PC_WR_F_AV_237B_{part}_SkelControl'") return true;
        }
        return false;
    }

    internal static (byte[] Data, SkeletalMeshNativeLayoutEvidence Layout) ReadDonor(
        string mesh, AssetCatalog donor, IChunkProtectionProvider provider)
    {
        var upper = mesh == Upper;
        var part = upper ? "upper" : "lower";
        var export = donor.Assets.Single(a => a.ClassName == "skeletalmesh" && a.ObjectName == $"{Donor}_{part}_sk");
        using var stream = new LogicalPackageStream(donor.Summary, provider);
        var data = ParticleEffects.Read(stream, export);
        var expected = upper ? "F787595C899FFDFD1A852C021FA33D34C2443103C4913D111541889917CB51B8" : "F85F1C34326612BFAC7EDAC5D0ED1AF7A17978C72E92273B51D24761AB73FAC3";
        var fields = ParticlePropertyStream.ReadLeading(data, donor.Names, 4, out int native);
        bool colors = fields?.Any(p => p.Name == "bhasvertexcolors" && data[p.ValueOffset] != 0) == true;
        if (SkeletalMeshSemanticDecoder.Sha(data) != expected ||
            !donor.Assets.Any(a => a.ClassName == "efdata_skelcontrolgroup" && a.ObjectName == $"{Donor}_{part}_skelcontrol") ||
            !new SkeletalMeshNativeLayoutParser().TryParse(data, export.SerialOffset, native, donor.Names, colors, out var source, out _) ||
            source is not { AllRangesInBounds: true, Lods.Count: > 0, BoneCount: 259 })
            throw new InvalidDataException("This version of Naturewear hasn't been verified as a motion donor.");
        return (data, source);
    }

    internal static (SkeletalMeshNativeLayoutEvidence Layout, SkeletalMeshGlbLod Candidate, byte[] Prefix, byte[] Tail)
        Add(AssetCatalog catalog, SkeletalMeshNativeLayoutEvidence original, SkeletalMeshGlbLod candidate,
            byte[] prefix, int growth, byte[] tail, string mesh, AssetCatalog donor, IChunkProtectionProvider provider, bool custom)
    {
        var (data, source) = ReadDonor(mesh, donor, provider);
        var names = Names(mesh);
        var helpers = Helpers(mesh, custom);
        int count = original.BoneCount, total = count + names.Length + helpers.Length;
        int start = checked((int)original.Bones[0].RelativeOffset + growth), end = start + count * 52;
        if (count != 242 || total > 255 || original.Lods.Any(l => l.RequiredBoneElementSize != 1) ||
            Read(prefix, start - 4) != count || Read(prefix, end) != original.SkeletalDepth || Read(tail, 0) != count)
            throw new InvalidDataException("Unexpected Swimwear skeleton layout.");
        var bones = original.Bones.ToList();
        for (int i = 0; i < count; ++i)
            if (Read(tail, 12 + i * 12) != i ||
                !prefix.AsSpan(start + 52 * i, 8).SequenceEqual(tail.AsSpan(4 + 12 * i, 8)))
                throw new InvalidDataException("Unexpected Swimwear bone map.");

        byte[] header = [.. prefix.AsSpan(0, end), .. new byte[(total - count) * 52], .. prefix.AsSpan(end)];
        int mapEnd = 4 + 12 * count;
        byte[] map = [.. tail.AsSpan(0, mapEnd), .. new byte[(total - count) * 12], .. tail.AsSpan(mapEnd)];
        Put(header, start - 4, total);
        Put(map, 0, total);
        foreach (string name in names)
        {
            var bone = source.Bones.Single(b => b.Name == name);
            var parent = bones.Single(b => b.Name == source.Bones[bone.ParentIndex].Name);
            int index = bones.Count, p = parent.BoneIndex, at = start + index * 52;
            if (p < count)
            {
                if (parent.ChildCount != bones.Count(b => b.ParentIndex == p))
                    throw new InvalidDataException("Unexpected donor attachment.");
                bones[p] = parent with { ChildCount = parent.ChildCount + 1 };
                Put(header, start + 52 * p + 40, parent.ChildCount + 1);
            }
            data.AsSpan((int)bone.RelativeOffset, 52).CopyTo(header.AsSpan(at));
            Put(header, at, catalog.Names.Single(n => n.Value == name).Index);
            Put(header, at + 44, p);
            header.AsSpan(at, 8).CopyTo(map.AsSpan(4 + index * 12));
            Put(map, 12 + index * 12, index);
            bones.Add(bone with { BoneIndex = index, ParentIndex = p, RelativeOffset = at });
        }
        foreach (var (helper, local) in helpers)
        {
            var parent = bones.Single(b => b.Name == helper.Parent);
            int p = parent.BoneIndex, index = bones.Count, at = start + index * 52;
            if (p >= count || parent.ChildCount != bones.Count(child => child.ParentIndex == p))
                throw new InvalidDataException("Unexpected motion parent.");
            bones[p] = parent with { ChildCount = parent.ChildCount + 1 };
            Put(header, start + p * 52 + 40, parent.ChildCount + 1);
            var name = helper.Reference(catalog);
            Put(header, at, name.Index);
            Put(header, at + 4, name.Number);
            Put(header, at + 24, BitConverter.SingleToInt32Bits(1f));
            var offset = local * 100;
            Put(header, at + 28, BitConverter.SingleToInt32Bits(offset.X));
            Put(header, at + 32, BitConverter.SingleToInt32Bits(offset.Z));
            Put(header, at + 36, BitConverter.SingleToInt32Bits(offset.Y));
            Put(header, at + 44, p);
            Put(header, at + 48, Read(header, start + 52 * p + 48));
            header.AsSpan(at, 8).CopyTo(map.AsSpan(4 + index * 12));
            Put(map, 12 + index * 12, index);
            bones.Add(new(index, helper.Name, p, 0, 0, 0, 0, 1, offset.X, offset.Z, offset.Y, at, ""));
        }
        if (bones.Skip(count).Any(b => b.ChildCount != bones.Count(child => child.ParentIndex == b.BoneIndex)))
            throw new InvalidDataException("Incomplete donor chain.");
        var extra = Enumerable.Range(count, total - count).Select(i => (short)i).ToArray();
        var lods = original.Lods.Select(l => l with
        {
            ActiveBones = [.. l.ActiveBones, .. extra], RequiredBones = [.. l.RequiredBones, .. extra]
        }).ToArray();
        var vertices = candidate.Vertices.ToDictionary();
        if (custom) TransferSpatial(mesh, data, source, vertices, original.Bones.Select(b => b.Name).ToArray());
        else Transfer(mesh, data, source, vertices);
        return (original with { Bones = bones, BoneCount = total, Lods = lods }, candidate with { Vertices = vertices }, header, map);
    }

    internal static void Transfer(string mesh, byte[] data, SkeletalMeshNativeLayoutEvidence source,
        Dictionary<uint, SkeletalMeshGlbVertex> vertices)
    {
        var upper = mesh == Upper;
        var samples = SkeletalMeshSemanticDecoder.DecodeLod(data, source, source.Lods[0]);
        var indices = Names(mesh).Select((n, i) => (n, i)).ToDictionary(
            b => source.Bones.Single(s => s.Name == b.n).BoneIndex, b => 242 + b.i);
        // UVs, unlike distance in world space, survive a large silhouette change.
        // Separate mirrored UV islands by side. Pick only body samples, never cloth.
        var section = source.Lods[0].Sections.Single(s => s.MaterialIndex == 1);
        var pool = samples.Indices.Skip(section.FirstIndex).Take(section.TriangleCount * 3).Distinct().ToArray();
        var sides = new int[2];
        foreach (var (id, v) in vertices)
        {
            var pos = v.Position;
            if (upper ? pos.Y is < .88f or > 1.075f || Math.Abs(pos.Z) > .16f || pos.X < -.05f
                      : pos.Y is < .59f or > .805f || pos.X > -.045f) continue;
            // The donor leaves out skin covered by its garment. Blend across a
            // small missing patch rather than pinning those vertices to the spine.
            float distance = .026f * .026f;
            foreach (int i in pool)
            {
                if (samples.Positions[i].Z * pos.Z < 0) continue;
                float d = Vector2.DistanceSquared(samples.TextureCoordinates[0][i], v.TextureCoordinates[0]);
                distance = Math.Min(distance, d);
            }
            if (distance >= .026f * .026f) continue;
            var weights = new Dictionary<int, float>();
            float sum = 0;
            foreach (int i in pool)
            {
                if (samples.Positions[i].Z * pos.Z < 0) continue;
                float d = Vector2.DistanceSquared(samples.TextureCoordinates[0][i], v.TextureCoordinates[0]);
                float k = 1 - (d - distance) / (.017f * .017f);
                if (k <= 0) continue;
                sum += k * k;
                for (int t = 0; t < 4; t++)
                {
                    int j = samples.Joints[i * 4 + t];
                    float w = samples.Weights[i][t];
                    if (w > 0 && indices.TryGetValue(j, out int mapped))
                        weights[mapped] = weights.GetValueOrDefault(mapped) + w * k * k;
                }
            }
            float taper = Math.Clamp(Math.Abs(pos.Z) / .014f, 0, 1);
            if (!upper) taper *= Math.Clamp((.795f - pos.Y) / .022f, 0, 1);
            weights = weights.Select(p => (p.Key, W: p.Value * taper / sum))
                .Where(p => p.W >= 1f / 255).OrderByDescending(p => p.W).Take(3).ToDictionary(p => p.Key, p => p.W);
            if (weights.Count == 0) continue;
            float left = 1 - weights.Values.Sum();
            var baseWeights = v.SkinWeights.OrderByDescending(pair => pair.Value).Take(4 - weights.Count).ToArray();
            if (left <= 0 || baseWeights.Length == 0) throw new InvalidDataException("No base influence for donor weight.");
            float factor = left / baseWeights.Sum(pair => pair.Value);
            foreach (var pair in baseWeights) weights.Add(pair.Key, pair.Value * factor);
            vertices[id] = v with { SkinWeights = weights, InfluenceCount = weights.Count };
            sides[pos.Z < 0 ? 0 : 1]++;
        }
        if (sides.Min() < 25) throw new InvalidDataException("Not enough matching body samples on both sides for motion.");
    }

    private static int Read(byte[] data, int offset) => BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(offset));
    private static void Put(byte[] data, int offset, int value) => BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(offset), value);
}
