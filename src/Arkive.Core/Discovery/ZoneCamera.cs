using System.Numerics;

namespace Arkive.Core.Discovery;

/// <summary>
/// A player camera volume, or a standard diagonal camera boom in a dedicated gameplay camera level.
/// Positions are in viewer metres and the field of view is recorded in degrees.
/// </summary>
public sealed record ZoneCamera(float[] Minimum, float[] Maximum, float Distance, float Fov, int Priority, bool Attached)
{
    // Default gameplay booms in the raid camera levels are (-800,-800,+1131) UE units.
    public const float DefaultDistance = 16;

    internal static ZoneCamera? Volume(IReadOnlyList<LevelProperty> fields, Vector3 minimum, Vector3 maximum)
    {
        float Scalar(string key) => fields.Float(key) ?? fields.Int(key) ?? 0;
        var range = Scalar("viewdistance") * .01f;
        var fov = Scalar("viewfov");
        if (!float.IsFinite(minimum.LengthSquared() + maximum.LengthSquared()) ||
            minimum.X > maximum.X || minimum.Y > maximum.Y || minimum.Z > maximum.Z ||
            !(range is >= 5 and <= 100 || fov is >= 20 and <= 120)) return null;
        return new([minimum.X, minimum.Y, minimum.Z], [maximum.X, maximum.Y, maximum.Z],
            range is >= 5 and <= 100 ? range : 0, fov is >= 20 and <= 120 ? fov : 0,
            fields.Int("camerapriority") ?? 0, false);
    }

    // Exclude cutaways, overhead mechanics and cameras without an actual base actor.
    internal static ZoneCamera? Boom(Vector3 centre, Vector3 offset, float fov)
    {
        var distance = offset.Length();
        if (!float.IsFinite(centre.LengthSquared()) || distance is not (>= 10 and <= 30) ||
            fov is not (>= 40 and <= 80) ||
            Vector3.Dot(offset / distance, new Vector3(-.5f, MathF.Sqrt(.5f), -.5f)) < .9999f) return null;
        float[] point = [centre.X, centre.Y, centre.Z];
        return new(point, point, distance, fov, 0, true);
    }

    /// <summary>Resolve the local player view independently of the free preview camera.</summary>
    public static (float Distance, float Fov) At(IReadOnlyList<ZoneCamera> cameras, Vector3 point)
    {
        ZoneCamera? volume = null, boom = null;
        var area = float.MaxValue;
        var nearest = 12f * 12;
        foreach (var camera in cameras)
        {
            if (camera.Minimum is not [var x, var y, var z] || camera.Maximum is not [var u, var v, var w]) continue;
            if (camera.Attached)
            {
                var d = Vector3.DistanceSquared(new(x, y, z), point);
                if (d < nearest || d == nearest && boom != null && camera.Distance < boom.Distance)
                {
                    nearest = d;
                    boom = camera;
                }
            }
            else if (point.X >= x && point.X <= u && point.Y >= y && point.Y <= v && point.Z >= z && point.Z <= w)
            {
                var size = (u - x) * (w - z);
                if (volume == null || camera.Priority > volume.Priority || camera.Priority == volume.Priority && size < area)
                {
                    volume = camera;
                    area = size;
                }
            }
        }
        return (volume is { Distance: > 0 } ? volume.Distance : boom?.Distance ?? DefaultDistance,
            volume is { Fov: > 0 } ? volume.Fov : boom?.Fov ?? 55);
    }
}
