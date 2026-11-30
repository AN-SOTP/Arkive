using Arkive.Core.Archives;
using Arkive.Core.Packages;
using Arkive.Core.Particles;

namespace Arkive.Core.Extraction;

/// <summary>An object of a package as an effect dump reads it: its bytes and the tagged properties found in them.</summary>
/// <param name="Leading">True when other data follows the properties (a material's compiled shaders), which is not read.</param>
internal sealed record EffectObject(ExportPackage Package, int Index, byte[] Bytes, IReadOnlyList<ParticleProperty> Properties, bool Leading)
{
    public string Name => Package.NameOf(Index);

    public string Class => Package.ClassOf(Index);

    public ParticleProperty? Find(string name) =>
        Properties.FirstOrDefault(property => property.Name.Equals(name, StringComparison.OrdinalIgnoreCase) && property.ArrayIndex == 0);
}

/// <summary>What a reference names, as the package that holds the reference writes it.</summary>
/// <param name="Outer">The objects the object is inside, outermost first and without the package ("par_test" for a module).</param>
/// <param name="Target">Where the object was found, when it was looked for and found.</param>
internal sealed record EffectReference(string Package, string Object, string Class, string Outer, (ExportPackage Package, int Index)? Target)
{
    public string Key => (Package + "." + (Outer.Length > 0 ? Outer + "." : string.Empty) + Object).ToLowerInvariant();

    public string ShortKey => (Package + "." + Object).ToLowerInvariant();
}

/// <summary>
/// The packages one effect export has open. A system's modules, materials and textures are spread over many
/// packages, so each is opened once and only a few are kept reading at a time.
/// </summary>
internal sealed class EffectPackages(ExportGame game) : IDisposable
{
    private const int MaximumReading = 24;
    private readonly Dictionary<string, ExportPackage?> _packages = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Dictionary<string, List<int>>> _byName = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<string> _reading = new();
    private const long MaximumObjectBytes = 48L * 1024 * 1024;
    private readonly Dictionary<(string, int), EffectObject?> _objects = [];
    private long _objectBytes;

    public ExportGame Game => game;

    /// <summary>A package by its name, or null when the game has none (or it cannot be read).</summary>
    public ExportPackage? Open(string alias)
    {
        if (_packages.TryGetValue(alias, out var known)) return known;
        ExportPackage? package = null;
        try
        {
            package = game.OpenPackage(alias);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or PackageFormatException or PackageAccessException or
                                              UnauthorizedAccessException)
        {
            // A package that cannot be opened is treated like one the game does not have: what points into it stays a name.
        }
        return _packages[alias] = package;
    }

    /// <summary>Takes a package the caller opened, so objects found in it are read through the same stream.</summary>
    public ExportPackage Adopt(ExportPackage package)
    {
        if (_packages.TryGetValue(package.Alias, out var known) && known is not null) return known;
        _packages[package.Alias] = package;
        return package;
    }

    /// <summary>
    /// An object's bytes and properties, or null when they do not read as a property list. Particle objects are a
    /// property list and nothing else; materials have compiled data after theirs.
    /// </summary>
    public EffectObject? Load(ExportPackage package, int index)
    {
        // A shared material or module is asked for by many systems in a row; the last few megabytes read are kept.
        if (_objects.TryGetValue((package.Alias, index), out var known)) return known;
        var loaded = Read(package, index);
        if (_objectBytes > MaximumObjectBytes)
        {
            _objects.Clear();
            _objectBytes = 0;
        }
        _objects[(package.Alias, index)] = loaded;
        _objectBytes += (loaded?.Bytes.Length ?? 0) + 64;
        return loaded;
    }

    private EffectObject? Read(ExportPackage package, int index)
    {
        byte[] bytes;
        try
        {
            Touch(package);
            bytes = package.Read(index);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or PackageFormatException or PackageAccessException or
                                              ArgumentException or NotSupportedException)
        {
            return null;
        }
        var names = package.Catalog.Names;
        if (ParticlePropertyStream.Read(bytes, names) is { } exact) return new EffectObject(package, index, bytes, exact, false);
        // An object that keeps every default is just the end marker after its number.
        for (var start = 0; start <= Math.Min(8, bytes.Length - 8); start += 4)
            if (bytes.Length - start == 8 && IsNone(package, bytes, start)) return new EffectObject(package, index, bytes, [], false);
        for (var start = 0; start <= Math.Min(64, bytes.Length - 8); start += 4)
            if (ParticlePropertyStream.ReadLeading(bytes, names, start, out _) is { } leading)
                return new EffectObject(package, index, bytes, leading, true);
        return null;
    }

