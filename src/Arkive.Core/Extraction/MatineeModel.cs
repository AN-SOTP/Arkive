using System.Text.Json.Nodes;

namespace Arkive.Core.Extraction;

/// <summary>One key of a curve: the time it sits at, its value, the tangents it is reached and left with, and how the stretch after it is interpolated.</summary>
/// <param name="Value">One number for a float curve, three for a vector curve.</param>
/// <param name="Mode">The engine's name of the mode (CIM_Linear, CIM_Constant, CIM_CurveAuto…).</param>
public sealed record MatineeCurvePoint(float Time, float[] Value, float[] ArriveTangent, float[] LeaveTangent, string Mode);

/// <summary>
/// A keyed curve of a cutscene track, of one number (a float track) or three (a vector track), and the engine's way
/// of reading a value off it at a time.
/// </summary>
/// <param name="Width">1 or 3.</param>
/// <param name="Method">The engine's name of how tangents are used (IMT_…).</param>
public sealed record MatineeCurve(int Width, string Method, IReadOnlyList<MatineeCurvePoint> Points)
{
    public const string Linear = "CIM_Linear";
    public const string Constant = "CIM_Constant";
    public const string DefaultMethod = "IMT_UseFixedTangentEvalAndNewAutoTangents";
    public const string BrokenTangentMethod = "IMT_UseBrokenTangentEval";

    private static readonly string[] Modes = [Linear, "CIM_CurveAuto", Constant, "CIM_CurveUser", "CIM_CurveBreak", "CIM_CurveAutoClamped"];
    private static readonly string[] Methods = [DefaultMethod, "IMT_UseFixedTangentEval", BrokenTangentMethod];

    /// <summary>How many numbers a curve struct of this type holds per key; 0 for a struct that is not a curve this reads.</summary>
    public static int WidthOf(string structType) => structType switch
    {
        "interpcurvefloat" => 1,
        "interpcurvevector" => 3,
        _ => 0,
    };

    /// <summary>The engine's spelling of an interpolation mode stored in lower case, or null for one the engine does not have.</summary>
    public static string? ModeName(string stored) => Modes.FirstOrDefault(mode => mode.Equals(stored, StringComparison.OrdinalIgnoreCase));

