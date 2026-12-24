using Arkive.Core.Extraction;
using Arkive.Core.Meshes;
using Arkive.Core.Mods;
using Arkive.Core.Skills;
using Arkive.Core.Viewer;

namespace Arkive.Core.Animations;

/// <summary>Save only. Import, selection, conflict handling and deployment remain normal Mods operations.</summary>
public static class AnimationWorkshop
{
    public static bool CanAuthor(MotionRow row) => row is
        { Kind: "Emote", CanCompare: true, Clip.Sequence: { Frames: > 1, LengthSeconds: > 0, Notifies.Count: 0 },
            Callers.Count: 1 } && row.Uses.All(u => !u.Selector && !u.Disabled);

    public static async Task SaveAsync(string clean, MotionRow row, MotionClip? donor, string? glb, string output, CancellationToken token)
    {
        if (!CanAuthor(row) || row.Clip is not { } target || (donor == null) == (glb == null) ||
            donor != null && !MotionPreview.Compatible(target, donor))
            throw new InvalidDataException("Choose a direct, non-shared emote with an eligible replacement.");
        AuthoredMotion? custom = null;
        if (glb != null)
        {
            if (new FileInfo(glb).Length > 128 * 1024 * 1024) throw new InvalidDataException("Motion GLB exceeds 128 MiB.");
            var frames = target.Sequence.Frames!.Value;
            var hz = (frames - 1) / target.Sequence.LengthSeconds!.Value;
            var nearest = MathF.Round(hz);
            if (Math.Abs(nearest - hz) < .0001f) hz = nearest;
            var rig = LoadRig(clean, target.Set.Info, token);
            custom = AuthoredMotion.FromGlb(await File.ReadAllBytesAsync(glb, token).ConfigureAwait(false),
                rig, target.Set.Info.Translation, frames, hz);
        }
        var asset = await SkeletalMeshStagedUpkService.DescribeMotionAsync(clean, target.Set.Info.Name,
            target.Sequence.Name, donor?.Sequence.Name, token, custom).ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow;
        var manifest = new ArkiveModFileManifest(ArkiveModFileFormat.FormatId, ArkiveModFileFormat.AnimationFormatVersion,
            Guid.NewGuid().ToString("N"), Path.GetFileNameWithoutExtension(output), "0.1.0", null,
            $"{target.Set.Package}: {asset.DisplayName}. Original action events and timing are unchanged." +
            (row.Action.Label.Props > 0 ? $" Also used by {row.Action.Label.Props} interaction records." : ""),
            null, ["animation"], ArkiveModBundleService.WesternGlobalProfile, now, now, "Arkive animation workshop", [asset]);
        await ArkiveModFileService.WriteAsync(output, manifest, [new(asset, [])], token).ConfigureAwait(false);
    }

    private static AnimationSkeleton LoadRig(string clean, AnimationSetInfo set, CancellationToken token)
    {
        string work = Directory.CreateTempSubdirectory("arkive-reference-").FullName;
        try
        {
            using var package = ExportGame.Open(Path.GetDirectoryName(clean)!).OpenPackageFile(clean);
            return AuthoredMotion.ReferenceRig(package, set, work, token);
        }
        finally { Directory.Delete(work, true); }
    }
}
