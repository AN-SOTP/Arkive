using System.Numerics;

namespace Arkive.Core.Particles;

public sealed class CascadeCollision
{
    private const int Radius = 64, Side = Radius * 2, Layers = 8;
    private const int BlockSize = 1024;
    private readonly List<int>?[] _cells = new List<int>?[Side * Side * Layers];
    private readonly List<Face[]> _blocks = [];
    private int _remaining = 1_500_000;
    private readonly record struct Face(Vector3 A, Vector3 B, Vector3 C, Vector3 Normal, float Bottom, float Top);
    private static int Cell(float x) => (int)Math.Clamp(x + Radius, 0, Side - 1);
    private static int Layer(float y) => (int)Math.Clamp((y + 6) * .5f, 0, Layers - 1);
    public int Count { get; private set; }
    public bool Full => _remaining <= 0 || Count >= 512_000;
    private readonly List<(Vector3 Position, float Range, float Strength, float Exponent)> _attractors = [];

    public void AddAttractor(Vector3 position, float range, float strength, float exponent)
    {
        if (_attractors.Count < 256 && range > 0 && exponent >= 0 && float.IsFinite(position.LengthSquared() + range + strength + exponent))
            _attractors.Add((position, range, strength, exponent));
    }

    internal Vector3 Force(Vector3 point)
    {
        var force = Vector3.Zero;
        foreach (var (position, range, strength, exponent) in _attractors)
        {
            var delta = position - point;
            float length = delta.Length();
            if (length < 1e-6f || length > range) continue;
            var weight = exponent == 0 ? 1 : MathF.Pow(1 - length / range, exponent);
            force += delta * (weight * strength / length);
        }
        return force;
    }

    public void Add(Vector3 a, Vector3 b, Vector3 c)
    {
        if (Full) return;
        var ab = b - a;
        var ac = c - a;
        var normal = Vector3.Cross(ab, ac);
        var length = normal.LengthSquared();
        // Walkable faces are already sampled in the arena height field.
        if (!float.IsFinite(length) || length < 1e-8f || normal.Y * normal.Y >= .5f * length) return;
        var min = Vector3.Min(a, Vector3.Min(b, c));
        var max = Vector3.Max(a, Vector3.Max(b, c));
        if (min.X > Radius || max.X < -Radius || min.Z > Radius || max.Z < -Radius || min.Y > 10 || max.Y < -6) return;
        int x0 = Cell(min.X), x1 = Cell(max.X), z0 = Cell(min.Z), z1 = Cell(max.Z);
        int y0 = Layer(min.Y), y1 = Layer(max.Y);
        int cost = (x1 - x0 + 1) * (z1 - z0 + 1) * (y1 - y0 + 1);
        if (cost > _remaining) return;
        _remaining -= cost;
        var index = Count++;
        if (index % BlockSize == 0) _blocks.Add(new Face[BlockSize]);
        _blocks[^1][index % BlockSize] = new(a, ab, ac, normal / MathF.Sqrt(length), min.Y, max.Y);
        for (int y = y0; y <= y1; y++)
        for (int z = z0; z <= z1; z++)
        for (int x = x0; x <= x1; x++) (_cells[(y * Side + z) * Side + x] ??= []).Add(index);
    }

    public bool Trace(Vector3 start, Vector3 end, out float fraction, out Vector3 normal)
    {
        normal = default;
        fraction = 1;
        if (Count == 0 || start == end) return false;
        var d = end - start;
        var min = Vector3.Min(start, end);
        var max = Vector3.Max(start, end);
        if (!float.IsFinite(d.LengthSquared()) || min.X > Radius || max.X < -Radius || min.Z > Radius || max.Z < -Radius ||
            min.Y > 10 || max.Y < -6) return false;
        int x0 = Cell(min.X), x1 = Cell(max.X), z0 = Cell(min.Z), z1 = Cell(max.Z);
        int y0 = Layer(min.Y), y1 = Layer(max.Y);
        int remaining = 8192;
        for (int y = y0; y <= y1; y++)
        for (int z = z0; z <= z1; z++)
        for (int x = x0; x <= x1; x++)
        {
            if (_cells[(y * Side + z) * Side + x] is not { } cell) continue;
            foreach (var i in cell)
            {
                if (--remaining < 0) return normal != default;
                ref readonly var face = ref _blocks[i / BlockSize][i % BlockSize];
                if (min.Y > face.Top || max.Y < face.Bottom) continue;
                float dot = Vector3.Dot(d, face.Normal);
                if (Math.Abs(dot) < 1e-7f) continue;
                float t = Vector3.Dot(face.A - start, face.Normal) / dot;
                if (t <= 1e-5f || t > fraction) continue;
                var p = start - face.A + d * t;
                if (Vector3.Dot(Vector3.Cross(face.B, p), face.Normal) < 0 ||
                    Vector3.Dot(Vector3.Cross(p, face.C), face.Normal) < 0 ||
                    Vector3.Dot(Vector3.Cross(face.C - face.B, p - face.B), face.Normal) < 0) continue;
                normal = dot < 0 ? face.Normal : -face.Normal;
                fraction = t;
            }
        }
        return normal != default;
    }
}
