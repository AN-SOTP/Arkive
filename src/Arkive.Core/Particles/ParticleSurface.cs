using System.Numerics;

namespace Arkive.Core.Particles;

internal sealed class ParticleSurface(Vector3[] points, ushort[] indices, float[] area)
{
    public static ParticleSurface? Create(Vector3[] positions, ushort[] indices)
    {
        if (indices.Length < 3 || indices.Length % 3 != 0) return null;
        var points = new Vector3[positions.Length];
        for (int i = 0; i < positions.Length; i++)
        {
            var p = positions[i];
            points[i] = new Vector3(p.X, p.Z, p.Y) * 100;
            if (!float.IsFinite(points[i].LengthSquared())) return null;
        }
        var area = new float[indices.Length / 3];
        float total = 0;
        for (int i = 0; i < indices.Length; i += 3)
        {
            if (indices[i] >= points.Length || indices[i + 1] >= points.Length || indices[i + 2] >= points.Length) return null;
            var a = points[indices[i]];
            total += Vector3.Cross(points[indices[i + 1]] - a, points[indices[i + 2]] - a).Length();
            area[i / 3] = total;
        }
        return total > 0 && float.IsFinite(total) ? new(points, indices, area) : null;
    }

    public Vector3 Sample(ref CascadeRandom random, bool surfaceOnly)
    {
        var target = random.Next() * area[^1];
        int lo = 0, hi = area.Length - 1;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (area[mid] <= target) lo = mid + 1;
            else hi = mid;
        }
        int first = 3 * lo;
        var edge = Vector3.Lerp(points[indices[first + 1]], points[indices[first + 2]], random.Next());
        var point = Vector3.Lerp(points[indices[first]], edge, MathF.Sqrt(random.Next()));
        return surfaceOnly ? point : point * MathF.Cbrt(random.Next());
    }
}
