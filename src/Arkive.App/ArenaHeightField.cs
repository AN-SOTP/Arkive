using System.Numerics;
using Arkive.Core.Particles;

namespace Arkive.App;

internal sealed class ArenaHeightField
{
    private const int Radius = 128;
    private const int Side = Radius * 2 + 1;
    private readonly short?[] _heights = new short?[Side * Side];
    private int _remaining = 8_000_000;
    private int _detailsRemaining = 8_000_000;
    private Vector3[] _points = [];
    public short?[]? Samples { get; private set; }
    public CascadeCollision Walls { get; } = new();

    public float? PlatformHeight(int metresAhead = 0)
    {
        var centreX = Radius + Math.Clamp(metresAhead, -56, 56) * 2;
        // The boss can occupy a hole. Sample the surrounding eight metres, excluding distant storeys.
        Span<short> samples = stackalloc short[33 * 33];
        int count = 0;
        for (int z = -16; z <= 16; z++)
        for (int x = -16; x <= 16; x++)
            if (x * x + z * z <= 256 && _heights[(Radius + z) * Side + centreX + x] is short h && h is > -150 and < 150)
                samples[count++] = h;
        if (count < 32) return null;
        samples[..count].Sort();
        var median = samples[count / 2];
        // A boss beside the platform can have no triangle at its own origin. Require
        // at least eight square metres of nearby floor at a consistent height, so a
        // post, a steep pile of debris or a distant storey cannot qualify on its own.
        int flat = 0;
        foreach (short h in samples[..count])
            if (Math.Abs(h - median) <= 20 && ++flat == 32) return median * .01f;
        return null;
    }

    // Local, half-metre grid. Keep the surface nearest the recorded spawn plane, not overhead scenery.
    public void Add(ReadOnlySpan<Vector3> vertices, ReadOnlySpan<ushort> indices, Matrix4x4 transform, bool detail,
        CancellationToken token)
    {
        ref var budget = ref (detail ? ref _detailsRemaining : ref _remaining);
        if (budget <= 0 || indices.Length < 3 || detail && Walls.Full) return;
        vertices = vertices[..Math.Min(vertices.Length, ushort.MaxValue + 1)];
        if (_points.Length < vertices.Length) _points = new Vector3[vertices.Length];
        for (var i = 0; i < vertices.Length; i++)
            _points[i] = Vector3.Transform(vertices[i], transform);
        for (var i = 0; i + 2 < indices.Length && budget > 0; i += 3)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            budget--;
            if (indices[i] >= vertices.Length || indices[i + 1] >= vertices.Length || indices[i + 2] >= vertices.Length) continue;
            var a = _points[indices[i]];
            var b = _points[indices[i + 1]];
            var c = _points[indices[i + 2]];
            var min = Vector3.Min(a, Vector3.Min(b, c));
            var max = Vector3.Max(a, Vector3.Max(b, c));
            if (min.Y > 10 || max.Y < -6 || min.X > 64 || max.X < -64 || min.Z > 64 || max.Z < -64) continue;
            var normal = Vector3.Cross(b - a, c - a);
            var areaSquared = normal.LengthSquared();
            if (normal.Y * normal.Y < .5f * areaSquared)
            {
                // Cover structural surfaces across the arena before spending the remaining budget on small bevels.
                if (detail == (areaSquared < .0004f)) Walls.Add(a, b, c);
                if (detail && Walls.Full) return;
                continue;
            }
            if (detail || min.Y > 6 || Math.Abs(normal.Y) < 1e-6f) continue;
            b -= a;
            c -= a;
            var x0 = Math.Max(-Radius, (int)MathF.Ceiling(min.X * 2));
            var x1 = Math.Min(Radius, (int)MathF.Floor(max.X * 2));
            var z0 = Math.Max(-Radius, (int)MathF.Ceiling(min.Z * 2));
            var z1 = Math.Min(Radius, (int)MathF.Floor(max.Z * 2));
            for (var z = z0; z <= z1; z++)
            for (var x = x0; x <= x1; x++)
            {
                if (--_remaining < 0) return;
                var dx = a.X - x * .5f;
                var dz = a.Z - z * .5f;
                var u = (dx * c.Z - dz * c.X) / normal.Y;
                var v = (dz * b.X - dx * b.Z) / normal.Y;
                if (u < -.0001f || v < -.0001f || u + v > 1.0001f) continue;
                var y = a.Y + b.Y * u + c.Y * v;
                if (!float.IsFinite(y) || Math.Abs(y) > 6) continue;
                var index = (z + Radius) * Side + x + Radius;
                var height = (short)MathF.Round(y * 100);
                if (_heights[index] is not { } previous || Math.Abs(height) < Math.Abs(previous))
                    _heights[index] = height;
                Samples = _heights;
            }
        }
    }
}
