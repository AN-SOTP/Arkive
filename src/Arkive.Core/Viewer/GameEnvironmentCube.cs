using System.Buffers.Binary;
using Arkive.Core.Archives;
using Arkive.Core.Assets;
using Arkive.Core.Inspection;
using Arkive.Core.Particles;
using Arkive.Core.Textures;

namespace Arkive.Core.Viewer;

/// <summary>Linear RGBM faces in D3D cube order, then nine incident-light SH coefficients per colour.</summary>
public static class GameEnvironmentCube
{
    public const int Size = 128, Levels = 6;
    // The client's reflection shader samples LOD 5 * roughness. The 2x2 and 1x1 tails are not radiance.
    public const int FaceBytes = (128 * 128 + 64 * 64 + 32 * 32 + 16 * 16 + 8 * 8 + 4 * 4) * 4;
    public const int Length = 6 * FaceBytes + 27 * sizeof(float);
    private static readonly string[] FaceKeys = ["faceposx", "facenegx", "faceposy", "facenegy", "faceposz", "facenegz"];
    private static readonly string NoHash = new('0', 64);

    internal static async Task<byte[]?> ReadAsync(string path, AssetCatalog catalog, string name,
        IChunkProtectionProvider provider, CancellationToken token)
    {
        var cube = catalog.Assets.FirstOrDefault(a => a.ClassName.Equals("texturecube", StringComparison.OrdinalIgnoreCase)
            && a.ObjectName.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (cube == null || cube.SerialSize is < 12 or > 65536) return null;
        var bytes = new byte[cube.SerialSize];
        using (var stream = new LogicalPackageStream(catalog.Summary, provider))
        {
            stream.Position = cube.SerialOffset;
            stream.ReadExactly(bytes);
        }
        var tags = ParticlePropertyStream.ReadLeading(bytes, catalog.Names, 4, out _);
        if (tags?.FirstOrDefault(p => p.Name == "bispbrenvironmentmap") is not { Size: 1 } pbr ||
            bytes[pbr.ValueOffset] != 1) return null;

        var result = new byte[Length];
        if (tags.FirstOrDefault(p => p.Name == "incidentlightingsh") is { } sh)
        {
            int offset = 6 * FaceBytes;
            foreach (string channel in new[] { "r", "g", "b" })
            {
                var colour = sh.Child(channel);
                for (int i = 0; i < 9; i++)
                {
                    if (colour?.Children.FirstOrDefault(p => p.Name == "v" && p.ArrayIndex == i) is not
                        { Size: 4, Type: "floatproperty" } value) return null;
                    float f = BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(value.ValueOffset));
                    if (!float.IsFinite(f)) return null;
                    BinaryPrimitives.WriteSingleLittleEndian(result.AsSpan(offset), f);
                    offset += 4;
                }
            }
        }

        var inspect = new TextureReconnaissanceService(protectionProvider: provider);
        var exporter = new NativeTextureExportService(protectionProvider: provider);
        for (int face = 0; face < FaceKeys.Length; face++)
        {
            token.ThrowIfCancellationRequested();
            if (tags.FirstOrDefault(p => p.Name == FaceKeys[face]) is not { Size: 4, Type: "objectproperty" } reference)
                return null;
            int index = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(reference.ValueOffset));
            var texture = catalog.Assets.FirstOrDefault(a => a.ExportIndex == index);
            if (texture is not { ClassName: "texture2d", SerialSize: > 0 and < 1048576 }) return null;
            var report = await inspect.InspectAsync(new TextureReconnaissanceRequest(path, Path.GetFileNameWithoutExtension(path),
                index - 1, AssetKind.Texture, texture.ClassName, texture.ObjectName, texture.SerialOffset, texture.SerialSize,
                KnownPackageSha256: NoHash), token).ConfigureAwait(false);
            var (dds, width, height, format) = await exporter.DecodeChainAsync(report, Size, token).ConfigureAwait(false);
            if (width != Size || height != Size || format != "BGRA" || dds.Length < 128 + FaceBytes) return null;
            int start = face * FaceBytes;
            Buffer.BlockCopy(dds, 128, result, start, FaceBytes);
            for (int i = start; i < start + FaceBytes; i += 4)
                (result[i], result[i + 2]) = (result[i + 2], result[i]);
        }
        return result;
    }
}
