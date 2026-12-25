using System.Numerics;
using Arkive.Core.Proportions;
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
    private static HumanoidTake Fixture(int frames)
    {
        var bones = new List<SourceJoint>();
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

    private static byte[] Glb(string mode = "LINEAR", bool skin = false)
    {
        using var glb = new GltfBuilder();
        var bones = Fixture(2).Bones;
        var matrices = new List<float>();
        var joints = new JsonArray();
        foreach (var b in bones)
        {
            var v = b.Rest.Position - (b.Parent < 0 ? Vector3.Zero : bones[b.Parent].Rest.Position);
            var node = new JsonObject { ["name"] = b.Name, ["translation"] = GltfBuilder.Numbers(v.X, v.Y, v.Z) };
            var children = new JsonArray();
            foreach (var child in bones.Where(x => x.Parent == b.Id)) children.Add(child.Id);
            if (children.Count > 0) node["children"] = children;
            glb.AddNode(node);
            joints.Add(b.Id);
            var p = -b.Rest.Position;
            matrices.AddRange([1,0,0,0, 0,1,0,0, 0,0,1,0, p.X,p.Y,p.Z,1]);
        }
        int root = glb.AddNode(new JsonObject { ["name"] = "Rig", ["children"] = new JsonArray(0) });
        if (skin) glb.AddSkin(new JsonObject { ["joints"] = joints, ["inverseBindMatrices"] = glb.AddFloats(matrices.ToArray(), "MAT4") });
        glb.AddScene("Test", [root]);
        int times = glb.AddFloats([0, 1], "SCALAR", bounds: true);
        var q = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, .6f);
        int values = glb.AddFloats(mode == "CUBICSPLINE"
            ? [0,0,0,0, 0,0,0,1, 0,0,0,0, 0,0,0,0, 0,0,q.Z,q.W, 0,0,0,0]
            : [0,0,0,1, 0,0,q.Z,q.W], "VEC4");
        glb.AddAnimation(new JsonObject
        {
            ["samplers"] = new JsonArray(new JsonObject { ["input"] = times, ["output"] = values, ["interpolation"] = mode }),
            ["channels"] = new JsonArray(new JsonObject { ["sampler"] = 0,
                ["target"] = new JsonObject { ["node"] = 4, ["path"] = "rotation" } })
        });
        return glb.ToGlb();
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
        AuthoredMotion Bake(HumanoidTake sample) =>
            HumanoidRetarget.Convert(sample, rig, new(true, [], []), 30, default, out _);
        void Refuse(Action attempt)
        {
            try { attempt(); }
            catch (InvalidDataException) { return; }
            throw new InvalidOperationException("Accepted a malformed rig.");
        }

        var fitted = GlbTake.Read(Glb(skin: true), 8, 1, default);
        var rounded = GlbContainer.Parse(Glb(skin: true));
        rounded.WriteFloat(rounded.Accessor(0), 0, 15, MathF.BitDecrement(1));
        GlbTake.Read(rounded.ToBytes(), 8, 1, default);
        rounded.WriteFloat(rounded.Accessor(0), 0, 15, .9f);
        Refuse(() => GlbTake.Read(rounded.ToBytes(), 8, 1, default));
        if (fitted.Seconds != 1 || Bake(fitted).Tracks.Single().Bone != "bip001-l-forearm" ||
            fitted.Samples.Where((sample, i) => Vector3.Distance(sample[5].Position, take.Samples[i][5].Position) > 1e-5f).Any())
            throw new InvalidDataException("GLB skin sampling changed the arm motion.");
        var step = GlbTake.Read(Glb("STEP"), 5, 1, default);
        var delayed = GlbContainer.Parse(Glb());
        delayed.WriteFloat(delayed.Accessor(0), 0, 0, .5f);
        var hold = GlbTake.Read(delayed.ToBytes(), 5, 1, default);
        if (hold.Seconds != 1 || hold.Samples[2][4].Rotation != Quaternion.Identity)
            throw new InvalidDataException("Trimmed a GLB lead-in.");
        var loop = GlbTake.Read(Glb("CUBICSPLINE"), 5, 2, default);
        if (step.Samples[3][4].Rotation != Quaternion.Identity || step.Samples[4][4].Rotation.Z < .29f ||
            Math.Abs(loop.Samples[1][4].Rotation.Z - Math.Sin(.15)) > 1e-5 ||
            loop.Samples[1][4] != loop.Samples[3][4] || loop.Samples[4][4].Rotation != Quaternion.Identity)
            throw new InvalidDataException("Unexpected GLB interpolation or loop seam.");
        void RejectGlb(Action<GlbContainer> damage)
        {
            var bad = GlbContainer.Parse(Glb());
            damage(bad);
            Refuse(() => GlbTake.Read(bad.ToBytes(), 8, 1, default));
        }
        RejectGlb(g => g.Json["nodes"]![2]!["children"] = new JsonArray(15));
        RejectGlb(g => g.Json["nodes"]![2]!["scale"] = GltfBuilder.Numbers(1, 2, 1));
        RejectGlb(g => g.Json["animations"]!.AsArray().Add(g.Json["animations"]![0]!.DeepClone()));
        RejectGlb(g => g.Json["buffers"]![0]!["uri"] = "not-embedded.bin");
        RejectGlb(g => g.Json["skins"] = new JsonArray(new JsonObject
            { ["joints"] = new JsonArray(0), ["inverseBindMatrices"] = 0 }));
        RejectGlb(g => g.WriteFloat(g.Accessor(0), 1, 0, 0));
        RejectGlb(g => g.WriteFloat(g.Accessor(1), 0, 0, float.NaN));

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
            var dir = Directory.CreateTempSubdirectory("arkive-glb-test-");
            try
            {
                string path = Path.Combine(dir.FullName, "arm.glb");
                await File.WriteAllBytesAsync(path, Glb(skin: true));
                var imported = await AnimationWorkshop.ImportAsync(clean, row, path, default, retargetGlb: true);
                if (imported.Fit is not { Format: "GLB", Mapped: 15 } || imported.Preview.Length == 0)
                    throw new InvalidDataException("Unexpected GLB retarget result.");
                Compare(baked, imported.Curves.Bake(rig, set.Info));
                await RoundTrip(clean, row, imported);
            }
            finally { dir.Delete(true); }

            if (skills || key != "BERSERKER_FEMALE" || Environment.GetEnvironmentVariable("ARKIVE_FBX_FILE") is not { } file) continue;
            var result = await AnimationWorkshop.ImportAsync(clean, row, file, default, 2);
            Console.WriteLine($"FBX: {result.Fit}, {result.Curves.Tracks.Count} tracks, {result.Curves.Frames} frames");
            await RoundTrip(clean, row, result);
            if (Environment.GetEnvironmentVariable("ARKIVE_FBX_BASELINE") is not { } baseline) continue;
            var expected = AnimationWorkshop.Import(target, rig, hz, File.ReadAllBytes(baseline));
            Compare(expected.Curves.Bake(rig, set.Info), result.Curves.Bake(rig, set.Info));
            // The old standalone test script replaced all accessors but retained an unused, stale
            // skin. Exercise the validated skeleton-only take, separately from a real exported skin.
            var baselineGlb = GlbContainer.Parse(File.ReadAllBytes(baseline));
            baselineGlb.Json.Remove("skins");
            var sampled = GlbTake.Read(baselineGlb.ToBytes(), target.Sequence.Frames.Value, 1, default);
            var retargeted = HumanoidRetarget.Convert(sampled, rig, set.Info.Translation, hz, default, out _);
            Compare(expected.Curves.Bake(rig, set.Info), retargeted.Bake(rig, set.Info));
            var bytes = AnimationWorkshop.Template(target, rig, hz);
            var exported = GlbContainer.Parse(bytes);
            var matrices = exported.Accessor((int)exported.Json["skins"]![0]!["inverseBindMatrices"]!);
            for (int i = 0; i < matrices.Count; i++)
                if (exported.ReadFloat(matrices, i, 15) != 1) throw new InvalidDataException("Non-affine inverse bind.");
            var template = GlbTake.Read(bytes, target.Sequence.Frames.Value, 1, default);
            for (int i = 0; i < template.Bones.Length; i++)
                if (Vector3.Distance(template.Bones[i].Rest.Position, template.Samples[0][i].Position) > .0001f)
                    throw new InvalidDataException("Exported skin differs from the neutral pose.");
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
