using System.Buffers.Binary;
using System.IO;
using System.Text.Json;
using Arkive.Core.Archives;
using Arkive.Core.Assets;
using Arkive.Core.External;
using Arkive.Core.Materials;
using Arkive.Core.Packages;
using Arkive.Core.Particles;
using Arkive.Core.Viewer;
using Arkive.Core.Viewer.Shaders;

namespace Arkive.App;

/// <summary>An object found in a game package: the package file, its catalogue and the object's export.</summary>
public sealed record LocatedObject(string PackagePath, AssetCatalog Catalog, AssetCatalogEntry Entry);

/// <summary>
/// Effect materials' own compiled shaders (see <see cref="ParticleShaderPlanner"/>), built once from the game's shader
/// cache and kept next to the material's exported textures, for the particle window and skill preview.
/// Thread-safe: materials can be prepared side by side.
/// </summary>
public sealed class ParticleShaderCache(UpkPackageReader packageReader, IChunkProtectionProvider provider, UmodelBridge umodel)
{
    internal const string RecordName = "shader17.json";
    private const int MaximumParents = 8;

    /// <summary>
    /// Finds a material or texture ("material", "texture") by name, starting from the package of the object that refers
    /// to it (whose imports say which package it is in), when known.
    /// </summary>
    public delegate Task<LocatedObject?> Locate(string name, string classFragment, string? nearPackage, CancellationToken cancellationToken);

    private readonly MaterialInstanceReconnaissanceService _materials = new(packageReader, provider);

    /// <param name="folder">The material's folder: UModel's export of it under "export".</param>
    /// <param name="root">The folder the page's texture references are relative to.</param>
    /// <param name="materialPackage">The package the material is in, when known.</param>
    public async Task<ParticleShaderSet?> GetAsync(ShaderCacheIndex index, string material, string? materialPackage, string folder,
        string root, Locate locate, Action<string> log, CancellationToken cancellationToken)
    {
        var record = Path.Combine(folder, RecordName);
        try
        {
            if (File.Exists(record))
            {
                var cached = JsonSerializer.Deserialize<Record>(await File.ReadAllTextAsync(record, cancellationToken))?.Shader;
                if (cached is null || !cached.Shaders.Values.Any(s => s.Samplers.Values.Any(ParticleMaterialInfo.IsEditorLabel)) &&
                    (cached.VertexPrograms != null || !NeedsVertexSelection(index, cached)) &&
                    (cached.DistortionFactories?.Values.All(id => cached.Shaders.GetValueOrDefault(id)?.ZeroOffset != null)
                        ?? !index.FindMapsByName(cached.MaterialMap).Any(m => m.DistortionPixels != null)))
                    return cached;
            }
            var exportRoot = Path.Combine(folder, "export");
            var exported = Directory.Exists(exportRoot)
                ? MaterialInstanceDescriptionReader.ReadExportFolder(exportRoot, particleDefaults: true).Values.ToArray()
                : [];
            // UModel exports nothing for materials without textures (glows and rings drawn by their shader alone);
            // those are read from the game package instead.
            var description = exported.FirstOrDefault(item => item.Name.Equals(material, StringComparison.OrdinalIgnoreCase))
                              ?? exported.FirstOrDefault(item => !exported.Any(other =>
                                  other.ParentChain.Contains(item.Name, StringComparer.OrdinalIgnoreCase)))
                              ?? await DescribeFromPackageAsync(material, materialPackage, locate, cancellationToken);
            Directory.CreateDirectory(folder);
            // A decal instance can export with Parent=None even though its
            // package has an explicit DecalMaterial reference. Follow only a
            // longer chain rooted in the same instance, never infer by name.
            if (description != null && materialPackage != null &&
                description.Name.Equals(material, StringComparison.OrdinalIgnoreCase) &&
                index.FindMapsByName(description.RootMaterial).Count == 0 &&
                await DescribeFromPackageAsync(material, materialPackage, locate, cancellationToken) is { } packageChain)
                description = CompleteChain(description, packageChain);
            if (description is null)
            {
                log($"Particle material shader not used: material={material}, reason=the material was not found in the game packages.");
                await File.WriteAllTextAsync(record, JsonSerializer.Serialize(new Record(null, "not found")), cancellationToken);
                return null;
            }
            var pngs = Directory.Exists(exportRoot)
                ? Directory.EnumerateFiles(exportRoot, "*.png", SearchOption.AllDirectories)
                    .GroupBy(path => Path.GetFileNameWithoutExtension(path), StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase)
                : [];
            // The planner reads material and texture exports synchronously; they are found in the game packages first,
            // each parent from the package of the material that names it.
            var bytes = new Dictionary<string, byte[]?>(StringComparer.OrdinalIgnoreCase);
            var packages = new List<string>();
            var near = materialPackage;
            foreach (var name in description.ParentChain.Prepend(description.Name).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var found = await locate(name, "material", near, cancellationToken);
                bytes[name] = found is null ? null : Read(found);
                if (found is null) continue;
                near = found.PackagePath;
                packages.Add(found.PackagePath);
            }
            var sampling = new Dictionary<string, TextureSamplingInfo>(StringComparer.OrdinalIgnoreCase);
            async Task<LocatedObject?> FindTextureAsync(string name)
            {
                foreach (var package in packages.Append(null))
                    if (await locate(name, "texture", package, cancellationToken) is { } texture) return texture;
                return null;
            }
            void ReadSampling(string name, LocatedObject texture)
            {
                if (Read(texture) is { } data) sampling[name] = TexturePropertyProbe.Read(data, texture.Catalog.Names);
            }
            foreach (var name in pngs.Keys)
                if (await FindTextureAsync(name) is { } texture) ReadSampling(name, texture);
            string? failure = null;
            var missing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string? TextureReference(string name)
            {
                if (pngs.TryGetValue(name, out var png)) return Path.GetRelativePath(root, png);
                missing.Add(name);
                return null;
            }
            Task<ParticleShaderSet?> PlanAsync() => Task.Run(() => ParticleShaderPlanner.Build(index, description,
                name => bytes.GetValueOrDefault(name),
                TextureReference,
                name => sampling.TryGetValue(name, out var info) ? info : TexturePropertyProbe.Default(name),
                out failure), cancellationToken);
            var shader = await PlanAsync();
            // UModel can omit inherited defaults. Only fetch textures the selected shader actually samples.
            if (shader is not null && missing.Count > 0)
            {
                var recovered = false;
                foreach (var name in missing)
                {
                    if (await FindTextureAsync(name) is not { } texture ||
                        !texture.Entry.ClassName.Equals("Texture2D", StringComparison.OrdinalIgnoreCase)) continue;
                    try
                    {
                        var files = await umodel.ExportNamedObjectAsync(texture.PackagePath, texture.Entry.ObjectName, exportRoot, cancellationToken);
                        var png = files.FirstOrDefault(path => Path.GetFileName(path).Equals(name + ".png", StringComparison.OrdinalIgnoreCase));
                        if (png is null) continue;
                        ReadSampling(name, texture);
                        pngs[name] = png;
                        recovered = true;
                    }
                    catch (Exception exception) when (exception is UmodelBridgeException or IOException or UnauthorizedAccessException or InvalidDataException)
                    {
                        log($"Particle shader texture unavailable: material={material}, texture={name}, error={exception.Message}");
                    }
                }
                if (recovered) shader = await PlanAsync();
            }
            if (shader is null) log($"Particle material shader not used: material={material}, reason={failure}");
            await File.WriteAllTextAsync(record, JsonSerializer.Serialize(new Record(shader, failure)), cancellationToken);
            return shader;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or
                                              InvalidDataException or FormatException or ArgumentException)
        {
            log($"Particle material shader not built: material={material}, error={exception.Message}");
            return null;
        }
    }

