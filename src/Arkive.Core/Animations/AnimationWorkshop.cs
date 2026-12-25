using System.Text.Json.Nodes;
using Arkive.Core.Extraction;
using Arkive.Core.Meshes;
using Arkive.Core.Mods;
using Arkive.Core.Skills;
using Arkive.Core.Viewer;

namespace Arkive.Core.Animations;

/// <summary>Keep the validated curves, not a path to a file that can change between compare and save.</summary>
public sealed record MotionImport(MotionClip Target, AuthoredMotion Curves, byte[] Preview)
{
    public MotionFit? Fit { get; init; }
}

public sealed record MotionFit(string Format, double Seconds, int Repeats, int Mapped, bool PelvisMotion);

public static class AnimationWorkshop
{
    public static bool CanAuthor(MotionRow row) => Blocker(row) == null;

    public static string? Blocker(MotionRow row)
    {
        if (row.Clip == null) return row.Matches.Count > 1 ? "Select an animation set first." : "No sequence was resolved.";
        if (!row.CanCompare) return "The sequence is not unique in this set.";
        if (row.Clip.Sequence is not { Frames: > 1, LengthSeconds: > 0 } || row.Clip.Sequence.RateScale is <= 0 ||
            row.Clip.Set.Info.TrackBones.Count == 0) return "Missing track or timing information.";
        return null;
    }

    public static double DisplayRate(MotionClip clip) =>
        (clip.Sequence.Frames!.Value - 1) / (double)clip.Sequence.LengthSeconds!.Value;

    public static bool FbxAvailable => File.Exists(FbxTake.Helper);

    public static async Task<MotionImport> ImportAsync(string clean, MotionRow row, string glb, CancellationToken token, int repeats = 1, bool retargetGlb = false)
    {
        bool fbx = Path.GetExtension(glb).Equals(".fbx", StringComparison.OrdinalIgnoreCase);
        if (new FileInfo(glb).Length > 128 * 1024 * 1024) throw new InvalidDataException("Motion file exceeds 128 MiB.");
        var (target, rig, hz) = Reference(clean, row, token);
        if (fbx || retargetGlb)
        {
            var set = target.Set.Info;
            int frames = target.Sequence.Frames!.Value;
            var take = fbx
                ? await FbxTake.SampleAsync(glb, frames, repeats, token).ConfigureAwait(false)
                : GlbTake.Read(await File.ReadAllBytesAsync(glb, token).ConfigureAwait(false), frames, repeats, token);
            var motion = HumanoidRetarget.Convert(take, rig, set.Translation, hz, token, out int mapped);
            var preview = ModelViewerAnimationService.PackCustom(motion.Bake(rig, set), set.TrackBones);
            return new(target, motion, preview)
            {
                Fit = new(fbx ? "FBX" : "GLB", take.Seconds, repeats, mapped, set.Translation.Animates("bip001-pelvis", false))
            };
        }
        return Import(target, rig, hz, await File.ReadAllBytesAsync(glb, token).ConfigureAwait(false));
    }

    internal static MotionImport Import(MotionClip target, AnimationSkeleton rig, float hz, byte[] bytes)
    {
        var set = target.Set.Info;
        var custom = AuthoredMotion.FromGlb(bytes, rig, set.Translation, target.Sequence.Frames!.Value, hz);
        var packed = ModelViewerAnimationService.PackCustom(custom.Bake(rig, set), set.TrackBones);
        return new(target, custom, packed);
    }

    public static byte[] Template(string clean, MotionRow row, CancellationToken token)
    {
        var (target, rig, hz) = Reference(clean, row, token);
        return Template(target, rig, hz);
    }

    internal static byte[] Template(MotionClip target, AnimationSkeleton rig, float hz)
    {
        // A neutral, editable take: export no stock sequence keys.
        using var glb = new GltfBuilder();
        var pose = AnimationGltfWriter.RestPose(rig);
        var set = target.Set.Info;
        var frames = target.Sequence.Frames!.Value;
        AnimationGltfWriter.AddSkeleton(glb, rig, pose, new() { Source = set.Name, Translation = set.Translation });
        glb.AssetExtras["about"] = "Arkive reference pose. Edit the rotations, preserve the root and bake every frame.";
        glb.AssetExtras["frames"] = frames;
        glb.AssetExtras["fps"] = hz;
        var times = glb.AddFloats(Enumerable.Range(0, frames).Select(i => i / hz).ToArray(), "SCALAR", bounds: true);
        var samplers = new JsonArray();
        var channels = new JsonArray();
        for (int bone = 1; bone < pose.Length; bone++)
        {
            var q = pose[bone].Rotation;
            var values = new float[4 * frames];
            for (int i = 0; i < frames; i++) new System.Numerics.Vector4(q.X, q.Y, q.Z, q.W).CopyTo(values.AsSpan(i * 4));
            channels.Add(new JsonObject { ["sampler"] = samplers.Count,
                ["target"] = new JsonObject { ["node"] = bone, ["path"] = "rotation" } });
            samplers.Add(new JsonObject { ["input"] = times, ["output"] = glb.AddFloats(values, "VEC4") });
        }
        glb.AddAnimation(new JsonObject { ["name"] = target.Sequence.Name, ["samplers"] = samplers, ["channels"] = channels });
        return glb.ToGlb();
    }

