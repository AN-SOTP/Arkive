using System.Numerics;
using Arkive.Core.Extraction;

namespace Arkive.SmokeTests;

/// <summary>Exports of cutscenes.</summary>
internal static class CutsceneExportSmokeTests
{
    internal static IReadOnlyList<SmokeTestCase> Cases { get; } =
    [
        new("reads a cutscene curve as the engine does: held, straight and curved keys, and the old tangent rule", TestCutsceneCurves),
        new("turns cutscene rotation keys and moves relative to the start the way the engine does", TestCutsceneMotion),
        new("writes a cutscene's cameras and moving actors as a glTF that checks out, in the map export's space", TestCutsceneGltf),
        new("writes a cutscene as JSON with its key times kept and what it leaves out written down", TestCutsceneJson),
    ];

    private static void TestCutsceneCurves()
    {
        var curve = Curve(1, (0f, [0f], MatineeCurve.Constant), (1f, [4f], MatineeCurve.Linear), (3f, [8f], "CIM_CurveAuto"), (5f, [0f], MatineeCurve.Linear));
        Assert(curve.Evaluate(-1)[0] == 0 && curve.Evaluate(0.99f)[0] == 0, "a held key does not hold its value until the next key");
        Assert(curve.Evaluate(1)[0] == 4 && Math.Abs(curve.Evaluate(2)[0] - 6) < 1e-5f, "a straight key does not go straight to the next");
        // A curved key with flat tangents eases in and out: a quarter of the way along it is 15.625% of the way there.
        Assert(Math.Abs(curve.Evaluate(3.5f)[0] - (8 - 8 * 0.15625f)) < 1e-4f, "a curved key is not a cubic through its tangents: " + curve.Evaluate(3.5f)[0]);
        Assert(curve.Evaluate(9)[0] == 0, "after the last key the curve does not keep its value");

        // Tangents count per second of the gap, except with the old rule where they are taken as they are.
        var sloped = new MatineeCurve(1, MatineeCurve.DefaultMethod, [new(0, [0], [0], [5], "CIM_CurveUser"), new(2, [10], [5], [0], "CIM_CurveUser")]);
        Assert(Math.Abs(sloped.Evaluate(1)[0] - 5) < 1e-5f && Math.Abs(sloped.Evaluate(0.5f)[0] - 2.5f) < 1e-5f, "a curve whose tangents match its slope is not a straight line");
        var broken = sloped with { Method = MatineeCurve.BrokenTangentMethod };
        Assert(Math.Abs(broken.Evaluate(1)[0] - 5) < 1e-5f && Math.Abs(broken.Evaluate(0.5f)[0] - sloped.Evaluate(0.5f)[0]) > 0.1f,
            "the old tangent rule is not told apart");
        Assert(new MatineeCurve(3, MatineeCurve.DefaultMethod, []).Evaluate(1).SequenceEqual([0f, 0f, 0f]), "a curve without keys is not zero");
        Assert(MatineeCurve.ModeName("cim_curveautoclamped") == "CIM_CurveAutoClamped" && MatineeCurve.ModeName("cim_other") is null,
            "interpolation modes are not given their engine names");

        var times = CutsceneGltf.SampleTimes(1.05f, 10, [0.333f, 0.5f, 7f]);
        Assert(times[0] == 0 && times[^1] == 1.05f && times.Contains(0.333f) && times.Contains(0.5f) && !times.Contains(7f) &&
               times.Zip(times.Skip(1)).All(pair => pair.First < pair.Second),
            "the scene's reading times are not an even grid with its keys and its end, in order: " + string.Join(',', times));
    }

