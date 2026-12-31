using System.Security.Cryptography;
using Arkive.Core.Archives;
using Arkive.Core.Assets;
using Arkive.Core.Discovery;
using Arkive.Core.Meshes;
using Arkive.Core.Particles;
using Arkive.Core.Proportions;

namespace Arkive.Core.Physics;

public sealed record BodyMotionSettings(int Chest = 100, int Hips = 100)
{
    public int ChestStiffness { get; init; } = 100;
    public int HipsStiffness { get; init; } = 100;
    public int HipsDamping { get; init; } = 100;
    // Zero means no extra joint motion. 100 is the in-game calibrated Test 8 response.
    public int Belly { get; init; }
    public int Thighs { get; init; }
    public bool Helpers => Belly != 0 || Thighs != 0;
    public bool ChestChanged => Chest != 100 || ChestStiffness != 100;
    public bool HipsChanged => Hips != 100 || HipsStiffness != 100 || HipsDamping != 100;
    public bool Changed => ChestChanged || HipsChanged || Helpers;
    public bool Valid => Chest is >= 50 and <= 200 && Hips is >= 50 and <= 200 &&
        ChestStiffness is >= 50 and <= 200 && HipsStiffness is >= 50 and <= 200 && HipsDamping is >= 50 and <= 200 &&
        Belly is >= 0 and <= 200 && Thighs is >= 0 and <= 200;
}

public sealed record OutfitDriver(string Bone, int Axis, float StrokeCm, float PeriodSeconds);

public sealed record OutfitMotionBinding(int Part, string Alias, string Group, bool Chest, IReadOnlyList<OutfitSpring> Springs)
{
    public bool SupportsAnatomical { get; init; }
    public IReadOnlyList<OutfitDriver> Drivers { get; init; } = [];
    public IReadOnlyList<OutfitJoint> Joints { get; init; } = [];
    public bool Changed(BodyMotionSettings values) => Chest ? values.ChestChanged : values.HipsChanged || SupportsAnatomical && values.Helpers;
    public OutfitMotion Recipe(BodyMotionSettings values) => new((Chest ? values.Chest : values.Hips) / 100f)
    {
        Stiffness = (Chest ? values.ChestStiffness : values.HipsStiffness) / 100f,
        Damping = Chest ? 1 : values.HipsDamping / 100f,
        AnatomicalHelpers = !Chest && SupportsAnatomical && values.Helpers,
        ExtraSprings = !Chest && SupportsAnatomical && values.Helpers,
        Independent = !Chest && SupportsAnatomical && values.Helpers ? new(values.Belly, values.Thighs) : null
    };
}

/// <summary>Resolve the selected piece's parent groups, not every controller in the package.
/// Never take a path, control name, bone or patch offset from the editor or a preset.</summary>
public sealed class OutfitMotionResolver(IChunkProtectionProvider provider, Func<string, CancellationToken, Task<string>> clean)
{
    public const string Chest = "pc_bustmorphing_skelcontrol";
    public const string Hips = "pc_av_hip_skelcontrol";

    public static string PackagePath(string directory, string alias) =>
        Path.Combine(directory, LostArkPackageName.EncodedStem(alias) + ".upk");

    public static bool SingleOutfit(IReadOnlyList<BodyProportionPieceRequest> pieces) =>
        pieces.Count != 0 && pieces.All(p =>
            p.PackageAlias.Equals(pieces[0].PackageAlias, StringComparison.OrdinalIgnoreCase) &&
            p.PackageAlias.Equals(BodyProfiles.OutfitStem(p.ObjectName), StringComparison.OrdinalIgnoreCase));

