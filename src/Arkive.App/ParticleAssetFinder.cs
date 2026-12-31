using System.Collections.Concurrent;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using Arkive.Core.Archives;
using Arkive.Core.Assets;
using Arkive.Core.Discovery;
using Arkive.Core.External;
using Arkive.Core.Packages;
using Arkive.Core.Particles;
using Arkive.Core.Viewer.Shaders;

namespace Arkive.App;

/// <summary>
/// What effects draw with: each emitter material's texture, settings and compiled game shaders, and each mesh
/// particle's mesh, converted once to glTF and kept in a cache folder. Objects are found through the packages that
/// refer to them (their imports name the package; the index's alias map gives its file), falling back to an index
/// search, and several materials are prepared at once.
/// </summary>
public sealed partial class ParticleAssetFinder(
    PackageIndexStore index,
    Func<string?> libraryRoot,
    Func<GameAssetMetadataIndex?> metadata,
    UmodelBridge umodel,
    UpkPackageReader reader,
    IChunkProtectionProvider protectionProvider,
    Func<CancellationToken, Task<ShaderCacheIndex?>> shaderIndex,
    string cacheRoot,
    Action<string> log)
{
    private const int Parallelism = 4;

    private readonly AssetCatalogCache _catalogs = new(new AssetCatalogReader(reader, protectionProvider));
    private readonly ParticleShaderCache _shaders = new(reader, protectionProvider, umodel);
    private readonly ConcurrentDictionary<string, Task<LocatedObject?>> _searches = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The folder the cached textures and meshes are in (the pages' asset host).</summary>
    public string CacheRoot => cacheRoot;

    /// <summary>The shared catalogue cache, for reading the effects' own packages too.</summary>
    public AssetCatalogCache Catalogs => _catalogs;

    /// <summary>The store shares the directory across viewers and invalidates it on game updates.</summary>
    public Task<IReadOnlyDictionary<string, string>?> PackageFilesAsync(CancellationToken cancellationToken)
    {
        return libraryRoot() is { Length: > 0 } root
            ? index.PackageFilesByAliasAsync(root, metadata(), cancellationToken)
            : Task.FromResult<IReadOnlyDictionary<string, string>?>(null);
    }

    // Keep short keys for ordinary effects. If two packages supply a name,
    // each emitter and mesh section must retrieve its own version. An unnamed
    // reference in such a set is ambiguous and must not inherit the first one.
    internal static IEnumerable<(string Key, string Name, string? Package)> Requests(IEnumerable<ParticleMeshMaterial> slots)
    {
        foreach (var group in slots.GroupBy(s => s.Name, StringComparer.OrdinalIgnoreCase))
        {
            var packages = group.Select(s => s.Package).OfType<string>().Where(p => p.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (packages.Length < 2)
                yield return (group.Key, group.Key, packages.FirstOrDefault());
            else
                foreach (var package in packages)
                    yield return (QualifiedKey(group.Key, package), group.Key, package);
        }
    }

    private static string QualifiedKey(string name, string package) => (name + "@" + package).ToLowerInvariant();

    /// <summary>The textures, shaders and meshes the emitters draw with; progress goes from 0 to 1.</summary>
    public async Task<ParticleEditorAssets> FindAsync(IEnumerable<ParticleEmitterModel> emitters, IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        var list = emitters.ToArray();
        var materials = Requests(list.Where(e => e.Material != null)
            .Select(e => new ParticleMeshMaterial(e.Material!, e.MaterialPackage))
            .Concat(list.SelectMany(e => e.MeshMaterials ?? []).OfType<ParticleMeshMaterial>())
            .Concat(list.Select(e => e.MeshFallback).OfType<ParticleMeshMaterial>())).ToArray();
        var meshes = Requests(list.Where(e => e.Mesh != null)
            .Select(e => new ParticleMeshMaterial(e.Mesh!, e.MeshPackage))).ToArray();
        var textures = new ConcurrentDictionary<string, ParticleEditorTexture>(StringComparer.OrdinalIgnoreCase);
        var meshFiles = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var total = Math.Max(1, materials.Length + meshes.Length);
        var done = 0;
        void Step() => progress?.Report(Interlocked.Increment(ref done) / (double)total);
        var shaders = await shaderIndex(cancellationToken);
        await Parallel.ForEachAsync(materials, new ParallelOptions { MaxDegreeOfParallelism = Parallelism, CancellationToken = cancellationToken },
            async (material, token) =>
            {
                if (await TextureAsync(material.Name, material.Package, shaders, token) is { } texture) textures[material.Key] = texture;
                Step();
            });
        await Parallel.ForEachAsync(meshes, new ParallelOptions { MaxDegreeOfParallelism = Parallelism, CancellationToken = cancellationToken },
            async (mesh, token) =>
            {
                if (await MeshAsync(mesh.Name, mesh.Package, token) is { } file) meshFiles[mesh.Key] = file;
                Step();
            });
        var fields = new Dictionary<string, ParticleVectorField>(StringComparer.OrdinalIgnoreCase);
        var names = list.SelectMany(e => e.Modules).Where(m => m.Class == "particlemodulelocalvectorfield")
            .Select(m => m.Values.GetValueOrDefault("vectorfield")).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var name in names.Take(32))
        {
            try
            {
                var entry = await FindObjectAsync(name, "vectorfield", null, cancellationToken);
                if (entry?.Entry.SerialSize is not (> 0 and <= ParticleVectorField.MaximumExportBytes)) continue;
                using var stream = new LogicalPackageStream(entry.Catalog.Summary, protectionProvider);
                stream.Position = entry.Entry.SerialOffset;
                var data = new byte[entry.Entry.SerialSize];
                await stream.ReadExactlyAsync(data, cancellationToken);
                if (LevelProperties.Read(data, entry.Catalog.Names, out _) is { } properties &&
                    ParticleVectorField.Read(properties) is { } field) fields[name] = field;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                log($"Could not load vector field {name}: {ex.Message}");
            }
        }
        return new ParticleEditorAssets(textures, meshFiles) { ShaderIndex = shaders, Fields = fields };
    }

    // The material's first texture, blend mode and settings (texture5.json) and its game shaders.
    private async Task<ParticleEditorTexture?> TextureAsync(string material, string? package, ShaderCacheIndex? shaders,
        CancellationToken cancellationToken)
    {
        try
        {
            var folder = MaterialFolder(cacheRoot, material, package);
            if (shaders != null && await NativeMaterialAsync(material, package, folder, shaders, cancellationToken) is { } native)
                return native;
            var record = Path.Combine(folder, "texture5.json");
            ParticleEditorTexture? texture = null;
            if (File.Exists(record))
            {
                texture = JsonSerializer.Deserialize<ParticleEditorTexture>(await File.ReadAllTextAsync(record, cancellationToken));
                if (ParticleMaterialInfo.IsEditorLabel(texture?.RelativePath)) texture = null;
                Core.Mods.ArkiveCacheCleanup.MarkUsed(folder);
            }
            var found = texture is null || shaders is not null && !File.Exists(Path.Combine(folder, ParticleShaderCache.RecordName))
                ? await FindObjectAsync(material, "material", package, cancellationToken)
                : null;
            if (texture is null)
            {
                if (found is null) return null;
                if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
                var target = found.Entry.ObjectName;
                var files = await umodel.ExportNamedObjectAsync(found.PackagePath, target, Path.Combine(folder, "export"), cancellationToken);
                var info = ParticleMaterialInfo.Read(files, target);
                texture = new ParticleEditorTexture(info.TexturePath is null ? null : Path.GetRelativePath(cacheRoot, info.TexturePath),
                    info.Additive ? "additive" : "translucent", info.Tint, info.Scalars);
                Directory.CreateDirectory(folder);
                await File.WriteAllTextAsync(record, JsonSerializer.Serialize(texture), cancellationToken);
            }
            if (shaders is null) return texture;
            return texture with
            {
                Shader = await _shaders.GetAsync(shaders, found?.Entry.ObjectName ?? material, found?.PackagePath,
                    folder, cacheRoot, LocateAsync, log, cancellationToken),
            };
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or UmodelBridgeException)
        {
            log($"Particle material texture not found: material={material}, error={exception.Message}");
            return null;
        }
    }

    internal static string MaterialFolder(string root, string material, string? package)
    {
        var name = SafeFolderName(material);
        var legacy = Path.Combine(root, name);
        if (string.IsNullOrEmpty(package)) return legacy;
        var alias = SafeFolderName(package);
        var qualified = Path.Combine(root, name + "@" + alias);
        if (Directory.Exists(qualified)) return qualified;
        // Older exports were indexed by object name alone, which need not be unique across packages.
        var export = Path.Combine(legacy, "export", alias);
        return Directory.Exists(export) && Directory.EnumerateFiles(export, name + ".props.txt", SearchOption.AllDirectories).Any()
            ? legacy : qualified;
    }

    // Preview LODs are read from the package before trying the external exporter.
    // A bare mesh name is not unique, and a game update can change the buffers
    // in place. Key the GLB by package, revision and concrete export.
    private async Task<string?> MeshAsync(string mesh, string? package, CancellationToken cancellationToken)
    {
        try
        {
            if (await FindObjectAsync(mesh, "staticmesh", package, cancellationToken) is not { } found) return null;
            var entry = found.Entry;
            var source = new FileInfo(found.PackagePath);
            var key = $"{source.Name}|{source.Length}|{source.LastWriteTimeUtc.Ticks}|{entry.ExportIndex}|{entry.SerialOffset}|{entry.SerialSize}";
            var stamp = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key)))[..20];
            var folder = Path.Combine(cacheRoot, "meshes", SafeFolderName(mesh) + "@" + stamp);
            var native = Path.Combine(folder, "particle1.glb");
            var record = Path.Combine(folder, "mesh.txt");
            if (File.Exists(native))
            {
                Core.Mods.ArkiveCacheCleanup.MarkUsed(folder);
                return Path.GetRelativePath(cacheRoot, native);
            }
            if (File.Exists(record))
            {
                var cached = (await File.ReadAllTextAsync(record, cancellationToken)).Trim();
                if (cached.Length > 0 && File.Exists(Path.Combine(cacheRoot, cached)))
                {
                    Core.Mods.ArkiveCacheCleanup.MarkUsed(folder);
                    return cached;
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (ReadParticleMesh(found) is { } geometry)
            {
                var glb = geometry.ToGlb();
                Directory.CreateDirectory(folder);
                var temp = native + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    await File.WriteAllBytesAsync(temp, glb, cancellationToken);
                    File.Move(temp, native, overwrite: true);
                }
                finally
                {
                    if (File.Exists(temp)) File.Delete(temp);
                }
                return Path.GetRelativePath(cacheRoot, native);
            }
            var export = await umodel.ExportForViewerAsync(found.PackagePath,
                new UmodelAssetEntry(entry.ExportIndex, entry.SerialOffset, entry.SerialSize, entry.ClassName, entry.ObjectName),
                Path.Combine(folder, "export"), libraryRoot(), cancellationToken);
            var model = export.OutputFiles.FirstOrDefault(path => path.EndsWith(".gltf", StringComparison.OrdinalIgnoreCase) ||
                                                            path.EndsWith(".glb", StringComparison.OrdinalIgnoreCase));
            if (model == null) return null;
            var relative = Path.GetRelativePath(cacheRoot, model);
            await File.WriteAllTextAsync(record, relative, cancellationToken);
            return relative;
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or UmodelBridgeException)
        {
            log($"Particle mesh not exported: mesh={mesh}, error={exception.Message}");
            return null;
        }
    }

    private ParticleMeshGeometry? ReadParticleMesh(LocatedObject found)
    {
        try
        {
            return ParticleMeshGeometry.Read(found.Catalog, found.Entry, protectionProvider);
        }
        catch (Exception e) when (e is InvalidDataException or IOException or NotSupportedException or ArgumentException or OverflowException)
        {
            log($"Particle mesh {found.Entry.ObjectName} could not be read natively. {e.Message}");
            return null;
        }
    }

    public async Task<LocatedObject?> FindPlaybackSystemAsync(string asset, CancellationToken cancellationToken)
    {
        var separator = asset.IndexOf('.');
        if (separator < 1 || asset.EndsWith('.')) return null;
        var name = asset[(asset.LastIndexOf('.') + 1)..];
        var alias = asset[..separator];
        if ((await PackageFilesAsync(cancellationToken))?.GetValueOrDefault(alias) is { } file && File.Exists(file))
        {
            if (InPackage(file, name, "particlesystem") is { } direct) return direct;
            var catalog = _catalogs.Read(file);
            if (ParticleEffects.LocalizedSystem(catalog, asset, protectionProvider) is { } target)
                return new LocatedObject(file, catalog, target);
        }
        return await LocateAsync(name, "particlesystem", null, cancellationToken);
    }

    // Only after the normal resolver (including localized exports and the full index) has missed.
    // Never fall through to a short name in another group or package for a substitute.
    internal ParticleEffectModel? ReadFallback(BossParticleFallbacks.Source source,
        IReadOnlyDictionary<string, string>? files, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var asset = source.Asset;
        var alias = asset[..asset.IndexOf('.')];
        if (files is null || !files.TryGetValue(alias, out var file) || !File.Exists(file)) return null;
        var catalog = _catalogs.Read(file);
        if (ParticleEffects.ResolvePlaybackPath(catalog, asset) is not { } path) return null;
        var model = ParticleEffectModels.Build(file, alias, asset[(asset.LastIndexOf('.') + 1)..], path,
            protectionProvider, other => files.GetValueOrDefault(other), _catalogs.Read);
        return model.Emitters.Any(e => e.Enabled) ? model : null;
    }

    /// <summary>LookInfo slot references are package-specific. A same-named material
    /// in another boss's package is not a valid fallback.</summary>
    public async Task<LocatedObject?> FindLookMaterialAsync(string package, string name, CancellationToken token)
    {
        if ((await PackageFilesAsync(token))?.GetValueOrDefault(package) is not { } file || !File.Exists(file))
            return null;
        token.ThrowIfCancellationRequested();
        var catalog = _catalogs.Read(file);
        var local = catalog.Assets.Where(asset => asset.ObjectName.Equals(name, StringComparison.OrdinalIgnoreCase) &&
            (asset.ClassName.Equals("MaterialInstanceConstant", StringComparison.OrdinalIgnoreCase) ||
             asset.ClassName.Equals("LocAssetRedirector", StringComparison.OrdinalIgnoreCase))).Take(2).ToArray();
        if (local is not [var entry]) return null;
        if (entry.ClassName.Equals("MaterialInstanceConstant", StringComparison.OrdinalIgnoreCase))
            return new LocatedObject(file, catalog, entry);
        using var stream = new LogicalPackageStream(catalog.Summary, protectionProvider);
        return LocalizedAsset.Resolve(catalog, stream, entry, "MaterialInstanceConstant") is { } target
            ? new LocatedObject(file, catalog, target) : null;
    }

    /// <summary>An object in the package named by its alias, else wherever the index finds it.</summary>
    public async Task<LocatedObject?> FindObjectAsync(string name, string classFragment, string? package, CancellationToken cancellationToken)
    {
        if (package is not null && (await PackageFilesAsync(cancellationToken))?.GetValueOrDefault(package) is { } file &&
            InPackage(file, name, classFragment) is { } inPackage)
            return inPackage;
        return await LocateAsync(name, classFragment, null, cancellationToken);
    }

    /// <summary>
    /// An object by name and class: in the package that refers to it (its own export, or the package its import names),
    /// or, without one, wherever the index finds it.
    /// </summary>
    public async Task<LocatedObject?> LocateAsync(string name, string classFragment, string? nearPackage, CancellationToken cancellationToken)
    {
        if (nearPackage is not null)
        {
            try
            {
                if (InPackage(nearPackage, name, classFragment) is { } own) return own;
                var catalog = _catalogs.Read(nearPackage);
                var files = await PackageFilesAsync(cancellationToken);
                foreach (var import in catalog.Imports.Where(item => item.ObjectName.Resolve(catalog.Names).Equals(name, StringComparison.OrdinalIgnoreCase)))
                {
                    var outer = import.OuterIndex;
                    string? alias = null;
                    for (int depth = 0; depth < 16 && outer < 0 && outer >= -catalog.Imports.Count; depth++)
                    {
                        var item = catalog.Imports[-outer - 1];
                        if (item.OuterIndex == 0) alias = item.ObjectName.Resolve(catalog.Names);
                        outer = item.OuterIndex;
                    }
                    if (alias is not null && files?.GetValueOrDefault(alias) is { } file && InPackage(file, name, classFragment) is { } found)
                        return found;
                }
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException)
            {
            }
            return null;
        }
        if (libraryRoot() is not { Length: > 0 } root) return null;
        var key = $"{root}|{classFragment}|{name}";
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var lookup = _searches.GetOrAdd(key, _ => SearchAsync(root, name, classFragment, cancellationToken));
            try
            {
                return await lookup.WaitAsync(cancellationToken);
            }
            catch when (lookup.IsCanceled || lookup.IsFaulted)
            {
                // A previous preview may have started this lookup and been
                // cancelled by a selection change. Never poison future loads.
                _searches.TryRemove(new KeyValuePair<string, Task<LocatedObject?>>(key, lookup));
                if (!lookup.IsCanceled || cancellationToken.IsCancellationRequested) throw;
            }
        }
    }

    private LocatedObject? InPackage(string file, string name, string classFragment)
    {
        if (!File.Exists(file)) return null;
        var catalog = _catalogs.Read(file);
        var entry = catalog.Assets.FirstOrDefault(asset => asset.ObjectName.Equals(name, StringComparison.OrdinalIgnoreCase) &&
                                                           asset.ClassName.Contains(classFragment, StringComparison.OrdinalIgnoreCase));
        if (entry != null) return new LocatedObject(file, catalog, entry);
        if (classFragment is not ("staticmesh" or "material" or "texture")) return null;
        var redirects = catalog.Assets.Where(a => a.ObjectName.Equals(name, StringComparison.OrdinalIgnoreCase) &&
            a.ClassName.Equals("LocAssetRedirector", StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (redirects is not [var redirect]) return null;
        using var stream = new LogicalPackageStream(catalog.Summary, protectionProvider);
        var target = classFragment switch
        {
            "staticmesh" => LocalizedAsset.Resolve(catalog, stream, redirect, "StaticMesh"),
            "texture" => LocalizedAsset.Resolve(catalog, stream, redirect, "Texture2D"),
            _ => LocalizedAsset.Resolve(catalog, stream, redirect, "MaterialInstanceConstant") ??
                 LocalizedAsset.Resolve(catalog, stream, redirect, "Material")
        };
        return target == null ? null : new LocatedObject(file, catalog, target);
    }

    private async Task<LocatedObject?> SearchAsync(string root, string name, string classFragment, CancellationToken cancellationToken)
    {
        var search = await index.SearchAsync(root, name, null, metadata(), PackageIndexSearchScope.ObjectName, null, resultLimit: 20,
            cancellationToken: cancellationToken);
        var match = search.Matches.FirstOrDefault(item => item.ObjectName.Equals(name, StringComparison.OrdinalIgnoreCase) &&
                                                          item.ClassName.Contains(classFragment, StringComparison.OrdinalIgnoreCase) &&
                                                          File.Exists(item.SourcePath));
        return match is null ? null : InPackage(match.SourcePath, name, classFragment);
    }

    private static string SafeFolderName(string value)
    {
        var name = SafeName().Replace(value, "_").TrimEnd('.');
        return name.Length == 0 ? "_" : name;
    }

    [GeneratedRegex(@"[^A-Za-z0-9_.-]")]
    private static partial Regex SafeName();
}
