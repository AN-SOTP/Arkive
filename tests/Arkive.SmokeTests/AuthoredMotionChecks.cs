using System.Numerics;
using Arkive.Core.Animations;
using Arkive.Core.Archives;
using Arkive.Core.Extraction;
using Arkive.Core.Meshes;
using Arkive.Core.Mods;

namespace Arkive.SmokeTests;

internal static class AuthoredMotionChecks
{
    // Original analytical bow and double nod. Only the reference pose, hierarchy and target timing are inputs.
    internal static byte[] Bow(AnimationSkeleton rig, int frames, float rate)
    {
        using var glb = new GltfBuilder();
        var samplers = new JsonArray();
        var channels = new JsonArray();
        int time = glb.AddFloats(Enumerable.Range(0, frames).Select(f => f / rate).ToArray(), "SCALAR", bounds: true);
        var rest = AnimationGltfWriter.RestPose(rig);
        for (int i = 0; i < rig.Bones.Count; i++)
        {
            var bone = rig.Bones[i];
            var (p, q) = rest[i];
            var node = new JsonObject { ["name"] = bone.Name, ["translation"] = GltfBuilder.Numbers(p.X,p.Y,p.Z),
                ["rotation"] = GltfBuilder.Numbers(q.X,q.Y,q.Z,q.W) };
            var children = new JsonArray();
            for (int j = i + 1; j < rig.Bones.Count; j++)
                if (rig.Bones[j].ParentIndex == i) children.Add(j);
            if (children.Count > 0) node["children"] = children;
            glb.AddNode(node);
            float weight = bone.Name.ToLowerInvariant() switch
            {
                "bip001-spine" => 14, "bip001-spine1" => 12, "bip001-spine2" => 9,
                "bip001-neck" => 8, "bip001-head" => 12, _ => 0
            };
            if (weight == 0) continue;
            float[] keys = new float[frames * 4];
            for (int f = 0; f < frames; f++)
            {
                float t = f / (frames - 1f);
                static float Pulse(float x, float start, float end) =>
                    x < start || x > end ? 0 : MathF.Pow(MathF.Sin(MathF.PI * (x - start) / (end - start)), 2);
                float fraction = bone.Name.ToLowerInvariant() is "bip001-neck" or "bip001-head"
                    ? Pulse(t,.55f,.74f) + Pulse(t,.75f,.94f) : Pulse(t,.05f,.54f);
                var rotation = AnimationGltfWriter.Rotation(
                    bone.Rotation * Quaternion.CreateFromAxisAngle(Vector3.UnitZ, -weight * fraction * MathF.PI / 180), false);
                keys[4*f] = rotation.X; keys[4*f+1] = rotation.Y; keys[4*f+2] = rotation.Z; keys[4*f+3] = rotation.W;
            }
            channels.Add(new JsonObject { ["sampler"] = samplers.Count,
                ["target"] = new JsonObject { ["node"] = i, ["path"] = "rotation" } });
            samplers.Add(new JsonObject { ["input"] = time, ["output"] = glb.AddFloats(keys, "VEC4") });
        }
        glb.AddScene("Test", [0]);
        glb.AddAnimation(new JsonObject { ["name"] = "Bow", ["samplers"] = samplers, ["channels"] = channels });
        return glb.ToGlb();
    }

    // Cross-check a known installed sample decoded by the reference ACL tool against UModel's
    // independently produced, 16-bit packed viewer cache. The two paths must agree up to sign.
    private static void Reference(string rawFile, string viewerFile)
    {
        using var decoder = new BinaryReader(File.OpenRead(rawFile));
        using var viewer = new BinaryReader(File.OpenRead(viewerFile));
        int bones = decoder.ReadInt32(), frames = decoder.ReadInt32();
        if (bones != 242 || frames != 116 || decoder.ReadSingle() != 30 ||
            viewer.ReadInt32() != frames || viewer.ReadInt32() != bones) throw new InvalidDataException("Wrong reference.");
        float max = 0;
        for (int i = 0; i < bones; i++)
        {
            int flags = viewer.ReadByte();
            var rotations = new Quaternion[(flags & 1) == 0 ? 1 : frames];
            var positions = new Vector3[(flags & 2) == 0 ? 1 : frames];
            float Q() => viewer.ReadInt16() / 32767f;
            for (int k = 0; k < rotations.Length; k++) rotations[k] = new Quaternion(Q(), Q(), Q(), Q());
            for (int k = 0; k < positions.Length; k++) positions[k] = new Vector3(viewer.ReadSingle(), viewer.ReadSingle(), viewer.ReadSingle());
            for (int f = 0; f < frames; f++)
            {
                decoder.BaseStream.Position = 12 + (f * bones + i) * 40;
                float D() => decoder.ReadSingle();
                var q = MotionCodec.ToStored(new(D(),D(),D(),D()));
                var t = new Vector3(D(),-D(),D());
                var a = Arkive.Core.Viewer.ModelViewerAnimationService.ToViewerRotation(q.X,q.Y,q.Z,q.W,i == 0);
                var b = Arkive.Core.Viewer.ModelViewerAnimationService.ToViewerPosition(t.X,t.Y,t.Z,i == 0);
                var expected = rotations[f % rotations.Length];
                var rotation = new Quaternion(a[0],a[1],a[2],a[3]);
                var error = (rotation - (Quaternion.Dot(rotation,expected) < 0 ? -expected : expected)).Length();
                max = Math.Max(max, error);
                if (!(error < .0001f && Vector3.Distance(new Vector3(b), positions[f % positions.Length]) < .0001f))
                    throw new InvalidDataException($"Reference mismatch on {i}:{f} ({error}).");
            }
        }
        Console.WriteLine($"Verified {bones * frames} ACL/UModel samples, maximum quaternion delta {max:G4}.");
    }

