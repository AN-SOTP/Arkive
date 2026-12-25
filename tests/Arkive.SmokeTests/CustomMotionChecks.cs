using System.Numerics;
using Arkive.Core.Animations;
using Arkive.Core.Extraction;
using Arkive.Core.Proportions;
using Arkive.Core.Skills;
using Arkive.Core.Viewer;

namespace Arkive.SmokeTests;

internal static class CustomMotionChecks
{
    // Independent hinge rig; node indices intentionally differ from reference track indices.
    private static byte[] Fixture(string change)
    {
        using var glb = new GltfBuilder();
        var times = glb.AddFloats([0, change == "time" ? .2f : .5f, 1], "SCALAR", bounds: true);
        var pos = glb.AddFloats([0,0,0, .25f,.5f,-.1f, 0,0,0], "VEC3");
        var rot = glb.AddFloats([0,0,0,1, 0,-.6f,0,change == "rotation" ? 0 : .8f, 0,0,0,-1], "VEC4");
        glb.AddNode(new JsonObject { ["name"] = change == "duplicate" ? "Root" : "Hinge",
            ["translation"] = GltfBuilder.Numbers(0, change == "rest" ? .5f : 1, 0) });
        glb.AddNode(new JsonObject { ["name"] = "Root", ["children"] = change == "hierarchy" ? new JsonArray() : new JsonArray(0) });
        glb.AddScene("Fixture", [1]);
        glb.AddAnimation(new JsonObject
        {
            ["name"] = "Test",
            ["samplers"] = new JsonArray(new JsonObject { ["input"] = times, ["output"] = pos },
                new JsonObject { ["input"] = times, ["output"] = rot }),
            ["channels"] = new JsonArray(
                new JsonObject { ["sampler"] = 0, ["target"] = new JsonObject { ["node"] = change == "locked" ? 0 : 1, ["path"] = "translation" } },
                new JsonObject { ["sampler"] = 1, ["target"] = new JsonObject { ["node"] = 0, ["path"] = "rotation" } })
        });
        return glb.ToGlb();
    }

    public static void Verify()
    {
        var rig = new AnimationSkeleton([new("Root", -1, Quaternion.Identity, Vector3.Zero),
            new("Hinge", 0, Quaternion.Identity, new(0, 0, 100))]);
        var rule = new AnimationTranslationRule(true, [], []);
        var take = new AnimationSequenceInfo("sample", 3, 1, 1, []);
        var info = new AnimationSetInfo("sample", 1, null, true, true, ["Root","Hinge"], [], [], [take]);
        var target = new MotionClip(new MotionSet("sample", "file", info), take);
        var doc = GlbContainer.Parse(AnimationWorkshop.Template(target, rig, 2));
        var rotation = doc.Accessor((int)doc.Json["animations"]![0]!["samplers"]![0]!["output"]!);
        doc.WriteFloat(rotation, 1, 1, -.6f);
        doc.WriteFloat(rotation, 1, 3, .8f);
        var imported = AnimationWorkshop.Import(target, rig, 2, doc.ToBytes());
        var root = SmokeTestEnvironment.fixtureDirectory;
        var original = Path.Combine(root, "original.bin");
        var cache = new ModelViewerAnimationSet("sample", root, info.TrackBones, [new("sample", "Emote", 3, 2, "original.bin")]);
        File.WriteAllBytes(original, imported.Preview);
        string path;
        using (var preview = new MotionPreview.Custom(cache, "rest.json", target, imported))
        {
            path = Path.Combine(root, preview.Offer.InitialFile!);
            if (preview.Offer.Set.Animations.Count != 2 || cache.Animations.Count != 1 || path == original ||
                !File.ReadAllBytes(path).SequenceEqual(imported.Preview) || imported.Curves.Tracks.Single().Bone != "Hinge")
                throw new InvalidDataException("Wrong replacement in preview.");
        }
        if (File.Exists(path) || !File.Exists(original)) throw new InvalidDataException("Preview lifetime error.");
        var clip = BakedMotionReader.Read(Fixture("valid"), rig, rule, 3, 2);
        var packed = Arkive.Core.Viewer.ModelViewerAnimationService.PackCustom(clip, ["Root", "Hinge"]);
        using var reader = new BinaryReader(new MemoryStream(packed));
        if (reader.ReadInt32() != 3 || reader.ReadInt32() != 2 || reader.ReadByte() != 2)
            throw new InvalidDataException("Custom root track is not packed as expected.");
        reader.BaseStream.Position += 8 + 12;
        if (Math.Abs(reader.ReadSingle() - .25f) > .0001f || Math.Abs(reader.ReadSingle() - .5f) > .0001f ||
            Math.Abs(reader.ReadSingle() - .1f) > .0001f)
            throw new InvalidDataException("Root position was not converted to viewer coordinates.");
        reader.BaseStream.Position += 12;
        if (reader.ReadByte() != 1) throw new InvalidDataException("Missing moving hinge.");
        reader.BaseStream.Position += 8 + 2;
        if (Math.Abs(reader.ReadInt16() / 32767f + .6f) > .0001f)
            throw new InvalidDataException("Incorrect hinge rotation after packing.");
        if (clip.Tracks[0].Positions[1] != new Vector3(25, 10, 50) ||
            clip.Tracks[1].Positions[0] != new Vector3(0, 0, 100) ||
            Math.Abs(clip.Tracks[1].Rotations[1].Z - .6f) > 1e-6f || clip.Tracks[1].Rotations[2].W < 0)
            throw new InvalidDataException("Expected the authored keys in reference order with continuous signs.");
        foreach (var change in new[] { "duplicate", "rest", "hierarchy", "time", "rotation", "locked" })
        {
            try { BakedMotionReader.Read(Fixture(change), rig, rule, 3, 2); }
            catch (InvalidDataException) { continue; }
            throw new InvalidDataException("Did not reject: " + change);
        }
    }
}
