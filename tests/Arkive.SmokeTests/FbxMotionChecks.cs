using System.Numerics;
using Arkive.Core.Animations;
using Arkive.Core.Archives;
using Arkive.Core.Extraction;
using Arkive.Core.Meshes;
using Arkive.Core.Mods;
using Arkive.Core.Skills;
using Arkive.Core.Viewer;

namespace Arkive.SmokeTests;

internal static class FbxMotionChecks
{
    // Neutral arm movement, independent of any artist or game animation.
    private static FbxTake Fixture(int frames)
    {
        var bones = new List<FbxJoint>();
        void Add(string name, int parent, Vector3 p) =>
            bones.Add(new("mixamorig:" + name, bones.Count, parent, new(p, Quaternion.Identity)));
        Add("Hips", -1, new(0, 1, 0));
        Add("Spine", 0, new(0, 1.2f, 0));
        Add("Head", 1, new(0, 1.65f, 0));
        foreach (var (side, sign) in new[] { ("Left", 1), ("Right", -1) })
        {
            Add(side + "Arm", 1, new(.2f * sign, 1.5f, 0));
            Add(side + "ForeArm", bones.Count - 1, new(.5f * sign, 1.5f, 0));
            Add(side + "Hand", bones.Count - 1, new(.8f * sign, 1.5f, 0));
            Add(side + "UpLeg", 0, new(.1f * sign, .95f, 0));
            Add(side + "Leg", bones.Count - 1, new(.1f * sign, .5f, 0));
            Add(side + "Foot", bones.Count - 1, new(.1f * sign, .05f, 0));
        }
        var samples = new JointPose[frames][];
        for (int f = 0; f < frames; f++)
        {
            var row = samples[f] = bones.Select(b => b.Rest).ToArray();
            var q = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, .6f * f / (frames - 1));
            row[4] = row[4] with { Rotation = q };
            row[5] = new(row[4].Position + Vector3.Transform(row[5].Position - row[4].Position, q), q);
        }
        return new(bones.ToArray(), samples, 1);
    }

    public static void Verify()
    {
        var take = Fixture(8);
        var names = new[] { "pelvis", "spine", "head", "l-upperarm", "l-forearm", "l-hand", "l-thigh", "l-calf", "l-foot",
            "r-upperarm", "r-forearm", "r-hand", "r-thigh", "r-calf", "r-foot" };
        var list = new List<AnimationBone> { new("root", -1, Quaternion.Identity, Vector3.Zero) };
        foreach (var b in take.Bones)
        {
            var v = b.Rest.Position - (b.Parent < 0 ? Vector3.Zero : take.Bones[b.Parent].Rest.Position);
            list.Add(new("bip001-" + names[b.Id], b.Parent + 1, Quaternion.Identity, new Vector3(v.X, -v.Z, v.Y) * 100));
        }
        var rig = new AnimationSkeleton(list);
        AuthoredMotion Bake(FbxTake sample) =>
            HumanoidRetarget.Convert(sample, rig, new(true, [], []), 30, default, out _);
        void Refuse(Action attempt)
        {
            try { attempt(); }
            catch (InvalidDataException) { return; }
            throw new InvalidOperationException("Accepted a malformed rig.");
        }

        string[][] aliases = [
            take.Bones.Select(b => b.Name).ToArray(),
            names.Select(n => "Bip001 " + n.Replace('-', ' ')).ToArray(),
            ["pelvis", "spine_01", "head", "upperarm_l", "lowerarm_l", "hand_l", "thigh_l", "calf_l", "foot_l",
                "upperarm_r", "lowerarm_r", "hand_r", "thigh_r", "calf_r", "foot_r"]
        ];
        foreach (var variant in aliases)
        {
            var curves = Bake(take with { Bones = take.Bones.Select(b => b with { Name = variant[b.Id] }).ToArray() });
            if (curves.Tracks.Single().Bone != "bip001-l-forearm" || curves.Tracks[0].Positions != null)
                throw new InvalidDataException("Unexpected joint or locked translation.");
        }
        Refuse(() => Bake(take with { Bones = take.Bones[..^1] }));
        Refuse(() => Bake(take with { Bones = [.. take.Bones, take.Bones[4] with { Id = 100 }] }));
        Refuse(() => Bake(take with { Bones = take.Bones.Select(b => b.Id == 4 ? b with { Parent = 10 } : b).ToArray() }));
        Refuse(() => AuthoredMotion.OrderTracks(rig, ["root", "bip001-spine"]));
        Refuse(() => AuthoredMotion.OrderTracks(rig, ["root", "root"]));
        var ordered = AuthoredMotion.OrderTracks(rig, ["root", "bip001-pelvis", "bip001-r-thigh", "bip001-spine", "bip001-head"]);
        if (ordered.Bones[^1].ParentIndex != 3) throw new InvalidDataException("Parent order changed.");
    }

    public static async Task Installed()
    {
        var root = Environment.GetEnvironmentVariable("ARKIVE_ANIMATION_PACKAGES")!;
        var classes = Environment.GetEnvironmentVariable("ARKIVE_FBX_CLASSES")!.Split(',');
        bool skills = Environment.GetEnvironmentVariable("ARKIVE_FBX_SKILLS") == "1";
        var seen = new HashSet<(string, string, string)>();
        foreach (var key in classes)
        {
            var catalogue = AnimationCatalogue.Load(root, key, null);
            var eligible = catalogue.Rows.Where(AnimationWorkshop.CanAuthor);
            var row = skills
                ? eligible.First(r => key switch
                {
                    "BERSERKER_FEMALE" => r.Name.Equals("SK_BrutalImpact_04", StringComparison.OrdinalIgnoreCase),
                    "BARD" => r.Name.Equals("SK_WindOfMusic_Custom_7", StringComparison.OrdinalIgnoreCase),
                    _ => r.Name.StartsWith("SK_", StringComparison.OrdinalIgnoreCase) && r.Clip!.Sequence.Frames is >= 25 and <= 150
                })
                : eligible.FirstOrDefault(r => r.Name.Equals("sc_dance_1", StringComparison.OrdinalIgnoreCase))
                    ?? eligible.First(r => r.Name.StartsWith("sc_", StringComparison.OrdinalIgnoreCase));
            var set = row.Clip!.Set;
            var clean = set.Info.Name.Equals("pc_wr_f_00_ani", StringComparison.OrdinalIgnoreCase)
                ? Environment.GetEnvironmentVariable("ARKIVE_WORKSHOP_REFERENCE") ?? set.Path : set.Path;
            if (!seen.Add((set.Path, set.Info.Name, row.Name))) continue;
            Console.WriteLine($"{key}: {set.Info.Name} / {row.Name}");
            var (target, rig, hz) = AnimationWorkshop.Reference(clean, row, default);
            var fixture = Fixture(target.Sequence.Frames!.Value);
            var curves = HumanoidRetarget.Convert(fixture, rig, set.Info.Translation, hz, default, out int mapped);
            var baked = curves.Bake(rig, set.Info);
            if (mapped != 15 || curves.Tracks.All(t => !t.Bone.Equals("bip001-l-forearm", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("Incomplete arm mapping.");
            var preview = ModelViewerAnimationService.PackCustom(baked, set.Info.TrackBones);
            await RoundTrip(clean, row, new(target, curves, preview));

            if (skills || key != "BERSERKER_FEMALE" || Environment.GetEnvironmentVariable("ARKIVE_FBX_FILE") is not { } file) continue;
            var result = await AnimationWorkshop.ImportAsync(clean, row, file, default, 2);
            Console.WriteLine($"FBX: {result.Fit}, {result.Curves.Tracks.Count} tracks, {result.Curves.Frames} frames");
            await RoundTrip(clean, row, result);
            if (Environment.GetEnvironmentVariable("ARKIVE_FBX_BASELINE") is not { } baseline) continue;
            var expected = AnimationWorkshop.Import(target, rig, hz, File.ReadAllBytes(baseline));
            Compare(expected.Curves.Bake(rig, set.Info), result.Curves.Bake(rig, set.Info));
        }
        Console.WriteLine($"{classes.Length} class entries, {seen.Count} distinct clip targets");
    }

    private static async Task RoundTrip(string clean, MotionRow row, MotionImport result)
    {
        var manifest = await AnimationWorkshop.PrepareAsync(clean, row, null, result, "FBX test", default);
        var dir = Directory.CreateTempSubdirectory("arkive-fbx-test-");
        try
        {
            var mod = await AnimationWorkshop.WriteAsync(Path.Combine(dir.FullName, "test.arkive"), manifest, default);
            var recipe = mod.Manifest.Assets.Single();
            if (recipe.Files.Count != 0 || recipe.Animation?.Custom?.Frames != result.Curves.Frames)
                throw new InvalidDataException("Unexpected packaged motion.");
            var service = new SkeletalMeshStagedUpkService(protectionProvider: ChunkProtectionProviderFactory.CreateWesternGlobal());
            var staged = await service.BuildMotionAsync(clean, recipe.Target.SourcePackageSha256, recipe, dir.FullName,
                default, Path.GetDirectoryName(result.Target.Set.Path));
            using var package = ExportGame.Open(dir.FullName).OpenPackageFile(staged.OutputUpkPath);
            if (MotionReplacementTrial.SampleRate(package, result.Target) != result.Curves.Hz)
                throw new InvalidDataException("Target timing changed.");
        }
        finally { dir.Delete(true); }
    }

    private static void Compare(BakedMotion expected, BakedMotion actual)
    {
        double angle = 0, total = 0;
        float drift = 0;
        int n = 0;
        string worst = "";
        double interior = 0;
        for (int i = 0; i < expected.Tracks.Count; i++)
        {
            var a = expected.Tracks[i];
            var b = actual.Tracks[i];
            if (!a.Bone.StartsWith("bip001-", StringComparison.OrdinalIgnoreCase)) continue;
            for (int f = 0; f < expected.Frames; f++)
            {
                double d = 360 / Math.PI * Math.Acos(Math.Min(1, Math.Abs(Quaternion.Dot(a.Rotations[f], b.Rotations[f]))));
                if (angle < d) worst = $"{a.Bone} frame {f}";
                if (f < expected.Frames - 1) interior = Math.Max(interior, d);
                angle = Math.Max(angle, d);
                total += d;
                drift = Math.Max(drift, Vector3.Distance(a.Positions[f], b.Positions[f]));
                n++;
            }
        }
        Console.WriteLine($"GLB comparison: mean {total / n:F4}°, maximum {angle:F4}° ({worst}), before end {interior:F4}°, {drift:F4} cm");
        if (n == 0 || total / n > .15 || angle > 3 || drift > .25f) throw new InvalidDataException("Unexpected deviation from GLB.");
    }
}
