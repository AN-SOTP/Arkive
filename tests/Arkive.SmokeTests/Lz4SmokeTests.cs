using Arkive.Core.Compression;

namespace Arkive.SmokeTests;

/// <summary>
/// The LZ4 encoder and decoder and the package reader borrow their buffers instead of allocating them for every
/// block. These tests hold them to the encoder and decoder kept in <see cref="ReferenceLz4BlockEncoder"/> and
/// <see cref="ReferenceLz4BlockDecoder"/>: the same bytes out, and the same refusals, for many made-up inputs.
/// </summary>
internal static class Lz4SmokeTests
{
    internal static IReadOnlyList<SmokeTestCase> Cases { get; } =
    [
        new("LZ4-encodes every block byte for byte as the kept encoder does", TestEncoderMatchesReference),
        new("LZ4-encodes the same bytes from many threads at once", TestEncoderIsThreadSafe),
        new("LZ4-decodes and refuses blocks exactly as the kept decoder does", TestDecoderMatchesReference),
        new("reads packages of several chunks, protected, stored and old raw blocks, in any order", TestChunkedPackageReads),
    ];

    private static void TestEncoderMatchesReference()
    {
        var blocks = 0;
        long bytes = 0;
        foreach (var (name, input) in Inputs())
        {
            var expected = ReferenceLz4BlockEncoder.Encode(input);
            var actual = Lz4BlockEncoder.Encode(input);
            Assert(actual.AsSpan().SequenceEqual(expected),
                $"the encoder wrote different bytes for {name} ({input.Length:N0} bytes): {actual.Length:N0} against {expected.Length:N0}, " +
                $"first difference at {actual.AsSpan().CommonPrefixLength(expected):N0}");
            Assert(Lz4BlockEncoder.EncodeLiteralOnly(input).AsSpan().SequenceEqual(ReferenceLz4BlockEncoder.EncodeLiteralOnly(input)),
                $"the literal-only encoder wrote different bytes for {name} ({input.Length:N0} bytes)");
            if (input.Length > 0)
            {
                Assert(Lz4BlockDecoder.Decode(actual, input.Length).AsSpan().SequenceEqual(input),
                    $"{name} ({input.Length:N0} bytes) did not decode back to itself");
                Assert(Lz4BlockDecoder.Decode(Lz4BlockEncoder.EncodeLiteralOnly(input), input.Length).AsSpan().SequenceEqual(input),
                    $"{name} ({input.Length:N0} bytes) did not decode back from its literal-only block");
            }
            blocks++;
            bytes += input.Length;
        }
        Assert(blocks > 3_000 && bytes > 20_000_000, $"too few inputs were compared: {blocks:N0} blocks, {bytes:N0} bytes");
        Console.WriteLine($"  {blocks:N0} blocks, {bytes:N0} bytes: the same LZ4 bytes from the encoder in use and the kept one");
    }

    private static void TestEncoderIsThreadSafe()
    {
        var inputs = Inputs().Where(item => item.Input.Length is > 0 and <= 300_000).Select(item => item.Input).Take(600).ToArray();
        var expected = inputs.Select(input => ReferenceLz4BlockEncoder.Encode(input)).ToArray();
        var wrong = 0;
        Parallel.For(0, inputs.Length * 4, new ParallelOptions { MaxDegreeOfParallelism = 8 }, index =>
        {
            var input = inputs[index % inputs.Length];
            if (!Lz4BlockEncoder.Encode(input).AsSpan().SequenceEqual(expected[index % inputs.Length])) Interlocked.Increment(ref wrong);
        });
        Assert(wrong == 0, $"{wrong:N0} blocks encoded on several threads at once came out different");
    }

