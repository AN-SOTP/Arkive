using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using Arkive.Core.Archives;
using Arkive.Core.Assets;
using Arkive.Core.Particles;

namespace Arkive.Core.Physics;

public enum MotionProbeMode { None, Active, Disabled, Controlled }
public sealed record AnatomicalMotion(int Belly, int Thighs)
{
    [JsonIgnore]
    public bool Valid => Belly is >= 0 and <= 200 && Thighs is >= 0 and <= 200 && (Belly > 0 || Thighs > 0);
}

public sealed record OutfitSpring(string Bone, float TravelCm, float Stiffness, float Damping, float ResetCm,
    bool TranslateX, bool TranslateY, bool TranslateZ, bool RotateX, bool RotateY, bool RotateZ);

// Read-only preview of a single, translation-locked AnimDynamics link. The mod
// writer only changes EFSkelControl_Spring values, never these joint constraints.
public sealed record OutfitJoint(string Bone, float[] Offset, float[] Extents, float[] Minimum, float[] Maximum,
    float Gravity, float AngularSpring, float Damping);

/// <summary>Relative spring response on one shared game control group. Never trust a mod's byte offsets.</summary>
public sealed record OutfitMotion(float Response)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ExtraSprings { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool StrongHelpers { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AnatomicalHelpers { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AnatomicalMotion? Independent { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public MotionProbeMode ProbeMode { get; init; }

    internal static string ContentHash(BodyPhysicsFit fit, IReadOnlyList<ParticleEffectPatch> patches)
    {
        var hash = ParticleEffects.ContentSha256(patches);
        if (fit.Motion?.ExtraSprings != true) return hash;
        var route = fit.Motion.StrongHelpers ? Meshes.OutfitHelperRig.StrongRoute : Meshes.OutfitHelperRig.Route;
        if (fit.Motion.AnatomicalHelpers) route = Meshes.OutfitHelperRig.AnatomicalRoute;
        if (fit.Motion.Independent is { } tuning)
            route += FormattableString.Invariant($":{tuning.Belly}:{tuning.Thighs}");
        if (fit.Motion.ProbeMode != MotionProbeMode.None)
            route = Meshes.OutfitHelperRig.ProbeRoute + ":" + fit.Motion.ProbeMode;
        return Convert.ToHexString(SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(route + ":" + hash)));
    }

    public float Stiffness { get; init; } = 1;
    public float Damping { get; init; } = 1;
    public const string GroupClass = "efdata_skelcontrolgroup";
    public static bool IsGroup(string name) => GroupClass.Equals(name, StringComparison.OrdinalIgnoreCase);
    [JsonIgnore]
    public bool Valid => (!StrongHelpers || ExtraSprings) &&
        (Independent == null || AnatomicalHelpers && Independent.Valid) &&
        (!AnatomicalHelpers || ExtraSprings && !StrongHelpers && ProbeMode == MotionProbeMode.None) &&
        (ProbeMode == MotionProbeMode.None || Enum.IsDefined(ProbeMode) && ExtraSprings && !StrongHelpers) &&
        Response is >= 0.5f and <= 2f && Stiffness is >= .5f and <= 2f &&
        Damping is >= .5f and <= 2f && (Response != 1 || Stiffness != 1 || Damping != 1 || Independent != null);

    public float Scale(string field, float value)
    {
        if (!Valid || !float.IsFinite(value) || value <= 0 || value > 1000)
            throw new InvalidDataException("Unsupported spring response or source value.");
        return field switch
        {
            "maxdisplacement" => value * Response,
            "springstiffness" => value / Response * Stiffness,
            "springdamping" => value * Damping,
            _ => throw new InvalidDataException($"Unsupported spring field: {field}."),
        };
    }

    public PhysicsAssetReport Inspect(string package, string hash, string groupName,
        IChunkProtectionProvider provider, CancellationToken token = default) =>
        Read(package, hash, groupName, provider, null, null, token);

    // Same inspection as the writer, without generating edits for the original values.
    public static IReadOnlyList<OutfitSpring> Preview(string package, string groupName,
        IChunkProtectionProvider provider, CancellationToken token = default)
    {
        var springs = new List<OutfitSpring>();
        new OutfitMotion(1).Read(package, "", groupName, provider, springs, null, token);
        return springs;
    }

