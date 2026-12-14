using System.Numerics;
using System.Runtime.CompilerServices;

namespace Arkive.Core.Particles;

internal struct CascadeRandom(int seed)
{
    private int _state = seed;
    public float Next()
    {
        _state = unchecked(_state * 196314165 + 907633515);
        return (_state & 0x7fffff) / 8388608f;
    }

    public Vector3 Vector() => new(Next(), Next(), Next());
}

internal readonly struct CascadeDistribution
{
    private readonly ParticleTableModel? _table;
    private readonly Vector3 _fallback;

    public CascadeDistribution(ParticleTableModel? table, float fallback = 0)
    {
        _table = table;
        _fallback = new(fallback);
    }

    public bool Present => _table != null;
    public float UpperBound => _table is null ? _fallback.X : _table.Values.Skip(2).Max();

    public Vector3 Draw(float time, ref CascadeRandom random)
    {
        var t = _table;
        if (t == null || t.ChunkSize < 2 * t.Dimensions) return At(time, default);
        return At(time, t.Dimensions == 1 || t.Operation == 3 ? new Vector3(random.Next()) : random.Vector());
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public Vector3 At(float time, Vector3 fraction)
    {
        if (_table is not { } t) return _fallback;
        if (t.Curve is { Length: > 0 } curve) return Curve(t.Values, t.Dimensions, curve, time);
        int width = t.ChunkSize, size = t.Dimensions, last = (t.Values.Length - 2) / width - 1;
        float position = Math.Clamp((time - t.StartTime) * t.TimeScale, 0, last);
        int index = (int)position;
        if (width >= size * 2)
        {
            if (t.Operation == 3) fraction = fraction.X >= .5f ? Vector3.One : Vector3.Zero;
            else switch (t.AxisLock & 7)
            {
                case 1: fraction.Y = fraction.X; break;
                case 2: fraction.Z = fraction.X; break;
                case 3: fraction.Z = fraction.Y; break;
                case 4: fraction = new(fraction.X); break;
            }
        }
        var a = Value(t, 2 + index * width, fraction);
        if (index == last || position == index) return a;
        return Vector3.Lerp(a, Value(t, 2 + (index + 1) * width, fraction), position - index);
    }

    private static Vector3 Value(ParticleTableModel t, int i, Vector3 fraction)
    {
        var v = t.Values;
        if (t.Dimensions == 1)
            return new(t.ChunkSize < 2 ? v[i] : float.Lerp(v[i], v[i + 1], fraction.X));
        var low = new Vector3(v.AsSpan(i, 3));
        return t.ChunkSize < 6 ? low : low + (new Vector3(v.AsSpan(i + 3, 3)) - low) * fraction;
    }

    private static Vector3 Curve(float[] values, int dimensions, ParticleCurveKey[] keys, float time)
    {
        Vector3 Channels(float[] data, int start = 0) => dimensions == 1 ? new(data[start]) : new(data.AsSpan(start, 3));
        int lo = 0, hi = keys.Length;
        while (lo + 1 < hi)
        {
            var mid = (lo + hi) / 2;
            if (keys[mid].Time <= time) lo = mid;
            else hi = mid;
        }
        var a = keys[lo];
        var x = Channels(values, 2 + lo * dimensions);
        if (hi == keys.Length || time <= a.Time || a.Mode == "cim_constant") return x;
        var b = keys[hi];
        var y = Channels(values, 2 + hi * dimensions);
        var span = b.Time - a.Time;
        var t = (time - a.Time) / span;
        if (a.Mode == "cim_linear") return Vector3.Lerp(x, y, t);
        return Vector3.Lerp(x, y, t * t * (3 - 2 * t)) +
            span * t * (1 - t) * ((1 - t) * Channels(a.Leave) - t * Channels(b.Arrive));
    }
}
