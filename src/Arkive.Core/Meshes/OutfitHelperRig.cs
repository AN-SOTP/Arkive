using System.Buffers.Binary;
using System.Numerics;
using Arkive.Core.Assets;
using Arkive.Core.Inspection;
using Arkive.Core.Proportions;

namespace Arkive.Core.Meshes;

// First trial: append three child joints without renumbering any existing tracks.
// The package already names these parent bones. A numbered UE FName is a distinct
// bone; it resolves identically even when two packages have different name indices.
internal static partial class OutfitHelperRig
{
    internal sealed record Region(int Parent, Vector3 Local, Func<Vector3, float, float> Weight);

    // Cap the slope against neighbouring vertices that cannot spare a joint slot.
    // This avoids a hard edge at the hip while keeping all original influences.
    internal static Region MotionRegion(GlbContainer container, Helper h, IEnumerable<Vector3> full, bool anatomical = false)
    {
        var (rest, joints) = BodyProportionEngine.RestBones(container);
        int p = Array.IndexOf(joints, h.Parent);
        if (p < 0 || !rest.TryGetValue(h.Parent, out var origin) || !rest.TryGetValue("bip001-head", out var head))
            throw new InvalidDataException("Missing reference joints.");
        float size = head.Y;
        if (size is < .6f or > 2.5f || !float.IsFinite(size)) throw new InvalidDataException("Unexpected body scale.");
        bool abdomen = h.Parent == Helpers[0].Parent;
        var centre = origin + size * (abdomen ? new Vector3(.065f, -.02f, 0) : new Vector3(.01f, -.105f, 0));
        if (anatomical) centre = MassCentre(rest, h.Parent, size);
        var bind = container.Accessor((int)container.Json["skins"]![0]!["inverseBindMatrices"]!);
        if (bind is not { ComponentType: 5126, Components: 16 } || bind.Count != joints.Length)
            throw new InvalidDataException("Bad inverse bind matrices.");
        float F(int j) => container.ReadFloat(bind, p, j);
        var local = Vector3.Transform(centre, new Matrix4x4(F(0),F(1),F(2),F(3), F(4),F(5),F(6),F(7),
            F(8),F(9),F(10),F(11), F(12),F(13),F(14),F(15)));
        if (!float.IsFinite(local.Length()) || local.Length() is < .02f or > .32f)
            throw new InvalidDataException("Unexpected secondary bone offset.");
        var blockers = full.Where(v => MathF.Abs(v.Y - centre.Y) < size * .13f).Distinct().ToArray();
        float Weight(Vector3 position, float baseWeight)
        {
            var d = (position - centre) / size;
            float radius = abdomen ? new Vector3(d.X / .054f, d.Y / .088f, d.Z / .095f).LengthSquared()
                : d.Y * d.Y / (h.ThighRadius * h.ThighRadius);
            if (radius >= 1 || !abdomen && position.Z * origin.Z <= 0) return 0;
            float amount = (abdomen ? .55f : h.ThighInfluence) * baseWeight * (1-radius) * (1-radius);
            if (amount < 1f / 255) return 0;
            float distance = float.PositiveInfinity;
            foreach (var v in blockers) distance = Math.Min(distance, Vector3.DistanceSquared(position, v));
            amount = Math.Min(amount, MathF.Sqrt(distance) * 6.5f / size);
            return amount >= 1f / 255 ? amount : 0;
        }
        return new(p, local, Weight);
    }
    internal const string Route = "WavewearHelperRigV1";
    internal const string StrongRoute = "WavewearHelperRigV2";
    internal const string ProbeRoute = "WavewearMotionProbes";
    internal const string ControlledRoute = "WavewearControlledProbes";
    internal static bool IsRoute(string? route) => route is Route or StrongRoute or ProbeRoute or ControlledRoute or AnatomicalRoute;
    internal const string ControllerPackage = "3A2FCEDA74AE1B90ED25A79FDB8A48161A19454582DA8D7E67AF14D119E2BF5A";
    internal static bool Supports(string mesh, string hash, bool anatomical = false) => anatomical && (mesh, hash) is
        ("pc_wr_f_av_237c_lower_sk", "22A2FC102F7A9B908E829A2259A749526DBFCC20C7C5B01B4B6F20D2CFF58895") or
        ("pc_dk_av_237c_lower_sk", "DD43427D030F3A7B06AEC849231A6D39334D7516BF1982132E3A190E9A669006") or
        ("pc_mg_av_237c_lower_sk", "E6E25906879DA5E6043ED1CFE06FE68E2A214AF4C7BE98F55B419A1DCCEA5927") or
        ("pc_ft_av_237c_lower_sk", "15E75163603FD0D77631C9AE0C9806C46BC8C0E3B361F45009A36ED722E539AA") or
        ("pc_dl_av_237c_lower_sk", "21531EC767B7F0444C28179EB4CAA8513C50320C9A31174B1275CA28802B6BF8") or
        ("pc_wr_f_av_237b_lower_sk", "F85F1C34326612BFAC7EDAC5D0ED1AF7A17978C72E92273B51D24761AB73FAC3") or
        ("pc_ft_av_237b_lower_sk", "5272F2CB14FBF564ED3640F18D2D0FFEB0A71BDE227ED3AB6BB8D42731702B9A") or
        ("pc_mg_av_237b_lower_sk", "6DB32D2372CD49FBD800AA9D260972B70299816F18EDDA491A2D8935E3AD84FF") or
        ("pc_ft_av_237a_dress_sk", "A0A02098B71C24119D86D262D558A6AD3B6FBB68CB3E1B880DD97BBFF32D383D") or
        ("pc_mg_av_237a_dress_sk", "23FA15CB37EBB427867F465D9066C51C52D4A646F7C324914FE8756BCA72CF90") ||
        (mesh, hash) is
        ("pc_wr_f_av_237a_dress_sk", "63747D3208473A323E04425381FC0DF61F57F725290F121B952EA2A099CCCB0B") or
        ("pc_dk_av_237a_dress_sk", "6D48D5657AA81859A8DAC4FBEF7E67C38B1CD19EA61BC72DC80270ACD0867E2E");

