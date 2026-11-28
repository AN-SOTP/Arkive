namespace Arkive.SmokeTests;

/// <summary>
/// The package byte checks compare whole runs of bytes. These tests keep the byte-by-byte walk they replaced and
/// require the same answer from both for many made-up inputs.
/// </summary>
internal static class ByteComparisonSmokeTests
{
    internal static IReadOnlyList<SmokeTestCase> Cases { get; } =
    [
        new("checks unrelated logical bytes exactly as a byte-by-byte walk does", TestUnrelatedBytesMatchByteWalk),
        new("checks retained source bytes exactly as a byte-by-byte walk does", TestRetainedBytesMatchByteWalk),
        new("finds the first byte off the audited plan exactly as a byte-by-byte walk does", TestPlanDifferenceMatchesByteWalk),
    ];

    private static void TestUnrelatedBytesMatchByteWalk()
    {
        var random = new Random(20260707);
        var accepted = 0;
        var refused = 0;
        for (var round = 0; round < 40_000; round++)
        {
            var (source, output, ranges) = MakeBuffers(random, sameLengthBias: 9);
            var serialOffset = random.Next(-3, source.Length + 4);
            var serialSize = random.Next(-2, source.Length + 4);
            var expected = ReferenceUnrelated(source, output, serialOffset, serialSize, ranges);
            var actual = LogicalByteComparison.UnrelatedBytesIdentical(source, output, serialOffset, serialSize, ranges);
            Assert(actual == expected,
                $"unrelated-bytes check answered {actual}, the byte walk {expected} (round {round}: {Describe(source, output, ranges)}, serial {serialOffset}+{serialSize})");
            if (expected) accepted++;
            else refused++;
        }
        Assert(accepted > 2_000 && refused > 2_000, $"the inputs were one-sided: {accepted} accepted, {refused} refused");

        // A long buffer whose whole serial range and whole metadata range differ, and nothing else.
        var large = new byte[3 * 1024 * 1024];
        random.NextBytes(large);
        var changed = large.ToArray();
        for (var index = 1_000_000; index < 2_000_000; index++) changed[index] ^= 0x5A;
        for (var index = 100; index < 228; index++) changed[index] ^= 0xFF;
        (long Offset, int Size)[] metadata = [(100, 128)];
        Assert(LogicalByteComparison.UnrelatedBytesIdentical(large, changed, 1_000_000, 1_000_000, metadata),
            "differences inside the serial and metadata ranges were refused");
        changed[2_000_000] ^= 1;
        Assert(!LogicalByteComparison.UnrelatedBytesIdentical(large, changed, 1_000_000, 1_000_000, metadata),
            "a changed byte just past the serial range was accepted");
        changed[2_000_000] ^= 1;
        changed[99] ^= 1;
        Assert(!LogicalByteComparison.UnrelatedBytesIdentical(large, changed, 1_000_000, 1_000_000, metadata),
            "a changed byte just before a metadata range was accepted");
        changed[99] ^= 1;
        changed[228] ^= 1;
        Assert(!LogicalByteComparison.UnrelatedBytesIdentical(large, changed, 1_000_000, 1_000_000, metadata),
            "a changed byte just past a metadata range was accepted");
        changed[228] ^= 1;
        changed[^1] ^= 1;
        Assert(!LogicalByteComparison.UnrelatedBytesIdentical(large, changed, 1_000_000, 1_000_000, metadata),
            "a changed last byte was accepted");
        Assert(!LogicalByteComparison.UnrelatedBytesIdentical(large, large.AsSpan(0, large.Length - 1), 0, large.Length, []),
            "buffers of different lengths were accepted");
    }

