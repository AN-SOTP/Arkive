using System.Text.Json.Serialization;
using Arkive.Core.GameData;
using Arkive.Core.Materials;
using Arkive.Core.Outfits;
using Arkive.Core.Particles;
using Arkive.Core.Textures;

namespace Arkive.Core.Mods;

public static class ArkiveModFileFormat
{
    public const string Extension = ".arkive";
    public const string FormatId = "arkive.mod";
    public const int CurrentFormatVersion = 16;
    public const int IndependentMotionFormatVersion = 16;
    public const int TransplantFormatVersion = 15;
    public const int SwimwearRigFormatVersion = 14;
    public const int AnatomicalHelperFormatVersion = 13;
    public const int ControlledProbeFormatVersion = 12;
    public const int ProbeFormatVersion = 11;
    public const int StrongHelperFormatVersion = 10;
    public const int HelperFormatVersion = 9;
    public const int SpringTuningFormatVersion = 8;
    public const int MotionFormatVersion = 7;
    public const int AnimationFormatVersion = 6;
    public const int NightmareFormatVersion = 5;
    // Version 2 added game table edits (GameData), version 3 item look edits (Looks) and version 4 physics assets; mods
    // without them are still written as version 1, so older Arkive versions keep reading them.
    public const int GameDataFormatVersion = 2;
    public const int LooksFormatVersion = 3;
    public const int PhysicsFormatVersion = 4;

    public static int VersionFor(ArkiveModFileManifest manifest) =>
        manifest.Assets.Any(a => a.Physics?.Fit?.Motion?.Independent != null) ? IndependentMotionFormatVersion :
        manifest.Assets.Any(a => a.Mesh?.ImportRoute == Meshes.SwimwearRig.CustomRoute) ? TransplantFormatVersion :
        manifest.Assets.Any(a => a.Mesh?.ImportRoute == Meshes.SwimwearRig.Route) ? SwimwearRigFormatVersion :
        manifest.Assets.Any(a => a.Physics?.Fit?.Motion?.AnatomicalHelpers == true ||
            a.Mesh?.ImportRoute == Meshes.OutfitHelperRig.AnatomicalRoute) ? AnatomicalHelperFormatVersion :
        manifest.Assets.Any(a => a.Physics?.Fit?.Motion?.ProbeMode == Physics.MotionProbeMode.Controlled ||
            a.Mesh?.ImportRoute == Meshes.OutfitHelperRig.ControlledRoute) ? ControlledProbeFormatVersion :
        manifest.Assets.Any(a => a.Physics?.Fit?.Motion is { ProbeMode: not Physics.MotionProbeMode.None } ||
            a.Mesh?.ImportRoute == Meshes.OutfitHelperRig.ProbeRoute) ? ProbeFormatVersion :
        manifest.Assets.Any(a => a.Physics?.Fit?.Motion?.StrongHelpers == true ||
            a.Mesh?.ImportRoute == Meshes.OutfitHelperRig.StrongRoute) ? StrongHelperFormatVersion :
        manifest.Assets.Any(a => a.Physics?.Fit?.Motion?.ExtraSprings == true ||
            a.Mesh?.ImportRoute == Meshes.OutfitHelperRig.Route) ? HelperFormatVersion :
        manifest.Assets.Any(a => a.Physics?.Fit?.Motion is { Stiffness: not 1 } or { Damping: not 1 }) ? SpringTuningFormatVersion :
        manifest.Assets.Any(a => a.Physics?.Fit?.Motion != null) ? MotionFormatVersion :
        manifest.Assets.Any(a => a.Kind == UnifiedPackageAssetKind.Animation) ? AnimationFormatVersion :
        manifest.NightmareWarnings is not null ? NightmareFormatVersion :
        manifest.Assets.Any(asset => asset.Kind == UnifiedPackageAssetKind.PhysicsAsset) ? PhysicsFormatVersion
        : manifest.Looks is not null ? LooksFormatVersion : manifest.GameData is not null ? GameDataFormatVersion : 1;
    public const string ManifestEntryName = "arkive.json";
    public const string AssetDirectory = "assets";
    public const string ImageRole = "image";
    public const string GlbRole = "glb";
    public const string MovieRole = "movie";

    // Size limits only guard against damaged or hostile archives; real mods (a whole zone, every effect of a boss) stay far
    // below them. The manifest is read into memory in one piece, so its limit is what a PC can parse comfortably.
    public const long MaximumArchiveBytes = 64L * 1024 * 1024 * 1024;
    public const long MaximumManifestBytes = 1024L * 1024 * 1024;
    public const long MaximumEntryBytes = 2L * 1024 * 1024 * 1024;
    public const long MaximumTotalUncompressedBytes = 256L * 1024 * 1024 * 1024;
    public const int MaximumEntries = 1_000_000;
    public const int MaximumAssets = 500_000;
    public const int MaximumEntryNameLength = 240;
    public const double MaximumCompressionRatio = 1000d;

    public const long CompressionRatioCheckMinimumEntryBytes = 128L * 1024 * 1024;
}