    internal sealed record Helper(string Parent, float Travel, float Stiffness, float Damping,
        float ThighRadius = .092f, float ThighInfluence = .35f)
    {
        public int Number { get; init; } = 901;
        public string Name => Number == 0 ? Parent : Parent + "_" + (Number - 1);
        public UnrealNameReference Reference(AssetCatalog catalog) =>
            new(catalog.Names.Single(n => n.Value == Parent).Index, Number);
    }

    internal static readonly Helper[] Helpers =
    [
        new("bip001-spine", 3, 72, 12),
        new("bip001-l-thigh", 2, 95, 10),
        new("bip001-r-thigh", 2, 95, 10)
    ];

    // Keep the original profile reproducible for A/B testing and rollback. Only
    // widen the thigh field; both profiles retain the same four-slot edge guard.
    private static readonly Helper[] Strong =
    [
        Helpers[0] with { Travel = 4.2f },
        Helpers[1] with { Travel = 4, ThighRadius = .117f, ThighInfluence = .55f },
        Helpers[2] with { Travel = 4, ThighRadius = .117f, ThighInfluence = .55f }
    ];
    private static readonly Helper[] Probes = Strong.Select(h => h with { Travel = 10f }).ToArray();
    internal static Helper[] Profile(bool strong, bool probes = false) => probes ? Probes : strong ? Strong : Helpers;

    // Markers only. A matched pair of followers share a driven parent at the
    // same pivot. The last marker is an un-driven sibling of the oscillator.
    internal const string ReferenceDriver = "b_skirt_l_04";
    internal const float StrokeCm = 8, PeriodSeconds = .65f;
    internal static readonly Helper[] Controlled =
    [
        Probes[0], Probes[1], Probes[2] with { Stiffness = 20, Damping = 1.5f },
        Probes[0] with { Number = 902 },
        Probes[0] with { Number = 903, Stiffness = 95, Damping = 10 },
        Probes[0] with { Number = 904, Stiffness = 20, Damping = 1.5f },
        Probes[0] with { Number = 905 }
    ];
    internal static bool Follower(Helper h) => h.Number is 903 or 904;

    // These three unused carriers hold only the rigid diamonds in the diagnostic GLBs.
    // Never transfer weights from the surrounding dress or from the fixed frames.
    internal static int Carrier(string[] joints, int i) =>
        Array.IndexOf(joints, i < 4 ? "b_skirt_br_0" + (i + 1) : "b_skirt_bl_0" + (i - 3)) is int n && n >= 0
            ? n : throw new InvalidDataException("Missing diagnostic carrier.");

