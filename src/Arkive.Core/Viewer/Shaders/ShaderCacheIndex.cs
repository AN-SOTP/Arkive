using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using Arkive.Core.Archives;
using Arkive.Core.Assets;
using Arkive.Core.Packages;

namespace Arkive.Core.Viewer.Shaders;

/// <summary>Where one material shader map (one compiled permutation of a material) lives in a shader cache.</summary>
/// <param name="MaterialId">The base material GUID every permutation of the material shares.</param>
/// <param name="VariantKey">The <see cref="StaticParameterSet.Key"/> the permutation was compiled for.</param>
/// <param name="OnSwitches">Its static switches that are on (<see cref="StaticParameterSet.OnSwitches"/>).</param>
public sealed record ShaderCacheMaterialMap(
    string MaterialId,
    string FriendlyName,
    int CacheIndex,
    long ExpressionsOffset,
    string? BasePassPixelShaderId,
    string VariantKey,
    IReadOnlyList<string> OnSwitches,
    int SwitchCount)
{
    /// <summary>
    /// The base-pass pixel shader compiled for each vertex factory the material is used with (lower-case type names
    /// such as fparticledynamicparametervertexfactory); particles need their own, as their inputs differ from meshes'.
    /// </summary>
    public IReadOnlyDictionary<string, string>? VertexFactoryPixelShaders { get; init; }
    public IReadOnlyDictionary<string, string>? VertexFactoryVertexShaders { get; init; }
    public IReadOnlyDictionary<string, string>? DirectionalPixels { get; init; }
    public IReadOnlyDictionary<string, string>? DirectionalVertices { get; init; }
    public IReadOnlyDictionary<string, string>? DistortionPixels { get; init; }
    public IReadOnlyDictionary<string, string>? DistortionVertices { get; init; }
}

/// <summary>The shader map chosen for a material, and how it was matched.</summary>
/// <param name="Exact">The map was compiled for exactly the material's static parameters.</param>
/// <param name="Differences">Static switches that differ, for a nearest match.</param>
public sealed record ShaderVariantMatch(ShaderCacheMaterialMap Map, bool Exact, int Differences, bool FromStaticParameters);

/// <summary>One shader cache export: its package and logical byte range.</summary>
public sealed record ShaderCacheExport(string PackagePath, long PackageLength, long PackageTicks, long Offset, long Size);

public sealed record ShaderCacheIndexDocument(
    int SchemaVersion,
    IReadOnlyList<ShaderCacheExport> Caches,
    IReadOnlyList<ShaderCacheMaterialMap> Maps,
    IReadOnlyDictionary<string, ShaderCacheRecord> PixelShaderRecords,
    IReadOnlyDictionary<int, long[]> BlobOffsets,
    IReadOnlyDictionary<int, ShaderGroup[]> Groups);

public sealed record ShaderGroup(long Table, int Entries, int FirstBlob, int Blobs);

/// <summary>Where a serialized shader object (with its parameter bindings) starts.</summary>
public sealed record ShaderCacheRecord(int CacheIndex, long Offset);

/// <summary>Constant-buffer registers the compiled shader uses for its uniform expressions (-1 where unused).</summary>
/// <param name="ScalarRegisters">The register of each group of four scalar expressions.</param>
/// <param name="TextureSlots">The t# slot of each 2D texture expression, in expression order (empty when unknown).</param>
public sealed record ShaderParameterBindings(
    IReadOnlyList<int> ScalarRegisters,
    IReadOnlyList<int> VectorRegisters,
    IReadOnlyList<int> TextureSlots);

/// <summary>
/// Indexes Lost Ark's UE3 shader caches (the ReleasePC packages whose exports are
/// <c>ShaderCache</c> objects): which compiled shaders exist and, for every material
/// shader map, its friendly name, uniform expression set and base-pass pixel shader.
///
/// Layout (868/16 Western client), relative to a ShaderCache export:
/// +0x11 group count; each group has a type name, count and 24-byte entries (GUID, u16 group-local blob, u32 offset, u16 size);
/// u32 blob count, then blobs (u32 raw size, u32 packed size, LZ4 block);
/// later, material shader maps: shader type/GUID pairs, a vertex factory, the
/// length-prefixed friendly name, the material GUID, 16 bytes, then the uniform
/// expression lists.
/// </summary>
public sealed class ShaderCacheIndex
{
    public const int CurrentSchemaVersion = 12;
    private const int IndexOffset = 0x11;
    private const int EntrySize = 24;
    private const string BasePassPixelShader = "tbasepasspixelshaderfnolightmappolicyskylight";
    private const string BasePassVertexShader = "tbasepassvertexshaderfnolightmappolicyfnodensitypolicy";
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private readonly IChunkProtectionProvider _protectionProvider;
    private readonly Dictionary<string, List<ShaderCacheMaterialMap>> _mapsByBase;
    private readonly Dictionary<string, ShaderCacheMaterialMap> _mapsByVariant;
    private readonly Dictionary<string, List<ShaderCacheMaterialMap>> _mapsByName;
    private readonly Dictionary<int, CacheState> _caches = new();
    private readonly object _gate = new();
    private readonly Lazy<GlobalShaderCache?> _globals;

