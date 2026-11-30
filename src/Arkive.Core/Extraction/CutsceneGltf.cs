using System.Numerics;
using System.Text.Json.Nodes;
using Arkive.Core.Discovery;

namespace Arkive.Core.Extraction;

/// <summary>What <see cref="CutsceneGltf"/> wrote for one cutscene.</summary>
/// <param name="Nodes">Actors written as nodes.</param>
/// <param name="Animated">Actors whose movement over the scene was written.</param>
/// <param name="Cameras">Camera actors written with a glTF camera.</param>
/// <param name="NotFollowed">Actors and groups whose movement was left out, each with its reason.</param>
public sealed record CutsceneGltfResult(int Nodes, int Animated, int Cameras, IReadOnlyList<string> NotFollowed);

/// <summary>
/// Writes a cutscene's actors and their movement as glTF, in the space the map export uses: metres, Y up, an
/// Unreal position (x, y, z) in centimetres at (x, z, y) / 100, and an Unreal transform M at swap·M·swap. Each
/// actor a group drives is a node named after the group; camera actors carry a glTF camera on a child node, turned
/// so that it looks along the actor's forward axis. Movement tracks are read off at an even rate and at every key.
/// </summary>
public static class CutsceneGltf
{
    private static readonly Matrix4x4 Swap = new(1, 0, 0, 0, 0, 0, 1, 0, 0, 1, 0, 0, 0, 0, 0, 1);

    /// <summary>
    /// The turn from a glTF camera (looking down -Z, +Y up, +X right) to an actor's axes in the export's space
    /// (looking down +X, +Y up, +Z right): a quarter turn about Y.
    /// </summary>
    public static Quaternion Lens { get; } = Quaternion.CreateFromRotationMatrix(new Matrix4x4(0, 0, 1, 0, 0, 1, 0, 0, -1, 0, 0, 0, 0, 0, 0, 1));

    /// <summary>The times a scene is read off at: an even grid from 0 to its length, its end, and the given key times inside it.</summary>
    public static float[] SampleTimes(float length, int samplesPerSecond, IEnumerable<float> keyTimes)
    {
        var times = new SortedSet<float> { 0f };
        if (float.IsFinite(length) && length > 0)
        {
            var steps = (int)Math.Min(Math.Floor(length * (double)samplesPerSecond), 1_000_000);
            for (var step = 1; step <= steps; step++) times.Add((float)(step / (double)samplesPerSecond));
            times.Add(length);
        }
        var end = times.Max;
        foreach (var time in keyTimes)
            if (float.IsFinite(time) && time > 0 && time < end) times.Add(time);
        return [.. times];
    }

