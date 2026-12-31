using System.Numerics;

namespace Arkive.Core.Discovery;

public sealed partial class ZoneMapSceneBuilder
{
    // A LandscapeMaterialInstanceConstant reserves one weight channel for visibility.
    // Clip at its half-coverage contour once. This gives the GPU, Zone Viewer, normals and
    // height queries the same holes, without carrying a ninth terrain layer at runtime.
    internal static (Vector3[] Positions, Vector2[] Uvs, uint[] Indices, byte[]? Weights) ClipLandscape(
        Vector3[] positions, Vector2[] uvs, uint[] indices, byte[]? weights, int stride, byte[]? holes)
    {
        if (holes == null || holes.Length != positions.Length || !holes.Any(v => v >= 128))
            return (positions, uvs, indices, weights);
        var points = new List<Vector3>();
        var coordinates = new List<Vector2>();
        var blend = weights == null ? null : new List<byte>();
        var triangles = new List<uint>(indices.Length);
        var shared = new Dictionary<(int, int), uint>();
        uint Vertex(int a, int b)
        {
            if (a > b) (a, b) = (b, a);
            if (shared.TryGetValue((a, b), out var cached)) return cached;
            var id = (uint)points.Count;
            shared.Add((a, b), id);
            // a == b is an original vertex, otherwise this is the shared edge crossing.
            float t = a == b ? 0 : (127.5f - holes[a]) / (holes[b] - holes[a]);
            points.Add(Vector3.Lerp(positions[a], positions[b], t));
            coordinates.Add(Vector2.Lerp(uvs[a], uvs[b], t));
            if (weights != null)
                for (var channel = 0; channel < stride; channel++)
                {
                    int l = weights[a * stride + channel], r = weights[b * stride + channel];
                    blend!.Add((byte)MathF.Round(l + (r - l) * t));
                }
            return id;
        }
        Span<uint> polygon = stackalloc uint[4];
        for (var i = 0; i < indices.Length; i += 3)
        {
            var previous = (int)indices[i + 2];
            var count = 0;
            for (var j = 0; j < 3; j++)
            {
                var current = (int)indices[i + j];
                if ((holes[previous] < 128) != (holes[current] < 128))
                    polygon[count++] = Vertex(previous, current);
                if (holes[current] < 128) polygon[count++] = Vertex(current, current);
                previous = current;
            }
            for (var j = 2; j < count; j++)
            {
                triangles.Add(polygon[0]);
                triangles.Add(polygon[j - 1]);
                triangles.Add(polygon[j]);
            }
        }
        // Scene indices are 16-bit. An unusually large component with many holes
        // can require more boundary vertices than that. Preserve its original indexing.
        if (points.Count > ushort.MaxValue + 1)
        {
            triangles.Clear();
            for (var i = 0; i < indices.Length; i += 3)
                if (holes[indices[i]] < 128 && holes[indices[i + 1]] < 128 && holes[indices[i + 2]] < 128)
                    triangles.AddRange(indices.AsSpan(i, 3));
            return (positions, uvs, triangles.ToArray(), weights);
        }
        return (points.ToArray(), coordinates.ToArray(), triangles.ToArray(), blend?.ToArray());
    }
}
