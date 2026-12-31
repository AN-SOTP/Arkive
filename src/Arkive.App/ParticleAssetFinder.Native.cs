using System.Collections.Concurrent;
using System.IO;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Arkive.Core.Archives;
using Arkive.Core.Assets;
using Arkive.Core.Inspection;
using Arkive.Core.Mods;
using Arkive.Core.Particles;
using Arkive.Core.Textures;
using Arkive.Core.Viewer.Shaders;

namespace Arkive.App;

public sealed partial class ParticleAssetFinder
{
    // Keep shared masters only while their package catalogues are live.
    private readonly ConditionalWeakTable<AssetCatalog, ConcurrentDictionary<int, ParticleMaterialLayer>> _layers = new();
    private readonly TextureReconnaissanceService _textureReader = new(reader, protectionProvider);
    private readonly NativeTextureExportService _textureDecoder = new(reader, protectionProvider);

    private sealed record ParticleSourceFile(string Name, long Length, long Revision)
    {
        public static ParticleSourceFile From(string path)
        {
            var file = new FileInfo(path);
            return new(file.Name, file.Length, file.LastWriteTimeUtc.Ticks);
        }
    }

    private sealed record PreparedMaterial(ParticleEditorTexture Preview, ParticleShaderSet Shader, ParticleSourceFile[] Files);
    private readonly record struct MaterialPart(LocatedObject Source, ParticleMaterialLayer Layer, byte[] Data);

