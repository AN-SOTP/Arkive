using System.Numerics;
using Arkive.Core.Proportions;
using Arkive.Core.Textures;

namespace Arkive.Core.Mods;

/// <summary>A small, untextured shape preview for the library. Only reads the first GLB mesh.
/// Never loads external buffers, animations, textures or game packages.</summary>
public static class ModMeshThumbnail
{
    private const int Size = 256;

    public static RgbaImage? Draw(byte[] bytes)
    {
        if (bytes.Length is < 28 or > 16 * 1024 * 1024 ||
            System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(12)) > 1024 * 1024) return null;
        var glb = GlbContainer.Parse(bytes);
        var primitives = glb.Json["meshes"]?[0]?["primitives"]?.AsArray();
        if (primitives is null || primitives.Count > 256) return null;
        var vertices = new Dictionary<int, Vector3[]>();
        var parts = new List<(Vector3[] Points, AccessorView Indices)>();
        var min = new Vector3(float.MaxValue);
        var max = new Vector3(float.MinValue);
        int pointsLeft = 160_000, indicesLeft = 600_000;
        foreach (var part in primitives)
        {
            if (((int?)part?["mode"] ?? 4) != 4 || (int?)part?["indices"] is not int index ||
                (int?)part?["attributes"]?["POSITION"] is not int key) continue;
            var indices = glb.Accessor(index);
            if (indices.ComponentType is not (5121 or 5123 or 5125) || indices.Components != 1 ||
                indices.Count < 3 || indices.Count > indicesLeft) return null;
            indicesLeft -= indices.Count;
            if (!vertices.TryGetValue(key, out var points))
            {
                var pos = glb.Accessor(key);
                if (pos.ComponentType != 5126 || pos.Components != 3 || pos.Count < 3 || pos.Count > pointsLeft) return null;
                pointsLeft -= pos.Count;
                vertices.Add(key, points = new Vector3[pos.Count]);
                for (int i = 0; i < points.Length; i++)
                {
                    var v = new Vector3(glb.ReadFloat(pos, i, 0), glb.ReadFloat(pos, i, 1), glb.ReadFloat(pos, i, 2));
                    if (!float.IsFinite(v.LengthSquared())) return null;
                    points[i] = v;
                    min = Vector3.Min(min, v);
                    max = Vector3.Max(max, v);
                }
            }
            parts.Add((points, indices));
        }
        var extent = max - min;
        var diameter = Math.Max(Math.Max(extent.X, extent.Z) + .24f * Math.Min(extent.X, extent.Z), extent.Y);
        if (diameter < .00001f || !float.IsFinite(diameter)) return null;
        foreach (var positions in vertices.Values)
            for (int i = 0; i < positions.Length; i++)
            {
                var v = (positions[i] - (min + max) * .5f) * (.92f * Size / diameter);
                var (x, z) = extent.Z >= extent.X ? (v.Z, v.X) : (v.X, -v.Z);
                positions[i] = new Vector3(Size / 2 + .97f * x - .24f * z, Size / 2 - v.Y, .24f * x + .97f * z);
            }

        var depth = new float[Size * Size];
        Array.Fill(depth, float.NegativeInfinity);
        var pixels = new byte[depth.Length * 4];
        int budget = 8_000_000;
        foreach (var (points, indices) in parts)
        {
            Vector3 At(int n) => points[glb.ReadInt(indices, n, 0)];
            for (int i = 0; i + 2 < indices.Count; i += 3)
            {
                var a = At(i);
                var b = At(i + 1);
                var c = At(i + 2);
                var u = b - a;
                var v = c - a;
                var normal = Vector3.Cross(u, v);
                if (Math.Abs(normal.Z) < .0001f) continue;
                var lo = Vector3.Max(Vector3.Zero, Vector3.Min(a, Vector3.Min(b, c)));
                var hi = Vector3.Min(new Vector3(Size - 1), Vector3.Max(a, Vector3.Max(b, c)));
                budget -= ((int)(hi.X - lo.X) + 2) * ((int)(hi.Y - lo.Y) + 2);
                if (budget < 0) return null;
                var facing = Vector3.Normalize(normal) * Math.Sign(normal.Z);
                var light = Math.Clamp(Vector3.Dot(facing, new Vector3(-.45f, -.65f, .61f)), 0, 1);
                var tone = (byte)(62 + 153 * light + 32 * (1 - facing.Z));
                for (int y = (int)lo.Y; y <= hi.Y; y++)
                for (int x = (int)lo.X; x <= hi.X; x++)
                {
                    float s = ((x - a.X) * v.Y - (y - a.Y) * v.X) / normal.Z;
                    float t = ((y - a.Y) * u.X - (x - a.X) * u.Y) / normal.Z;
                    if (s < 0 || t < 0 || s + t > 1) continue;
                    var z = a.Z + s * u.Z + t * v.Z;
                    int p = y * Size + x;
                    if (z <= depth[p]) continue;
                    depth[p] = z;
                    pixels[p * 4] = (byte)(tone * .88);
                    pixels[p * 4 + 1] = (byte)(tone * .93);
                    pixels[p * 4 + 2] = tone;
                    pixels[p * 4 + 3] = 255;
                }
            }
        }
        return budget == 8_000_000 ? null : new(Size, Size, pixels);
    }
}
