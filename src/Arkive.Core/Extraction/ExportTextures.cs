using System.Collections.Concurrent;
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
/// given, and otherwise written down as left out. Safe to call from several threads: a texture asked for twice at
/// once is still written once.
/// </summary>
public sealed class ExportTextures
{
    // The reader's reports carry the package's hash; an export keeps no report, so it does not have every package hashed.
    private static readonly string NoHash = new('0', 64);
    private readonly ExportManifest _manifest;
    private readonly UmodelBridge? _fallback;
    private readonly TextureReconnaissanceService _recon;
    private readonly NativeTextureExportService _native;
    private readonly ConcurrentDictionary<string, Lazy<Task<string?>>> _written = new(StringComparer.OrdinalIgnoreCase);

    public ExportTextures(ExportManifest manifest, IChunkProtectionProvider protection, UmodelBridge? fallback = null)
    {
        _manifest = manifest;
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
    public Task<string?> WriteAsync(string packagePath, string packageAlias, AssetCatalogEntry texture, ExportTextureFormat format,
        CancellationToken cancellationToken = default)
    {
        var relative = RelativePath(packageAlias, texture.ObjectName, format);
        return _written.GetOrAdd(relative, _ => new Lazy<Task<string?>>(
            () => WriteOnceAsync(relative, packagePath, packageAlias, texture, format, cancellationToken))).Value;
    }

    /// <summary>Writes the texture a reference points at (see <see cref="WriteAsync(string, string, AssetCatalogEntry, ExportTextureFormat, CancellationToken)"/>).</summary>
    public Task<string?> WriteAsync(ExportGame game, ExportReference texture, ExportTextureFormat format, CancellationToken cancellationToken = default)
    {
        if (Find(game, texture) is not { } found)
        {
            _manifest.Skip(texture.Key, "The game has no such texture.");
            return Task.FromResult<string?>(null);
        }
        return WriteAsync(found.Path, texture.Package, found.Entry, format, cancellationToken);
    }

    /// <summary>A texture's largest level as plain pixels, or null when Arkive's reader cannot read it.</summary>
    public async Task<RgbaImage?> DecodeAsync(string packagePath, string packageAlias, AssetCatalogEntry texture, bool opaque,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var report = await InspectAsync(packagePath, packageAlias, texture, cancellationToken).ConfigureAwait(false);
            return await _native.DecodePreviewAsync(report, int.MaxValue, cancellationToken, opaque).ConfigureAwait(false);
        }
        catch (Exception exception) when (IsReadFailure(exception))
        {
            return null;
        }
    }

    /// <summary>The package file and export of the texture a reference points at, or null when the game has none.</summary>
    public static (string Path, AssetCatalogEntry Entry)? Find(ExportGame game, ExportReference texture)
    {
        if (game.PackageFile(texture.Package) is not { } path) return null;
        var catalog = game.Catalog(path);
        for (var index = 0; index < catalog.Exports.Count; index++)
        {
            var export = catalog.Exports[index];
            if (!export.ObjectName.Resolve(catalog.Names).Equals(texture.Object, StringComparison.OrdinalIgnoreCase)) continue;
            var type = export.ClassIndex < 0 && -export.ClassIndex <= catalog.Imports.Count
                ? catalog.Imports[-export.ClassIndex - 1].ObjectName.Resolve(catalog.Names) : string.Empty;
            if (!type.Contains("texture", StringComparison.OrdinalIgnoreCase)) continue;
            return (path, new AssetCatalogEntry(index + 1, texture.Object, texture.Object, type, AssetKind.Texture, export.SerialSize, export.SerialOffset));
        }
        return null;
    }

    private Task<TextureReconnaissanceReport> InspectAsync(string packagePath, string packageAlias, AssetCatalogEntry texture, CancellationToken cancellationToken) =>
        // The reader counts exports from 0; a catalogue entry counts them from 1.
        _recon.InspectAsync(new TextureReconnaissanceRequest(packagePath, packageAlias, texture.ExportIndex - 1, AssetKind.Texture, texture.ClassName,
            texture.ObjectName, texture.SerialOffset, texture.SerialSize, KnownPackageSha256: NoHash), cancellationToken);

    private async Task<string?> WriteOnceAsync(string relative, string packagePath, string packageAlias, AssetCatalogEntry texture,
        ExportTextureFormat format, CancellationToken cancellationToken)
    {
        var package = new FileInfo(packagePath);
        var stamp = $"{package.Name}|{package.Length}|{package.LastWriteTimeUtc.Ticks}|{texture.ExportIndex}";
        if (_manifest.Fact("input:" + relative) == stamp && _manifest.Has(relative)) return relative;
        var source = $"{packageAlias.ToLowerInvariant()}.{texture.ObjectName}";
        var path = _manifest.PathOf(relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            var report = await InspectAsync(packagePath, packageAlias, texture, cancellationToken).ConfigureAwait(false);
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
            _manifest.Fact("input:" + relative, stamp);
            return relative;
        }
        catch (Exception exception) when (IsReadFailure(exception))
        {
            if (await WithToolAsync(packagePath, texture, format, path, cancellationToken).ConfigureAwait(false))
            {
                _manifest.Add(relative, "texture", source);
                _manifest.Fact("input:" + relative, stamp);
                return relative;
            }
            _manifest.Skip(source, $"The texture could not be read: {exception.Message}");
            return null;
        }
    }

    private static bool IsReadFailure(Exception exception) =>
        exception is IOException or InvalidDataException or NotSupportedException or InvalidOperationException or ArgumentException or
            PackageFormatException or PackageAccessException or IndexOutOfRangeException;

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
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or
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