    private static void TestCutsceneMotion()
    {
        // Rotation keys are degrees as (roll, pitch, yaw), cut to whole rotator units.
        var euler = MatineeMotion.EulerRotation([10f, 30f, 45f]);
        var rotator = ZoneMapSceneBuilder.Rotation(((int)(30 * 65536f / 360), (int)(45 * 65536f / 360), (int)(10 * 65536f / 360)));
        Assert(Same(euler, rotator), "a rotation key is not turned as the engine turns a rotator");
        var forward = Vector3.TransformNormal(Vector3.UnitX, MatineeMotion.EulerRotation([0f, 0f, 90f]));
        Assert(Vector3.Distance(forward, Vector3.UnitY) < 1e-4f, "a yaw of 90 degrees does not face +Y: " + forward);

        // Relative to the start: a key 100 forward, for an actor standing at (10, 20, 30) turned to face +Y, is 100 along +Y.
        var move = Move([(0f, Vector3.Zero, Vector3.Zero, MatineeCurve.Linear), (1f, new Vector3(100, 0, 0), Vector3.Zero, MatineeCurve.Linear)], MatineeMove.RelativeToInitial);
        var actor = Actor("interpactor", 1, new Vector3(10, 20, 30), yaw: 16384);
        var placed = MatineeMotion.Placed(actor);
        var start = MatineeMotion.World(move, placed, Matrix4x4.Identity, Matrix4x4.Identity, 0);
        var end = MatineeMotion.World(move, placed, Matrix4x4.Identity, Matrix4x4.Identity, 1);
        Assert(Vector3.Distance(start.Translation, new Vector3(10, 20, 30)) < 1e-3f && Vector3.Distance(end.Translation, new Vector3(10, 120, 30)) < 1e-3f,
            $"a move relative to the start is not taken from where the actor stands: {start.Translation} then {end.Translation}");
        var world = MatineeMotion.World(move with { Frame = MatineeMove.World }, placed, Matrix4x4.Identity, Matrix4x4.Identity, 1);
        Assert(Vector3.Distance(world.Translation, new Vector3(100, 0, 0)) < 1e-3f, "a move in the level's frame is not placed by its keys alone");

        var lookup = move with { Lookup = [new(null, 0), new("other", 1)] };
        Assert(MatineeMotion.WhyNotFollowed(new MatineeTrack("interptrackmove", "m", 1, "move", true, null, false) { Move = lookup })?.Contains("other") == true,
            "a key that takes its place from another group's actor is followed");
    }

    private static void TestCutsceneGltf()
    {
        var directory = Path.Combine(fixtureDirectory, "cutscene-gltf");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "scene.gltf");
        var matinee = SampleMatinee();
        var result = CutsceneGltf.Write(matinee, path, 30) ?? throw new InvalidOperationException("No glTF was written for a scene with actors.");
        var problems = GltfCheck.File(path, imagesMustExist: false);
        Assert(problems.Count == 0, "the cutscene glTF has problems: " + string.Join(" | ", problems));
        Assert(result is { Nodes: 5, Cameras: 1, Animated: 5 }, $"the scene's actors were not all written: {result}");
        Assert(result.NotFollowed.Any(note => note.Contains("Aim") && note.Contains("Box")) && result.NotFollowed.All(note => !note.StartsWith("Cam:", StringComparison.Ordinal)),
            "a rotation that faces another group is not written down as left out: " + string.Join(" | ", result.NotFollowed));

        var document = JsonNode.Parse(File.ReadAllText(path))!;
        var buffer = File.ReadAllBytes(GltfBuilder.BufferPath(path));
        var nodes = document["nodes"]!.AsArray();
        int NodeNamed(string name) => nodes.Select((node, index) => (node, index)).First(pair => pair.node!["name"]!.GetValue<string>() == name).index;
        var animation = document["animations"]![0]!;
        float[] Read(int accessor)
        {
            var item = document["accessors"]![accessor]!;
            var view = document["bufferViews"]![item["bufferView"]!.GetValue<int>()]!;
            var width = item["type"]!.GetValue<string>() switch { "SCALAR" => 1, "VEC3" => 3, _ => 4 };
            var values = new float[item["count"]!.GetValue<int>() * width];
            Buffer.BlockCopy(buffer, view["byteOffset"]!.GetValue<int>(), values, 0, values.Length * 4);
            return values;
        }
        (float[] Times, float[] Values) Channel(int node, string channelPath)
        {
            var channel = animation["channels"]!.AsArray().FirstOrDefault(item => item!["target"]!["node"]!.GetValue<int>() == node && item["target"]!["path"]!.GetValue<string>() == channelPath)
                          ?? throw new InvalidOperationException($"Node {node} has no {channelPath} channel.");
            var sampler = animation["samplers"]![channel["sampler"]!.GetValue<int>()]!;
            return (Read(sampler["input"]!.GetValue<int>()), Read(sampler["output"]!.GetValue<int>()));
        }
        Vector3 At(float[] values, int index) => new(values[index * 3], values[index * 3 + 1], values[index * 3 + 2]);