    private static void TestRetainedBytesMatchByteWalk()
    {
        var random = new Random(20260708);
        var accepted = 0;
        var refused = 0;
        for (var round = 0; round < 40_000; round++)
        {
            var (source, output, ranges) = MakeBuffers(random, sameLengthBias: 2);
            var expected = ReferenceRetained(source, output, ranges);
            var actual = LogicalByteComparison.RetainedSourceBytesIdentical(source, output, ranges);
            Assert(actual == expected,
                $"retained-bytes check answered {actual}, the byte walk {expected} (round {round}: {Describe(source, output, ranges)})");
            if (expected) accepted++;
            else refused++;
        }
        Assert(accepted > 2_000 && refused > 2_000, $"the inputs were one-sided: {accepted} accepted, {refused} refused");

        var large = new byte[2 * 1024 * 1024];
        random.NextBytes(large);
        var grown = large.Concat(new byte[4096]).ToArray();
        for (var index = 500_000; index < 500_064; index++) grown[index] ^= 0x33;
        (long Offset, int Size)[] metadata = [(500_000, 64)];
        Assert(LogicalByteComparison.RetainedSourceBytesIdentical(large, grown, metadata),
            "a longer output that keeps every source byte outside its metadata was refused");
        grown[500_064] ^= 1;
        Assert(!LogicalByteComparison.RetainedSourceBytesIdentical(large, grown, metadata),
            "a changed byte just past a metadata range was accepted");
        Assert(!LogicalByteComparison.RetainedSourceBytesIdentical(large, large.AsSpan(0, large.Length - 1), [(0, large.Length)]),
            "an output shorter than its source was accepted");
    }

    private static void TestPlanDifferenceMatchesByteWalk()
    {
        var random = new Random(20260709);
        var matched = 0;
        var differed = 0;
        for (var round = 0; round < 40_000; round++)
        {
            var position = random.Next(4) == 0 ? 0 : random.NextInt64(0, 5_000_000_000);
            var length = random.Next(8) == 0 ? 0 : random.Next(1, 96);
            var source = new byte[length];
            if (random.Next(3) != 0) random.NextBytes(source);

            // Patches are four bytes each, as in a plan; some lie before, across the edges of, or after the run.
            var patches = new Dictionary<long, byte>();
            var patchCount = random.Next(5);
            for (var patch = 0; patch < patchCount; patch++)
            {
                var start = position + random.Next(-6, length + 6);
                for (var offset = 0; offset < 4; offset++)
                {
                    // Sometimes the patched value is the value the source already has.
                    var relative = start + offset - position;
                    var value = random.Next(3) == 0 && relative >= 0 && relative < length
                        ? source[relative]
                        : (byte)random.Next(256);
                    patches.TryAdd(start + offset, value);
                }
            }

            var image = source.ToArray();
            foreach (var (offset, value) in patches)
                if (offset >= position && offset - position < length)
                    image[offset - position] = value;
            switch (random.Next(5))
            {
                case 0 when length > 0:
                    image[random.Next(length)] ^= (byte)random.Next(1, 256);
                    break;
                case 1 when patches.Count > 0:
                    // Put the source byte back at a patched offset: wrong unless the patch equals the source there.
                    var back = patches.Keys.ElementAt(random.Next(patches.Count)) - position;
                    if (back >= 0 && back < length) image[back] = source[back];
                    break;
                case 2 when length > 1:
                    image[0] ^= 1;
                    image[^1] ^= 1;
                    break;
            }

            var expected = ReferencePlanDifference(source, image, position, patches);
            var actual = LogicalByteComparison.FirstDifferenceFromPlan(source.ToArray(), image, position, patches);
            Assert(actual == expected,
                $"plan check reported 0x{actual:X}, the byte walk 0x{expected:X} (round {round}, position {position}, length {length})");
            if (expected < 0) matched++;
            else differed++;
        }
        Assert(matched > 2_000 && differed > 2_000, $"the inputs were one-sided: {matched} matched, {differed} differed");

        // A patched offset must hold the patched value even where the image still equals the source.
        byte[] plain = [1, 2, 3, 4, 5, 6, 7, 8];
        var unpatched = new Dictionary<long, byte> { [1002] = 9 };
        Assert(LogicalByteComparison.FirstDifferenceFromPlan(plain.ToArray(), plain, 1000, unpatched) == 1002,
            "an image that kept the source byte at a patched offset was accepted");
        byte[] patched = [1, 2, 9, 4, 5, 6, 7, 8];
        Assert(LogicalByteComparison.FirstDifferenceFromPlan(plain.ToArray(), patched, 1000, unpatched) == -1,
            "an image holding the patched value was refused");
        Assert(LogicalByteComparison.FirstDifferenceFromPlan(plain.ToArray(), patched, 1000, new Dictionary<long, byte>()) == 1002,
            "a changed byte nothing planned was accepted");
    }

