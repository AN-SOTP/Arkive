namespace Arkive.Core.Compression;

public static class Lz4BlockDecoder
{
    public static byte[] Decode(ReadOnlySpan<byte> source, int expectedLength)
    {
        if (expectedLength < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(expectedLength));
        }

        var output = new byte[expectedLength];
        Decode(source, output);
        return output;
    }

    /// <summary>
    /// Decodes a block into <paramref name="output"/>, which must be exactly as long as the block's data and must
    /// not share memory with <paramref name="source"/>. When the block is refused, part of the output may already
    /// have been written.
    /// </summary>
    /// <exception cref="InvalidDataException">The block is not valid LZ4, or does not decode to that length.</exception>
    public static void Decode(ReadOnlySpan<byte> source, Span<byte> output)
    {
        var sourceIndex = 0;
        var outputIndex = 0;

        while (sourceIndex < source.Length && outputIndex < output.Length)
        {
            var token = source[sourceIndex++];
            var literalLength = ReadExtendedLength(source, ref sourceIndex, token >> 4);

            if (literalLength > source.Length - sourceIndex ||
                literalLength > output.Length - outputIndex)
            {
                throw new InvalidDataException("LZ4 literal run exceeds its input or output buffer.");
            }

            source.Slice(sourceIndex, literalLength)
                .CopyTo(output.Slice(outputIndex, literalLength));
            sourceIndex += literalLength;
            outputIndex += literalLength;

            if (sourceIndex == source.Length || outputIndex == output.Length)
            {
                break;
            }

            if (source.Length - sourceIndex < 2)
            {
                throw new InvalidDataException("LZ4 match offset is truncated.");
            }

            var matchOffset = source[sourceIndex] | (source[sourceIndex + 1] << 8);
            sourceIndex += 2;
            if (matchOffset == 0 || matchOffset > outputIndex)
            {
                throw new InvalidDataException($"LZ4 match offset {matchOffset} is invalid.");
            }

            var matchLength = ReadExtendedLength(source, ref sourceIndex, token & 0x0F) + 4;
            if (matchLength > output.Length - outputIndex)
            {
                throw new InvalidDataException("LZ4 match exceeds the expected output size.");
            }

            var matchIndex = outputIndex - matchOffset;
            if (matchOffset >= matchLength)
            {
                // The match ends before the bytes it writes begin: one copy.
                output.Slice(matchIndex, matchLength).CopyTo(output.Slice(outputIndex, matchLength));
                outputIndex += matchLength;
            }
            else
            {
                // The match reads bytes it has just written, so it repeats them one by one.
                for (var index = 0; index < matchLength; index++)
                {
                    output[outputIndex++] = output[matchIndex + index];
                }
            }
        }

        if (outputIndex != output.Length)
        {
            throw new InvalidDataException(
                $"LZ4 decoded {outputIndex:N0} bytes; expected {output.Length:N0}.");
        }
    }

    private static int ReadExtendedLength(
        ReadOnlySpan<byte> source,
        ref int sourceIndex,
        int initialLength)
    {
        var length = initialLength;
        if (initialLength != 15)
        {
            return length;
        }

        while (true)
        {
            if (sourceIndex >= source.Length)
            {
                throw new InvalidDataException("LZ4 extended length is truncated.");
            }

            var extension = source[sourceIndex++];
            length = checked(length + extension);
            if (extension != byte.MaxValue)
            {
                return length;
            }
        }
    }
}