        // The camera: placed at (x, z, y) / 100, moving from (100, 200, 300) to (1100, 200, 300) over two seconds.
        var camera = NodeNamed("Cam");
        var placed = nodes[camera]!["translation"]!.AsArray().Select(value => value!.GetValue<float>()).ToArray();
        Assert(placed.SequenceEqual([1f, 3f, 2f]), "the camera is not placed at (x, z, y) / 100: " + string.Join(',', placed));
        var extras = nodes[camera]!["extras"]!;
        Assert(extras["unrealLocation"]!.AsArray().Select(value => value!.GetValue<float>()).SequenceEqual([100f, 200f, 300f]) && extras["unrealMatrix"]!.AsArray().Count == 16,
            "the camera's node does not keep the engine's own placement");
        var (times, moves) = Channel(camera, "translation");
        Assert(times.Contains(2f) && times.Contains(1.5f) && times.Contains(1.499f) && times[^1] == 3f,
            "the animation is not read off at every key and the scene's end: " + string.Join(',', times));
        var second = Array.IndexOf(times, 1f);
        Assert(Vector3.Distance(At(moves, second), new Vector3(6, 3, 2)) < 1e-4f, "the camera is not half way along its path after one second: " + At(moves, second));
        Assert(Vector3.Distance(At(moves, times.Length - 1), new Vector3(11, 3, 2)) < 1e-4f, "the camera does not stay at its last key after it");

        // It faces +X at the start and has turned to face game +Y (scene +Z) at its last key; the lens looks down its -Z.
        var lensNode = nodes[nodes[camera]!["children"]![0]!.GetValue<int>()]!;
        var lens = Quaternion(lensNode["rotation"]!);
        var (_, turns) = Channel(camera, "rotation");
        Vector3 Looking(int index) =>
            Vector3.Transform(-Vector3.UnitZ, System.Numerics.Quaternion.Concatenate(lens, new(turns[index * 4], turns[index * 4 + 1], turns[index * 4 + 2], turns[index * 4 + 3])));
        var last = Array.IndexOf(times, 2f);
        Assert(Vector3.Distance(Looking(0), Vector3.UnitX) < 1e-4f && Vector3.Distance(Looking(last), Vector3.UnitZ) < 1e-4f,
            $"the camera does not look where the game's camera looks: {Looking(0)} then {Looking(last)}");
        var lensCamera = document["cameras"]![lensNode["camera"]!.GetValue<int>()]!;
        var yfov = lensCamera["perspective"]!["yfov"]!.GetValue<float>();
        Assert(Math.Abs(yfov - 2 * Math.Atan(Math.Tan(Math.PI / 6) / (16 / 9.0))) < 1e-5 && lensCamera["extras"]!["fovAngle"]!.GetValue<float>() == 60,
            "the lens does not take the view angle the scene starts with, made vertical: " + yfov);

        // The box moves relative to where it stands and jumps at its held key; the effect fixed to the camera rides along.
        var (boxTimes, boxMoves) = Channel(NodeNamed("Box"), "translation");
        Assert(Vector3.Distance(At(boxMoves, Array.IndexOf(boxTimes, 1.499f)), new Vector3(0.1f, 0.3f, 0.2f)) < 1e-4f &&
               Vector3.Distance(At(boxMoves, Array.IndexOf(boxTimes, 1.5f)), new Vector3(0.1f, 0.3f, 1.2f)) < 1e-4f,
            "a held key does not hold until the next and then jump");
        var (_, effect) = Channel(NodeNamed("Fx"), "translation");
        Assert(Vector3.Distance(At(effect, second), new Vector3(6, 4, 2)) < 1e-4f, "an actor fixed to the camera does not move with it: " + At(effect, second));
        Assert(animation["channels"]!.AsArray().Count(item => item!["target"]!["node"]!.GetValue<int>() == NodeNamed("Aim")) == 1,
            "a track that faces another group still writes a rotation");
        var still = NodeNamed("Still");
        Assert(animation["channels"]!.AsArray().All(item => item!["target"]!["node"]!.GetValue<int>() != still) &&
               nodes[still]!["translation"]!.AsArray().Select(value => value!.GetValue<float>()).SequenceEqual([5f, 0f, 0f]),
            "an actor its track holds in one place is animated, or not put where the track holds it");
        Assert(document["asset"]!["extras"]!["cuts"]![0]!["targetCamGroup"]!.GetValue<string>() == "Cam", "the director's cuts are not kept");

