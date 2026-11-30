using System.Numerics;
using Arkive.Core.Extraction;

namespace Arkive.SmokeTests;

/// <summary>Exports of animations: the .psa reader, the skeleton reader and the glTF animation writer, on small made-up files.</summary>
internal static class AnimationExportSmokeTests
{
    internal static IReadOnlyList<SmokeTestCase> Cases { get; } =
    [
        new("reads an animation .psa file's bones, sequences and keys and refuses one cut short", TestPsaFile),
        new("writes .psa animations as glTF on a .psk skeleton whose keys, times and rest pose come back", TestAnimationGltf),
    ];

    // Three bones: a root turned a quarter about the game's Z, a child and a grandchild.
    private static readonly string[] BoneNames = ["b_root", "b_spine", "b_head"];

    private static void TestPsaFile()
    {
        var directory = Path.Combine(fixtureDirectory, "animation-psa");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "set.psa");
        File.WriteAllBytes(path, Psa(Keys(), scales: true));
        using (var psa = PsaFile.Open(path))
        {
            Assert(psa.Bones.Select(bone => bone.Name).SequenceEqual(BoneNames), "the bone names did not come back");
            Assert(psa.Sequences.Count == 2 && psa.Sequences[0].Name == "idle" && psa.Sequences[0].FrameCount == 3 && psa.Sequences[0].Rate == 30 &&
                   psa.Sequences[1].Name == "attack" && psa.Sequences[1].FirstRawFrame == 3 && psa.Sequences[1].FrameCount == 2 && psa.Sequences[1].Rate == 15,
                "the sequences did not come back");
            Assert(psa.KeyCount == 5 * BoneNames.Length && psa.HasScaleKeys, "the key count or the scale keys are wrong");
            var attack = psa.ReadKeys(psa.Sequences[1]);
            Assert(attack.Length == 2 * BoneNames.Length * PsaFile.KeyFloats, "a sequence's keys are not one per bone per frame");
            // Frame 1 of the attack is frame 4 of the file; a moving bone's position x is 100 * frame + bone.
            var x = attack[(1 * BoneNames.Length + 1) * PsaFile.KeyFloats];
            Assert(x == 401, "a key was read from the wrong place: " + x);
            Assert(psa.ReadScaleKeys(psa.Sequences[0])!.Where((_, index) => index % PsaFile.ScaleKeyFloats < 3).All(value => value == 1),
                "the scale keys did not come back");
        }