    internal static MaterialInstanceDescription CompleteChain(MaterialInstanceDescription exported, MaterialInstanceDescription source)
    {
        if (!source.Name.Equals(exported.Name, StringComparison.OrdinalIgnoreCase) ||
            source.ParentChain.Count <= exported.ParentChain.Count ||
            !source.ParentChain.Take(exported.ParentChain.Count).SequenceEqual(exported.ParentChain, StringComparer.OrdinalIgnoreCase))
            return exported;
        return source with
        {
            Scalars = Merge(source.Scalars, exported.Scalars),
            Vectors = Merge(source.Vectors, exported.Vectors),
            Textures = Merge(source.Textures, exported.Textures),
            StaticSwitches = exported.StaticSwitches,
            TwoSided = source.TwoSided || exported.TwoSided,
            Masked = source.Masked || exported.Masked,
            OpacityMaskClipValue = exported.OpacityMaskClipValue,
            ReferencedTextures = source.ReferencedTextures ?? exported.ReferencedTextures
        };

        static Dictionary<string, T> Merge<T>(IReadOnlyDictionary<string, T> inherited, IReadOnlyDictionary<string, T> leaf)
        {
            var values = new Dictionary<string, T>(inherited, StringComparer.OrdinalIgnoreCase);
            foreach (var (name, value) in leaf) values[name] = value;
            return values;
        }
    }