    /// <summary>
    /// Writes <paramref name="gltfPath"/> (and its .bin) for a cutscene. Returns null and writes nothing when no
    /// group of the scene drives an actor placed in the level.
    /// </summary>
    public static CutsceneGltfResult? Write(Matinee matinee, string gltfPath, int samplesPerSecond = 30)
    {
        if (samplesPerSecond is < 1 or > 240) throw new ArgumentOutOfRangeException(nameof(samplesPerSecond), "A scene is read off 1 to 240 times a second.");
        var bound = matinee.Groups.SelectMany(group => group.Actors.Select(actor => (Group: group, Actor: actor))).ToArray();
        if (bound.Length == 0) return null;

        // The movement track that drives each actor, and why an actor with one is not followed.
        var actors = new Dictionary<int, MatineeActor>();
        var moves = new Dictionary<int, MatineeMove>();
        var notFollowed = new List<string>();
        foreach (var (group, actor) in bound)
        {
            actors.TryAdd(actor.ExportIndex, actor);
            if (moves.ContainsKey(actor.ExportIndex)) continue;
            foreach (var track in group.Tracks.Where(track => track.Kind == "move"))
            {
                if (track.Disabled) continue;
                var reason = MatineeMotion.WhyNotFollowed(track);
                if (reason is null && actor.BaseBone is not null) reason = "the actor is attached to a bone, whose place depends on an animation";
                if (reason is null && actor.Base is not null && actor.BaseExportIndex == 0) reason = $"the actor is attached to {actor.Base}, which is not in this level package";
                if (reason is not null) notFollowed.Add($"{group.Name}: {reason}; its movement is left out");
                else moves[actor.ExportIndex] = track.Move!;
                break;
            }
        }

        // An actor attached to another needs that actor's place too, whether a group drives it or not.
        foreach (var actor in actors.Values.ToArray())
            for (var (from, depth) = (actor, 0); from.BaseActor is { } baseActor && depth < 8; (from, depth) = (baseActor, depth + 1))
                actors.TryAdd(baseActor.ExportIndex, baseActor);
        var placed = new Dictionary<int, Matrix4x4>();
        foreach (var actor in actors.Values) placed[actor.ExportIndex] = MatineeMotion.Placed(actor);

        Matrix4x4? World(int index, float time, int depth)
        {
            if (!actors.TryGetValue(index, out var actor)) return null;
            var own = placed[index];
            var baseStart = Matrix4x4.Identity;
            var baseNow = Matrix4x4.Identity;
            var hasBase = false;
            if (actor.BaseExportIndex != 0 && actors.ContainsKey(actor.BaseExportIndex) && depth < 8)
            {
                hasBase = true;
                baseStart = placed[actor.BaseExportIndex];
                baseNow = World(actor.BaseExportIndex, time, depth + 1) ?? baseStart;
            }
            if (moves.TryGetValue(index, out var move))
            {
                // A base no group of this scene drives stays where the level places it; its place is still needed.
                if (actor.BaseExportIndex != 0 && !hasBase) return null;
                return MatineeMotion.World(move, own, baseStart, baseNow, time);
            }
            if (hasBase && actor.HardAttach && Moves(actor.BaseExportIndex, 0) && Matrix4x4.Invert(baseStart, out var inverse)) return own * inverse * baseNow;
            return own;
        }

        bool Moves(int index, int depth)
        {
            if (!actors.TryGetValue(index, out var actor) || depth > 8) return false;
            if (moves.ContainsKey(index)) return true;
            return actor.BaseExportIndex != 0 && actor.HardAttach && Moves(actor.BaseExportIndex, depth + 1);
        }

        // A tracked actor attached to an actor outside the scene's groups cannot be placed: say so and keep it still.
        foreach (var (index, _) in moves.ToArray())
        {
            var actor = actors[index];
            if (actor.BaseExportIndex == 0 || actors.ContainsKey(actor.BaseExportIndex)) continue;
            moves.Remove(index);
            notFollowed.Add($"{actor.Name}: it is attached to {actor.Base}, which is not in this level package, so its place through that actor is not known here; its movement is left out");
        }

        var keyTimes = new List<float>();
        foreach (var move in moves.Values)
        {
            var curves = move.Axes is { } axes ? axes.Select(axis => axis.Curve) : [move.Position, move.Euler];
            foreach (var curve in curves)
                for (var index = 0; index < curve.Points.Count; index++)
                {
                    keyTimes.Add(curve.Points[index].Time);
                    // A key held until the next one is a jump: one more reading just before the next key keeps it a jump.
                    if (index > 0 && curve.Points[index - 1].Mode == MatineeCurve.Constant && curve.Points[index].Time - curve.Points[index - 1].Time > 0.002f)
                        keyTimes.Add(curve.Points[index].Time - 0.001f);
                }
        }
        var times = SampleTimes(matinee.Length, samplesPerSecond, keyTimes);

        using var gltf = GltfBuilder.ToFile(gltfPath);
        var roots = new List<int>();
        var samplers = new JsonArray();
        var channels = new JsonArray();
        var timeAccessor = -1;
        var animated = 0;
        var cameras = 0;
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (group, actor) in bound)
        {
            var count = seen[group.Name] = seen.GetValueOrDefault(group.Name) + 1;
            var name = count == 1 ? group.Name : $"{group.Name} ({count})";
            var own = placed[actor.ExportIndex];
            var extras = new JsonObject
            {
                ["group"] = group.Name,
                ["actor"] = matinee.Level + "." + actor.Name,
                ["class"] = actor.Class,
                ["unrealLocation"] = GltfBuilder.Numbers(actor.Location),
                ["unrealRotation"] = new JsonObject { ["pitch"] = actor.Rotation[0], ["yaw"] = actor.Rotation[1], ["roll"] = actor.Rotation[2], ["unitsPerTurn"] = 65536 },
                ["unrealScale"] = GltfBuilder.Numbers(actor.Scale),
                ["unrealMatrix"] = GltfBuilder.Matrix(own),
            };
            if (actor.Base is not null) extras["base"] = actor.Base;
            if (actor.BaseBone is not null) extras["baseBone"] = actor.BaseBone;
            var node = new JsonObject
            {
                ["name"] = name,
                ["translation"] = Vector(Position(own.Translation)),
                ["rotation"] = Rotation(Turn(own)),
                ["scale"] = GltfBuilder.Numbers(actor.Scale[0], actor.Scale[2], actor.Scale[1]),
                ["extras"] = extras,
            };

            if (!moves.ContainsKey(actor.ExportIndex) && !actor.HardAttach && actor.BaseExportIndex != 0 && Moves(actor.BaseExportIndex, 0))
            {
                // A loosely attached actor follows its base by rules of the engine's that this does not follow.
                extras["movement"] = $"not written: it is attached to {actor.Base}, which moves, without being fixed to it";
                notFollowed.Add($"{group.Name}: it is attached to {actor.Base}, which moves, but not fixed to it; how the engine carries it along is not followed here, so it stays where the level places it");
            }
            if (Moves(actor.ExportIndex, 0))
            {
                moves.TryGetValue(actor.ExportIndex, out var move);
                var translations = new float[times.Length * 3];
                var rotations = new float[times.Length * 4];
                var previous = Quaternion.Identity;
                var failed = false;
                for (var index = 0; index < times.Length && !failed; index++)
                {
                    if (World(actor.ExportIndex, times[index], 0) is not { } world)
                    {
                        failed = true;
                        break;
                    }
                    var position = Position(world.Translation);
                    translations[index * 3] = position.X;
                    translations[index * 3 + 1] = position.Y;
                    translations[index * 3 + 2] = position.Z;
                    var turn = Turn(world);
                    // The same turn has two quaternions; keeping to the nearer one stops a player spinning the long way round.
                    if (index > 0 && Quaternion.Dot(previous, turn) < 0) turn = Quaternion.Negate(turn);
                    previous = turn;
                    rotations[index * 4] = turn.X;
                    rotations[index * 4 + 1] = turn.Y;
                    rotations[index * 4 + 2] = turn.Z;
                    rotations[index * 4 + 3] = turn.W;
                }
                if (!failed && translations.All(float.IsFinite) && rotations.All(float.IsFinite))
                {
                    var target = gltf.NodeCount;
                    // A track that turns its actor towards another group's actor, or leaves its rotation alone, gives no rotation here.
                    var rotates = move is null || move.RotationMode == MatineeMove.Keyframed;
                    if (Still(translations, 3) && (!rotates || Still(rotations, 4)))
                    {
                        // Held in one place for the whole scene: the node stands there, with no animation to carry.
                        node["translation"] = GltfBuilder.Numbers(translations[0], translations[1], translations[2]);
                        if (rotates) node["rotation"] = GltfBuilder.Numbers(rotations[0], rotations[1], rotations[2], rotations[3]);
                        extras["movement"] = "held in one place for the whole scene; the node stands where the scene holds it";
                    }
                    else
                    {
                        if (timeAccessor < 0) timeAccessor = gltf.AddFloats(times, "SCALAR", bounds: true);
                        samplers.Add(new JsonObject { ["input"] = timeAccessor, ["output"] = gltf.AddFloats(translations, "VEC3"), ["interpolation"] = "LINEAR" });
                        channels.Add(new JsonObject { ["sampler"] = samplers.Count - 1, ["target"] = new JsonObject { ["node"] = target, ["path"] = "translation" } });
                        if (rotates)
                        {
                            samplers.Add(new JsonObject { ["input"] = timeAccessor, ["output"] = gltf.AddFloats(rotations, "VEC4"), ["interpolation"] = "LINEAR" });
                            channels.Add(new JsonObject { ["sampler"] = samplers.Count - 1, ["target"] = new JsonObject { ["node"] = target, ["path"] = "rotation" } });
                        }
                    }
                    if (!rotates && move!.RotationMode == MatineeMove.LookAtGroupMode)
                    {
                        extras["rotation"] = $"not written: the track turns the actor to face the actor of group {move.LookAtGroup ?? "(none named)"} while the scene plays";
                        notFollowed.Add($"{group.Name}: its rotation follows the actor of group {move.LookAtGroup ?? "(none named)"} while the scene plays; only its movement is written");
                    }
                    if (move is not null)
                    {
                        extras["moveFrame"] = move.Frame;
                        if (move.QuaternionInterpolation) extras["rotationInterpolation"] = "shortest turn between keys";
                    }
                    else extras["movement"] ??= $"follows {actor.Base}, which it is fixed to";
                    animated++;
                }
                else notFollowed.Add($"{group.Name}: its movement did not work out to finite numbers; it is left out");
            }

            var nodeIndex = gltf.AddNode(node);
            roots.Add(nodeIndex);
            if (Camera(actor, group, extras) is { } camera)
            {
                var lens = gltf.AddNode(new JsonObject { ["name"] = name + " lens", ["rotation"] = Rotation(Lens), ["camera"] = gltf.AddCamera(camera) });
                node["children"] = new JsonArray(lens);
                cameras++;
            }
        }