    internal static (MotionClip Target, AnimationSkeleton Rig, float Hz) Reference(string clean, MotionRow row, CancellationToken token)
    {
        if (Blocker(row) is { } reason) throw new InvalidDataException(reason);
        var target = row.Clip!;
        var set = target.Set.Info;
        int frames = target.Sequence.Frames!.Value;
        if (frames > 3600 || set.TrackBones.Count is < 2 or > 1024 || (long)frames * set.TrackBones.Count > 1_000_000)
            throw new InvalidDataException("This rig or frame count exceeds the custom motion limits.");
        using var package = ExportGame.Open(Path.GetDirectoryName(clean)!).OpenPackageFile(clean);
        var hz = MotionReplacementTrial.SampleRate(package, target);
        if (hz > 240) throw new InvalidDataException("Custom animation supports up to 240 fps.");
        var work = Directory.CreateTempSubdirectory("arkive-reference-").FullName;
        try { return (target, AuthoredMotion.ReferenceRig(package, set, work, token, Path.GetDirectoryName(target.Set.Path)), hz); }
        finally { Directory.Delete(work, true); }
    }

    public static async Task SaveAsync(string clean, MotionRow row, MotionClip? donor, string? glb, string output, CancellationToken token)
    {
        var import = glb == null ? null : await ImportAsync(clean, row, glb, token).ConfigureAwait(false);
        var manifest = await PrepareAsync(clean, row, donor, import, Path.GetFileNameWithoutExtension(output), token).ConfigureAwait(false);
        await WriteAsync(output, manifest, token).ConfigureAwait(false);
    }

    public static async Task<ArkiveModFileManifest> PrepareAsync(string clean, MotionRow row, MotionClip? donor,
        MotionImport? custom, string name, CancellationToken token)
    {
        if (!CanAuthor(row) || row.Clip is not { } target || (donor == null) == (custom == null) ||
            donor != null && !MotionPreview.Compatible(target, donor) ||
            custom != null && !ReferenceEquals(custom.Target, target))
            throw new InvalidDataException("Choose a resolved sequence with an eligible replacement.");
        var asset = await SkeletalMeshStagedUpkService.DescribeMotionAsync(clean, target.Set.Info.Name,
            target.Sequence.Name, donor?.Sequence.Name, token, custom?.Curves, Path.GetDirectoryName(target.Set.Path)).ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow;
        var description = $"{target.Set.Package}: {asset.DisplayName}. Original action events and timing are unchanged." +
            (row.Action.Label.Props > 0 ? $" Also used by {row.Action.Label.Props} interaction records." : "");
        return ArkiveModAuthoringService.CreateManifest(Guid.NewGuid().ToString("N"),
            new(name, "0.1.0", Description: description, Tags: ["animation"]), now, now) with { Assets = [asset] };
    }

    public static Task<ArkiveModFileReadResult> WriteAsync(string output, ArkiveModFileManifest manifest, CancellationToken token) =>
        ArkiveModFileService.WriteAsync(output, manifest, [new(manifest.Assets.Single(), [])], token);

    public static async Task<ArkiveModLibraryEntry> AddAsync(ArkiveModLibrary library, ArkiveModFileManifest manifest)
    {
        var mods = await library.LoadAsync().ConfigureAwait(false);
        var file = library.UniqueFileName(ArkiveModLibrary.SuggestFileName(manifest.Name), mods);
        var written = await WriteAsync(Path.Combine(library.ModsDirectory, file), manifest, CancellationToken.None).ConfigureAwait(false);
        return await library.RegisterWrittenFileAsync(written, ArkiveModOrigin.Created, enabled: false, priority: 0, [], null)
            .ConfigureAwait(false);
    }
}