    private static void TestDecoderMatchesReference()
    {
        var random = new Random(20260711);
        var valid = 0;
        var refused = 0;
        foreach (var (name, input) in Inputs().Where(item => item.Input.Length is > 0 and <= 70_000))
        {
            var block = Lz4BlockEncoder.Encode(input);
            Compare(block, input.Length, name);
            // The same block with a wrong length, cut short, and with bytes changed: both decoders must agree on each.
            Compare(block, input.Length + 1, name + ", one byte more expected");
            Compare(block, Math.Max(0, input.Length - 1), name + ", one byte fewer expected");
            Compare(block.AsSpan(0, random.Next(block.Length)).ToArray(), input.Length, name + ", cut short");
            for (var round = 0; round < 3; round++)
            {
                var damaged = block.ToArray();
                for (var change = random.Next(1, 4); change > 0; change--) damaged[random.Next(damaged.Length)] = (byte)random.Next(256);
                Compare(damaged, input.Length, name + ", damaged");
            }
        }
        // Blocks no encoder wrote: random bytes read as LZ4.
        for (var round = 0; round < 20_000; round++)
        {
            var noise = new byte[random.Next(0, 64)];
            random.NextBytes(noise);
            Compare(noise, random.Next(0, 200), "random bytes");
        }
        Assert(valid > 3_000 && refused > 3_000, $"the blocks were one-sided: {valid:N0} decoded, {refused:N0} refused");

        void Compare(byte[] block, int length, string what)
        {
            byte[]? expected = null;
            Exception? expectedError = null;
            try { expected = ReferenceLz4BlockDecoder.Decode(block, length); }
            catch (Exception exception) when (exception is InvalidDataException or OverflowException) { expectedError = exception; }
            byte[]? actual = null;
            Exception? actualError = null;
            try { actual = Lz4BlockDecoder.Decode(block, length); }
            catch (Exception exception) when (exception is InvalidDataException or OverflowException) { actualError = exception; }
            Assert(expectedError?.GetType() == actualError?.GetType() && expectedError?.Message == actualError?.Message,
                $"the decoders disagree on {what}: kept '{expectedError?.Message ?? "decoded"}', in use '{actualError?.Message ?? "decoded"}'");
            if (expected is null)
            {
                refused++;
                return;
            }
            valid++;
            Assert(actual!.AsSpan().SequenceEqual(expected), $"the decoders returned different bytes for {what}");
            // Decoding into a buffer that already holds other bytes gives the same result.
            var dirty = new byte[length];
            Array.Fill(dirty, (byte)0xA5);
            Lz4BlockDecoder.Decode(block, dirty);
            Assert(dirty.AsSpan().SequenceEqual(expected), $"decoding {what} into a used buffer returned different bytes");
        }
    }

    private static void TestChunkedPackageReads()
    {
        var random = new Random(20260712);
        foreach (var protect in new[] { false, true })
        {
            // Six chunks: four of one size (the reader keeps one buffer for those), a shorter one, and a longer one.
            // Blocks of 1,024 bytes; some chunks' data compresses, some does not.
            int[] sizes = [3_000, 3_000, 3_000, 700, 3_000, 5_121];
            var logical = sizes.Select((size, index) => index % 2 == 0 ? Compressible(random, size) : Bytes(random, size)).ToArray();
            var physical = new byte[sizes.Length][];
            var flags = new uint[sizes.Length];
            for (var index = 0; index < sizes.Length; index++)
            {
                flags[index] = protect ? 1u : 0u;
                // Chunk 1 keeps its second block as raw bytes, as Arkive 0.4.1 and earlier wrote blocks that did not shrink.
                physical[index] = EncodeChunk(logical[index], 1024, protect, rawBlock: index == 1 ? 1 : -1);
            }
            if (!protect)
            {
                // An unprotected chunk whose stored size is its data size is the data itself, with no block table.
                physical[4] = logical[4].ToArray();
            }

            var path = Path.Combine(fixtureDirectory, $"lz4-chunks-{(protect ? "protected" : "plain")}.upk");
            var header = WriteChunkedPackage(path, logical, physical, flags);
            var expected = header.Concat(logical.SelectMany(chunk => chunk)).ToArray();

            var summary = new UpkPackageReader().Read(path);
            Assert(summary.CompressedChunks.Count == sizes.Length, "the fixture's chunk table was not read");
            using var stream = protect
                ? new LogicalPackageStream(summary, new AesEcbPrefixProtectionProvider(testKey))
                : new LogicalPackageStream(summary);
            Assert(stream.Length == expected.Length, $"the logical length is {stream.Length:N0}, not {expected.Length:N0}");

            var whole = new byte[expected.Length];
            stream.ReadExactly(whole);
            Assert(whole.AsSpan().SequenceEqual(expected), $"reading the {(protect ? "protected" : "plain")} package from start to end returned other bytes");

            // Back and forth across chunks, so each chunk is decoded again and again into the buffer another one used.
            for (var round = 0; round < 4_000; round++)
            {
                var offset = random.Next(expected.Length);
                var count = random.Next(1, Math.Min(4_500, expected.Length - offset) + 1);
                var read = new byte[count];
                stream.Position = offset;
                stream.ReadExactly(read);
                Assert(read.AsSpan().SequenceEqual(expected.AsSpan(offset, count)),
                    $"reading {count:N0} bytes at {offset:N0} of the {(protect ? "protected" : "plain")} package returned other bytes (round {round})");
            }
            Assert(stream.HashRangeSha256(129, expected.Length - 129) == Convert.ToHexString(SHA256.HashData(expected.AsSpan(129))),
                "the hash of the logical data is not the hash of the bytes written");

            // A chunk that cannot be decoded is refused, and the chunks around it still read true afterwards.
            var broken = Path.Combine(fixtureDirectory, $"lz4-chunks-{(protect ? "protected" : "plain")}-broken.upk");
            var damagedPhysical = physical.ToArray();
            damagedPhysical[2] = damagedPhysical[2].ToArray();
            // Block sizes of chunk 2 that add up to more than the chunk holds.
            BinaryPrimitives.WriteInt32LittleEndian(damagedPhysical[2].AsSpan(20), 4_000);
            WriteChunkedPackage(broken, logical, damagedPhysical, flags);
            using var damaged = protect
                ? new LogicalPackageStream(new UpkPackageReader().Read(broken), new AesEcbPrefixProtectionProvider(testKey))
                : new LogicalPackageStream(new UpkPackageReader().Read(broken));
            var first = new byte[sizes[0]];
            damaged.Position = 129;
            damaged.ReadExactly(first);
            Assert(first.AsSpan().SequenceEqual(logical[0]), "the chunk before a broken one was not read");
            try
            {
                damaged.Position = 129 + sizes[0] + sizes[1] + 10;
                _ = damaged.ReadByte();
                throw new InvalidOperationException("a chunk whose block sizes exceed it was read");
            }
            catch (PackageFormatException)
            {
            }
            damaged.Position = 129;
            damaged.ReadExactly(first);
            Assert(first.AsSpan().SequenceEqual(logical[0]), "the chunk before a broken one read differently after the refusal");
            var fourth = new byte[sizes[3]];
            damaged.Position = 129 + sizes[0] + sizes[1] + sizes[2];
            damaged.ReadExactly(fourth);
            Assert(fourth.AsSpan().SequenceEqual(logical[3]), "the chunk after a broken one was not read");
        }
    }

