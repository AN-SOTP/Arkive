using System.Numerics;
using System.Runtime.InteropServices;
using Arkive.Core.Discovery;

namespace Arkive.Core.Particles;

public sealed class ParticleVectorField
{
    public const int MaximumCells = 524288;
    public const int MaximumExportBytes = MaximumCells * 12 + 65536;
    private readonly Vector3[] _vectors;
    private readonly int _x, _y, _z;

    private ParticleVectorField(int x, int y, int z, Vector3[] vectors)
        => (_x, _y, _z, _vectors) = (x, y, z, vectors);

    public static ParticleVectorField? Read(IReadOnlyList<LevelProperty> properties)
    {
        byte[]? Get(string name) => properties.FirstOrDefault(p => p.Name == name)?.Value;
        int Size(string name) => Get(name) is { Length: 4 } bytes ? BitConverter.ToInt32(bytes) : 0;
        int x = Size("sizex"), y = Size("sizey"), z = Size("sizez");
        if (x is < 1 or > 128 || y is < 1 or > 128 || z is < 1 or > 128 || x*y*z > MaximumCells ||
            Get("vectordata") is not { Length: >= 4 } data) return null;
        int count = BitConverter.ToInt32(data), length = x*y*z*3;
        if ((count != length && count != length + 1) || data.Length != 4 + count*4 ||
            count != length && BitConverter.ToInt32(data, data.Length - 4) != 0) return null;
        var vectors = MemoryMarshal.Cast<byte, Vector3>(data.AsSpan(4, length * 4));
        foreach (var vector in vectors)
            if (!float.IsFinite(vector.LengthSquared())) return null;
        return new(x, y, z, vectors.ToArray());
    }

    public bool TrySample(Vector3 cell, out Vector3 value)
    {
        value = default;
        cell += new Vector3(_x, _y, _z) * .5f;
        if (!(cell.X >= 0 && cell.X < _x && cell.Y >= 0 && cell.Y < _y && cell.Z >= 0 && cell.Z < _z)) return false;
        cell = Vector3.Max(cell - new Vector3(.5f), Vector3.Zero);
        int x = (int)cell.X, y = (int)cell.Y, z = (int)cell.Z;
        var t = cell - new Vector3(x,y,z);
        int a = x + _x * (y + _y * z), b = a + (z + 1 < _z ? _x * _y : 0);
        int dx = x + 1 < _x ? 1 : 0, dy = y + 1 < _y ? _x : 0;
        Vector3 Row(int i) => Vector3.Lerp(_vectors[i], _vectors[i + dx], t.X);
        value = Vector3.Lerp(Vector3.Lerp(Row(a), Row(a + dy), t.Y), Vector3.Lerp(Row(b), Row(b + dy), t.Y), t.Z);
        return true;
    }
}
