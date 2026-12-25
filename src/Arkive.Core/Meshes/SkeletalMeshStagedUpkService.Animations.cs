using Arkive.Core.Animations;
using Arkive.Core.Extraction;
using Arkive.Core.Mods;
using Arkive.Core.Skills;

namespace Arkive.Core.Meshes;

public sealed partial class SkeletalMeshStagedUpkService
{
    internal static MotionReplacementTrial.Candidate MotionCandidate(ExportPackage package, AnimationRecipe recipe, CancellationToken token,
        string? packagesRoot = null)
    {
        var sets = AnimationSetInfo.SetsOf(package).Where(s =>
            s.Name.Equals(recipe.SetName, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (sets.Length != 1 || AnimationSetInfo.Read(package, sets[0].ExportIndex) is not { } info)
            throw new InvalidDataException("Missing or ambiguous animation set.");
        var set = new MotionSet(package.Alias, package.Path, info);
        MotionClip Find(string name)
        {
            var matches = info.Sequences.Where(s => s.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).ToArray();
            return matches.Length == 1 ? new MotionClip(set, matches[0]) :
                throw new InvalidDataException($"Missing or ambiguous sequence {name}.");
        }
        return recipe.Custom is { } motion
            ? MotionReplacementTrial.Compile(package, Find(recipe.Sequence), null,
                (frames, hz) => motion.Encode(package, info, frames, hz, token, packagesRoot))
            : MotionReplacementTrial.Compile(package, Find(recipe.Sequence), Find(recipe.Donor!));
    }

    public static async Task<ArkiveModFileAsset> DescribeMotionAsync(string packagePath, string setName, string sequence,
        string? donor, CancellationToken token, AuthoredMotion? custom = null, string? packagesRoot = null)
    {
        string path = Path.GetFullPath(packagePath);
        using var package = ExportGame.Open(Path.GetDirectoryName(path)!).OpenPackageFile(path);
        if ((donor == null) == (custom == null)) throw new ArgumentException("Specify one donor or one custom motion.");
        var recipe = new AnimationRecipe(setName, sequence, donor, null) { Custom = custom };
        var result = MotionCandidate(package, recipe, token, packagesRoot).Report;
        var entry = package.Catalog.Assets.Single(a => a.ExportIndex == result.TargetExport);
        var target = new ArkiveModAssetTarget(package.Alias, Path.GetFileName(path), entry.ClassName, entry.ObjectName,
            entry.ExportIndex, await ArkiveModFileService.HashFileAsync(path, token).ConfigureAwait(false),
            Hash(package.Read(result.TargetExport)));
        return new(Guid.NewGuid().ToString("N"), UnifiedPackageAssetKind.Animation,
            $"{sequence} → {donor ?? "custom motion"}", target, [])
        {
            Animation = custom != null ? recipe : recipe with { DonorSha256 = Hash(package.Read(result.SourceExport)) }
        };
    }

    internal async Task<SkeletalMeshTopologyStagedUpkResult> BuildMotionAsync(string packagePath, string inputHash,
        ArkiveModFileAsset descriptor, string directory, CancellationToken token, string? packagesRoot = null)
    {
        var recipe = descriptor.Animation ?? throw new InvalidDataException("Missing animation recipe.");
        var target = descriptor.Target;
        var game = ExportGame.Open(Path.GetDirectoryName(Path.GetFullPath(packagePath))!, _protectionProvider);
        using var package = game.OpenPackageFile(packagePath);
        var candidate = MotionCandidate(package, recipe, token, packagesRoot);
        var report = candidate.Report;
        var asset = package.Catalog.Assets.Single(a => a.ExportIndex == report.TargetExport);
        if (asset.ExportIndex != target.NativeExportIndex || !asset.ObjectName.Equals(target.ObjectName, StringComparison.OrdinalIgnoreCase) ||
            !asset.ClassName.Equals("AnimSequence", StringComparison.OrdinalIgnoreCase) ||
            Hash(package.Read(report.TargetExport)) != target.SourceExportSha256 ||
            recipe.Custom == null && Hash(package.Read(report.SourceExport)) != recipe.DonorSha256 ||
            !Path.GetFileName(packagePath).Equals(target.PhysicalPackageName, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The animation package, target or donor changed. Recreate this swap from the updated game.");
        Directory.CreateDirectory(directory);
        var proof = Path.Combine(directory, "motion.json");
        var sha = Hash(candidate.Bytes);
        await SaveJsonAtomicAsync(proof, new { descriptor, report, sha }, token).ConfigureAwait(false);
        var request = new VariableSerializedExportStagedUpkRequest(packagePath, inputHash, target.PhysicalPackageName,
            target.PackageAlias, asset.ExportIndex, asset.ClassName, asset.ObjectName, asset.SerialOffset, asset.SerialSize,
            target.SourceExportSha256, "", sha, proof, candidate.NativeStart, Path.Combine(directory, "staged"));
        return await AppendAndRetargetAsync(request, candidate.Bytes, proof, descriptor.AssetId, inputHash, "animation",
            bytes => bytes.AsSpan().SequenceEqual(candidate.Bytes) ? null : "Animation readback differs from the verified sequence.",
            new("SVX_MOTION", "Passed", $"{report.Tracks} tracks, {report.Frames} frames at {report.Hz} Hz. Target identity retained."),
            token).ConfigureAwait(false);
    }
}