    private ShaderCacheIndex(ShaderCacheIndexDocument document, IChunkProtectionProvider protectionProvider)
    {
        Document = document;
        _protectionProvider = protectionProvider;
        _globals = new(() => GlobalShaderCache.Read(Path.GetDirectoryName(document.Caches.FirstOrDefault()?.PackagePath)));
        // Several caches can hold the same permutation; the first one with a pixel shader wins.
        var usable = document.Maps.OrderBy(map => map.BasePassPixelShaderId is null ? 1 : 0).ToList();
        _mapsByBase = usable.GroupBy(map => map.MaterialId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.ToList(), StringComparer.OrdinalIgnoreCase);
        _mapsByVariant = new Dictionary<string, ShaderCacheMaterialMap>(StringComparer.OrdinalIgnoreCase);
        foreach (var map in usable) _mapsByVariant.TryAdd(map.VariantKey, map);
        _mapsByName = document.Maps.GroupBy(map => map.FriendlyName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.ToList(), StringComparer.OrdinalIgnoreCase);
    }

    public ShaderCacheIndexDocument Document { get; }

    public ReadOnlyMemory<byte> Fxaa3 => _globals.Value?.Fxaa3 ?? default;
    public ReadOnlyMemory<byte> AngleOcclusion => _globals.Value?.AngleOcclusion ?? default;
    public ReadOnlyMemory<byte> DepthRange => _globals.Value?.DepthRange ?? default;
    public ReadOnlyMemory<byte> CloseupDepth => _globals.Value?.CloseupDepth ?? default;
    public ReadOnlyMemory<byte> CloseupDown => _globals.Value?.CloseupDown ?? default;
    public ReadOnlyMemory<byte> CloseupUp => _globals.Value?.CloseupUp ?? default;

    public IReadOnlyList<ShaderCacheMaterialMap> FindMapsByName(string friendlyName) =>
        _mapsByName.TryGetValue(friendlyName, out var maps) ? maps : [];

    /// <summary>
    /// Finds the permutation a material export uses. A material instance with its own static permutation
    /// stores an <see cref="StaticParameterSet"/>: the map compiled for the same values is an exact match,
    /// otherwise the map of the same base material with the fewest differing switches. Without a set, a
    /// known base material GUID in the bytes selects that material's default (switch-free) permutation.
    /// </summary>
    public ShaderVariantMatch? FindVariant(ReadOnlySpan<byte> bytes)
    {
        ShaderVariantMatch? baseOnly = null;
        for (var index = 0; index + 16 <= bytes.Length; index++)
        {
            var window = bytes.Slice(index, 16);
            if (window.IndexOfAnyExcept((byte)0) < 0) continue;
            if (!_mapsByBase.TryGetValue(Convert.ToHexString(window), out var maps)) continue;
            if (StaticParameterSet.TryRead(bytes, index, out var set, out _) && set.Switches.Count + set.ComponentMasks.Count > 0)
                return Match(set, maps);
            baseOnly ??= Default(maps);
        }
        return baseOnly;
    }

    private ShaderVariantMatch Match(StaticParameterSet set, List<ShaderCacheMaterialMap> maps)
    {
        if (_mapsByVariant.TryGetValue(set.Key, out var exact)) return new ShaderVariantMatch(exact, true, 0, true);
        var on = set.OnSwitches.ToHashSet(StringComparer.Ordinal);
        var nearest = maps.Where(map => map.BasePassPixelShaderId is not null)
            .Select(map => (Map: map, Differences: map.OnSwitches.Count(item => !on.Contains(item)) +
                                                   on.Count(item => !map.OnSwitches.Contains(item, StringComparer.Ordinal))))
            .OrderBy(item => item.Differences)
            .ThenBy(item => Math.Abs(item.Map.SwitchCount - set.Switches.Count))
            .FirstOrDefault();
        return nearest.Map is null ? Default(maps) : new ShaderVariantMatch(nearest.Map, false, nearest.Differences, true);
    }