    internal static (SkeletalMeshNativeLayoutEvidence Layout, SkeletalMeshGlbLod Candidate, byte[] Prefix, byte[] Tail)
        Add(AssetCatalog catalog, SkeletalMeshNativeLayoutEvidence original, SkeletalMeshGlbLod candidate,
            byte[] prefix, int growth, byte[] tail, byte[] glb, bool strong, bool probes, bool controlled, bool anatomical, bool lower)
    {
        int count = original.BoneCount;
        var helpers = anatomical ? ForPiece(lower) : controlled ? Controlled : Profile(strong, probes);
        if (original.Lods.Any(l => l.RequiredBoneElementSize != 2 &&
            !(anatomical && l.RequiredBoneElementSize == 1 && count + helpers.Length <= 255)) || count + helpers.Length > 4096 ||
            original.Bones.Any(b => helpers.Any(h => h.Name == b.Name)) || Read(tail, 0) != count)
            throw new InvalidDataException("Unsupported helper bone table.");
        int start = checked((int)original.Bones[0].RelativeOffset + growth);
        int end = checked(start + 52 * count);
        if (Read(prefix, start - 4) != count || Read(prefix, end) != original.SkeletalDepth)
            throw new InvalidDataException("Unrecognized skeleton header.");
        for (int i = 0; i < count; i++)
            if (Read(tail, 12 + i * 12) != i ||
                !prefix.AsSpan(start + 52 * i, 8).SequenceEqual(tail.AsSpan(4 + 12 * i, 8)))
                throw new InvalidDataException("Bone name map does not match the reference skeleton.");

        var bones = original.Bones.ToList();
        var header = new byte[prefix.Length + helpers.Length * 52];
        var map = new byte[tail.Length + helpers.Length * 12];
        prefix.AsSpan(0, end).CopyTo(header);
        prefix.AsSpan(end).CopyTo(header.AsSpan(end + helpers.Length * 52));
        int mapEnd = 4 + count * 12;
        tail.AsSpan(0, mapEnd).CopyTo(map);
        tail.AsSpan(mapEnd).CopyTo(map.AsSpan(mapEnd + helpers.Length * 12));
        Put(header, start - 4, count + helpers.Length);
        Put(map, 0, count + helpers.Length);
        var container = GlbContainer.Parse(glb);
        var (rest, joints) = BodyProportionEngine.RestBones(container);
        var vertices = candidate.Vertices.ToDictionary();
        var field = anatomical ? new AnatomicalField(container, lower) : null;
        foreach (var h in helpers)
        {
            var parent = bones.Single(b => b.Name == (Follower(h) ? Controlled[3].Name : h.Parent));
            int p = parent.BoneIndex, index = bones.Count, boneAt = start + 52 * index;
            if (bones.Count(b => b.ParentIndex == p) != parent.ChildCount || (!Follower(h) && joints[p] != h.Parent))
                throw new InvalidDataException("Unexpected helper parent.");
            bones[p] = parent with { ChildCount = parent.ChildCount + 1 };
            Put(header, start + 52 * p + 40, parent.ChildCount + 1);
            var name = h.Reference(catalog);
            Put(header, boneAt, name.Index);
            Put(header, boneAt + 4, name.Number);
            Put(header, boneAt + 24, BitConverter.SingleToInt32Bits(1f));
            Put(header, boneAt + 44, p);
            Put(header, boneAt + 48, Read(header, start + 52 * p + 48));
            header.AsSpan(boneAt, 8).CopyTo(map.AsSpan(4 + 12 * index));
            Put(map, 12 + 12 * index, index);
            // Put the spring where the mass sits, not on the rotation pivot.
            // A fixed child translation cancels against its inverse bind at rest.
            var region = MotionRegion(container, h, anatomical ? [] : vertices.Values.Where(v => v.SkinWeights.Count == 4)
                .Select(v => v.Position), anatomical);
            // Keep the followers at one identical, non-zero lever arm.
            var local = Follower(h) ? new Vector3(1, 0, 0) : region.Local * 100;
            Put(header, boneAt + 28, BitConverter.SingleToInt32Bits(local.X));
            Put(header, boneAt + 32, BitConverter.SingleToInt32Bits(local.Z));
            Put(header, boneAt + 36, BitConverter.SingleToInt32Bits(local.Y));
            bones.Add(new(index, h.Name, p, 0, 0, 0, 0, 1, local.X, local.Z, local.Y, boneAt, ""));
            if (field != null) continue;
            if (probes || controlled)
            {
                var carrier = Carrier(joints.ToArray(), index - count);
                var ids = vertices.Where(kv => kv.Value.SkinWeights.ContainsKey(carrier)).Select(kv => kv.Key).ToArray();
                if (ids.Length == 0 || ids.Any(id => vertices[id].SkinWeights.Count != 1))
                    throw new InvalidDataException("Missing or mixed diagnostic weights.");
                foreach (var id in ids)
                    vertices[id] = vertices[id] with { SkinWeights = new Dictionary<int,float> { [index] = 1f } };
                continue;
            }
            int affected = 0;
            foreach (var (id, v) in vertices)
            {
                if (!v.SkinWeights.TryGetValue(p, out var weight) || v.SkinWeights.Count == 4) continue;
                float amount = region.Weight(v.Position, weight);
                if (amount < 1f / 255) continue;
                var row = v.SkinWeights.ToDictionary();
                row[p] -= amount;
                row.Add(index, amount);
                vertices[id] = v with { SkinWeights = row, InfluenceCount = row.Count };
                affected++;
            }
            if (affected < 50) throw new InvalidDataException($"Too little matching skin for {h.Name}: {affected}.");
        }
        if (field != null)
        {
            foreach (var (id, v) in vertices)
                if (field.Split(v.Position, v.SkinWeights) is { } skin)
                    vertices[id] = v with { SkinWeights = skin, InfluenceCount = skin.Count };
            field.Validate();
        }
        return (original with { BoneCount = bones.Count, Bones = bones }, candidate with { Vertices = vertices }, header, map);
    }

    private static int Read(byte[] b, int at) => BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(at));
    private static void Put(byte[] b, int at, int value) => BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(at), value);
}