    public static bool IsNone(ExportPackage package, ReadOnlySpan<byte> bytes, int offset)
    {
        if (offset < 0 || offset + 8 > bytes.Length) return false;
        var index = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(bytes[offset..]);
        var number = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(bytes[(offset + 4)..]);
        var names = package.Catalog.Names;
        return number == 0 && index >= 0 && index < names.Count && names[index].Value.Equals("None", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The objects an object of a package is inside, outermost first, joined by dots.</summary>
    public static string OuterPath(ExportPackage package, int index)
    {
        var parts = new List<string>();
        for (var outer = package.OuterOf(index); outer > 0 && outer <= package.Catalog.Exports.Count && parts.Count < 32; outer = package.OuterOf(outer))
            parts.Add(package.NameOf(outer));
        parts.Reverse();
        return string.Join('.', parts);
    }

    /// <summary>True when an object is inside a particle system (a module, a distribution, an emitter...).</summary>
    public static bool InsideSystem(ExportPackage package, int index)
    {
        var guard = 0;
        for (var outer = package.OuterOf(index); outer > 0 && outer <= package.Catalog.Exports.Count && guard < 32; outer = package.OuterOf(outer), guard++)
            if (package.ClassOf(outer) == "particlesystem") return true;
        return false;
    }

    /// <summary>
    /// What a reference inside an object names, and where that object is. A reference into another package is
    /// followed there by the whole path the reference gives (two systems of one package both have a module called
    /// particlemodulerequired_1), and by name and class alone only when the package has just one such object.
    /// Null for "nothing" and for numbers outside the package's tables.
    /// </summary>
    public EffectReference? Describe(ExportPackage from, int reference, bool follow = true)
    {
        var catalog = from.Catalog;
        if (reference > 0 && reference <= catalog.Exports.Count)
            return new EffectReference(from.Alias, from.NameOf(reference), from.ClassOf(reference), OuterPath(from, reference), (from, reference));
        if (reference >= 0 || -reference > catalog.Imports.Count) return null;
        var import = catalog.Imports[-reference - 1];
        var chain = new List<string>();
        var top = import;
        for (var outer = import.OuterIndex; outer < 0 && -outer <= catalog.Imports.Count && chain.Count < 32; outer = top.OuterIndex)
        {
            top = catalog.Imports[-outer - 1];
            chain.Add(top.ObjectName.Resolve(catalog.Names));
        }
        var name = import.ObjectName.Resolve(catalog.Names);
        var type = import.ClassName.Resolve(catalog.Names).ToLowerInvariant();
        // An import with nothing around it is a package itself.
        if (chain.Count == 0) return new EffectReference(name.ToLowerInvariant(), name, type, string.Empty, null);
        var package = chain[^1].ToLowerInvariant();
        chain.RemoveAt(chain.Count - 1);
        chain.Reverse();
        var path = string.Join('.', chain);
        return new EffectReference(package, name, type, path, follow ? Find(package, name, type, path) : null);
    }

    /// <summary>An object of a package by its name, class and the objects it is inside.</summary>
    public (ExportPackage Package, int Index)? Find(string alias, string name, string type, string outerPath)
    {
        if (Open(alias) is not { } package) return null;
        if (!_byName.TryGetValue(alias, out var index))
        {
            index = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
            for (var export = 1; export <= package.Catalog.Exports.Count; export++)
            {
                var key = package.NameOf(export);
                if (!index.TryGetValue(key, out var list)) index[key] = list = [];
                list.Add(export);
            }
            _byName[alias] = index;
        }
        if (!index.TryGetValue(name, out var named)) return null;
        var candidates = named.Where(export => type.Length == 0 || package.ClassOf(export).Equals(type, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (candidates.Length == 0) return null;
        foreach (var candidate in candidates)
            if (OuterPath(package, candidate).Equals(outerPath, StringComparison.OrdinalIgnoreCase)) return (package, candidate);
        return candidates.Length == 1 ? (package, candidates[0]) : null;
    }

    public void Dispose()
    {
        foreach (var package in _packages.Values) package?.Dispose();
        _packages.Clear();
        _reading.Clear();
    }

    // Closing a package only lets go of its file; it opens again by itself when it is read later.
    private void Touch(ExportPackage package)
    {
        if (_reading.First?.Value == package.Alias) return;
        _reading.Remove(package.Alias);
        _reading.AddFirst(package.Alias);
        while (_reading.Count > MaximumReading)
        {
            var last = _reading.Last!.Value;
            _reading.RemoveLast();
            if (_packages.TryGetValue(last, out var old)) old?.Dispose();
        }
    }
}
