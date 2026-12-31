using System.IO;
using Arkive.Core.Textures;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace Arkive.App;

public sealed partial class NativeParticleRenderer
{
    internal static int ParticleMip(DdsBlockTexture dds, int maxDimension, long remaining, bool allowReduction)
    {
        if (dds.Width > maxDimension || dds.Height > maxDimension || dds.MipCount < 2 ||
            dds.Format is not (BlockTextureFormat.Bc1 or BlockTextureFormat.Bc3 or BlockTextureFormat.Bc5)) return -1;
        var scale = ParticleScale(dds.Width, dds.Height, remaining);
        if (scale == 0 || !allowReduction && scale != 1) return -1;
        var level = System.Numerics.BitOperations.Log2((uint)scale);
        return level < dds.MipCount ? level : -1;
    }

    private sealed partial class Pass
    {
        private static DdsBlockTexture? ParticleChain(string image)
        {
            var path = Path.ChangeExtension(image, ".dds");
            if (!File.Exists(path)) return null;
            try
            {
                using var input = File.OpenRead(path);
                if (input.Length is < 128 or > 24 * 1024 * 1024) return null;
                var bytes = GC.AllocateUninitializedArray<byte>((int)input.Length);
                input.ReadExactly(bytes);
                return DdsBlockTexture.Parse(path, bytes);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or
                ArgumentException or OverflowException or NotSupportedException)
            {
                // An interrupted or stale optional mip chain must not block the ordinary preview.
                return null;
            }
        }

        private ID3D11ShaderResourceView UploadMipChain(DdsBlockTexture dds, bool srgb, int first)
        {
            var format = dds.Format switch
            {
                BlockTextureFormat.Bc1 => srgb ? Format.BC1_UNorm_SRgb : Format.BC1_UNorm,
                BlockTextureFormat.Bc3 => srgb ? Format.BC3_UNorm_SRgb : Format.BC3_UNorm,
                BlockTextureFormat.Bc5 => Format.BC5_UNorm,
                _ => throw new InvalidDataException("Unsupported block texture.")
            };
            // D3D11 requires a block-aligned top level for BC resources. Some scenery
            // uses odd dimensions (e.g. 853 x 682). Padding would move the UVs and
            // introduce a seam at wrap boundaries, so retain each original mip extent.
            if ((uint)first >= dds.MipCount) throw new ArgumentOutOfRangeException(nameof(first));
            var top = dds.Mips[first];
            bool expand = ((top.Width | top.Height) & 3) != 0;
            if (expand) format = srgb && dds.Format != BlockTextureFormat.Bc5 ? Format.R8G8B8A8_UNorm_SRgb : Format.R8G8B8A8_UNorm;
            using var texture = device.CreateTexture2D(format, (uint)top.Width, (uint)top.Height,
                mipLevels: (uint)(dds.MipCount - first), bindFlags: BindFlags.ShaderResource);
            foreach (var mip in dds.Mips)
            {
                if (mip.Index < first) continue;
                uint target = (uint)(mip.Index - first);
                if (expand)
                {
                    var image = dds.DecodeMip(mip.Index, editableView: false);
                    context.UpdateSubresource(image.Pixels, texture, target, (uint)image.Stride);
                }
                else context.UpdateSubresource<byte>(dds.Bytes.AsSpan(mip.Offset, mip.Length), texture, target,
                    (uint)((mip.Width + 3) / 4 * dds.BytesPerBlock));
            }
            return device.CreateShaderResourceView(texture);
        }
    }
}