    // The same short name can denote the master, an instance, and even a
    // second instance in a different group. Follow the actual object reference.
    private async Task<LocatedObject?> ResolveReferenceAsync(LocatedObject owner, int id, CancellationToken token)
    {
        var catalog = owner.Catalog;
        string file = owner.PackagePath;
        if (id > 0 && id <= catalog.Assets.Count && catalog.Assets[id - 1].ExportIndex == id)
            return new(file, catalog, catalog.Assets[id - 1]);
        if (id >= 0 || id < -catalog.Imports.Count) return null;
        var entry = catalog.Imports[-id - 1];
        var name = entry.ObjectName.Resolve(catalog.Names);
        var type = entry.ClassName.Resolve(catalog.Names);
        var outers = new List<string>();
        var parent = entry.OuterIndex;
        while (parent < 0 && parent >= -catalog.Imports.Count && outers.Count < 16)
        {
            var outer = catalog.Imports[-parent - 1];
            outers.Add(outer.ObjectName.Resolve(catalog.Names));
            parent = outer.OuterIndex;
        }
        if (parent != 0 || outers.Count == 0 ||
            (await PackageFilesAsync(token))?.GetValueOrDefault(outers[^1]) is not { } path || !File.Exists(path)) return null;
        var target = _catalogs.Read(path);
        var matches = target.Assets.Where(a => a.ObjectName.Equals(name, StringComparison.OrdinalIgnoreCase) &&
            a.ClassName.Equals(type, StringComparison.OrdinalIgnoreCase));
        if (outers.Count > 1)
        {
            var suffix = "." + string.Join(".", outers.SkipLast(1).Reverse().Append(name));
            matches = matches.Where(a => a.ObjectPath.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
        }
        return matches.Take(2).ToArray() is [var match] ? new(path, target, match) : null;
    }

    private async Task<List<MaterialPart>?> MaterialPartsAsync(LocatedObject source, CancellationToken token)
    {
        var parts = new List<MaterialPart>();
        while (parts.Count < 8)
        {
            token.ThrowIfCancellationRequested();
            if (parts.Any(p => p.Source == source) || _shaders.Read(source) is not { } data) return null;
            var layers = _layers.GetOrCreateValue(source.Catalog);
            var id = source.Entry.ExportIndex;
            if (!layers.TryGetValue(id, out var layer))
            {
                using var stream = new LogicalPackageStream(source.Catalog.Summary, protectionProvider);
                layer = ParticleMaterialLayer.Read(source.Catalog, source.Entry, stream, data, token);
                if (layer == null) return null;
                layers.TryAdd(id, layer);
            }
            parts.Add(new(source, layer, data));
            if (layer.Parent == null) return parts;
            if (await ResolveReferenceAsync(source, layer.ParentReference, token) is not { } parent) return null;
            source = parent;
        }
        return null;
    }

    // Several emitter materials may first request the same texture in parallel.
    // A bounded set of locks avoids duplicate decodes and competing atomic renames.
    private static readonly SemaphoreSlim[] ImageWrites = Enumerable.Range(0, 32).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    // Texture files are shared by revision and export, not by short name.
    // D3D11 can upload the game's mip chain. The browser uses the top-level PNG.
    private async Task<string?> PrepareImageAsync(LocatedObject source, CancellationToken token)
    {
        var entry = source.Entry;
        if (entry.ClassName.Equals("LocAssetRedirector", StringComparison.OrdinalIgnoreCase))
        {
            using var stream = new LogicalPackageStream(source.Catalog.Summary, protectionProvider);
            if (LocalizedAsset.Resolve(source.Catalog, stream, entry, "Texture2D") is not { } target) return null;
            entry = target;
        }
        if (!entry.ClassName.Equals("Texture2D", StringComparison.OrdinalIgnoreCase)) return null;
        var file = ParticleSourceFile.From(source.PackagePath);
        var identity = $"{file.Name}|{file.Length}|{file.Revision}|{entry.ExportIndex}|{entry.SerialOffset}|{entry.SerialSize}";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(identity));
        var stamp = Convert.ToHexString(hash)[..24];
        var folder = Path.Combine(cacheRoot, "image-" + stamp);
        var png = Path.Combine(folder, SafeFolderName(entry.ObjectName) + ".png");
        var gate = ImageWrites[hash[0] % ImageWrites.Length];
        await gate.WaitAsync(token);
        try
        {
            if (File.Exists(png))
            {
                ArkiveCacheCleanup.MarkUsed(folder);
                return Path.GetRelativePath(cacheRoot, png);
            }
            var report = await _textureReader.InspectAsync(new TextureReconnaissanceRequest(
                source.PackagePath, Path.GetFileNameWithoutExtension(file.Name), entry.ExportIndex - 1, AssetKind.Texture,
                entry.ClassName, entry.ObjectName, entry.SerialOffset, entry.SerialSize, KnownPackageSha256: new string('0', 64)), token);
            var chain = await _textureDecoder.DecodeChainAsync(report, 4096, token);
            var dds = DdsBlockTexture.Parse(entry.ObjectName, chain.Dds);
            var image = dds.DecodeMip(0, editableView: false);
            Directory.CreateDirectory(folder);
            if (dds.MipCount > 1 && dds.FourCc is "DXT1" or "DXT5" or "ATI2")
                await WriteCacheFileAsync(Path.ChangeExtension(png, ".dds"), chain.Dds, token);
            await PngRgbaCodec.WriteAsync(png, image, token, overwrite: true, fast: true);
        }
        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or InvalidOperationException or IOException)
        {
            log($"Particle texture {entry.ObjectName} needs the export fallback. {ex.Message}");
            return null;
        }
        finally { gate.Release(); }
        return Path.GetRelativePath(cacheRoot, png);
    }

    private static async Task WriteCacheFileAsync(string path, byte[] bytes, CancellationToken token)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(temp, bytes, token);
            token.ThrowIfCancellationRequested();
            File.Move(temp, path, overwrite: true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    private static IEnumerable<string> ImagePaths(ParticleShaderSet shader) =>
        shader.Shaders.Values.SelectMany(p => p.Samplers.Values)
            .Where(s => !ParticleShaderPlanner.IsSceneTexture(s)).Distinct(StringComparer.OrdinalIgnoreCase);

    private async Task<ParticleEditorTexture?> LoadPreparedAsync(string folder, string record, ShaderCacheIndex shaders,
        CancellationToken token)
    {
        if (!File.Exists(record) || libraryRoot() is not { } packages) return null;
        var cached = JsonSerializer.Deserialize<PreparedMaterial>(await File.ReadAllBytesAsync(record, token));
        if (cached is not { Preview: { }, Files.Length: > 0, Shader: { Shaders.Count: > 0 } } ||
            shaders.FindMapsByName(cached.Shader.MaterialMap).Count == 0) return null;
        foreach (var source in cached.Files)
        {
            if (source.Name != Path.GetFileName(source.Name)) return null;
            var path = Path.Combine(packages, source.Name);
            if (!File.Exists(path) || ParticleSourceFile.From(path) != source) return null;
        }
        foreach (var path in ImagePaths(cached.Shader).Append(cached.Preview.RelativePath).OfType<string>()
                     .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var imageFolder = Path.GetDirectoryName(path);
            if (imageFolder == null || !imageFolder.StartsWith("image-", StringComparison.Ordinal) ||
                Path.GetFileName(imageFolder) != imageFolder || !File.Exists(Path.Combine(cacheRoot, path))) return null;
            ArkiveCacheCleanup.MarkUsed(Path.Combine(cacheRoot, imageFolder));
        }
        ArkiveCacheCleanup.MarkUsed(folder);
        return cached.Preview with { Shader = cached.Shader };
    }

    private async Task<ParticleEditorTexture?> NativeMaterialAsync(string material, string? package,
        string folder, ShaderCacheIndex shaders, CancellationToken token)
    {
        try
        {
            var record = Path.Combine(folder, "native1.json");
            if (await LoadPreparedAsync(folder, record, shaders, token) is { } cached) return cached;
            if (await FindObjectAsync(material, "material", package, token) is not { } source ||
                await MaterialPartsAsync(source, token) is not { } parts ||
                ParticleMaterialLayer.Combine(parts.Select(p => p.Layer).ToArray()) is not { } description) return null;

            var settings = new Dictionary<string, TextureSamplingInfo>(StringComparer.OrdinalIgnoreCase);
            var urls = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var files = parts.Select(p => ParticleSourceFile.From(p.Source.PackagePath)).ToHashSet();
            ParticleShaderSet? Plan(bool bound) => ParticleShaderPlanner.Build(shaders, description,
                name => parts.FirstOrDefault(p => p.Layer.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Data,
                name => bound ? urls.GetValueOrDefault(name) : name,
                name => settings.GetValueOrDefault(name) ?? TexturePropertyProbe.Default(name), out _);

            // Resolve only textures used by the selected permutations. A master can
            // contain dozens of other samples behind inactive static switches.
            if (Plan(false) is not { } initial) return null;
            var preview = ParticleMaterialInfo.FromSource(parts[0].Layer, description);
            var required = ImagePaths(initial).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var name in required.Append(preview.TexturePath).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase))
            {
                token.ThrowIfCancellationRequested();
                LocatedObject? texture = null;
                foreach (var part in parts)
                {
                    if (!part.Layer.References.TryGetValue(name, out var id)) continue;
                    texture = await ResolveReferenceAsync(part.Source, id, token);
                    if (texture != null) break;
                }
                if (texture == null || await PrepareImageAsync(texture, token) is not { } url)
                {
                    if (required.Contains(name)) return null;
                    continue;
                }
                urls.Add(name, url);
                files.Add(ParticleSourceFile.From(texture.PackagePath));
                if (_shaders.Read(texture) is { } raw) settings[name] = TexturePropertyProbe.Read(raw, texture.Catalog.Names);
            }
            if (Plan(true) is not { } shader) return null;
            var path = preview.TexturePath != null ? urls.GetValueOrDefault(preview.TexturePath) : null;
            var result = new ParticleEditorTexture(path ?? urls.Values.FirstOrDefault(),
                shader.BlendMode.Contains("additive", StringComparison.OrdinalIgnoreCase) ? "additive" : "translucent",
                preview.Tint, preview.Scalars) { Shader = shader };
            Directory.CreateDirectory(folder);
            await WriteCacheFileAsync(record, JsonSerializer.SerializeToUtf8Bytes(new PreparedMaterial(result, shader, files.ToArray())), token);
            return result;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or
            JsonException or ArgumentException or NotSupportedException or OverflowException or FormatException or InvalidOperationException)
        {
            log($"Native particle material unavailable: material={material}, error={ex.Message}");
            return null;
        }
    }
}
