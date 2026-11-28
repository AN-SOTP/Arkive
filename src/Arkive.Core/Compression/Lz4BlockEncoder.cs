using System.Buffers;
using System.Buffers.Binary;

namespace Arkive.Core.Compression;

/// <summary>
/// Small deterministic LZ4 block encoder for Arkive's UE3 bulk-data writer.
/// It emits ordinary raw LZ4 blocks (no frame header) understood by
/// <see cref="Lz4BlockDecoder"/>.
/// </summary>
/// <remarks>
/// Package layouts depend on compressed sizes, so the bytes written for an input never change: the match table and
/// the output buffer are borrowed and given back, and bytes are copied in runs, but every match is found and
/// written exactly as before. Safe to call from several threads at once.
/// </remarks>
public static class Lz4BlockEncoder
{
    private const int MinimumMatch = 4;
    private const int LastLiterals = 5;
    private const int MatchFindLimit = 12;
    private const int HashBits = 16;
    private const int HashSize = 1 << HashBits;

    public static byte[] Encode(ReadOnlySpan<byte> source)
    {
        if (source.IsEmpty)
        {
            return [];
        }

        var output = new BlockWriter(source.Length + source.Length / 255 + 16);
        int[]? borrowedTable = null;
        try
        {
            var anchor = 0;
            var cursor = 0;
            // Standard LZ4 block decoders may use wild-copy loops. The format therefore
            // requires the final five bytes to be literals and the final match to begin at
            // least twelve bytes before the end of the block. Arkive's decoder is bounds
            // checked, but emitted blocks must also satisfy native UE3/UModel decoders.
            if (source.Length >= MatchFindLimit)
            {
                // A shorter block has no position to look for a match at, and needs no table.
                borrowedTable = ArrayPool<int>.Shared.Rent(HashSize);
                var table = borrowedTable.AsSpan(0, HashSize);
                table.Fill(-1);
                while (cursor <= source.Length - MatchFindLimit)
                {
                    var sequence = BinaryPrimitives.ReadUInt32LittleEndian(source[cursor..]);
                    var hash = Hash(sequence);
                    var match = table[hash];
                    table[hash] = cursor;
                    if (match < 0 || cursor - match > ushort.MaxValue ||
                        BinaryPrimitives.ReadUInt32LittleEndian(source[match..]) != sequence)
                    {
                        cursor++;
                        continue;
                    }

                    // The match runs on while the bytes agree, and stops before the block's last five bytes.
                    var longest = source.Length - LastLiterals - cursor;
                    var matchLength = MinimumMatch + source.Slice(match + MinimumMatch, longest - MinimumMatch)
                        .CommonPrefixLength(source.Slice(cursor + MinimumMatch, longest - MinimumMatch));

                    output.WriteSequence(source[anchor..cursor], cursor - match, matchLength);
                    cursor += matchLength;
                    anchor = cursor;

                    // Seed positions inside the match so immediately following runs can
                    // reference them without changing deterministic output.
                    var seedStart = Math.Max(anchor - matchLength + 1, 0);
                    for (var seed = seedStart; seed < anchor && seed <= source.Length - MatchFindLimit; seed++)
                    {
                        var value = BinaryPrimitives.ReadUInt32LittleEndian(source[seed..]);
                        table[Hash(value)] = seed;
                    }
                }
            }

            output.WriteLastLiterals(source[anchor..]);
            return output.ToArray();
        }
        finally
        {
            if (borrowedTable is not null) ArrayPool<int>.Shared.Return(borrowedTable);
            output.Dispose();
        }
    }

    /// <summary>
    /// Emits one standards-compliant literal-only LZ4 sequence. Its stored size
    /// depends only on input length, which is useful for self-referential package
    /// metadata whose values contain the resulting compressed size.
    /// </summary>
    public static byte[] EncodeLiteralOnly(ReadOnlySpan<byte> source)
    {
        if (source.IsEmpty) return [];
        var output = new BlockWriter(source.Length + source.Length / 255 + 16);
        try
        {
            output.WriteLastLiterals(source);
            return output.ToArray();
        }
        finally
        {
            output.Dispose();
        }
    }

    private static int Hash(uint value) =>
        (int)((value * 2654435761u) >> (32 - HashBits));

    /// <summary>The block being written, in a borrowed buffer that grows if a block ever needs more than expected.</summary>
    private ref struct BlockWriter(int capacity)
    {
        private byte[] _buffer = ArrayPool<byte>.Shared.Rent(capacity);
        private int _count;

        public void WriteSequence(ReadOnlySpan<byte> literals, int matchOffset, int matchLength)
        {
            var literalNibble = Math.Min(15, literals.Length);
            var matchNibble = Math.Min(15, matchLength - MinimumMatch);
            Write((byte)((literalNibble << 4) | matchNibble));
            WriteExtendedLength(literals.Length, literalNibble);
            Write(literals);
            Write((byte)matchOffset);
            Write((byte)(matchOffset >> 8));
            WriteExtendedLength(matchLength - MinimumMatch, matchNibble);
        }

        public void WriteLastLiterals(ReadOnlySpan<byte> literals)
        {
            var literalNibble = Math.Min(15, literals.Length);
            Write((byte)(literalNibble << 4));
            WriteExtendedLength(literals.Length, literalNibble);
            Write(literals);
        }

        public readonly byte[] ToArray() => _buffer.AsSpan(0, _count).ToArray();

        public void Dispose()
        {
            ArrayPool<byte>.Shared.Return(_buffer);
            _buffer = [];
            _count = 0;
        }

        private void WriteExtendedLength(int length, int nibble)
        {
            if (nibble != 15) return;
            var remaining = length - 15;
            var full = remaining / byte.MaxValue;
            Reserve(full + 1);
            _buffer.AsSpan(_count, full).Fill(byte.MaxValue);
            _count += full;
            _buffer[_count++] = (byte)(remaining - full * byte.MaxValue);
        }

        private void Write(byte value)
        {
            Reserve(1);
            _buffer[_count++] = value;
        }

        private void Write(ReadOnlySpan<byte> values)
        {
            Reserve(values.Length);
            values.CopyTo(_buffer.AsSpan(_count));
            _count += values.Length;
        }

        private void Reserve(int more)
        {
            if (_buffer.Length - _count >= more) return;
            var larger = ArrayPool<byte>.Shared.Rent(Math.Max(checked(_count + more), _buffer.Length * 2));
            _buffer.AsSpan(0, _count).CopyTo(larger);
            ArrayPool<byte>.Shared.Return(_buffer);
            _buffer = larger;
        }
    }
}