public sealed record ArkiveModAssetTarget(
    string PackageAlias,
    string PhysicalPackageName,
    string ClassName,
    string ObjectName,
    int? NativeExportIndex,
    string SourcePackageSha256,
    string SourceExportSha256,
    // Set only when the package holds another object with this name and class; see ArkiveModObjectPath.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ObjectPath = null);

public sealed record ArkiveModFileEntry(
    string Role,
    string Path,
    long Bytes,
    string Sha256);

public sealed record ArkiveModTextureData(
    string PixelFormat,
    int Width,
    int Height,
    TextureImportAlphaPolicy AlphaPolicy);

public sealed record ArkiveModMeshData(
    string ImportRoute,
    string? SourceGlbSha256);

public sealed record ArkiveModMaterialReference(
    string Name,
    string SourceIdentity,
    string SourceResolvedObject,
    string TargetIdentity,
    string TargetResolvedObject)
{
    [JsonIgnore]
    public bool Changed => !SourceIdentity.Equals(TargetIdentity, StringComparison.OrdinalIgnoreCase);
}

public sealed record ArkiveModMaterialData(
    IReadOnlyList<MaterialScalarEdit> Scalars,
    IReadOnlyList<MaterialVectorEdit> Vectors,
    IReadOnlyList<ArkiveModMaterialReference> Textures,
    ArkiveModMaterialReference? Parent);

public sealed record ArkiveModFileAsset(
    string AssetId,
    UnifiedPackageAssetKind Kind,
    string DisplayName,
    ArkiveModAssetTarget Target,
    IReadOnlyList<ArkiveModFileEntry> Files)
{
    public ArkiveModTextureData? Texture { get; init; }

    public ArkiveModMeshData? Mesh { get; init; }

    public ArkiveModMaterialData? Material { get; init; }

    public ArkiveModParticleData? Particle { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ArkiveModPhysicsData? Physics { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AnimationRecipe? Animation { get; init; }
}

// Swaps reference a local donor. Custom replacements carry curves, never opaque native buffers.
public sealed record AnimationRecipe(string SetName, string Sequence, string? Donor, string? DonorSha256)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Animations.AuthoredMotion? Custom { get; init; }
}

/// <summary>
/// A particle effect change: the recipe it was made with and the value tables it writes. On a client whose effect is
/// byte-identical the patches are written as they are; after a game update the recipe is applied again to the new effect.
/// </summary>
public sealed record ArkiveModParticleData(ParticleEffectRecipe Recipe, IReadOnlyList<ParticleEffectPatch> Patches);

/// <summary>
/// A physics asset change: the body shapes matched to a Simple upscale (by bone, so they can be written again after a
/// game update) and the values they write on the client the mod was made on.
/// </summary>
public sealed record ArkiveModPhysicsData(Physics.BodyPhysicsFit Fit, IReadOnlyList<ParticleEffectPatch> Patches);

/// <summary>A mod's changes to the game's tables (see <see cref="GameDataArchive"/>), each one table cell.</summary>
public sealed record ArkiveModGameData(IReadOnlyList<GameDataCellEdit> Edits);

/// <summary>
/// A mod's changes to the game's item looks (see <see cref="OutfitLooks"/>), each one material slot: the materials the
/// game puts on the outfit meshes the mod changes.
/// </summary>
public sealed record ArkiveModLooks(IReadOnlyList<OutfitLookEdit> Edits);

public sealed record NightmareWarningRecipe(string SourceSha256, IReadOnlyList<string> Actions);

public sealed record ArkiveModFileManifest(
    string Format,
    int FormatVersion,
    string ModId,
    string Name,
    string Version,
    string? Author,
    string? Description,
    string? Website,
    IReadOnlyList<string> Tags,
    string GameProfile,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    string CreatedWith,
    IReadOnlyList<ArkiveModFileAsset> Assets)
{
    /// <summary>Changes to the game's tables in data2.lpk, or null for a mod that only changes packages.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ArkiveModGameData? GameData { get; init; }

    /// <summary>Changes to the game's item looks in data4.lpk, or null for a mod that changes none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ArkiveModLooks? Looks { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public NightmareWarningRecipe? NightmareWarnings { get; init; }

    [JsonIgnore]
    public IReadOnlyList<string> PhysicalPackageNames => Assets
        .Select(asset => asset.Target.PhysicalPackageName)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
        .ToArray();
}

public sealed record ArkiveModMetadata(
    string Name,
    string Version,
    string? Author = null,
    string? Description = null,
    string? Website = null,
    IReadOnlyList<string>? Tags = null);

public sealed record ArkiveModPackFile(string Role, string SourcePath, string FileName);

public sealed record ArkiveModPackAsset(ArkiveModFileAsset Descriptor, IReadOnlyList<ArkiveModPackFile> Files);

public sealed record ArkiveModFileReadResult(
    string Path,
    long Bytes,
    DateTimeOffset LastWriteTimeUtc,
    string Sha256,
    ArkiveModFileManifest Manifest);

public sealed record ArkiveModImportConflict(string CurrentFile, string CurrentVersion, string IncomingVersion);

public sealed class ArkiveModRefusalException : NotSupportedException
{
    public ArkiveModRefusalException(string code, string message)
        : base($"{code}: {message}") => Code = code;

    public string Code { get; }
    public ArkiveModImportConflict? ImportConflict { get; init; }
}