    public static async Task Verify()
    {
        var clean = Environment.GetEnvironmentVariable("ARKIVE_MOTION_CLEAN")!;
        var lab = Environment.GetEnvironmentVariable("ARKIVE_MOTION_LAB")!;
        var rig = AnimationSkeleton.FromPsk(Environment.GetEnvironmentVariable("ARKIVE_MOTION_RIG")!);
        var game = ExportGame.Open(Path.GetDirectoryName(clean)!);
        using var package = game.OpenPackageFile(clean);
        var set = AnimationSetInfo.Read(package, AnimationSetInfo.SetsOf(package).Single(s => s.Name == "pc_wr_f_00_ani").ExportIndex)!;
        if (Environment.GetEnvironmentVariable("ARKIVE_MOTION_REFERENCE") is { } raw)
            Reference(raw, Path.Combine(Environment.GetEnvironmentVariable("ARKIVE_ANIMATION_CACHE")!, "0041.bin"));
        var glb = Bow(rig, 116, 30);
        var authored = AuthoredMotion.FromGlb(glb, rig, set.Translation, 116, 30);
        var baked = authored.Bake(rig, set);
        Vector3 Head(int frame)
        {
            var world = Matrix4x4.Identity;
            for (int b = rig.IndexOf("bip001-head"); b >= 0; b = rig.Bones[b].ParentIndex)
            {
                var track = baked.Tracks[b];
                var p = track.Positions[frame];
                var stored = MotionCodec.ToStored(track.Rotations[frame]);
                world *= Matrix4x4.CreateFromQuaternion(b == 0 ? stored : Quaternion.Conjugate(stored)) *
                    Matrix4x4.CreateTranslation(p.X,-p.Y,p.Z);
            }
            return world.Translation;
        }
        Console.WriteLine($"Head position {Head(0)} → {Head(34)} → {Head(115)}");
        if (Head(0).Z < 100 || Head(34).X < Head(0).X + 10 || Vector3.Distance(Head(0),Head(115)) > .01f)
            throw new InvalidDataException("Bow is not upright, facing forward or settled.");
        var asset = await SkeletalMeshStagedUpkService.DescribeMotionAsync(clean, set.Name, "sc_surprise_1", null, default, authored);
        var now = DateTimeOffset.UtcNow;
        var mod = new ArkiveModFileManifest(ArkiveModFileFormat.FormatId, ArkiveModFileFormat.AnimationFormatVersion,
            Guid.NewGuid().ToString("N"), "Female Warrior - Custom Bow", "0.1.0", null,
            "Custom motion test: /surprised plays an original bow and two nods. Four interactions reuse this action. Use instead of the Encourage test.",
            null, ["animation"], ArkiveModBundleService.WesternGlobalProfile, now, now, "Arkive animation workshop", [asset]);
        var read = await ArkiveModFileService.WriteAsync(Path.Combine(lab, mod.Name + ".arkive"), mod, [new(asset, [])]);
        var service = new SkeletalMeshStagedUpkService(protectionProvider: ChunkProtectionProviderFactory.CreateWesternGlobal());
        var staged = await service.BuildMotionAsync(clean, asset.Target.SourcePackageSha256, read.Manifest.Assets.Single(),
            Path.Combine(lab,"bow"), default);
        using var output = game.OpenPackageFile(staged.OutputUpkPath);
        int id = asset.Target.NativeExportIndex!.Value;
        var before = package.Read(id);
        var after = output.Read(id);
        LevelProperties.Read(before, package.Catalog.Names, out int start);
        if (Environment.GetEnvironmentVariable("ARKIVE_MOTION_REFERENCE") is { } reference)
        {
            var dir = Path.GetDirectoryName(reference)!;
            string acl = Path.Combine(dir, "custom.acl"), decoded = Path.Combine(dir, "custom.bin");
            await File.WriteAllBytesAsync(acl, after[(start + 8)..]);
            using var tool = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                Path.Combine(dir, "Arkive.MotionCodec.exe")) { UseShellExecute = false, CreateNoWindow = true,
                ArgumentList = { acl, decoded, "reference" } })!;
            await tool.WaitForExitAsync();
            if (tool.ExitCode != 0) throw new InvalidDataException("Could not independently decode staged custom motion.");
            var error = MotionCodec.Verify(baked, decoded);
            Console.WriteLine($"Staged motion max error: {error.Degrees:F5} degrees, {error.Centimetres:F5} cm.");
        }
        if (!before.AsSpan(0,start).SequenceEqual(after.AsSpan(0,start)) || before.SequenceEqual(after))
            throw new InvalidDataException("Target metadata or motion mismatch.");
        Console.WriteLine($"Custom {authored.Tracks.Count} curves: {before.Length} → {after.Length} bytes.");
    }
}