    private static ShaderVariantMatch Default(List<ShaderCacheMaterialMap> maps)
    {
        var plain = maps.FirstOrDefault(map => map.SwitchCount == 0 && map.BasePassPixelShaderId is not null);
        return plain is not null
            ? new ShaderVariantMatch(plain, true, 0, false)
            : new ShaderVariantMatch(maps.FirstOrDefault(map => map.BasePassPixelShaderId is not null) ?? maps[0], false, -1, false);
    }

    /// <summary>Loads a saved index when the cache packages are unchanged, otherwise rebuilds and saves it.</summary>
    public static ShaderCacheIndex LoadOrBuild(
        string releasePcDirectory,
        string indexPath,
        UpkPackageReader? reader,
        IChunkProtectionProvider protectionProvider,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (File.Exists(indexPath))
        {
            try
            {
                // Reuse the saved index while every cache package it came from is unchanged.
                var saved = JsonSerializer.Deserialize<ShaderCacheIndexDocument>(File.ReadAllBytes(indexPath), JsonOptions);
                var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(releasePcDirectory));
                if (saved is { SchemaVersion: CurrentSchemaVersion, Caches.Count: > 0, Groups: not null, BlobOffsets: not null } &&
                    saved.Caches.All(c => string.Equals(Path.GetDirectoryName(c.PackagePath), root, StringComparison.OrdinalIgnoreCase)
                        && Unchanged(c)) && Enumerable.Range(0, saved.Caches.Count).All(i =>
                        saved.Groups.GetValueOrDefault(i) is not null && saved.BlobOffsets.GetValueOrDefault(i) is not null))
                    return new ShaderCacheIndex(saved, protectionProvider);
            }
            catch (JsonException) { }
        }
        var caches = DiscoverCaches(releasePcDirectory, reader, protectionProvider);