        if (channels.Count > 0) gltf.AddAnimation(new JsonObject { ["name"] = matinee.Name, ["samplers"] = samplers, ["channels"] = channels });
        gltf.AddScene(matinee.Name, roots);
        gltf.AssetExtras["source"] = matinee.Source;
        gltf.AssetExtras["space"] = "metres, Y up, as in Arkive's map export: a game position (x, y, z) in centimetres is (x, z, y) / 100 here, and a game transform M (rows: the placed X, Y and Z axes, then the position) is S·M·S with S swapping Y and Z";
        gltf.AssetExtras["length"] = matinee.Length;
        gltf.AssetExtras["samplesPerSecond"] = samplesPerSecond;
        gltf.AssetExtras["nodes"] = "one per actor a group drives, named after the group; a node's own transform is where the level places the actor, the animation is where the scene's movement tracks put it. extras.unrealLocation, unrealRotation and unrealScale are the actor's as the level stores them, and extras.unrealMatrix its rotation and location as the engine composes movement with (no scale), 16 numbers column by column";
        var cuts = new JsonArray();
        foreach (var track in matinee.Groups.Where(group => group.Director).SelectMany(group => group.Tracks).Where(track => track.Kind == "director" && !track.Disabled))
            foreach (var key in track.Keys ?? []) cuts.Add(key.DeepClone());
        if (cuts.Count > 0) gltf.AssetExtras["cuts"] = cuts;
        if (notFollowed.Count > 0) gltf.AssetExtras["notFollowed"] = new JsonArray(notFollowed.Select(note => (JsonNode)note).ToArray());
        gltf.Save();
        return new CutsceneGltfResult(roots.Count, animated, cameras, notFollowed);
    }

    // A camera actor's lens. Its view angle is horizontal in the game; glTF wants the vertical one, which the actor's
    // own picture shape gives. glTF cannot animate a view angle, so a track that drives it is carried along as keys.
    private static JsonObject? Camera(MatineeActor actor, MatineeGroup group, JsonObject extras)
    {
        if (!actor.Class.Contains("cameraactor", StringComparison.Ordinal)) return null;
        var tracks = new JsonArray();
        MatineeCurve? fovTrack = null;
        foreach (var track in group.Tracks.Where(track => track is { Kind: "float", Disabled: false, Curve: not null } && track.Drives is { } drives && drives.Contains("fov", StringComparison.OrdinalIgnoreCase)))
        {
            tracks.Add(new JsonObject { ["property"] = track.Drives, ["curve"] = track.Curve!.ToJson() });
            if (track.Drives!.Equals("fovangle", StringComparison.OrdinalIgnoreCase) && track.Curve!.Points.Count > 0) fovTrack ??= track.Curve;
        }
        if (tracks.Count > 0) extras["fovTracks"] = tracks;
        // A track that drives the view angle sets it from the first frame on; glTF cannot animate it, so the lens takes its value at the start.
        var fov = fovTrack?.Evaluate(0)[0] ?? actor.FovAngle;
        if (fov is not { } angle || actor.AspectRatio is not { } aspect || !(angle > 0 && angle < 180) || !(aspect > 0))
        {
            extras["camera"] = "not written: the actor stores no view angle and its class's own is not known";
            return null;
        }
        var vertical = 2 * Math.Atan(Math.Tan(angle * Math.PI / 360) / aspect);
        var perspective = new JsonObject { ["yfov"] = (float)vertical, ["znear"] = 0.1f };
        if (actor.ConstrainAspectRatio == true) perspective["aspectRatio"] = aspect;
        return new JsonObject
        {
            ["name"] = group.Name,
            ["type"] = "perspective",
            ["perspective"] = perspective,
            ["extras"] = new JsonObject
            {
                ["fovAngle"] = angle,
                ["fovAngleFrom"] = fovTrack is not null ? "the scene's FOVAngle track at its start (the track changes it over the scene; its keys are in the node's extras.fovTracks)" : "the camera actor",
                ["actorFovAngle"] = actor.FovAngle,
                ["aspectRatio"] = aspect,
                ["constrainAspectRatio"] = actor.ConstrainAspectRatio == true,
                ["note"] = "fovAngle is the actor's horizontal view angle in degrees; yfov is the vertical angle that gives at the actor's aspect ratio. The level stores no near plane: znear is 0.1 m only because glTF needs one.",
            },
        };
    }

    // True when every reading is the first one.
    private static bool Still(float[] values, int width)
    {
        for (var index = width; index < values.Length; index++)
            if (values[index] != values[index % width]) return false;
        return true;
    }

    private static Vector3 Position(Vector3 unreal) => new(unreal.X * 0.01f, unreal.Z * 0.01f, unreal.Y * 0.01f);

    private static Quaternion Turn(Matrix4x4 unreal)
    {
        unreal.Translation = Vector3.Zero;
        return Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(Swap * unreal * Swap));
    }

    private static JsonArray Vector(Vector3 value) => GltfBuilder.Numbers(value.X, value.Y, value.Z);

    private static JsonArray Rotation(Quaternion value) => GltfBuilder.Numbers(value.X, value.Y, value.Z, value.W);
}
