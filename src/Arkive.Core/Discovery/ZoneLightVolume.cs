using System.Buffers.Binary;
using System.Numerics;

namespace Arkive.Core.Discovery;

/// <summary>UE3 Lightmass samples for moving objects. The level stores two
/// directional RGBE lobes and one ambient RGBE value per sample, independently
/// of the lightmaps on static surfaces.</summary>
public static class ZoneLightVolume
{
    // The cooked Level tail in these packages has a serialized initialization
    // flag, valid FBox, spacing, count and packed samples. Only accept the
    // complete layout, including the empty visibility/distance-field suffix.
    private const int Suffix = 73, Header = 37;
    internal const int Stride = 33, MaximumSamples = 200_000;
    public const int Coefficients = 10;

    private static float Float(ReadOnlySpan<byte> b) => BinaryPrimitives.ReadSingleLittleEndian(b);
    private static Vector3 Point(ReadOnlySpan<byte> b) => new(Float(b), Float(b[4..]), Float(b[8..]));

    internal static byte[]? Read(ReadOnlySpan<byte> level)
    {
        if (level.Length < Header + Stride + Suffix || level[^Suffix..].ContainsAnyExcept((byte)0)) return null;
        int end = level.Length - Suffix;
        for (int count = 1; count <= Math.Min(MaximumSamples, (end - Header) / Stride); count++)
        {
            int start = end - count * Stride;
            var header = level.Slice(start - Header, Header);
            if (BinaryPrimitives.ReadInt32LittleEndian(header[33..]) != count || header[28] != 1 ||
                BinaryPrimitives.ReadInt32LittleEndian(header) != 1 || Float(header[29..]) != 0) continue;
            var min = Point(header[4..]);
            var max = Point(header[16..]);
            if (!float.IsFinite(min.LengthSquared() + max.LengthSquared()) ||
                min.X >= max.X || min.Y >= max.Y || min.Z >= max.Z) continue;
            var records = level[start..end];
            if (Valid(records, min, max)) return records.ToArray();
        }
        return null;
    }

    private static bool Valid(ReadOnlySpan<byte> records, Vector3 min, Vector3 max)
    {
        for (int i = 0; i < records.Length; i += Stride)
        {
            var s = records[i..];
            var position = Point(s);
            var radius = Float(s[12..]);
            if (!float.IsFinite(position.LengthSquared()) || Vector3.Clamp(position, min, max) != position ||
                radius is not (> 0 and <= 1_000_000) || s[32] > 1 ||
                s[23] > 150 || s[27] > 150 || s[31] > 150) return false;
        }
        return true;
    }

    private static Vector3 Colour(ReadOnlySpan<byte> c) => c[3] == 0 ? default :
        new Vector3(c[2], c[1], c[0]) * (MathF.ScaleB(1, c[3] - 128) / 255f);

    private static Vector3 Direction(byte polar, byte azimuth, Matrix4x4 rotation)
    {
        var (sin, cos) = MathF.SinCos(polar * (MathF.PI / 255));
        var (y, x) = MathF.SinCos(azimuth * (2 * MathF.PI / 255) - MathF.PI);
        return Vector3.TransformNormal(new(x * sin, cos, y * sin), rotation);
    }

    /// <summary>Interpolate only samples whose sphere contains the point. Smaller
    /// surface samples take precedence over overlapping coarse volume samples.
    /// The returned quadratic fits a clamped cosine through order two.</summary>
    public static bool Sample(ReadOnlySpan<byte> records, Vector3 position, Matrix4x4 toLocal, Span<Vector4> result)
    {
        if (result.Length < Coefficients) throw new ArgumentException("Missing light coefficients.", nameof(result));
        result = result[..Coefficients];
        result.Clear();
        if (records.Length % Stride != 0 || records.Length > MaximumSamples * Stride || !float.IsFinite(position.LengthSquared()))
            return false;
        var origin = new Vector3(position.X, position.Z, position.Y) * 100;
        float sum = 0;
        for (int i = 0; i < records.Length; i += Stride)
        {
            var s = records[i..];
            float r = Float(s[12..]);
            float distance = Vector3.DistanceSquared(origin, Point(s));
            if (r is not (> 0 and <= 1_000_000) || !(distance < r * r) ||
                s[23] > 150 || s[27] > 150 || s[31] > 150) continue;
            float weight = (1 - distance / (r * r)) / (r * r);
            sum += weight;
            result[0] += new Vector4(Colour(s[28..]), 0) * weight;
            AddLobe(result, Direction(s[16], s[17], toLocal), Colour(s[20..]) * weight);
            AddLobe(result, Direction(s[18], s[19], toLocal), Colour(s[24..]) * weight);
        }
        if (sum <= 0 || !float.IsFinite(sum)) return false;
        for (int i = 0; i < Coefficients; i++) result[i] /= sum;
        return true;
    }