        var whole = File.ReadAllBytes(path);
        File.WriteAllBytes(path, whole.AsSpan(0, whole.Length - 7).ToArray());
        Refused(() => PsaFile.Open(path).Dispose(), "a .psa cut short was opened");
        File.WriteAllBytes(path, Encoding.ASCII.GetBytes("not an animation file at all, just text".PadRight(64)));
        Refused(() => PsaFile.Open(path).Dispose(), "a file that is not a .psa was opened");
        // A file that was refused is not left open.
        File.Delete(path);
    }

    private static void TestAnimationGltf()
    {
        var directory = Path.Combine(fixtureDirectory, "animation-gltf");
        Directory.CreateDirectory(directory);
        var psaPath = Path.Combine(directory, "set.psa");
        var pskPath = Path.Combine(directory, "mesh.psk");
        var keys = Keys();
        File.WriteAllBytes(psaPath, Psa(keys, scales: false));
        File.WriteAllBytes(pskPath, Psk());
        var skeleton = AnimationSkeleton.FromPsk(pskPath, "pkg.mesh");
        Assert(skeleton.Bones.Count == 3 && skeleton.Bones[0].ParentIndex == -1 && skeleton.Bones[2].ParentIndex == 1 && skeleton.IndexOf("B_HEAD") == 2,
            "the skeleton's bones and parents did not come back");

        // Axes: the files' (x, y, z) centimetres are glTF's (x, z, -y) metres.
        var moved = AnimationGltfWriter.Position(new Vector3(100, 200, 300));
        Assert(Near(moved.X, 1) && Near(moved.Y, 3) && Near(moved.Z, -2), "positions are not turned into metres with Y up: " + moved);

        var gltfPath = Path.Combine(directory, "set.gltf");
        AnimationGltfResult result;
        using (var psa = PsaFile.Open(psaPath))
            result = AnimationGltfWriter.WriteSet(psa, skeleton, gltfPath, new AnimationGltfSettings { Source = "pkg.set" });
        Assert(result.GltfPaths.Count == 1 && result.Clips.All(clip => clip.NotWritten is null) && result.TracksWithoutBone.Count == 0 &&
               result.BonesWithoutTrack.Count == 0, "not every clip was written");
        var problems = GltfCheck.File(gltfPath, imagesMustExist: false);
        Assert(problems.Count == 0, "the animation glTF has problems: " + string.Join(" | ", problems));

        var document = JsonNode.Parse(File.ReadAllText(gltfPath))!;
        var buffer = File.ReadAllBytes(GltfBuilder.BufferPath(gltfPath));
        Assert(document["buffers"]![0]!["byteLength"]!.GetValue<long>() == buffer.Length, "the buffer is not the length the file says");
        var nodes = document["nodes"]!.AsArray();
        Assert(nodes.Count == 3 && nodes[0]!["children"]![0]!.GetValue<int>() == 1 && nodes[1]!["children"]![0]!.GetValue<int>() == 2,
            "the bones do not hang from their parents");
        Assert(document["skins"]![0]!["joints"]!.AsArray().Count == 3, "the skin does not name every bone");
        var inverse = Floats(document, buffer, document["skins"]![0]!["inverseBindMatrices"]!.GetValue<int>());
        Assert(inverse.Length == 3 * 16, "there is not one inverse bind matrix per bone");

        // The rest pose is the skeleton's, converted the same way as keys.
        var rest = AnimationGltfWriter.RestPose(skeleton);
        for (var bone = 0; bone < 3; bone++)
        {
            var rotation = nodes[bone]!["rotation"]!.AsArray().Select(value => value!.GetValue<float>()).ToArray();
            var translation = nodes[bone]!["translation"]!.AsArray().Select(value => value!.GetValue<float>()).ToArray();
            Assert(Near(rotation[0], rest[bone].Rotation.X) && Near(rotation[1], rest[bone].Rotation.Y) && Near(rotation[2], rest[bone].Rotation.Z) &&
                   Near(rotation[3], rest[bone].Rotation.W) && Near(translation[0], rest[bone].Position.X) && Near(translation[1], rest[bone].Position.Y) &&
                   Near(translation[2], rest[bone].Position.Z), $"bone {bone}'s rest pose is not the skeleton's");
        }
        // The head's inverse bind matrix undoes the rest pose of the whole chain.
        Matrix4x4 Local(int bone) => Matrix4x4.CreateFromQuaternion(rest[bone].Rotation) * Matrix4x4.CreateTranslation(rest[bone].Position);
        var world = Local(2) * Local(1) * Local(0);
        var undo = new Matrix4x4(inverse[32], inverse[33], inverse[34], inverse[35], inverse[36], inverse[37], inverse[38], inverse[39],
            inverse[40], inverse[41], inverse[42], inverse[43], inverse[44], inverse[45], inverse[46], inverse[47]);
        var identity = world * undo;
        Assert(Near(identity.M11, 1) && Near(identity.M22, 1) && Near(identity.M33, 1) && MathF.Abs(identity.M12) < 1e-5f &&
               MathF.Abs(identity.M41) < 1e-5f && MathF.Abs(identity.M42) < 1e-5f && MathF.Abs(identity.M43) < 1e-5f,
            "the head's inverse bind matrix does not undo its rest pose");

        var animations = document["animations"]!.AsArray();
        Assert(animations.Count == 2 && animations[0]!["name"]!.GetValue<string>() == "idle" && animations[1]!["name"]!.GetValue<string>() == "attack",
            "there is not one animation per sequence");
        var checkedKeys = 0;
        foreach (var (animation, frames, rate, first) in new[] { (animations[0]!, 3, 30f, 0), (animations[1]!, 2, 15f, 3) })
        {
            var samplers = animation["samplers"]!.AsArray();
            foreach (var channel in animation["channels"]!.AsArray())
            {
                var sampler = samplers[channel!["sampler"]!.GetValue<int>()]!;
                var times = Floats(document, buffer, sampler["input"]!.GetValue<int>());
                var values = Floats(document, buffer, sampler["output"]!.GetValue<int>());
                var bone = channel["target"]!["node"]!.GetValue<int>();
                var target = channel["target"]!["path"]!.GetValue<string>();
                Assert(times.Length == frames || times.Length == 1, $"a {target} track has {times.Length} keys for {frames} frames");
                if (times.Length == frames) Assert(Near(times[^1], (frames - 1) / rate), "the last key is not at (frames - 1) / rate seconds");
                for (var key = 0; key < times.Length; key++, checkedKeys++)
                {
                    var stored = ((first + key) * BoneNames.Length + bone) * PsaFile.KeyFloats;
                    if (target == "translation")
                    {
                        var expected = AnimationGltfWriter.Position(new Vector3(keys[stored], keys[stored + 1], keys[stored + 2]));
                        Assert(Near(values[key * 3], expected.X) && Near(values[key * 3 + 1], expected.Y) && Near(values[key * 3 + 2], expected.Z),
                            $"bone {bone}'s position on frame {key} did not come back");
                    }
                    else
                    {
                        var expected = AnimationGltfWriter.Rotation(new Quaternion(keys[stored + 3], keys[stored + 4], keys[stored + 5], keys[stored + 6]), bone == 0);
                        var got = new Quaternion(values[key * 4], values[key * 4 + 1], values[key * 4 + 2], values[key * 4 + 3]);
                        Assert(MathF.Abs(MathF.Abs(Quaternion.Dot(expected, got)) - 1) < 1e-5f, $"bone {bone}'s rotation on frame {key} did not come back");
                    }
                }
            }
        }
        Assert(checkedKeys > 10, "too few keys were written to check");
        // The head stays at its rest pose in the idle, so it has no channel there.
        Assert(animations[0]!["channels"]!.AsArray().All(channel => channel!["target"]!["node"]!.GetValue<int>() != 2),
            "a track that equals the rest pose was written");
        Assert(AnimationSkeletonAgreement.Compare(gltfPath, gltfPath).Agrees, "a skeleton does not agree with itself");

        // One file per sequence, and a set that takes positions from the mesh writes none for the other bones.
        var clips = Path.Combine(directory, "clips");
        Directory.CreateDirectory(clips);
        using (var psa = PsaFile.Open(psaPath))
            result = AnimationGltfWriter.WriteClips(psa, skeleton, clips, new AnimationGltfSettings { Translation = new AnimationTranslationRule(true, [], []) });
        Assert(result.GltfPaths.Count == 2 && result.GltfPaths.All(path => GltfCheck.File(path, imagesMustExist: false).Count == 0),
            "the per-sequence files are missing or have problems");
        var attack = JsonNode.Parse(File.ReadAllText(Path.Combine(clips, "attack.gltf")))!;
        Assert(attack["animations"]![0]!["channels"]!.AsArray().All(channel =>
                channel!["target"]!["path"]!.GetValue<string>() != "translation" || channel["target"]!["node"]!.GetValue<int>() == 0),
            "a rotation-only set moved a bone other than the first");
    }

    // Five frames (idle 3, attack 2) of three bones. The root and spine move (position x = 100 * frame + bone) and
    // the spine turns more each frame; the head stays at its rest pose in the idle and moves in the attack.
    private static float[] Keys()
    {
        var keys = new List<float>();
        for (var frame = 0; frame < 5; frame++)
        for (var bone = 0; bone < 3; bone++)
        {
            var (position, rotation) = RestOf(bone);
            if (bone < 2 || frame >= 3) position = new Vector3(100 * frame + bone, position.Y + frame, position.Z);
            if (bone == 1) rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitX, 0.2f * frame);
            keys.AddRange([position.X, position.Y, position.Z, rotation.X, rotation.Y, rotation.Z, rotation.W, frame]);
        }
        return keys.ToArray();
    }

    private static (Vector3 Position, Quaternion Rotation) RestOf(int bone) => bone switch
    {
        0 => (Vector3.Zero, Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 2)),
        1 => (new Vector3(0, 0, 50), Quaternion.Identity),
        _ => (new Vector3(10, -5, 30), Quaternion.CreateFromAxisAngle(Vector3.UnitY, 0.3f)),
    };

    private static byte[] Psa(float[] keys, bool scales)
    {
        using var stream = new MemoryStream();
        Chunk(stream, "ANIMHEAD", 0, 0, _ => { });
        Chunk(stream, "BONENAMES", 120, 3, writer =>
        {
            for (var bone = 0; bone < 3; bone++) Bone(writer, BoneNames[bone], 0, Vector3.Zero, Quaternion.Identity);
        });
        Chunk(stream, "ANIMINFO", 168, 2, writer =>
        {
            Sequence(writer, "idle", 30, 0, 3);
            Sequence(writer, "attack", 15, 3, 2);
        });
        Chunk(stream, "ANIMKEYS", 32, keys.Length / 8, writer =>
        {
            foreach (var value in keys) writer.Write(value);
        });
        if (scales)
            Chunk(stream, "SCALEKEYS", 16, keys.Length / 8, writer =>
            {
                for (var key = 0; key < keys.Length / 8; key++)
                {
                    writer.Write(1f); writer.Write(1f); writer.Write(1f); writer.Write(0f);
                }
            });
        return stream.ToArray();
    }

    private static byte[] Psk()
    {
        using var stream = new MemoryStream();
        Chunk(stream, "ACTRHEAD", 0, 0, _ => { });
        Chunk(stream, "PNTS0000", 12, 1, writer => writer.Write(new byte[12]));
        Chunk(stream, "REFSKELT", 120, 3, writer =>
        {
            for (var bone = 0; bone < 3; bone++)
            {
                var (position, rotation) = RestOf(bone);
                Bone(writer, BoneNames[bone], bone == 0 ? 0 : bone - 1, position, rotation);
            }
        });
        return stream.ToArray();
    }

    private static void Chunk(Stream stream, string id, int size, int count, Action<BinaryWriter> body)
    {
        using var writer = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: true);
        writer.Write(Fixed(id, 20));
        writer.Write(20100422);
        writer.Write(size);
        writer.Write(count);
        body(writer);
    }

    private static void Bone(BinaryWriter writer, string name, int parent, Vector3 position, Quaternion rotation)
    {
        writer.Write(Fixed(name, 64));
        writer.Write(0);
        writer.Write(0);
        writer.Write(parent);
        writer.Write(rotation.X); writer.Write(rotation.Y); writer.Write(rotation.Z); writer.Write(rotation.W);
        writer.Write(position.X); writer.Write(position.Y); writer.Write(position.Z);
        writer.Write(0f);
        writer.Write(0f); writer.Write(0f); writer.Write(0f);
    }

    private static void Sequence(BinaryWriter writer, string name, float rate, int first, int frames)
    {
        writer.Write(Fixed(name, 64));
        writer.Write(Fixed("none", 64));
        writer.Write(3);
        writer.Write(0); writer.Write(0); writer.Write(0);
        writer.Write(1f);
        writer.Write((float)frames);
        writer.Write(rate);
        writer.Write(0);
        writer.Write(first);
        writer.Write(frames);
    }

    private static byte[] Fixed(string text, int length)
    {
        var bytes = new byte[length];
        Encoding.ASCII.GetBytes(text).CopyTo(bytes, 0);
        return bytes;
    }

    private static void Refused(Action open, string message)
    {
        try
        {
            open();
        }
        catch (InvalidDataException)
        {
            return;
        }
        throw new InvalidOperationException(message);
    }

    private static float[] Floats(JsonNode document, byte[] buffer, int accessorIndex)
    {
        var accessor = document["accessors"]![accessorIndex]!;
        var view = document["bufferViews"]![accessor["bufferView"]!.GetValue<int>()]!;
        var width = accessor["type"]!.GetValue<string>() switch { "SCALAR" => 1, "VEC3" => 3, "VEC4" => 4, "MAT4" => 16, var other => throw new InvalidDataException(other) };
        var start = (view["byteOffset"]?.GetValue<int>() ?? 0) + (accessor["byteOffset"]?.GetValue<int>() ?? 0);
        var values = new float[accessor["count"]!.GetValue<int>() * width];
        for (var index = 0; index < values.Length; index++) values[index] = BitConverter.ToSingle(buffer, start + index * 4);
        return values;
    }

    private static bool Near(float value, float expected) => MathF.Abs(value - expected) <= 1e-5f + MathF.Abs(expected) * 1e-5f;
}