        // A scene with no actor placed in its level gives no file.
        Assert(CutsceneGltf.Write(matinee with { Groups = [matinee.Groups.First(group => group.Name == "Player")] }, Path.Combine(directory, "empty.gltf")) is null &&
               !File.Exists(Path.Combine(directory, "empty.gltf")), "a scene without placed actors wrote a glTF");
    }

    private static void TestCutsceneJson()
    {
        var matinee = SampleMatinee();
        var cast = CutsceneCast.Merge([
            new CutsceneCast(["chars.body"], [], ["anims.set"], [new("anims.set", "walk", "anims.walk")], [], [], ["sounds.boom"], [], []),
            new CutsceneCast(["CHARS.BODY"], [], [], [new("anims.set", "walk", "anims.walk"), new("anims.set", "run", null)], [], [], [], [], []),
        ]);
        Assert(cast.SkeletalMeshes.Count == 1 && cast.AnimSequences.Count == 2 && cast.AnimSequences.Single(item => item.Sequence == "run").Object is null,
            "a cast lists a mesh or animation twice, or loses one that was not found");
        var json = CutsceneExporter.ToJson(matinee, cast, new CutsceneGltfResult(4, 3, 1, ["Aim: faces another group"]), "scene.gltf");
        var text = json.ToJsonString(ExportJson.Indented);
        var back = JsonNode.Parse(text)!;
        var points = back["matinee"]!["groups"]![0]!["tracks"]![0]!["move"]!["position"]!["points"]!.AsArray();
        Assert(points.Select(point => point!["time"]!.GetValue<float>()).SequenceEqual([0f, 2f]) &&
               points[1]!["value"]!.AsArray().Select(value => value!.GetValue<float>()).SequenceEqual([1100f, 200f, 300f]) &&
               points[1]!["mode"]!.GetValue<string>() == MatineeCurve.Linear,
            "a key's time, value or mode did not come through the JSON unchanged");
        var notRead = back["notRead"]!.AsArray().Select(note => note!.GetValue<string>()).ToArray();
        Assert(notRead.Any(note => note.Contains("Player") && note.Contains("fills it in")) && notRead.Any(note => note.StartsWith("glTF: Aim", StringComparison.Ordinal)),
            "what the scene leaves out is not written down: " + string.Join(" | ", notRead));
        Assert(back["gltf"]!["file"]!.GetValue<string>() == "scene.gltf" && back["cast"]!["animSequences"]!.AsArray().Count == 2 &&
               back["matinee"]!["groups"]![0]!["actors"]![0]!["fovAngle"]!.GetValue<float>() == 90 && !text.Contains("\"base\": null", StringComparison.Ordinal),
            "the JSON does not carry the glTF, the cast and the camera, or writes empty values");
    }

    // A scene of three seconds: a camera that moves and turns, a box that jumps relative to where it stands, an
    // effect fixed to the camera, an actor that faces another group, a group the game fills in, and the director's cut.
    private static Matinee SampleMatinee()
    {
        var camera = Actor("cameraactor", 10, new Vector3(100, 200, 300)) with { FovAngle = 90, AspectRatio = 16 / 9f };
        var cameraMove = Move([(0f, new Vector3(100, 200, 300), Vector3.Zero, MatineeCurve.Linear), (2f, new Vector3(1100, 200, 300), new Vector3(0, 0, 90), MatineeCurve.Linear)],
            MatineeMove.World);
        var fov = new MatineeTrack("interptrackfloatprop", "fov", 12, "float", true, "FOVAngle", false)
        {
            Drives = "fovangle",
            Curve = Curve(1, (0f, [60f], MatineeCurve.Linear), (2f, [80f], MatineeCurve.Linear)),
        };
        var box = Actor("interpactor", 20, new Vector3(10, 20, 30), yaw: 16384);
        var boxMove = Move([(0f, Vector3.Zero, Vector3.Zero, MatineeCurve.Constant), (1.5f, new Vector3(100, 0, 0), Vector3.Zero, MatineeCurve.Linear)], MatineeMove.RelativeToInitial);
        var effect = Actor("emitter", 30, new Vector3(100, 200, 400)) with { Base = camera.Name, BaseExportIndex = camera.ExportIndex, HardAttach = true, BaseActor = camera };
        var aim = Actor("interpactor", 40, new Vector3(0, 0, 0));
        var aimMove = Move([(0f, Vector3.Zero, Vector3.Zero, MatineeCurve.Linear), (1f, new Vector3(0, 0, 50), Vector3.Zero, MatineeCurve.Linear)], MatineeMove.World) with
        {
            RotationMode = MatineeMove.LookAtGroupMode,
            LookAtGroup = "Box",
        };
        var held = Actor("interpactor", 50, Vector3.Zero);
        var heldMove = Move([(0f, new Vector3(500, 0, 0), Vector3.Zero, MatineeCurve.Linear), (2f, new Vector3(500, 0, 0), Vector3.Zero, MatineeCurve.Linear)], MatineeMove.World);
        MatineeTrack MoveTrack(int index, MatineeMove move) => new("interptrackmove", "move" + index, index, "move", true, null, false) { Move = move };
        return new Matinee("lv_test_scene01", "efseqact_matinee_0", 1, "efseqact_matinee", 3f, 1f, false)
        {
            Data = "interpdata_0",
            Groups =
            [
                new MatineeGroup("Cam", "interpgroup", 2, false, false) { Actors = [camera], Tracks = [MoveTrack(11, cameraMove), fov] },
                new MatineeGroup("Box", "interpgroup", 3, false, false) { Actors = [box], Tracks = [MoveTrack(21, boxMove)] },
                new MatineeGroup("Fx", "interpgroup", 4, false, false) { Actors = [effect] },
                new MatineeGroup("Aim", "interpgroup", 5, false, false) { Actors = [aim], Tracks = [MoveTrack(41, aimMove)] },
                new MatineeGroup("Still", "interpgroup", 8, false, false) { Actors = [held], Tracks = [MoveTrack(51, heldMove)] },
                new MatineeGroup("Player", "interpgroup", 6, false, false) { Unbound = "its variable names no actor in the level; the game fills it in when the scene plays" },
                new MatineeGroup("DirGroup", "interpgroupdirector", 7, true, false)
                {
                    Tracks = [new MatineeTrack("interptrackdirector", "cuts", 71, "director", true, null, false) { Keys = [new JsonObject { ["time"] = 0f, ["targetCamGroup"] = "Cam" }] }],
                },
            ],
        };
    }

    private static MatineeActor Actor(string actorClass, int index, Vector3 location, int yaw = 0) =>
        new(actorClass, actorClass + "_" + index, index, [location.X, location.Y, location.Z], [0, yaw, 0], [1, 1, 1]);

    private static MatineeMove Move((float Time, Vector3 Position, Vector3 Euler, string Mode)[] keys, string frame) =>
        new(new MatineeCurve(3, MatineeCurve.DefaultMethod, keys.Select(key => new MatineeCurvePoint(key.Time, [key.Position.X, key.Position.Y, key.Position.Z], [0, 0, 0], [0, 0, 0], key.Mode)).ToArray()),
            new MatineeCurve(3, MatineeCurve.DefaultMethod, keys.Select(key => new MatineeCurvePoint(key.Time, [key.Euler.X, key.Euler.Y, key.Euler.Z], [0, 0, 0], [0, 0, 0], key.Mode)).ToArray()),
            keys.Select(key => new MatineeLookupKey(null, key.Time)).ToArray(), frame, MatineeMove.Keyframed, null, false, null);

    private static MatineeCurve Curve(int width, params (float Time, float[] Value, string Mode)[] keys) =>
        new(width, MatineeCurve.DefaultMethod, keys.Select(key => new MatineeCurvePoint(key.Time, key.Value, new float[width], new float[width], key.Mode)).ToArray());

    private static System.Numerics.Quaternion Quaternion(JsonNode node)
    {
        var values = node.AsArray().Select(value => value!.GetValue<float>()).ToArray();
        return new System.Numerics.Quaternion(values[0], values[1], values[2], values[3]);
    }

    private static bool Same(Matrix4x4 first, Matrix4x4 second)
    {
        for (var row = 0; row < 4; row++)
            for (var column = 0; column < 4; column++)
                if (Math.Abs(first[row, column] - second[row, column]) > 1e-5f) return false;
        return true;
    }
}