    /// <summary>One chunk as a package stores it: the tag, the block size, both totals, each block's sizes, the blocks.</summary>
    private static byte[] EncodeChunk(byte[] logical, int blockSize, bool protect, int rawBlock)
    {
        var blocks = new List<(byte[] Stored, int Raw)>();
        for (var offset = 0; offset < logical.Length; offset += blockSize)
        {
            var raw = logical.AsSpan(offset, Math.Min(blockSize, logical.Length - offset));
            var stored = blocks.Count == rawBlock ? raw.ToArray() : Lz4BlockEncoder.Encode(raw);
            if (blocks.Count == rawBlock)
            {
                // Bytes that are not an LZ4 block of this length, so the reader has to fall back to them as they are.
                stored[0] = 0xF0;
                stored[1] = 0xFF;
                stored.AsSpan(2).Fill(0xFF);
                stored.CopyTo(logical.AsSpan(offset));
            }
            if (protect)
            {
                var length = Math.Min(4096, stored.Length);
                length -= length % 16;
                if (length > 0)
                {
                    using var aes = Aes.Create();
                    aes.KeySize = 256;
                    aes.Key = testKey;
                    aes.Mode = CipherMode.ECB;
                    aes.Padding = PaddingMode.None;
                    aes.EncryptEcb(stored.AsSpan(0, length), stored.AsSpan(0, length), PaddingMode.None);
                }
            }
            blocks.Add((stored, raw.Length));
        }

        using var output = new MemoryStream();
        using var writer = new BinaryWriter(output);
        writer.Write(PackageConstants.UnrealPackageTag);
        writer.Write(blockSize);
        writer.Write(blocks.Sum(block => block.Stored.Length));
        writer.Write(logical.Length);
        foreach (var block in blocks)
        {
            writer.Write(block.Stored.Length);
            writer.Write(block.Raw);
        }
        foreach (var block in blocks) writer.Write(block.Stored);
        writer.Flush();
        return output.ToArray();
    }

    /// <summary>Writes a package of the given chunks and returns the 129 header bytes a logical read begins with.</summary>
    private static byte[] WriteChunkedPackage(string path, byte[][] logical, byte[][] physical, uint[] flags)
    {
        var chunks = new List<CompressedChunk>();
        var logicalOffset = 129u;
        var physicalOffset = checked((uint)(129 + 20 * logical.Length + 7));
        for (var index = 0; index < logical.Length; index++)
        {
            chunks.Add(new CompressedChunk(logicalOffset, checked((uint)logical[index].Length), physicalOffset,
                checked((uint)physical[index].Length), flags[index]));
            logicalOffset += checked((uint)logical[index].Length);
            physicalOffset += checked((uint)physical[index].Length);
        }
        using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        using (var writer = new BinaryWriter(stream))
        {
            WriteSummary(writer, checked((int)logicalOffset), 0, 129, 0, 129, 0, 129, 129, 129, chunks);
            while (stream.Position < chunks[0].CompressedOffset) writer.Write((byte)0);
            foreach (var chunk in physical) writer.Write(chunk);
        }
        return File.ReadAllBytes(path).AsSpan(0, 129).ToArray();
    }