    public async Task<IReadOnlyList<OutfitMotionBinding>> FindAsync(
        IReadOnlyList<BodyProportionPieceRequest> pieces, CancellationToken token)
    {
        var output = new List<OutfitMotionBinding>();
        var catalogs = new Dictionary<string, (string File, AssetCatalog Catalog)>(StringComparer.OrdinalIgnoreCase);
        var sets = new Dictionary<(string, string), (IReadOnlyList<OutfitSpring> Springs, IReadOnlyList<OutfitJoint> Joints)>();
        bool verifiedController = false;
        for (int part = 0; part < pieces.Count; part++)
        {
            token.ThrowIfCancellationRequested();
            var piece = pieces[part];
            var stem = BodyProfiles.OutfitStem(piece.ObjectName);
            var slot = BodyProfiles.PieceName(piece.ObjectName);
            if (slot is not ("upper" or "lower" or "dress") || stem is null ||
                BodyProfiles.ForObjectName(piece.ObjectName)?.Id is not ("female-warrior" or "female-mage" or
                    "female-martial-artist" or "female-assassin" or "guardianknight")) continue;
            var dir = piece.PackageSearchRoot ?? Path.GetDirectoryName(piece.CleanPackagePath)!;
            var alias = piece.PackageAlias.ToLowerInvariant();
            var source = Open(piece.CleanPackagePath);
            var mesh = source;
            var group = Group(source.Catalog, alias, slot);
            // Some variants (e.g. Guardian Knight) share the matching outfit's complete rig.
            // Require an actual package import of the same outfit, not just similarly named bones.
            if (group is null && alias.StartsWith("pc_dk_av_", StringComparison.Ordinal))
            {
                var shared = "pc_dl_" + alias["pc_dk_".Length..];
                if (!source.Catalog.Imports.Any(x => x.OuterIndex == 0 &&
                    x.ObjectName.Resolve(source.Catalog.Names) == shared)) continue;
                var path = PackagePath(dir, shared);
                if (!File.Exists(path)) continue;
                source = Open(await clean(path, token).ConfigureAwait(false));
                alias = shared;
                group = Group(source.Catalog, alias, slot);
            }
            if (group is null) continue;
            var weighted = WeightedHierarchy(mesh.File, mesh.Catalog, piece.ObjectName);
            foreach (var (owner, name) in Parents(source.File, source.Catalog, alias, group))
            {
                if (name is not (Chest or Hips) || name == Chest && slot == "lower" || name == Hips && slot == "upper") continue;
                if (!sets.TryGetValue((owner, name), out var rig))
                {
                    var path = PackagePath(dir, owner);
                    if (!File.Exists(path)) continue;
                    // The displayed mesh can come from a backup while the viewer requests live controllers.
                    var file = await clean(path, token).ConfigureAwait(false);
                    if (name == Hips && owner == "pc_dl_av_237a")
                    {
                        await using var input = File.OpenRead(file);
                        verifiedController = Convert.ToHexString(await SHA256.HashDataAsync(input, token).ConfigureAwait(false))
                            == OutfitHelperRig.ControllerPackage;
                    }
                    rig = OutfitMotion.PreviewRig(file, name, provider, token);
                    if (rig.Springs.Any(s => s.Bone.Contains("bust")) != (name == Chest))
                        throw new InvalidDataException("Unexpected spring group.");
                    sets.Add((owner, name), rig);
                }
                if (rig.Springs.Any(s => weighted.Contains(s.Bone)))
                {
                    var supported = false;
                    if (verifiedController && name == Hips && owner == "pc_dl_av_237a" && slot is "dress" or "lower")
                    {
                        var asset = mesh.Catalog.Assets.Single(a => a.Kind == AssetKind.SkeletalMesh &&
                            a.ObjectName.Equals(piece.ObjectName, StringComparison.OrdinalIgnoreCase));
                        using var stream = new LogicalPackageStream(mesh.Catalog.Summary, provider);
                        var hash = Convert.ToHexString(SHA256.HashData(ParticleEffects.Read(stream, asset)));
                        supported = OutfitHelperRig.Supports(asset.ObjectName, hash, true);
                    }
                    output.Add(new(part, owner, name, name == Chest, rig.Springs) { Joints = rig.Joints, SupportsAnatomical = supported });
                }
            }
        }
        return output;

        (string File, AssetCatalog Catalog) Open(string path)
        {
            if (!catalogs.TryGetValue(path, out var item))
            {
                if (catalogs.Count >= 12) catalogs.Clear();
                catalogs[path] = item = (path, new AssetCatalogReader(protectionProvider: provider).Read(path));
            }
            return item;
        }
    }