        var maps = new List<ShaderCacheMaterialMap>();
        var records = new Dictionary<string, ShaderCacheRecord>(StringComparer.OrdinalIgnoreCase);
        var blobOffsets = new Dictionary<int, long[]>();
        var groups = new Dictionary<int, ShaderGroup[]>();
        for (var cacheIndex = 0; cacheIndex < caches.Count; cacheIndex++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report($"Indexing game shaders ({cacheIndex + 1}/{caches.Count})");
            var offsets = new List<long>();
            var tables = new List<ShaderGroup>();
            maps.AddRange(ScanMaterialMaps(caches[cacheIndex], cacheIndex, reader, protectionProvider, records, offsets, tables,
                cancellationToken));
            groups[cacheIndex] = tables.ToArray();
            blobOffsets[cacheIndex] = offsets.ToArray();
        }
        // Caches repeat permutations; keep one map for each, preferring one with a base-pass pixel shader.
        maps = maps.GroupBy(map => map.VariantKey, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.FirstOrDefault(map => map.BasePassPixelShaderId is not null) ?? group.First())
            .ToList();
        var used = maps.Select(map => map.BasePassPixelShaderId).OfType<string>()
            .Concat(maps.SelectMany(map => map.VertexFactoryPixelShaders?.Values ?? []))
            .Concat(maps.SelectMany(map => map.DirectionalPixels?.Values ?? []))
            .Concat(maps.SelectMany(map => map.DistortionPixels?.Values ?? []))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        records = records.Where(pair => used.Contains(pair.Key))
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
        var document = new ShaderCacheIndexDocument(CurrentSchemaVersion, caches, maps, records, blobOffsets, groups);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(indexPath))!);
        var temporary = indexPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(document, JsonOptions));
        File.Move(temporary, indexPath, overwrite: true);
        return new ShaderCacheIndex(document, protectionProvider);
    }

    private static bool Unchanged(ShaderCacheExport cache)
    {
        var file = new FileInfo(cache.PackagePath);
        return file.Exists && file.Length == cache.PackageLength && file.LastWriteTimeUtc.Ticks == cache.PackageTicks;
    }

    private static List<ShaderCacheExport> DiscoverCaches(
        string releasePcDirectory,
        UpkPackageReader? reader,
        IChunkProtectionProvider protectionProvider)
    {
        var result = new List<ShaderCacheExport>();
        if (!Directory.Exists(releasePcDirectory)) return result;
        var catalogReader = new AssetCatalogReader(reader, protectionProvider);
        foreach (var path in Directory.EnumerateFiles(releasePcDirectory, "*.upk", SearchOption.TopDirectoryOnly)
                     .OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
        {
            AssetCatalog catalog;
            try { catalog = catalogReader.Read(path); }
            catch (Exception exception) when (exception is PackageFormatException or InvalidDataException or IOException
                                                  or NotSupportedException or ArgumentException)
            {
                continue;
            }
            var file = new FileInfo(path);
            foreach (var asset in catalog.Assets.Where(asset => asset.ClassName.Equals("shadercache", StringComparison.OrdinalIgnoreCase)))
                result.Add(new ShaderCacheExport(file.FullName, file.Length, file.LastWriteTimeUtc.Ticks, asset.SerialOffset, asset.SerialSize));
        }
        return result;
    }

    /// <summary>
    /// Finds material shader maps: a length-prefixed friendly name, then the static parameter set the map
    /// was compiled for, then valid uniform expression lists.
    /// </summary>
    private static IEnumerable<ShaderCacheMaterialMap> ScanMaterialMaps(
        ShaderCacheExport cache,
        int cacheIndex,
        UpkPackageReader? reader,
        IChunkProtectionProvider protectionProvider,
        Dictionary<string, ShaderCacheRecord> records,
        List<long> blobOffsets,
        List<ShaderGroup> groups,
        CancellationToken cancellationToken)
    {
        var summary = (reader ?? new UpkPackageReader()).Read(cache.PackagePath);
        using var stream = new LogicalPackageStream(summary, protectionProvider);
        var names = new AssetCatalogReader(reader, protectionProvider).Read(summary).Names;
        var nameIndex = names.Select((name, index) => (name.Value, index))
            .GroupBy(pair => pair.Value, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.First().index);
        if (!nameIndex.TryGetValue(BasePassPixelShader, out var basePassName)) basePassName = -1;
        if (!nameIndex.TryGetValue(BasePassVertexShader, out var vertexName)) vertexName = -1;
        var directional = nameIndex.GetValueOrDefault("tlightpixelshaderfdirectionallightpolicyfnostaticshadowingpolicy", -1);
        var lightVertex = nameIndex.GetValueOrDefault("tlightvertexshaderfdirectionallightpolicyfnostaticshadowingpolicy", -1);
        var distort = nameIndex.GetValueOrDefault("tdistortionmeshpixelshader<fdistortmeshaccumulatepolicy>", -1);
        var distortVertex = nameIndex.GetValueOrDefault("tdistortionmeshvertexshader<fdistortmeshaccumulatepolicy>", -1);
        var vertexFactoryNames = names.Select((name, index) => (name.Value, index))
            .Where(pair => pair.Value.EndsWith("vertexfactory", StringComparison.OrdinalIgnoreCase))
            .ToDictionary(pair => pair.index, pair => pair.Value.ToLowerInvariant());

        ReadGroups(stream, cache, basePassName, vertexName, blobOffsets, groups, cancellationToken, distort, distortVertex, directional, lightVertex);

        const int overlap = 1 << 20;
        var buffer = new byte[(8 << 20) + overlap];
        var previousEnd = stream.Position;
        foreach (var (bufferStart, begin, limit, length) in MapWindows(stream, cache.Offset + cache.Size, buffer, overlap, cancellationToken))
        {
            for (var i = begin; i < limit; i++)
            {
                // A serialized base-pass pixel shader: its type name, GUID and a 20-byte hash (not the type again,
                // which is how material maps list their shaders).
                var type = BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(i));
                if (type >= 0 && (type == basePassName || type == directional || type == distort) && i + 52 <= length &&
                    BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(i + 4)) == 0 &&
                    !(BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(i + 24)) == type &&
                      BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(i + 28)) == 0))
                {
                    records.TryAdd(Convert.ToHexString(buffer, i + 8, 16), new ShaderCacheRecord(cacheIndex, bufferStart + i));
                }

                // A friendly name: u32 length (incl. NUL), ASCII identifier, NUL, then the static parameter set.
                var nameLength = buffer[i];
                if (nameLength is < 4 or > 96 || buffer[i + 1] != 0 || buffer[i + 2] != 0 || buffer[i + 3] != 0) continue;
                if (i + 4 + nameLength + 48 > length) continue;
                if (buffer[i + 4 + nameLength - 1] != 0 || !IsIdentifier(buffer.AsSpan(i + 4, nameLength - 1))) continue;
                var guidAt = i + 4 + nameLength;
                if (!StaticParameterSet.TryRead(buffer.AsSpan(0, length), guidAt, out var parameters, out var listAt) ||
                    listAt + 12 > length) continue;
                // The first list (or, when it is empty, the next one) must start with a uniform expression class.
                var vectors = BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(listAt));
                if (vectors is < 0 or > 256) continue;
                var probe = vectors > 0 ? listAt + 4 : listAt + 8;
                if (vectors == 0 && BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(listAt + 4)) is <= 0 or > 256) continue;
                var firstClass = BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(probe));
                if (firstClass < 0 || firstClass >= names.Count ||
                    !names[firstClass].Value.StartsWith("fmaterialuniformexpression", StringComparison.Ordinal)) continue;

                var friendly = Encoding.ASCII.GetString(buffer, i + 4, nameLength - 1);
                var absolute = bufferStart + i;
                var from = Math.Max(0, (int)(previousEnd - bufferStart));
                var perFactory = basePassName < 0 || i < from + 16
                    ? null : ReadFactoryShaders(buffer.AsSpan(from, i - 16 - from), basePassName, vertexFactoryNames);
                var vertices = vertexName < 0 || perFactory is not { Count: > 0 }
                    ? null : ReadFactoryShaders(buffer.AsSpan(from, i - 16 - from), vertexName, vertexFactoryNames);
                var lights = directional < 0 || perFactory is not { Count: > 0 } ? null :
                    ReadFactoryShaders(buffer.AsSpan(from, i - 16 - from), directional, vertexFactoryNames);
                var lightInputs = lightVertex < 0 || lights is not { Count: > 0 } ? null :
                    ReadFactoryShaders(buffer.AsSpan(from, i - 16 - from), lightVertex, vertexFactoryNames);
                var offsets = distort < 0 || i < from + 16 ? null :
                    ReadFactoryShaders(buffer.AsSpan(from, i - 16 - from), distort, vertexFactoryNames);
                var geometry = distortVertex < 0 || offsets is not { Count: > 0 } ? null :
                    ReadFactoryShaders(buffer.AsSpan(from, i - 16 - from), distortVertex, vertexFactoryNames);
                var basePass = perFactory?.GetValueOrDefault("flocalvertexfactory") ??
                    (basePassName < 0 ? null : FindLastShaderPair(buffer, from, i, basePassName));
                yield return new ShaderCacheMaterialMap(parameters.BaseMaterialId, friendly, cacheIndex, bufferStart + listAt,
                    basePass, parameters.Key, parameters.OnSwitches, parameters.Switches.Count)
                {
                    VertexFactoryPixelShaders = perFactory is { Count: > 0 } ? perFactory : null,
                    VertexFactoryVertexShaders = vertices is { Count: > 0 } ? vertices : null,
                    DirectionalPixels = lights is { Count: > 0 } ? lights : null,
                    DirectionalVertices = lightInputs is { Count: > 0 } ? lightInputs : null,
                    DistortionPixels = offsets is { Count: > 0 } ? offsets : null,
                    DistortionVertices = geometry is { Count: > 0 } ? geometry : null,
                };
                previousEnd = absolute + 4 + nameLength;
                i = listAt;
            }
        }
    }

    // A name identifies a map, but the factory table precedes the name and the static
    // parameters follow it. Keep context on both sides of every scan boundary. Each
    // possible name offset is examined only once, including the last few bytes of a window.
    internal static IEnumerable<(long Offset, int Begin, int Limit, int Length)> MapWindows(
        Stream stream, long end, byte[] buffer, int overlap, CancellationToken cancellationToken)
    {
        int carried = 0;
        while (stream.Position < end)
        {
            cancellationToken.ThrowIfCancellationRequested();
            long offset = stream.Position - carried;
            int wanted = (int)Math.Min(buffer.Length - overlap, end - stream.Position);
            int read = stream.ReadAtLeast(buffer.AsSpan(carried, wanted), wanted, throwOnEndOfStream: false);
            if (read == 0) yield break;
            int length = carried + read;
            bool last = stream.Position >= end || read < wanted;
            yield return (offset, carried / 2, last ? length - 5 : length - overlap / 2, length);
            if (last) yield break;
            Buffer.BlockCopy(buffer, length - overlap, buffer, 0, overlap);
            carried = overlap;
        }
    }

    // Each counted shader list ends with its factory name, then the next list starts. The final
    // factory must end exactly at the material GUID, even if an earlier map was skipped.
    internal static Dictionary<string, string>? ReadFactoryShaders(ReadOnlySpan<byte> data, int typeName,
        IReadOnlyDictionary<int, string> vertexFactories)
    {
        for (var start = data.Length - 32; start >= 0; start--)
        {
            if (BinaryPrimitives.ReadInt32LittleEndian(data[start..]) != 868 ||
                BinaryPrimitives.ReadInt32LittleEndian(data[(start + 4)..]) != 16) continue;
            var count = BinaryPrimitives.ReadInt32LittleEndian(data[(start + 16)..]);
            if (count <= 0 || count > vertexFactories.Count) continue;
            var remaining = data[(start + 20)..];
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            for (var group = 0; group < count; group++)
            {
                if (remaining.Length < 12) break;
                var entries = BinaryPrimitives.ReadInt32LittleEndian(remaining);
                if (entries < 0 || entries > (remaining.Length - 12) / 32) break;
                var factoryAt = 4 + entries * 32;
                if (!vertexFactories.TryGetValue(BinaryPrimitives.ReadInt32LittleEndian(remaining[factoryAt..]), out var factory) ||
                    BinaryPrimitives.ReadInt32LittleEndian(remaining[(factoryAt + 4)..]) != 0) break;
                for (var at = 4; at < factoryAt; at += 32)
                {
                    if (BinaryPrimitives.ReadInt32LittleEndian(remaining[at..]) != typeName ||
                        BinaryPrimitives.ReadInt32LittleEndian(remaining[(at + 4)..]) != 0 ||
                        !remaining.Slice(at, 8).SequenceEqual(remaining.Slice(at + 24, 8))) continue;
                    result.TryAdd(factory, Convert.ToHexString(remaining.Slice(at + 8, 16)));
                    break;
                }
                remaining = remaining[(factoryAt + 8)..];
                if (group == count - 1 && remaining.IsEmpty) return result;
            }
        }
        return null;
    }

    /// <summary>The GUID of the last "type, GUID, type" pair for <paramref name="typeName"/> in a range.</summary>
    private static string? FindLastShaderPair(byte[] buffer, int from, int to, int typeName)
    {
        for (var i = to - 24 - 8; i >= from; i--)
        {
            if (BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(i)) != typeName ||
                BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(i + 4)) != 0 ||
                BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(i + 24)) != typeName ||
                BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(i + 28)) != 0) continue;
            return Convert.ToHexString(buffer, i + 8, 16);
        }
        return null;
    }

    private static bool IsIdentifier(ReadOnlySpan<byte> text)
    {
        if (text.Length < 3 || !char.IsAsciiLetter((char)text[0])) return false;
        foreach (var c in text)
            if (!(char.IsAsciiLetterOrDigit((char)c) || c is (byte)'_' or (byte)'-' or (byte)'.' or (byte)' ')) return false;
        return true;
    }

    /// <summary>Reads the uniform expression lists of a material shader map.</summary>
    public ShaderMaterialExpressions ReadExpressions(ShaderCacheMaterialMap map)
    {
        var cache = Open(map.CacheIndex);
        lock (_gate)
        {
            cache.Stream.Position = map.ExpressionsOffset;
            var reader = new UniformExpressionReader(cache.Stream, cache.Names);
            var vectors = reader.ReadList();
            var scalars = reader.ReadList();
            var textures = reader.ReadList();
            return new ShaderMaterialExpressions(vectors, scalars, textures);
        }
    }

    /// <summary>
    /// Reads the uniform bindings serialized with a base-pass pixel shader: two arrays of
    /// (u32 index, u16 byte offset, u16 size, u16 buffer) for scalars then vectors, followed by an
    /// array of (u32 index, u16 texture slot, u16 count, u16 sampler) for the 2D textures.
    /// </summary>
    public ShaderParameterBindings? ReadBindings(string shaderId)
    {
        if (!Document.PixelShaderRecords.TryGetValue(shaderId, out var record)) return null;
        var cache = Open(record.CacheIndex);
        byte[] bytes;
        lock (_gate)
        {
            cache.Stream.Position = record.Offset;
            bytes = new byte[(int)Math.Min(4096, cache.Stream.Length - record.Offset)];
            cache.Stream.ReadExactly(bytes);
        }
        var arrays = new List<List<int>>();
        var end = 0;
        for (var i = 0; i + 4 < bytes.Length && arrays.Count < 2;)
        {
            var count = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(i));
            if (count is >= 1 and <= 64 && i + 4 + count * 10 <= bytes.Length && TryReadRegisters(bytes, i + 4, count, out var registers))
            {
                arrays.Add(registers);
                i += 4 + count * 10;
                end = i;
                continue;
            }
            if (arrays.Count == 1)
            {
                // A shader without scalar parameters: the one array is the vectors when textures follow it.
                if (IsTextureArray(bytes, i)) arrays.Insert(0, []);
                break;
            }
            i++;
        }
        if (arrays.Count != 2) return null;
        return new ShaderParameterBindings(arrays[0], arrays[1], ReadTextureSlots(bytes, end));
    }

    private static bool IsTextureArray(byte[] bytes, int at)
    {
        if (at + 4 > bytes.Length) return false;
        var count = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(at));
        if (count is < 1 or > 32 || at + 4 + count * 10 > bytes.Length) return false;
        for (var k = 0; k < count; k++)
            if (BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(at + 4 + k * 10 + 6)) != 1) return false;
        return true;
    }

    /// <summary>Reads the texture array that follows the vector array.</summary>
    private static IReadOnlyList<int> ReadTextureSlots(byte[] bytes, int at)
    {
        if (at + 4 > bytes.Length) return [];
        var textures = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(at));
        if (textures is < 0 or > 32 || at + 4 + textures * 10 > bytes.Length) return [];
        // Rows are (u32 expression index, u16 slot, u16 count = 1, u16 sampler); unused textures are dropped.
        var slots = new List<int>(textures);
        for (var k = 0; k < textures; k++)
        {
            var row = bytes.AsSpan(at + 4 + k * 10, 10);
            var index = BinaryPrimitives.ReadInt32LittleEndian(row);
            if (index < slots.Count || index > 255 || BinaryPrimitives.ReadUInt16LittleEndian(row[6..]) != 1) return [];
            while (slots.Count < index) slots.Add(-1);
            slots.Add(BinaryPrimitives.ReadUInt16LittleEndian(row[4..]));
        }
        return slots;
    }

    /// <summary>
    /// Reads (u32 expression index, u16 byte offset, u16 size, u16 buffer) rows. The compiler drops unused
    /// parameters, so indices only increase; the result holds -1 for the dropped ones.
    /// </summary>
    private static bool TryReadRegisters(byte[] bytes, int at, int count, out List<int> registers)
    {
        registers = new List<int>(count);
        for (var k = 0; k < count; k++)
        {
            var row = bytes.AsSpan(at + k * 10, 10);
            var index = BinaryPrimitives.ReadInt32LittleEndian(row);
            var offset = BinaryPrimitives.ReadUInt16LittleEndian(row[4..]);
            var size = BinaryPrimitives.ReadUInt16LittleEndian(row[6..]);
            if (index < registers.Count || index > 255 || size != 16 || offset % 16 != 0) return false;
            while (registers.Count < index) registers.Add(-1);
            registers.Add(offset / 16);
        }
        return true;
    }

    /// <summary>Returns the DXBC bytes of a compiled shader, trying its material map's cache export first.</summary>
    public byte[]? ReadShader(string shaderId, int preferredCache = -1)
    {
        IEnumerable<int> SearchOrder()
        {
            var count = Document.Caches.Count;
            if ((uint)preferredCache < count) yield return preferredCache;
            var recorded = Document.PixelShaderRecords.GetValueOrDefault(shaderId)?.CacheIndex ?? -1;
            if (recorded != preferredCache && (uint)recorded < count) yield return recorded;
            for (int i = 0; i < count; i++)
                if (i != preferredCache && i != recorded) yield return i;
        }
        foreach (var index in SearchOrder())
        {
            var cache = Open(index);
            lock (_gate)
            {
                if (!cache.Entries.TryGetValue(shaderId, out var entry)) continue;
                var blob = cache.ReadBlob(entry.Blob);
                if (entry.Offset < 0 || entry.Offset > blob.Length - entry.Size) return null;
                return blob.AsSpan(entry.Offset, entry.Size).ToArray();
            }
        }
        return null;
    }

    private CacheState Open(int index)
    {
        lock (_gate)
        {
            if (_caches.TryGetValue(index, out var state)) return state;
            state = new CacheState(Document.Caches[index], _protectionProvider, Document.BlobOffsets[index], Document.Groups[index]);
            _caches[index] = state;
            return state;
        }
    }

    internal static void ReadGroups(Stream stream, ShaderCacheExport cache, int pixelName, int vertexName,
        List<long> offsets, List<ShaderGroup> groups, CancellationToken cancellationToken, int distort = -1, int distortVertex = -1,
        int directional = -1, int lightVertex = -1)
    {
        var end = checked(cache.Offset + cache.Size);
        stream.Position = cache.Offset + IndexOffset;
        var count = ReadUInt32(stream);
        if (count > 65536 || end > stream.Length) throw new InvalidDataException("Invalid shader group count or size.");
        for (var i = 0; i < count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (stream.Position > end - 16) throw new InvalidDataException("Incomplete shader group.");
            var type = ReadUInt32(stream);
            var number = ReadUInt32(stream);
            var entries = ReadUInt32(stream);
            var table = stream.Position;
            if (entries > (end - table - 4) / EntrySize) throw new InvalidDataException("Invalid shader table size.");
            stream.Position += entries * (long)EntrySize;
            var blobs = ReadUInt32(stream);
            if (blobs > 65536) throw new InvalidDataException("Invalid shader blob count.");
            var keep = number == 0 && (type == pixelName || type == vertexName ||
                type == directional || type == lightVertex || type == distort || type == distortVertex);
            if (keep) groups.Add(new ShaderGroup(table, (int)entries, offsets.Count, (int)blobs));
            for (var b = 0; b < blobs; b++)
            {
                if (stream.Position > end - 8) throw new InvalidDataException("Truncated shader blob header.");
                if (keep) offsets.Add(stream.Position);
                ReadUInt32(stream);
                var packed = ReadUInt32(stream);
                if (packed > end - stream.Position) throw new InvalidDataException("Truncated shader blob.");
                stream.Position += packed;
            }
        }
    }

    private static uint ReadUInt32(Stream stream)
    {
        Span<byte> bytes = stackalloc byte[4];
        stream.ReadExactly(bytes);
        return BinaryPrimitives.ReadUInt32LittleEndian(bytes);
    }

    private sealed class CacheState
    {
        private readonly List<long> _blobs = [];
        private readonly Dictionary<int, byte[]> _decoded = new();

        public CacheState(ShaderCacheExport cache, IChunkProtectionProvider protectionProvider, long[] blobOffsets, ShaderGroup[] groups)
        {
            var summary = new UpkPackageReader().Read(cache.PackagePath);
            Stream = new LogicalPackageStream(summary, protectionProvider);
            Names = new AssetCatalogReader(null, protectionProvider).Read(summary).Names.Select(name => name.Value).ToArray();
            _blobs.AddRange(blobOffsets);
            foreach (var group in groups)
            {
                Stream.Position = group.Table;
                var table = new byte[checked(group.Entries * EntrySize)];
                Stream.ReadExactly(table);
                for (var i = 0; i < group.Entries; i++)
                {
                    var row = table.AsSpan(i * EntrySize, EntrySize);
                    var blob = BinaryPrimitives.ReadUInt16LittleEndian(row[16..]);
                    if (blob >= group.Blobs) continue;
                    Entries[Convert.ToHexString(row[..16])] = (
                        group.FirstBlob + blob, BinaryPrimitives.ReadInt32LittleEndian(row[18..]),
                        BinaryPrimitives.ReadUInt16LittleEndian(row[22..]));
                }
            }
        }

        public LogicalPackageStream Stream { get; }
        public IReadOnlyList<string> Names { get; }
        public Dictionary<string, (int Blob, int Offset, int Size)> Entries { get; } = new(StringComparer.OrdinalIgnoreCase);

        public byte[] ReadBlob(int index)
        {
            if (_decoded.TryGetValue(index, out var data)) return data;
            Stream.Position = _blobs[index];
            var raw = (int)ReadUInt32(Stream);
            var packed = (int)ReadUInt32(Stream);
            if (raw is < 0 or > 64 << 20 || packed is < 0 or > 64 << 20) throw new InvalidDataException("Invalid shader blob size.");
            var source = new byte[packed];
            Stream.ReadExactly(source);
            data = Arkive.Core.Compression.Lz4BlockDecoder.Decode(source, raw);
            if (_decoded.Count > 64) _decoded.Clear();
            _decoded[index] = data;
            return data;
        }
    }
}
