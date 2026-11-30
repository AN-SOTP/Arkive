using System.Numerics;
using Arkive.Core.Discovery;

namespace Arkive.Core.Extraction;

/// <summary>
/// Works out where a movement track puts its actor at a time, the way the engine does. All of it is in Unreal's
/// own terms: centimetres, Z up, matrices that place a row vector (the same as the map viewer's actor matrices).
/// </summary>
public static class MatineeMotion
{
    // Properties of a movement track that only change how the editor draws it, or only matter when keys are made.
    private static readonly HashSet<string> EditorOnly = new(StringComparer.Ordinal)
    {
        "hide3DTrack", "showArrowAtKeys", "showTranslationOnCurveEd", "showRotationOnCurveEd", "linCurveTension", "angCurveTension",
    };

    private static readonly string[] AxisOrder =
        ["AXIS_TranslationX", "AXIS_TranslationY", "AXIS_TranslationZ", "AXIS_RotationX", "AXIS_RotationY", "AXIS_RotationZ"];

    /// <summary>
    /// Why a movement track's motion cannot be worked out from the level alone, in plain words; null when it can.
    /// A track is only followed when everything that shapes its motion is understood: no key that takes its place
    /// from another actor at run time, and no property whose effect is not known.
    /// </summary>
    public static string? WhyNotFollowed(MatineeTrack track)
    {
        if (track.Move is not { } move) return "the movement track did not read";
        if (track.Disabled) return "the movement track is switched off";
        foreach (var name in track.Properties?.Select(property => property.Key) ?? [])
            if (!EditorOnly.Contains(name))
                return $"the movement track has the property {name}, whose effect on the movement is not known to this reader";
        if (move.Axes is { } axes)
        {
            if (axes.Count != 6 || !axes.Select(axis => axis.Axis).SequenceEqual(AxisOrder)) return "the track's per-axis curves are not the six the engine expects, in its order";
            if (axes.Any(axis => axis.Disabled)) return "one of the track's per-axis curves is switched off";
            if (axes.Any(axis => axis.Lookup.Any(key => key.Group is not null))) return "a key takes its place from another group's actor when the scene plays";
            if (axes.All(axis => axis.Curve.Points.Count == 0)) return "the movement track has no keys";
            return null;
        }
        if (move.Position.Points.Count == 0 && move.Euler.Points.Count == 0) return "the movement track has no keys";
        if (move.Position.Points.Count != move.Euler.Points.Count || move.Lookup.Count != move.Euler.Points.Count)
            return "the track's position, rotation and lookup lists differ in length, which the engine does not allow";
        for (var index = 0; index < move.Lookup.Count; index++)
            if (move.Lookup[index].Group is { } group)
                return $"key {index} takes its place from the actor of group {group} when the scene plays";
        return null;
    }

    /// <summary>
    /// The engine's rotation for a rotation key: degrees as (roll about X, pitch about Y, yaw about Z), each cut down
    /// to a whole rotator unit (65536 a turn) as the engine does, then its rotation matrix.
    /// </summary>
    public static Matrix4x4 EulerRotation(ReadOnlySpan<float> euler) =>
        ZoneMapSceneBuilder.Rotation(((int)(euler[1] * (65536f / 360f)), (int)(euler[2] * (65536f / 360f)), (int)(euler[0] * (65536f / 360f))));

    /// <summary>
    /// A movement track's own transform at a time, before it is put into the level: the rotation, then the move.
    /// With quaternion interpolation the turn goes the shortest way between the two keys around the time, at an
    /// even pace, whatever the keys' modes; otherwise the rotation curve is read like any curve.
    /// </summary>
    public static Matrix4x4 KeyTransform(MatineeMove move, float time)
    {
        Vector3 position;
        Matrix4x4 rotation;
        if (move.Axes is { Count: 6 } axes)
        {
            float Axis(int index) => axes[index].Curve.Evaluate(time)[0];
            position = new Vector3(Axis(0), Axis(1), Axis(2));
            rotation = EulerRotation([Axis(3), Axis(4), Axis(5)]);
        }
        else
        {
            var place = move.Position.Evaluate(time);
            position = new Vector3(place[0], place[1], place[2]);
            rotation = move.QuaternionInterpolation ? ShortestTurn(move.Euler, time) : EulerRotation(move.Euler.Evaluate(time));
        }
        return rotation * Matrix4x4.CreateTranslation(position);
    }

    /// <summary>
    /// The actor's place in the level at a time (rotation and position; its scale is not part of it). A track in
    /// the level's frame is placed by its keys alone; a track relative to the start is placed from where the actor
    /// stands when the scene starts. An actor attached to another is placed through that actor.
    /// </summary>
    /// <param name="placed">The actor as the level places it: its rotation, then its location.</param>
    /// <param name="baseAtStart">The actor it is attached to as the level places it; identity for none.</param>
    /// <param name="baseNow">The actor it is attached to at this time; identity for none.</param>
    public static Matrix4x4 World(MatineeMove move, Matrix4x4 placed, Matrix4x4 baseAtStart, Matrix4x4 baseNow, float time)
    {
        var reference = baseNow;
        if (move.Frame == MatineeMove.RelativeToInitial)
        {
            if (!Matrix4x4.Invert(baseAtStart, out var inverse)) inverse = Matrix4x4.Identity;
            reference = placed * inverse * baseNow;
        }
        return KeyTransform(move, time) * reference;
    }

    /// <summary>An actor's rotation and location as a matrix, the form the engine composes movement with.</summary>
    public static Matrix4x4 Placed(MatineeActor actor) =>
        ZoneMapSceneBuilder.Rotation((actor.Rotation[0], actor.Rotation[1], actor.Rotation[2])) *
        Matrix4x4.CreateTranslation(actor.Location[0], actor.Location[1], actor.Location[2]);

    private static Matrix4x4 ShortestTurn(MatineeCurve euler, float time)
    {
        var points = euler.Points;
        if (points.Count == 0) return Matrix4x4.Identity;
        if (points.Count < 2 || time <= points[0].Time) return EulerRotation(points[0].Value);
        if (time >= points[^1].Time) return EulerRotation(points[^1].Value);
        for (var index = 1; index < points.Count; index++)
        {
            if (!(time < points[index].Time)) continue;
            var gap = points[index].Time - points[index - 1].Time;
            var alpha = Math.Clamp((time - points[index - 1].Time) / gap, 0f, 1f);
            var from = Quaternion.CreateFromRotationMatrix(EulerRotation(points[index - 1].Value));
            var to = Quaternion.CreateFromRotationMatrix(EulerRotation(points[index].Value));
            return Matrix4x4.CreateFromQuaternion(Quaternion.Normalize(Quaternion.Slerp(from, to, alpha)));
        }
        return EulerRotation(points[^1].Value);
    }
}