    private static (byte[] Source, byte[] Output, (long Offset, int Size)[] Ranges) MakeBuffers(Random random, int sameLengthBias)
    {
        var length = random.Next(10) == 0 ? 0 : random.Next(1, 80);
        var source = new byte[length];
        if (random.Next(4) != 0) random.NextBytes(source);

        var ranges = new (long Offset, int Size)[random.Next(5)];
        for (var index = 0; index < ranges.Length; index++)
        {
            // Empty, negative, overlapping and out-of-buffer ranges all occur.
            ranges[index] = (random.Next(-4, length + 5), random.Next(8) == 0 ? random.Next(-3, 1) : random.Next(0, length + 3));
        }

        byte[] output;
        var lengthChoice = random.Next(sameLengthBias + 2);
        if (lengthChoice == 0) output = source.AsSpan(0, random.Next(length + 1)).ToArray();
        else if (lengthChoice == 1) output = [.. source, .. Bytes(random, random.Next(1, 12))];
        else output = source.ToArray();

        switch (random.Next(6))
        {
            case 0:
                break;
            case 1:
                // Change bytes inside ranges only.
                foreach (var range in ranges)
                    for (var index = Math.Max(0L, range.Offset); index < range.Offset + range.Size && index < Math.Min(length, output.Length); index++)
                        if (random.Next(2) == 0) output[index] ^= (byte)random.Next(1, 256);
                break;
            case 2 when ranges.Length > 0:
                // Change one byte at or beside a range edge.
                var chosen = ranges[random.Next(ranges.Length)];
                long[] edges = [chosen.Offset - 1, chosen.Offset, chosen.Offset + chosen.Size - 1, chosen.Offset + chosen.Size];
                var edge = edges[random.Next(edges.Length)];
                if (edge >= 0 && edge < output.Length) output[edge] ^= (byte)random.Next(1, 256);
                break;
            case 3 when output.Length > 0:
                output[random.Next(output.Length)] ^= (byte)random.Next(1, 256);
                break;
            case 4 when output.Length > 0:
                output[0] ^= 1;
                output[^1] ^= 1;
                break;
            default:
                for (var index = 0; index < output.Length; index++)
                    if (random.Next(6) == 0) output[index] ^= (byte)random.Next(1, 256);
                break;
        }
        return (source, output, ranges);
    }

    private static byte[] Bytes(Random random, int count)
    {
        var bytes = new byte[count];
        random.NextBytes(bytes);
        return bytes;
    }

    private static string Describe(byte[] source, byte[] output, (long Offset, int Size)[] ranges) =>
        $"source {Convert.ToHexString(source)}, output {Convert.ToHexString(output)}, ranges {string.Join(' ', ranges.Select(range => $"{range.Offset}+{range.Size}"))}";

    // The three walks below are the checks as they were before they compared whole runs. They stay here unchanged.

    private static bool ReferenceUnrelated(
        ReadOnlySpan<byte> source,
        ReadOnlySpan<byte> output,
        int serialOffset,
        int serialSize,
        IReadOnlyList<(long Offset, int Size)> metadataRanges)
    {
        if (source.Length != output.Length) return false;
        for (var index = 0; index < source.Length; index++)
        {
            if (index >= serialOffset && index < serialOffset + serialSize) continue;
            if (metadataRanges.Any(range => index >= range.Offset && index < range.Offset + range.Size)) continue;
            if (source[index] != output[index]) return false;
        }
        return true;
    }

    private static bool ReferenceRetained(
        ReadOnlySpan<byte> source,
        ReadOnlySpan<byte> output,
        IReadOnlyList<(long Offset, int Size)> metadataRanges)
    {
        if (output.Length < source.Length) return false;
        for (var index = 0; index < source.Length; index++)
        {
            if (metadataRanges.Any(range =>
                    index >= range.Offset && index < range.Offset + range.Size)) continue;
            if (source[index] != output[index]) return false;
        }
        return true;
    }

    private static long ReferencePlanDifference(byte[] sourceBuffer, byte[] imageBuffer, long position, Dictionary<long, byte> patchBytes)
    {
        for (var index = 0; index < sourceBuffer.Length; index++)
        {
            var logicalOffset = position + index;
            var expected = patchBytes.TryGetValue(logicalOffset, out var patched)
                ? patched
                : sourceBuffer[index];
            if (imageBuffer[index] != expected) return logicalOffset;
        }
        return -1;
    }
}
