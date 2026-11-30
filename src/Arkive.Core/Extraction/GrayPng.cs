using System.Buffers.Binary;
using System.IO.Compression;

namespace Arkive.Core.Extraction;

/// <summary>
/// Writes one-channel .png pictures: 16 bits a pixel for terrain heights (so no step of height is lost) and 8 bits a
/// pixel for masks.
/// </summary>
public static class GrayPng
{
    /// <summary>A 16-bit greyscale picture, rows from the top.</summary>
    public static byte[] Encode16(int width, int height, ReadOnlySpan<ushort> pixels)
    {
        if (width <= 0 || height <= 0 || pixels.Length != width * height) throw new ArgumentException("The picture's size does not match its pixels.");
        var rows = new byte[height * (1 + width * 2)];
        for (var y = 0; y < height; y++)
        {
            var row = rows.AsSpan(y * (1 + width * 2) + 1, width * 2);
            for (var x = 0; x < width; x++) BinaryPrimitives.WriteUInt16BigEndian(row[(x * 2)..], pixels[y * width + x]);
        }
        return Write(width, height, 16, rows);
    }

    /// <summary>An 8-bit greyscale picture, rows from the top.</summary>
    public static byte[] Encode8(int width, int height, ReadOnlySpan<byte> pixels)
    {
        if (width <= 0 || height <= 0 || pixels.Length != width * height) throw new ArgumentException("The picture's size does not match its pixels.");
        var rows = new byte[height * (1 + width)];
        for (var y = 0; y < height; y++) pixels.Slice(y * width, width).CopyTo(rows.AsSpan(y * (1 + width) + 1));
        return Write(width, height, 8, rows);
    }

    /// <summary>Reads back a picture this class wrote: its size, bit depth and pixels (16-bit values for both depths).</summary>
    public static (int Width, int Height, int Bits, ushort[] Pixels) Decode(ReadOnlySpan<byte> png)
    {
        if (png.Length < 33 || BinaryPrimitives.ReadUInt64BigEndian(png) != 0x89504E470D0A1A0A) throw new InvalidDataException("Not a .png picture.");
        var width = BinaryPrimitives.ReadInt32BigEndian(png[16..]);
        var height = BinaryPrimitives.ReadInt32BigEndian(png[20..]);
        var bits = png[24];
        if (png[25] != 0 || bits is not (8 or 16) || png[28] != 0) throw new InvalidDataException("Not a plain greyscale .png picture.");
        using var data = new MemoryStream();
        for (var cursor = 8; cursor + 12 <= png.Length;)
        {
            var length = BinaryPrimitives.ReadInt32BigEndian(png[cursor..]);
            if (png.Slice(cursor + 4, 4).SequenceEqual("IDAT"u8)) data.Write(png.Slice(cursor + 8, length));
            cursor += 12 + length;
        }
        data.Position = 0;
        using var inflate = new ZLibStream(data, CompressionMode.Decompress);
        var stride = 1 + width * bits / 8;
        var rows = new byte[height * stride];
        inflate.ReadExactly(rows);
        var pixels = new ushort[width * height];
        for (var y = 0; y < height; y++)
        {
            if (rows[y * stride] != 0) throw new InvalidDataException("The picture uses a row filter this reader does not undo.");
            for (var x = 0; x < width; x++)
                pixels[y * width + x] = bits == 16 ? BinaryPrimitives.ReadUInt16BigEndian(rows.AsSpan(y * stride + 1 + x * 2)) : rows[y * stride + 1 + x];
        }
        return (width, height, bits, pixels);
    }

    private static byte[] Write(int width, int height, byte bits, byte[] rows)
    {
        using var output = new MemoryStream();
        output.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        Span<byte> header = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header[4..], height);
        header[8] = bits;
        Chunk(output, "IHDR"u8, header);
        using (var compressed = new MemoryStream())
        {
            using (var deflate = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true)) deflate.Write(rows);
            Chunk(output, "IDAT"u8, compressed.GetBuffer().AsSpan(0, (int)compressed.Length));
        }
        Chunk(output, "IEND"u8, []);
        return output.ToArray();
    }

    private static void Chunk(Stream output, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> number = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(number, data.Length);
        output.Write(number);
        output.Write(type);
        output.Write(data);
        BinaryPrimitives.WriteUInt32BigEndian(number, ~Crc(Crc(0xFFFFFFFF, type), data));
        output.Write(number);
    }

    private static readonly uint[] CrcTable = BuildCrcTable();

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint index = 0; index < 256; index++)
        {
            var value = index;
            for (var bit = 0; bit < 8; bit++) value = (value & 1) != 0 ? (value >> 1) ^ 0xEDB88320u : value >> 1;
            table[index] = value;
        }
        return table;
    }

    private static uint Crc(uint crc, ReadOnlySpan<byte> data)
    {
        foreach (var value in data) crc = CrcTable[(crc ^ value) & 0xFF] ^ (crc >> 8);
        return crc;
    }
}