    // A material instance and its parents as the package holds them: their scalar and colour parameters (the instance's
    // own win), and the base material's blend mode and sidedness.
    private async Task<MaterialInstanceDescription?> DescribeFromPackageAsync(string material, string? materialPackage, Locate locate,
        CancellationToken cancellationToken)
    {
        var chain = new List<string>();
        var scalars = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
        var vectors = new Dictionary<string, float[]>(StringComparer.OrdinalIgnoreCase);
        var textures = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var defaults = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var blendMode = "BLEND_Opaque";
        var twoSided = false;
        var near = materialPackage;
        for (string? name = material; name is not null && chain.Count < MaximumParents && !chain.Contains(name, StringComparer.OrdinalIgnoreCase);)
        {
            if (await locate(name, "material", near, cancellationToken) is not { } found) break;
            chain.Add(name);
            near = found.PackagePath;
            var entry = found.Entry;
            var report = await _materials.InspectAsync(new MaterialInstanceReconnaissanceRequest(found.PackagePath, string.Empty,
                entry.ExportIndex, entry.Kind, entry.ClassName, entry.ObjectName, entry.SerialOffset, entry.SerialSize,
                KnownPackageSha256: new string('0', 64)), cancellationToken);
            foreach (var scalar in report.ScalarParameters) scalars.TryAdd(scalar.Name, scalar.Value);
            foreach (var vector in report.VectorParameters) vectors.TryAdd(vector.Name, [vector.Red, vector.Green, vector.Blue, vector.Alpha]);
            // Textures the instances set (the leaf's win), then the base material's defaults for the rest.
            foreach (var texture in report.TextureParameters)
                if (ObjectName(texture.ResolvedObject) is { Length: > 0 } value && value != "None" && !value.StartsWith('<')) textures.TryAdd(texture.Name, value);
            foreach (var texture in report.CollectedTextures)
                if (ObjectName(texture.ResolvedObject) is { Length: > 0 } value && value != "None" && !value.StartsWith('<')) defaults[texture.Name] = value;
            if (Read(found) is { } bytes && BlendModeOf(bytes, found.Catalog) is { } blend) blendMode = blend;
            if (report.Properties.Any(property => property.Name.Equals("TwoSided", StringComparison.OrdinalIgnoreCase) &&
                                                  property.ValuePreview.Equals("True", StringComparison.OrdinalIgnoreCase)))
                twoSided = true;
            name = report.ParentObject is { } parent && parent != "None" ? ObjectName(parent) : null;
        }
        if (chain.Count == 0) return null;
        // Lost Ark names effect materials by blend mode (_Ad additive, _Tr translucent) when the base sets none it reads.
        if (blendMode == "BLEND_Opaque")
            blendMode = chain.Any(name => name.EndsWith("_ad", StringComparison.OrdinalIgnoreCase)) ? "BLEND_Additive"
                : chain.Any(name => name.EndsWith("_tr", StringComparison.OrdinalIgnoreCase)) ? "BLEND_Translucent" : blendMode;
        foreach (var (name, value) in defaults) textures.TryAdd(name, value);
        return new MaterialInstanceDescription(material, "MaterialInstanceConstant", chain.Skip(1).ToArray(), chain[^1],
            scalars, vectors, textures, new Dictionary<string, bool>(), twoSided, false, blendMode, 0.3333f);
    }

    // A base material's BlendMode tag: its name, "ByteProperty", size and index, the enum's name, then the value's name
    // (BLEND_Additive...).
    private static string? BlendModeOf(byte[] bytes, AssetCatalog catalog)
    {
        var names = catalog.Names;
        var tag = names.FirstOrDefault(name => name.Value.Equals("BlendMode", StringComparison.OrdinalIgnoreCase))?.Index;
        if (tag is null) return null;
        for (var at = 0; at + 40 <= bytes.Length; at++)
        {
            if (BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(at)) != tag || BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(at + 4)) != 0)
                continue;
            foreach (var offset in (int[])[32, 24])
            {
                var value = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(at + offset));
                if (value >= 0 && value < names.Count && names[value].Value.StartsWith("BLEND_", StringComparison.OrdinalIgnoreCase))
                    return names[value].Value;
            }
        }
        return null;
    }

    // Material3'Pkg.Group.Name' -> Name
    private static string ObjectName(string reference)
    {
        var start = reference.IndexOf('\'');
        var path = start >= 0 ? reference[(start + 1)..].TrimEnd('\'') : reference;
        return path[(path.LastIndexOf('.') + 1)..];
    }

    /// <summary>An object's export bytes.</summary>
    public byte[]? Read(LocatedObject found)
    {
        if (found.Entry.SerialSize is <= 0 or > 64 << 20) return null;
        try
        {
            using var stream = new LogicalPackageStream(found.Catalog.Summary, provider);
            var bytes = new byte[found.Entry.SerialSize];
            stream.Position = found.Entry.SerialOffset;
            stream.ReadExactly(bytes);
            return bytes;
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException)
        {
            return null;
        }
    }

    // Older cache entries only retain pixel IDs. Re-plan when those IDs leave multiple possible vertex programs.
    private static bool NeedsVertexSelection(ShaderCacheIndex index, ParticleShaderSet cached)
    {
        var maps = index.FindMapsByName(cached.MaterialMap);
        if (maps.Count < 2) return false;
        foreach (var (factory, pixel) in cached.Factories)
        {
            string? selected = null;
            foreach (var map in maps)
            {
                if (map.VertexFactoryPixelShaders?.GetValueOrDefault(factory) != pixel ||
                    map.VertexFactoryVertexShaders?.GetValueOrDefault(factory) is not { } vertex) continue;
                if (selected != null && selected != vertex) return true;
                selected = vertex;
            }
        }
        return false;
    }

    private sealed record Record(ParticleShaderSet? Shader, string? Failure);
}
