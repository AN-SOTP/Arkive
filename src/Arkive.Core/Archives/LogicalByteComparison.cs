namespace Arkive.Core.Archives;

/// <summary>
/// Byte comparisons used when a rebuilt logical package is checked against its
/// source. Each one compares whole runs of bytes and looks at the allowed
/// ranges only where two bytes differ, so it answers exactly what a
/// byte-by-byte walk would answer.
/// </summary>
public static class LogicalByteComparison
{
    /// <summary>
    /// True when both buffers have the same length and every byte outside the
    /// serial range and outside every metadata range is the same.
    /// </summary>
    public static bool UnrelatedBytesIdentical(
        ReadOnlySpan<byte> source,
        ReadOnlySpan<byte> output,
        int serialOffset,
        int serialSize,
        IReadOnlyList<(long Offset, int Size)> metadataRanges)
    {
        if (source.Length != output.Length) return false;
        var index = 0;
        while (index < source.Length)
        {
            index += source[index..].CommonPrefixLength(output[index..]);
            if (index >= source.Length) break;
            if (index >= serialOffset && index < serialOffset + serialSize)
            {
                index = serialOffset + serialSize;
                continue;
            }
            var end = EndOfRangeHolding(index, metadataRanges);
            if (end < 0) return false;
            index = (int)Math.Min(end, source.Length);
        }
        return true;
    }

    /// <summary>
    /// True when the output is at least as long as the source and every source
    /// byte outside every metadata range is the same in the output.
    /// </summary>
    public static bool RetainedSourceBytesIdentical(
        ReadOnlySpan<byte> source,
        ReadOnlySpan<byte> output,
        IReadOnlyList<(long Offset, int Size)> metadataRanges)
    {
        if (output.Length < source.Length) return false;
        var index = 0;
        while (index < source.Length)
        {
            index += source[index..].CommonPrefixLength(output[index..]);
            if (index >= source.Length) break;
            var end = EndOfRangeHolding(index, metadataRanges);
            if (end < 0) return false;
            index = (int)Math.Min(end, source.Length);
        }
        return true;
    }

    /// <summary>
    /// Compares one run of an image with the bytes planned for it: the source
    /// bytes, with every patched offset holding its patched value. Writes the
    /// patched values into <paramref name="expected"/>. Returns the logical
    /// offset of the first byte that differs, or -1 when the run matches.
    /// </summary>
    public static long FirstDifferenceFromPlan(
        Span<byte> expected,
        ReadOnlySpan<byte> image,
        long position,
        IReadOnlyDictionary<long, byte> patchBytes)
    {
        if (image.Length != expected.Length)
            throw new ArgumentException("Both runs must have the same length.", nameof(image));
        foreach (var (offset, value) in patchBytes)
        {
            if (offset < position) continue;
            var relative = offset - position;
            if (relative < expected.Length) expected[(int)relative] = value;
        }
        var common = expected.CommonPrefixLength(image);
        return common == expected.Length ? -1 : position + common;
    }

    private static long EndOfRangeHolding(int index, IReadOnlyList<(long Offset, int Size)> ranges)
    {
        for (var item = 0; item < ranges.Count; item++)
        {
            var range = ranges[item];
            if (index >= range.Offset && index < range.Offset + range.Size)
                return range.Offset + range.Size;
        }
        return -1;
    }
}