    internal static (IReadOnlyList<OutfitSpring> Springs, IReadOnlyList<OutfitJoint> Joints) PreviewRig(
        string package, string groupName, IChunkProtectionProvider provider, CancellationToken token)
    {
        var springs = new List<OutfitSpring>();
        var joints = new List<OutfitJoint>();
        new OutfitMotion(1).Read(package, "", groupName, provider, springs, joints, token);
        return (springs, joints);
    }

    private static OutfitJoint? ReadJoint(string bone, byte[] bytes, IReadOnlyList<UnrealNameEntry> names)
    {
        var fields = ParticlePropertyStream.ReadLeading(bytes, names, 4, out _);
        ParticleProperty? Field(string name) => fields?.FirstOrDefault(p => p.Name == name);
        bool On(ParticleProperty? field) => field is { Type: "boolproperty" } && bytes[field.ValueOffset] == 1;
        float At(int offset) => BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(offset));
        float Number(string name) => Field(name) is { Type: "floatproperty", Size: 4 } p ? At(p.ValueOffset) : float.NaN;
        float[]? Vector(ParticleProperty? p)
        {
            if (p is not { Type: "structproperty", StructName: "vector", Size: 12 }) return null;
            var start = p.ValueOffset;
            var v = new[] { At(start), At(start + 4), At(start + 8) };
            return v.All(float.IsFinite) ? v : null;
        }