    // One two-metre texel per Lightmass surface-grid step. Lighting the
    // encounter at character height keeps movement continuous while scrubbing.
    // Plane 0 contains the mean plus coverage. The last plane is the fast
    // upward evaluation used for unbaked arena surfaces.
    public const int Side = 33, Planes = Coefficients + 1;
    public const float Spacing = 2;
    public static Vector4[]? Tile(ReadOnlySpan<byte> records, Vector3 centre, Matrix4x4 toLocal,
        CancellationToken token)
    {
        if (records.Length == 0 || records.Length % Stride != 0 || records.Length > Stride * MaximumSamples ||
            !Matrix4x4.Invert(toLocal, out var inverse)) return null;
        const float half = (Side - 1) * Spacing * .5f;
        centre.Y += 1.5f;
        var origin = new Vector3(centre.X, centre.Z, centre.Y) * 100;
        // The persistent level covers kilometres. Most samples cannot touch
        // this tile. Bound the work even on a damaged or overlapping sample set.
        using var candidates = new MemoryStream();
        for (int i = 0; i < records.Length; i += Stride)
        {
            var s = records.Slice(i, Stride);
            float range = Float(s[12..]) + half * 142;
            if (Vector3.DistanceSquared(Point(s), origin) > range * range) continue;
            if (candidates.Length >= 8192 * Stride) return null;
            candidates.Write(s);
        }
        if (candidates.Length == 0) return null;
        var nearby = candidates.GetBuffer().AsSpan(0, (int)candidates.Length);
        Span<Vector4> values = stackalloc Vector4[Coefficients];
        var pixels = new Vector4[Side * Side * Planes];
        bool any = false;
        for (int y = 0; y < Side; y++)
        {
            token.ThrowIfCancellationRequested();
            for (int x = 0; x < Side; x++)
            {
                var offset = new Vector3(x * Spacing - half, 0, y * Spacing - half);
                if (!Sample(nearby, centre + Vector3.TransformNormal(offset, inverse), toLocal, values)) continue;
                int index = y * Side + x;
                any = true;
                for (int j = 0; j < Coefficients; j++) pixels[index + j * Side * Side] = values[j];
                pixels[index].W = 1;
                pixels[index + Coefficients * Side * Side] = values[0] + values[2] + values[5] + Vector4.UnitW;
            }
        }
        return any ? pixels : null;
    }

    // max(0, n.l) ≈ 1/4 + 1/2 (n.l) + 15/32 ((n.l)^2 - 1/3).
    // Keep the spherical mean separate for UE3's character contrast control.
    private static void AddLobe(Span<Vector4> c, Vector3 d, Vector3 colour)
    {
        var l = new Vector4(colour, 0);
        c[0] += .25f * l;
        c[1] += .5f * d.X * l;
        c[2] += .5f * d.Y * l;
        c[3] += .5f * d.Z * l;
        l *= 15f / 32;
        c[4] += (d.X * d.X - 1f / 3) * l;
        c[5] += (d.Y * d.Y - 1f / 3) * l;
        c[6] += (d.Z * d.Z - 1f / 3) * l;
        c[7] += (2 * d.X * d.Y) * l;
        c[8] += (2 * d.Y * d.Z) * l;
        c[9] += (2 * d.Z * d.X) * l;
    }
}