    /// <summary>Blocks of every kind the encoder meets, small and around the 64 KB and 128 KB sizes packages use.</summary>
    private static IEnumerable<(string Name, byte[] Input)> Inputs()
    {
        var random = new Random(20260710);
        yield return ("nothing", []);
        for (var length = 1; length <= 40; length++)
        {
            yield return ($"zeros {length}", new byte[length]);
            yield return ($"counting {length}", Enumerable.Range(0, length).Select(value => (byte)value).ToArray());
            yield return ($"random {length}", Bytes(random, length));
            yield return ($"pairs {length}", Enumerable.Range(0, length).Select(value => (byte)(value % 2)).ToArray());
        }

        int[] edges = [255, 256, 269, 270, 271, 4095, 4096, 4097, 65_534, 65_535, 65_536, 65_537, 65_547, 65_548, 131_071, 131_072, 131_073, 262_144];
        foreach (var length in edges)
        {
            yield return ($"zeros {length}", new byte[length]);
            yield return ($"random {length}", Bytes(random, length));
            yield return ($"compressible {length}", Compressible(random, length));
        }

        // Repeats of every short period, and of periods at and around the farthest a match may reach back (65,535).
        foreach (var period in Enumerable.Range(1, 24).Concat([255, 256, 257, 4096, 65_534, 65_535, 65_536, 65_537]))
        {
            var unit = Bytes(random, period);
            foreach (var length in new[] { period + 11, period + 12, period + 13, period * 2 + 40, Math.Max(period * 3 + 5, 70_000) })
                yield return ($"period {period} length {length}", Enumerable.Range(0, length).Select(index => unit[index % period]).ToArray());
        }

        // A match found only far back, and the same data just too far back to be matched.
        foreach (var distance in new[] { 65_000, 65_535, 65_536, 70_000 })
        {
            var head = Bytes(random, 600);
            var input = new byte[distance + 600];
            head.CopyTo(input, 0);
            Bytes(random, distance - 600).CopyTo(input, 600);
            head.CopyTo(input, distance);
            yield return ($"repeat {distance} back", input);
        }

        // Long literal runs and long matches, for the lengths written in more than one byte.
        foreach (var literals in new[] { 14, 15, 16, 269, 270, 271, 524, 525, 526, 3000 })
        foreach (var match in new[] { 4, 18, 19, 20, 273, 274, 275, 528, 529, 4000 })
        {
            var unit = Bytes(random, literals);
            yield return ($"{literals} literals then a match of {match}", [.. unit, .. unit.Concat(unit).Concat(unit).Concat(unit).Take(match), .. Bytes(random, 12)]);
        }

        // Many made-up blocks: mostly short, some as long as a package block, each a mix of noise, repeats and runs.
        for (var round = 0; round < 3_000; round++)
        {
            var length = (round % 50) switch
            {
                0 => random.Next(100_000, 140_000),
                < 10 => random.Next(2_000, 70_000),
                _ => random.Next(0, 700),
            };
            yield return ($"mixed {round}", Compressible(random, length, alphabet: round % 3 == 0 ? 4 : 256));
        }
    }

    private static byte[] Bytes(Random random, int count)
    {
        var bytes = new byte[count];
        random.NextBytes(bytes);
        return bytes;
    }

    /// <summary>Noise, runs of one byte, and copies of earlier parts at every distance, in turn.</summary>
    private static byte[] Compressible(Random random, int length, int alphabet = 256)
    {
        var bytes = new byte[length];
        var position = 0;
        while (position < length)
        {
            var count = Math.Min(length - position, random.Next(1, random.Next(4) == 0 ? 900 : 40));
            switch (random.Next(4))
            {
                case 0:
                    for (var index = 0; index < count; index++) bytes[position + index] = (byte)random.Next(alphabet);
                    break;
                case 1:
                    bytes.AsSpan(position, count).Fill((byte)random.Next(alphabet));
                    break;
                default:
                    if (position == 0) goto case 0;
                    var back = random.Next(3) == 0 ? random.Next(1, Math.Min(position, 16) + 1) : random.Next(1, position + 1);
                    for (var index = 0; index < count; index++) bytes[position + index] = bytes[position + index - back];
                    break;
            }
            position += count;
        }
        return bytes;
    }
}
