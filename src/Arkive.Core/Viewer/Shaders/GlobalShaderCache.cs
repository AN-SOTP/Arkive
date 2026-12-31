using System.Security.Cryptography;
using Arkive.Core.Compression;

namespace Arkive.Core.Viewer.Shaders;

/// <summary>Read an optional global shader next to the material shader caches.
/// Only verified programs are eligible for use. Never persist client bytecode.</summary>
internal sealed record GlobalShaderCache(ReadOnlyMemory<byte> Fxaa3, ReadOnlyMemory<byte> AngleOcclusion,
    ReadOnlyMemory<byte> DepthRange, ReadOnlyMemory<byte> CloseupDepth,
    ReadOnlyMemory<byte> CloseupDown, ReadOnlyMemory<byte> CloseupUp)
{
    private enum Program { Edge, Medium, Range, Depth, Down, Up }

    // EFPostProcess.DefaultScenePostProcess, PostProcess_CharacterInfo and
    // BG_PCSelect02.CharacterCloseupScene. A name alone does not guarantee
    // the same register bindings or packing on a different game build.
    private static readonly Dictionary<string, (Program Id, string Digest)> Known = new(StringComparer.Ordinal)
    {
        ["FFXAABlendPixelShader3"] = (Program.Edge, "4D18AC1B0649113FCA58432ABBA121C07E5C41DA1E2325102F8DE3A795463AA2"),
        ["TAmbientOcclusionPixelShaderFDefaultQualityAOFALSETRUE"] =
            (Program.Medium, "E6DC7C24ACB2EA8D6B2F0E995BF515909C7581B145453C8BD3F8DC5112A393D3"),
        ["TDownsampleDepthPixelShader<FALSE>"] =
            (Program.Range, "48EBC7EDFD9BE8D8FAF87361FC05445B8EDA27672D16F01CF6D193BF8831CE88"),
        ["TDownsampleDepthPixelShader<TRUE>"] =
            (Program.Depth, "C1BCD49A8519EB8359001275DE32981A15317C52530098CEF8B1529E3CAF3403"),
        ["TAmbientOcclusionPixelShaderFHighDownQualityAOFALSETRUE"] =
            (Program.Down, "945A7C42BD28CF86AE1663CB802383564CF881F24A55A330C7EBD0FEF15E722A"),
        ["TAmbientOcclusionPixelShaderFHighUpQualityAOFALSETRUE"] =
            (Program.Up, "45C2A46D8CD67475ED613F2AE86297ED12A1374E8F81CD38702BC07AB4BCB9E4")
    };

    internal static GlobalShaderCache? Read(string? directory)
    {
        if (directory == null) return null;
        try
        {
            foreach (var path in Directory.EnumerateFiles(directory, "*.bin", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    using var file = File.OpenRead(path);
                    if (file.Length is < 17 or > 64 * 1024 * 1024) continue;
                    if (Read(file) is { } shader) return shader;
                }
                catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
                {
                    // Unrelated or incomplete file. Other caches may still be usable.
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return null;
    }

    internal static GlobalShaderCache? Read(Stream file)
    {
        using var reader = new BinaryReader(file, System.Text.Encoding.ASCII, leaveOpen: true);
        if (!reader.ReadBytes(4).AsSpan().SequenceEqual("BMSG"u8) || reader.ReadUInt32() != 868 ||
            reader.ReadUInt32() != 16 || reader.ReadByte() != 4) return null;
        int count = reader.ReadInt32();
        if (count is < 1 or > 65536) return null;
        var found = new Dictionary<Program, byte[]>();
        Span<byte> name = stackalloc byte[2048];
        for (int i = 0; i < count; i++)
        {
            int length = reader.ReadInt32();
            if (length < 2 || length > name.Length) return null;
            file.ReadExactly(name[..length]);
            // This version stores a single entry and a single LZ4 blob per type.
            if (reader.ReadInt32() != 1) return null;
            file.Position += 16; // shader GUID
            if (reader.ReadUInt16() != 0 || reader.ReadUInt32() != 0) return null;
            int size = reader.ReadUInt16();
            if (reader.ReadUInt32() != 1 || reader.ReadInt32() != size) return null;
            int packed = reader.ReadInt32();
            if (packed is < 1 or > 1024 * 1024 || packed > file.Length - file.Position) return null;
            if (name[length-1] != 0 || !Known.TryGetValue(System.Text.Encoding.ASCII.GetString(name[..(length-1)]), out var program))
            {
                file.Position += packed;
                continue;
            }
            var code = Lz4BlockDecoder.Decode(reader.ReadBytes(packed), size);
            if (Convert.ToHexString(SHA256.HashData(code)) == program.Digest) found[program.Id] = code;
            if (found.Count == Known.Count) break;
        }

        // Never mix partially matched pass families.
        bool medium = found.ContainsKey(Program.Range) && found.ContainsKey(Program.Medium);
        bool high = found.ContainsKey(Program.Depth) && found.ContainsKey(Program.Down) && found.ContainsKey(Program.Up);
        if (!medium && !high && !found.ContainsKey(Program.Edge)) return null;
        return new(found.GetValueOrDefault(Program.Edge), medium ? found[Program.Medium] : null,
            medium ? found[Program.Range] : null, high ? found[Program.Depth] : null,
            high ? found[Program.Down] : null, high ? found[Program.Up] : null);
    }
}
