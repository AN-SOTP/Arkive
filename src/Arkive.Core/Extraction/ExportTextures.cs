using Arkive.Core.Archives;
using Arkive.Core.Assets;
using Arkive.Core.External;
using Arkive.Core.Inspection;
using Arkive.Core.Packages;
using Arkive.Core.Textures;

namespace Arkive.Core.Extraction;

/// <summary>The picture format an export writes textures in.</summary>
public enum ExportTextureFormat
{
    /// <summary>The game's own compressed blocks with every mip level, as a .dds file. Nothing is decoded or lost.</summary>
    Dds,

    /// <summary>The largest mip level decoded to a .png file, which every 3D program reads.</summary>
    Png,

    /// <summary>The largest mip level decoded to an uncompressed .tga file.</summary>
    Tga,
}

/// <summary>
/// Writes game textures into an export folder, each one once: <c>textures/&lt;package&gt;/&lt;object&gt;.dds</c> (or
/// .png, .tga). Arkive's own reader is used; a texture it cannot read is handed to the external tool when one is
/// given, and otherwise written down as left out.
/// </summary>
public sealed class ExportTextures
{
    private readonly ExportManifest _manifest;
    private readonly IChunkProtectionProvider _protection;
    private readonly UmodelBridge? _fallback;
    private readonly TextureReconnaissanceService _recon;
    private readonly NativeTextureExportService _native;
    private readonly Dictionary<string, string?> _written = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _gate = new(1, 1);

    public ExportTextures(ExportManifest manifest, IChunkProtectionProvider protection, UmodelBridge? fallback = null)
    {
        _manifest = manifest;
        _protection = protection;
        _fallback = fallback;
        _recon = new TextureReconnaissanceService(protectionProvider: protection);
        _native = new NativeTextureExportService(protectionProvider: protection);
    }

    /// <summary>The file extension of a format, with its dot.</summary>
    public static string Extension(ExportTextureFormat format) => format switch
    {
        ExportTextureFormat.Dds => ".dds",
        ExportTextureFormat.Png => ".png",
        _ => ".tga",
    };

    /// <summary>Where a texture goes in the export folder.</summary>
    public static string RelativePath(string packageAlias, string objectName, ExportTextureFormat format) =>
        $"textures/{ExportManifest.SafeName(packageAlias.ToLowerInvariant())}/{ExportManifest.SafeName(objectName.ToLowerInvariant())}{Extension(format)}";

    /// <summary>
    /// Writes one texture unless this export already has it, and returns its path in the export folder, or null
    /// when it could not be read (the reason is written down in the manifest).
    /// </summary>
    public async Task<string?> WriteAsync(string packagePath, string packageAlias, AssetCatalogEntry texture, ExportTextureFormat format,
        CancellationToken cancellationToken = default)
    {
        var relative = RelativePath(packageAlias, texture.ObjectName, format);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_written.TryGetValue(relative, out var known)) return known;
            if (_manifest.Has(relative)) return _written[relative] = relative;
            var source = $"{packageAlias}.{texture.ObjectName}";
            var path = _manifest.PathOf(relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            try
            {
                var report = await _recon.InspectAsync(new TextureReconnaissanceRequest(packagePath, packageAlias, texture.ExportIndex,
                    AssetKind.Texture, texture.ClassName, texture.ObjectName, texture.SerialOffset, texture.SerialSize), cancellationToken).ConfigureAwait(false);
                if (format == ExportTextureFormat.Dds)
                {
                    var chain = await _native.DecodeChainAsync(report, int.MaxValue, cancellationToken).ConfigureAwait(false);
                    await File.WriteAllBytesAsync(path, chain.Dds, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    var image = await _native.DecodePreviewAsync(report, int.MaxValue, cancellationToken, opaque: false).ConfigureAwait(false);
                    if (format == ExportTextureFormat.Png) await PngRgbaCodec.WriteAsync(path, image, cancellationToken).ConfigureAwait(false);
                    else await File.WriteAllBytesAsync(path, TgaImage.Encode(image), cancellationToken).ConfigureAwait(false);
                }
                _manifest.Add(relative, "texture", source);
                return _written[relative] = relative;
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or NotSupportedException or InvalidOperationException or
                                                  ArgumentException or PackageFormatException or PackageAccessException)
            {
                if (await WithToolAsync(packagePath, texture, format, path, cancellationToken).ConfigureAwait(false))
                {
                    _manifest.Add(relative, "texture", source);
                    return _written[relative] = relative;
                }
                _manifest.Skip(source, $"The texture could not be read: {exception.Message}");
                return _written[relative] = null;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    // The external tool writes into a folder of its own choosing; its picture is moved to where the export wants it.
    private async Task<bool> WithToolAsync(string packagePath, AssetCatalogEntry texture, ExportTextureFormat format, string path,
        CancellationToken cancellationToken)
    {
        if (_fallback is null) return false;
        var work = Path.Combine(Path.GetDirectoryName(path)!, ".tool-" + Guid.NewGuid().ToString("N"));
        try
        {
            var asset = new UmodelAssetEntry(texture.ExportIndex, texture.SerialOffset, texture.SerialSize, texture.ClassName, texture.ObjectName);
            IReadOnlyList<string> files;
            if (format == ExportTextureFormat.Dds)
                files = (await _fallback.ExportAsync(packagePath, asset, work, allowPackageWideFallback: false, cancellationToken).ConfigureAwait(false)).OutputFiles;
            else
                files = (await _fallback.ExportForViewerAsync(packagePath, asset, work, null, cancellationToken).ConfigureAwait(false)).OutputFiles;
            var wanted = format == ExportTextureFormat.Dds ? ".dds" : ".png";
            var produced = files.FirstOrDefault(file => Path.GetExtension(file).Equals(wanted, StringComparison.OrdinalIgnoreCase) &&
                                                         Path.GetFileNameWithoutExtension(file).Equals(texture.ObjectName, StringComparison.OrdinalIgnoreCase))
                           ?? files.FirstOrDefault(file => Path.GetExtension(file).Equals(wanted, StringComparison.OrdinalIgnoreCase));
            if (produced is null) return false;
            if (format == ExportTextureFormat.Tga)
            {
                var image = await PngRgbaCodec.ReadAsync(produced, cancellationToken).ConfigureAwait(false);
                await File.WriteAllBytesAsync(path, TgaImage.Encode(image), cancellationToken).ConfigureAwait(false);
            }
            else
            {
                File.Move(produced, path, overwrite: true);
            }
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or UmodelBridgeException or InvalidDataException or
                                              System.ComponentModel.Win32Exception)
        {
            return false;
        }
        finally
        {
            try { if (Directory.Exists(work)) Directory.Delete(work, recursive: true); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
    }
}

/// <summary>Writes an uncompressed 32-bit .tga picture, top row first.</summary>
public static class TgaImage
{
    public static byte[] Encode(RgbaImage image)
    {
        image.Validate();
        var result = new byte[18 + image.Pixels.Length];
        result[2] = 2;
        result[12] = (byte)image.Width;
        result[13] = (byte)(image.Width >> 8);
        result[14] = (byte)image.Height;
        result[15] = (byte)(image.Height >> 8);
        result[16] = 32;
        result[17] = 0x28;
        for (var index = 0; index < image.Pixels.Length; index += 4)
        {
            result[18 + index] = image.Pixels[index + 2];
            result[18 + index + 1] = image.Pixels[index + 1];
            result[18 + index + 2] = image.Pixels[index];
            result[18 + index + 3] = image.Pixels[index + 3];
        }
        return result;
    }
}
