using System.Buffers.Binary;
using System.Text;

namespace Arkive.Core.Viewer.Shaders;

public readonly record struct DxbcStageParameter(string Name, int Index, int Register, int Type, byte Mask, byte Usage);

public static class DxbcStageSignature
{
    public static DxbcStageParameter[]? Read(ReadOnlySpan<byte> bytes, bool output)
    {
        if (bytes.Length < 32 || !bytes.StartsWith("DXBC"u8)) return null;
        var count = Int(bytes, 28);
        if (count < 0 || count > (bytes.Length - 32) / 4) return null;
        for (var i = 0; i < count; i++)
        {
            var start = Int(bytes, 32 + i * 4);
            if (start < 0 || start > bytes.Length - 8) return null;
            var chunk = bytes[start..];
            if (!chunk.StartsWith(output ? "OSGN"u8 : "ISGN"u8)) continue;
            var size = Int(chunk, 4);
            if (size < 8 || size > chunk.Length - 8) return null;
            var data = chunk.Slice(8, size);
            var entries = Int(data, 0);
            var first = Int(data, 4);
            if (first < 8 || first > size || entries is < 0 or > 256 || entries > (size - first) / 24) return null;
            var parameters = new DxbcStageParameter[entries];
            for (var j = 0; j < entries; j++)
            {
                var row = data[(first + j * 24)..];
                var name = Int(row, 0);
                if (name < first + entries * 24 || name >= size) return null;
                var length = data[name..].IndexOf((byte)0);
                if (length is <= 0 or > 256) return null;
                parameters[j] = new(Encoding.ASCII.GetString(data.Slice(name, length)).ToUpperInvariant(),
                    Int(row, 4), Int(row, 16), Int(row, 12), row[20], row[21]);
            }
            return parameters;
        }
        return null;
    }

    public static bool Covers(ReadOnlySpan<DxbcStageParameter> outputs, ReadOnlySpan<DxbcStageParameter> inputs)
    {
        foreach (var input in inputs)
        {
            if (input.Usage == 0 || input.Name is "SV_ISFRONTFACE" or "SV_PRIMITIVEID" or "SV_SAMPLEINDEX" or "SV_COVERAGE")
                continue;
            var found = false;
            foreach (var output in outputs)
            {
                // In an output signature the usage bits denote components never written.
                if (input.Register == output.Register && input.Name == output.Name && input.Index == output.Index &&
                    input.Type == output.Type && (input.Usage & output.Mask & ~output.Usage) == input.Usage)
                {
                    found = true;
                    break;
                }
            }
            if (!found) return false;
        }
        return true;
    }

    private static int Int(ReadOnlySpan<byte> data, int at) => BinaryPrimitives.ReadInt32LittleEndian(data[at..]);
}