        if (Field("simulationspace") is not { Type: "byteproperty", Size: 8 } space) return null;
        var index = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(space.ValueOffset));
        if ((uint)index >= names.Count || names[index].Value != "world" ||
            Field("chainbonecount") is not { Type: "intproperty", Size: 4 } count ||
            BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(count.ValueOffset)) != 1 ||
            !On(Field("bangularspring")) || !On(Field("boverrideangulardamping")) ||
            Field("constraintsetup") is not { } limits || !On(limits.Child("blinearfullylocked")) ||
            Vector(limits.Child("angularlimitsmin")) is not { } min ||
            Vector(limits.Child("angularlimitsmax")) is not { } max ||
            Vector(Field("localjointoffset")) is not { } offset || Vector(Field("boxextents")) is not { } box ||
            box.Any(x => x is <= 0 or > 100) || offset.Any(x => Math.Abs(x) > 100) ||
            min.Any(x => x is < -180 or > 0) || max.Any(x => x is < 0 or > 180)) return null;
        var gravity = Number("gravityscale");
        var spring = Number("angularspringconstant");
        var damping = Number("angulardampingoverride");
        return gravity is >= 0 and <= 10 && spring is > 0 and <= 1_000_000 && damping is >= 0 and <= 100
            ? new(bone, offset, box, min, max, gravity, spring, damping) : null;
    }

    private PhysicsAssetReport Read(string package, string hash, string groupName,
        IChunkProtectionProvider provider, List<OutfitSpring>? preview, List<OutfitJoint>? joints, CancellationToken token)
    {
        var catalog = new AssetCatalogReader(protectionProvider: provider).Read(package);
        var exports = catalog.Assets.ToDictionary(a => a.ExportIndex);
        using var stream = new LogicalPackageStream(catalog.Summary, provider);
        var group = catalog.Assets.Single(a => IsGroup(a.ClassName) &&
            a.ObjectName.Equals(groupName, StringComparison.OrdinalIgnoreCase));
        var groupBytes = ParticleEffects.Read(stream, group);
        var list = Properties(groupBytes).Single(p => p.Name == "skelcontrollist");
        var actions = ParticlePropertyStream.ReadObjectArray(groupBytes, list);
        if (actions is not { Count: > 0 and <= 64 }) throw new InvalidDataException("Missing controller list.");
        var patches = new List<ParticleEffectPatch>();
        var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in actions)
        {
            token.ThrowIfCancellationRequested();
            if (!exports.TryGetValue(id, out var action) || action.ClassName != "efactionskelcontrol" ||
                !ChildOf(action, group)) throw new InvalidDataException("Expected a local control action.");
            var data = ParticleEffects.Read(stream, action);
            var props = Properties(data);
            if (props.SingleOrDefault(p => p is { Name: "enable", Type: "boolproperty" }) is not { } enabled ||
                data[enabled.ValueOffset] != 1) continue;
            var boneOffset = props.Single(p => p is { Name: "affectbonename", Type: "nameproperty", Size: 8 }).ValueOffset;
            var bone = new UnrealNameReference(Int(data, boneOffset), Int(data, boneOffset + 4)).Resolve(catalog.Names);
            var link = props.Single(p => p is { Name: "skelcontrol", Type: "objectproperty", Size: 4 });
            if (!exports.TryGetValue(Int(data, link.ValueOffset), out var spring) || !ChildOf(spring, action))
                throw new InvalidDataException("Expected an owned skeletal controller.");
            if (joints is not null && spring.ClassName == "skelcontrolanimdynamics" &&
                bone is "b_r_bust_00" or "b_l_bust_00" &&
                ReadJoint(bone, ParticleEffects.Read(stream, spring), catalog.Names) is { } joint)
                joints.Add(joint);
            // Do not rescale the separate constrained AnimDynamics chain, clothing or unrelated helpers.
            if (spring.ClassName != "efskelcontrol_spring" || bone is not
                ("b_hipmorphing_r_00" or "b_hipmorphing_l_00" or "b_r_bust_01" or "b_l_bust_01" or
                 "b_r_bust_03" or "b_l_bust_03" or "b_bust")) continue;
            if (!targets.Add(bone)) throw new InvalidDataException($"Duplicate spring for {bone}.");
            var bytes = ParticleEffects.Read(stream, spring);
            var fields = Properties(bytes);
            var limit = fields.Single(p => p is { Name: "blimitdisplacement", Type: "boolproperty" });
            if (bytes[limit.ValueOffset] != 1) throw new InvalidDataException("Spring has no travel limit.");
            float Number(string key, float fallback)
            {
                var field = fields.SingleOrDefault(p => p.Name == key && p is { Type: "floatproperty", Size: 4 });
                var number = field is null ? fallback : BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(field.ValueOffset));
                return number is >= 0 and <= 1000 ? number : throw new InvalidDataException($"Invalid spring {key}.");
            }
            bool Flag(string key, bool fallback) =>
                fields.SingleOrDefault(p => p.Name == key && p.Type == "boolproperty") is { } prop
                    ? bytes[prop.ValueOffset] != 0 : fallback;
            // Defaults observed on EFGame.Default__EFSkelControl_Spring in the Western client.
            preview?.Add(new(bone, Number("maxdisplacement", float.NaN), Number("springstiffness", float.NaN),
                Number("springdamping", 4), Number("errorresetthresh", 256),
                Flag("btranslatex", true), Flag("btranslatey", true), Flag("btranslatez", true),
                Flag("brotatex", false), Flag("brotatey", false), Flag("brotatez", false)));
            // Several chest springs inherit the default. Don't append properties or tune just one side.
            if (Damping != 1 && (groupName != OutfitMotionResolver.Hips || !bone.StartsWith("b_hipmorphing_")))
                throw new InvalidDataException("Damping requires the paired hip springs.");
            foreach (var name in new[] { "maxdisplacement", "springstiffness", "springdamping" })
            {
                if (name == "springdamping" && Damping == 1) continue;
                var field = fields.Single(p => p.Name == name && p is { Type: "floatproperty", Size: 4, ArrayIndex: 0 });
                var value = BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(field.ValueOffset));
                if (preview is not null)
                {
                    if (!(value > 0)) throw new InvalidDataException($"Invalid spring {name}.");
                    continue;
                }
                var scaled = Scale(name, value);
                if (scaled != value)
                    patches.Add(new(spring.ObjectPath, spring.ClassName, spring.ExportIndex, spring.SerialOffset,
                        spring.SerialSize, Sha(bytes), name, field.ValueOffset, [value], [scaled]));
            }
        }
        if (!targets.SetEquals(["b_hipmorphing_l_00", "b_hipmorphing_r_00"]) &&
            !targets.SetEquals(["b_l_bust_01", "b_r_bust_01", "b_l_bust_03", "b_r_bust_03", "b_bust"]))
            throw new InvalidDataException($"No complete, supported bilateral spring group in {groupName}.");
        return new PhysicsAssetReport(Path.GetFullPath(package), hash, group, Sha(groupBytes), [])
            { MotionPatches = patches, Motion = this };

        IReadOnlyList<ParticleProperty> Properties(byte[] bytes) =>
            ParticlePropertyStream.ReadLeading(bytes, catalog.Names, 4, out _) ??
            throw new InvalidDataException("Unreadable control properties.");
        static int Int(byte[] bytes, int offset) => BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(offset));
        static string Sha(byte[] data) => Convert.ToHexString(SHA256.HashData(data));
        static bool ChildOf(AssetCatalogEntry child, AssetCatalogEntry parent) =>
            child.ObjectPath.Equals(parent.ObjectPath + "." + child.ObjectName, StringComparison.OrdinalIgnoreCase);
    }
}