    /// <summary>The engine's spelling of a tangent method stored in lower case, or null for one the engine does not have.</summary>
    public static string? MethodName(string stored) => Methods.FirstOrDefault(method => method.Equals(stored, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The curve's value at a time, worked out as the engine does: the first key's value before it, the last key's
    /// after it, and between two keys the earlier key's mode decides: constant holds its value, linear goes straight,
    /// every other mode is a cubic through the earlier key's leave tangent and the later key's arrive tangent (both
    /// times the gap between the keys, unless the curve uses the old "broken tangent" method). No keys gives zeros.
    /// </summary>
    public float[] Evaluate(float time)
    {
        var count = Points.Count;
        if (count == 0) return new float[Width];
        if (count < 2 || time <= Points[0].Time) return (float[])Points[0].Value.Clone();
        if (time >= Points[count - 1].Time) return (float[])Points[count - 1].Value.Clone();
        for (var index = 1; index < count; index++)
        {
            if (!(time < Points[index].Time)) continue;
            var before = Points[index - 1];
            var after = Points[index];
            var gap = after.Time - before.Time;
            if (!(gap > 0f) || before.Mode == Constant) return (float[])before.Value.Clone();
            var alpha = (time - before.Time) / gap;
            var result = new float[Width];
            if (before.Mode == Linear)
            {
                for (var axis = 0; axis < Width; axis++) result[axis] = before.Value[axis] + alpha * (after.Value[axis] - before.Value[axis]);
                return result;
            }
            var scale = Method == BrokenTangentMethod ? 1f : gap;
            var alpha2 = alpha * alpha;
            var alpha3 = alpha2 * alpha;
            for (var axis = 0; axis < Width; axis++)
                result[axis] = (2 * alpha3 - 3 * alpha2 + 1) * before.Value[axis] + (alpha3 - 2 * alpha2 + alpha) * (before.LeaveTangent[axis] * scale) +
                               (alpha3 - alpha2) * (after.ArriveTangent[axis] * scale) + (-2 * alpha3 + 3 * alpha2) * after.Value[axis];
            return result;
        }
        return (float[])Points[count - 1].Value.Clone();
    }

    /// <summary>The curve as JSON: a float curve's values are numbers, a vector curve's are [x, y, z].</summary>
    public JsonObject ToJson()
    {
        JsonNode Numbers(float[] values) => Width == 1 ? values[0] : new JsonArray(values.Select(value => (JsonNode)value).ToArray());
        return new JsonObject
        {
            ["method"] = Method,
            ["points"] = new JsonArray(Points.Select(point => (JsonNode)new JsonObject
            {
                ["time"] = point.Time,
                ["value"] = Numbers(point.Value),
                ["arriveTangent"] = Numbers(point.ArriveTangent),
                ["leaveTangent"] = Numbers(point.LeaveTangent),
                ["mode"] = point.Mode,
            }).ToArray()),
        };
    }
}

/// <summary>One key of a movement track's lookup list: the group whose actor gives the key its position at run time (null for none), and the key's time.</summary>
public sealed record MatineeLookupKey(string? Group, float Time);

/// <summary>One axis of a movement track that keeps each axis as its own curve.</summary>
/// <param name="Axis">The engine's name of the axis (AXIS_TranslationX … AXIS_RotationZ).</param>
public sealed record MatineeMoveAxis(string Axis, MatineeCurve Curve, IReadOnlyList<MatineeLookupKey> Lookup, bool Disabled);

/// <summary>
/// A movement track: where its actor is and how it is turned over time. Positions are in Unreal units
/// (centimetres, Z up); the rotation curve holds degrees as (roll about X, pitch about Y, yaw about Z).
/// </summary>
/// <param name="Frame">IMF_World (keys are places in the level) or IMF_RelativeToInitial (keys are offsets from where the actor stands when the scene starts).</param>
/// <param name="RotationMode">IMR_Keyframed, IMR_LookAtGroup (the actor faces another group's actor) or IMR_Ignore.</param>
/// <param name="QuaternionInterpolation">True when turns go the shortest way between keys instead of through the rotation curve.</param>
/// <param name="Axes">The six per-axis curves of a track split by axis, else null.</param>
public sealed record MatineeMove(
    MatineeCurve Position,
    MatineeCurve Euler,
    IReadOnlyList<MatineeLookupKey> Lookup,
    string Frame,
    string RotationMode,
    string? LookAtGroup,
    bool QuaternionInterpolation,
    IReadOnlyList<MatineeMoveAxis>? Axes)
{
    public const string World = "IMF_World";
    public const string RelativeToInitial = "IMF_RelativeToInitial";
    public const string Keyframed = "IMR_Keyframed";
    public const string LookAtGroupMode = "IMR_LookAtGroup";
    public const string Ignore = "IMR_Ignore";
}

/// <summary>
/// One track of a cutscene group. <see cref="Kind"/> says how it was read: "move", "float" and "vector" (a curve),
/// "animControl", "director", "event", "toggle", "visibility", "soundEvent", "keys" (a list of timed entries of a
/// class read by its shape), "settings" (a class read by its shape that stores nothing but its settings), or "raw"
/// for a class this reader has no reading for, whose properties are written as they are stored.
/// </summary>
/// <param name="Decoded">True when the class is a known one and every value of the track was read; false for a "raw" track and for one with a value kept as raw bytes.</param>
public sealed record MatineeTrack(string Class, string Name, int ExportIndex, string Kind, bool Decoded, string? Title, bool Disabled)
{
    /// <summary>
    /// True for a class with no reading of its own here (most are the game's own, named EF…): its curve or its list
    /// of timed entries was found by its shape and every value is as stored, but what the track does with them when
    /// the scene plays is known only from the names. Kind is then "float", "vector", "keys", "settings" or "raw".
    /// </summary>
    public bool Generic { get; init; }

    /// <summary>What a curve track drives: a property, a material or particle parameter, a bone controller.</summary>
    public string? Drives { get; init; }

    public MatineeMove? Move { get; init; }

    /// <summary>The curve of a float or vector track.</summary>
    public MatineeCurve? Curve { get; init; }

    /// <summary>The keys of a track that is a list of timed entries (animations, camera cuts, events, toggles, sounds), as JSON objects.</summary>
    public IReadOnlyList<JsonObject>? Keys { get; init; }

    /// <summary>Tracks that belong to this one (an animation track's blend curve).</summary>
    public IReadOnlyList<MatineeTrack>? SubTracks { get; init; }

    /// <summary>Every property of the track the fields above do not carry, as stored.</summary>
    public JsonObject? Properties { get; init; }

    /// <summary>How many of the track's values are kept as raw bytes because their layout is not known.</summary>
    public int RawValues { get; init; }

    /// <summary>The game objects the track and its keys point at outside the scene itself (sound events, effects, animation sets), as package.object with their class.</summary>
    public IReadOnlyList<MatineeReference> References { get; init; } = [];

    /// <summary>What could not be read of this track, in plain words.</summary>
    public IReadOnlyList<string> NotRead { get; init; } = [];
}

/// <summary>A game object a track points at: package.object and its class in lower case.</summary>
public sealed record MatineeReference(string Object, string Class);

/// <summary>A component of a placed actor and the assets it names (each as package.object).</summary>
public sealed record MatineeComponent(string Class, string Name)
{
    public string? SkeletalMesh { get; init; }
    public string? StaticMesh { get; init; }
    public string? ParticleSystem { get; init; }
    public string? AnimTree { get; init; }
    public IReadOnlyList<string> AnimSets { get; init; } = [];

    /// <summary>The materials set on the component, slot by slot; null where the slot keeps the mesh's own.</summary>
    public IReadOnlyList<string?> Materials { get; init; } = [];

    /// <summary>The component this one hangs from (a weapon on a body), and the bone it hangs from.</summary>
    public string? AttachedTo { get; init; }
    public string? AttachBone { get; init; }
}

/// <summary>
/// An actor placed in the level that a cutscene group drives: where it stands (Unreal units, Z up), how it is
/// turned (Unreal rotator units, 65536 a full turn), and what it is made of.
/// </summary>
public sealed record MatineeActor(string Class, string Name, int ExportIndex, float[] Location, int[] Rotation, float[] Scale)
{
    /// <summary>The actor this one is attached to, by name, and whether that is to one of its bones.</summary>
    public string? Base { get; init; }
    public int BaseExportIndex { get; init; }
    public string? BaseBone { get; init; }

    /// <summary>The actor this one is attached to, when it is in the same level package.</summary>
    public MatineeActor? BaseActor { get; init; }

    /// <summary>True when the actor is fixed to its base and moves and turns with it.</summary>
    public bool HardAttach { get; init; }

    /// <summary>A camera's horizontal field of view in degrees, its aspect ratio and whether it keeps to it.</summary>
    public float? FovAngle { get; init; }
    public float? AspectRatio { get; init; }
    public bool? ConstrainAspectRatio { get; init; }

    public bool IsCamera => Class.Contains("camera", StringComparison.Ordinal) && FovAngle is not null;

    public IReadOnlyList<MatineeComponent> Components { get; init; } = [];

    /// <summary>The actor's other plain properties (numbers, names, texts, flags), as stored.</summary>
    public JsonObject? Properties { get; init; }
}

/// <summary>One group of a cutscene: a named row of tracks and the actors it drives.</summary>
/// <param name="Director">True for the director group, which cuts between cameras and drives no actor.</param>
/// <param name="Folder">True for a group that only holds other groups.</param>
public sealed record MatineeGroup(string Name, string Class, int ExportIndex, bool Director, bool Folder)
{
    /// <summary>The animation sets the group's animation tracks take their sequences from (package.object).</summary>
    public IReadOnlyList<string> AnimSets { get; init; } = [];

    /// <summary>The placed actors the group drives; empty when it drives none or they could not be found.</summary>
    public IReadOnlyList<MatineeActor> Actors { get; init; } = [];

    /// <summary>Why the group has no actor, when it needs one and has none; null otherwise.</summary>
    public string? Unbound { get; init; }

    public IReadOnlyList<MatineeTrack> Tracks { get; init; } = [];

    /// <summary>The group's other properties, as stored.</summary>
    public JsonObject? Properties { get; init; }
}

/// <summary>A cutscene as a level holds it: a Matinee sequence, its length, its groups, tracks and keys, and the actors it drives.</summary>
/// <param name="Level">The level package, in lower case.</param>
/// <param name="Length">The scene's length in seconds.</param>
public sealed record Matinee(string Level, string Name, int ExportIndex, string Class, float Length, float PlayRate, bool Looping)
{
    /// <summary>package.object of the sequence.</summary>
    public string Source => Level + "." + Name;

    /// <summary>The note the scene's author left on it.</summary>
    public string? Comment { get; init; }

    /// <summary>The name of the object that holds the groups, or null when the sequence has none.</summary>
    public string? Data { get; init; }

    public IReadOnlyList<MatineeGroup> Groups { get; init; } = [];

    /// <summary>The sound events the sequence itself names (package.object), beside those its sound tracks play.</summary>
    public IReadOnlyList<string> SoundEvents { get; init; } = [];

    /// <summary>The sequence's other properties, as stored (its links to other Kismet nodes are left out).</summary>
    public JsonObject? Properties { get; init; }

    /// <summary>What could not be read of this cutscene, in plain words.</summary>
    public IReadOnlyList<string> NotRead { get; init; } = [];

    /// <summary>Every track, with the tracks that belong to other tracks.</summary>
    public IEnumerable<MatineeTrack> AllTracks()
    {
        foreach (var track in Groups.SelectMany(group => group.Tracks))
        {
            yield return track;
            foreach (var sub in track.SubTracks ?? []) yield return sub;
        }
    }
}