    // Parent groups can be present even when the corresponding part has no weights.
    // Count ancestors too: in the 237 outfits the hip spring drives _00 and the mesh uses _01.
    private HashSet<string> WeightedHierarchy(string file, AssetCatalog catalog, string name)
    {
        var asset = catalog.Assets.SingleOrDefault(a => a.Kind == AssetKind.SkeletalMesh &&
            a.ObjectName.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (asset is null) return [];
        using var stream = new LogicalPackageStream(catalog.Summary, provider);
        var data = ParticleEffects.Read(stream, asset);
        var fields = ParticlePropertyStream.ReadLeading(data, catalog.Names, 4, out var end);
        var colors = fields?.Any(p => p.Name == "bhasvertexcolors" && data[p.ValueOffset] != 0) == true;
        if (!new SkeletalMeshNativeLayoutParser().TryParse(data, asset.SerialOffset, end, catalog.Names, colors,
            out var layout, out _) || layout is not { AllRangesInBounds: true, Lods.Count: > 0 }) return [];
        var lod = SkeletalMeshSemanticDecoder.DecodeLod(data, layout, layout.Lods[0]);
        var active = new HashSet<int>();
        for (var i = 0; i < lod.Joints.Length; i++)
        {
            if (lod.Weights[i / 4][i % 4] <= 0) continue;
            int index = lod.Joints[i];
            while ((uint)index < layout.Bones.Count && active.Add(index))
                index = layout.Bones[index].ParentIndex;
        }
        return active.Select(i => layout.Bones[i].Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private static AssetCatalogEntry? Group(AssetCatalog catalog, string alias, string slot)
    {
        var name = $"{alias}_{slot}_skelcontrol";
        return catalog.Assets.SingleOrDefault(a => OutfitMotion.IsGroup(a.ClassName) &&
            (a.ObjectName == name || a.ObjectName == name.Replace("_av_", "_") ||
             a.ObjectName == name.Replace("pc_dl_av_", "pc_av_")));
    }

    private IEnumerable<(string Alias, string Name)> Parents(string file, AssetCatalog catalog, string alias, AssetCatalogEntry group)
    {
        using var stream = new LogicalPackageStream(catalog.Summary, provider);
        var bytes = ParticleEffects.Read(stream, group);
        var fields = ParticlePropertyStream.ReadLeading(bytes, catalog.Names, 4, out _);
        if (fields?.SingleOrDefault(p => p.Name == "parentgroups") is not { } parents) yield break;
        foreach (var index in ParticlePropertyStream.ReadObjectArray(bytes, parents) ?? [])
        {
            if (index > 0)
            {
                var local = catalog.Assets.SingleOrDefault(a => a.ExportIndex == index);
                if (local is not null && OutfitMotion.IsGroup(local.ClassName)) yield return (alias, local.ObjectName);
                continue;
            }
            if (Import(index) is not { } link || !OutfitMotion.IsGroup(link.ClassName.Resolve(catalog.Names)) ||
                Import(link.OuterIndex) is not { } folder || Import(folder.OuterIndex) is not { OuterIndex: 0 } package) continue;
            var owner = package.ObjectName.Resolve(catalog.Names);
            if (owner.StartsWith("pc_") && owner.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-'))
                yield return (owner, link.ObjectName.Resolve(catalog.Names));
        }
        UnrealObjectImport? Import(int id) => id < 0 && id >= -catalog.Imports.Count ? catalog.Imports[-id - 1] : null;
    }

    public async Task<PhysicsAssetReport> BuildAsync(string directory, OutfitMotionBinding binding,
        BodyMotionSettings settings, CancellationToken token)
    {
        var file = await clean(PackagePath(directory, binding.Alias), token).ConfigureAwait(false);
        await using var input = File.OpenRead(file);
        var hash = Convert.ToHexString(await SHA256.HashDataAsync(input, token).ConfigureAwait(false));
        return binding.Recipe(settings).Inspect(file, hash, binding.Group, provider, token);
    }
}
