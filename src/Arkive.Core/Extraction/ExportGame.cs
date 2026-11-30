using System.Collections.Concurrent;
using Arkive.Core.Archives;
using Arkive.Core.Assets;
using Arkive.Core.Discovery;
using Arkive.Core.External;

namespace Arkive.Core.Extraction;

/// <summary>An object another object points at: the package it lives in, its name and its class (all as the game writes them).</summary>
public sealed record ExportReference(string Package, string Object, string Class, int ExportIndex)
{
    /// <summary>package.object in lower case, the key Arkive's lists use.</summary>
    public string Key => (Package + "." + Object).ToLowerInvariant();

    /// <summary>True when the object is in the package that points at it.</summary>
    public bool IsLocal => ExportIndex > 0;
}

/// <summary>
/// The game's files as an export sees them: the Packages folder, each package's file by its name, and the readers
/// for them. It only ever reads. Package names come from the file names themselves, so no index has to be built
/// before an export can run.
/// </summary>
public sealed class ExportGame
{
    private readonly AssetCatalogCache _catalogs;
    private readonly ConcurrentDictionary<string, string> _files;

    private ExportGame(string packagesDirectory, IChunkProtectionProvider protection, ConcurrentDictionary<string, string> files, UmodelBridge? tool)
    {
        PackagesDirectory = packagesDirectory;
        Protection = protection;
        _files = files;
        Tool = tool;
        _catalogs = new AssetCatalogCache(new AssetCatalogReader(protectionProvider: protection), 256);
    }

    /// <summary>The game's Packages folder (…\EFGame\ReleasePC\Packages).</summary>
    public string PackagesDirectory { get; }

    /// <summary>The game's EFGame folder, where the data archives, sounds and videos are.</summary>
    public string EfGameDirectory => Path.GetFullPath(Path.Combine(PackagesDirectory, "..", ".."));

    public IChunkProtectionProvider Protection { get; }

    /// <summary>The external export tool, when it is installed beside Arkive; null otherwise.</summary>
    public UmodelBridge? Tool { get; }

    /// <summary>Every package's file by its name.</summary>
    public IReadOnlyDictionary<string, string> PackageFiles => _files;

    /// <summary>Opens the game's Packages folder for reading.</summary>
    /// <exception cref="DirectoryNotFoundException">The folder does not exist.</exception>
    public static ExportGame Open(string packagesDirectory, IChunkProtectionProvider? protection = null, UmodelBridge? tool = null)
    {
        var root = Path.GetFullPath(packagesDirectory);
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException($"The game's Packages folder was not found: {root}");
        var files = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in Directory.EnumerateFiles(root, "*.upk"))
            files.TryAdd(LostArkPackageName.GetDisplayName(file), file);
        if (tool is null && UmodelLocator.FindExecutable() is { } executable) tool = new UmodelBridge(executable);
        return new ExportGame(root, protection ?? ChunkProtectionProviderFactory.CreateWesternGlobal(), files, tool);
    }

    /// <summary>The file of a package by its name, or null when the game has no such package.</summary>
    public string? PackageFile(string alias) => _files.GetValueOrDefault(alias);

    /// <summary>The list of a package's names, imports and exports. Lists are remembered, so asking again is cheap.</summary>
    public AssetCatalog Catalog(string packagePath) => _catalogs.Read(packagePath);

    /// <summary>Opens a package for reading its objects, or returns null when the game has no package of that name.</summary>
    public ExportPackage? OpenPackage(string alias) =>
        PackageFile(alias) is { } path ? new ExportPackage(this, alias.ToLowerInvariant(), path, Catalog(path)) : null;

    /// <summary>Opens a package file for reading its objects.</summary>
    public ExportPackage OpenPackageFile(string packagePath) =>
        new(this, LostArkPackageName.GetDisplayName(packagePath).ToLowerInvariant(), packagePath, Catalog(packagePath));
}

/// <summary>
/// One package open for reading: its objects' bytes, and what the references inside them point at. Reads go through
/// one stream, so reading many objects of a package decodes each part of the file once in a row. Not for use from
/// several threads at once.
/// </summary>
public sealed class ExportPackage : IDisposable
{
    private readonly ExportGame _game;
    private LogicalPackageStream? _stream;

    internal ExportPackage(ExportGame game, string alias, string path, AssetCatalog catalog)
    {
        _game = game;
        Alias = alias;
        Path = path;
        Catalog = catalog;
    }

    /// <summary>The package's name in lower case.</summary>
    public string Alias { get; }

    public string Path { get; }

    public AssetCatalog Catalog { get; }

    /// <summary>The bytes of an object, by its number in the export table (1 is the first).</summary>
    public byte[] Read(int exportIndex)
    {
        var export = Catalog.Exports[exportIndex - 1];
        var bytes = new byte[export.SerialSize];
        _stream ??= new LogicalPackageStream(Catalog.Summary, _game.Protection);
        _stream.Position = export.SerialOffset;
        _stream.ReadExactly(bytes);
        return bytes;
    }

    public byte[] Read(AssetCatalogEntry entry) => Read(entry.ExportIndex);

    /// <summary>An object's name.</summary>
    public string NameOf(int exportIndex) => Catalog.Exports[exportIndex - 1].ObjectName.Resolve(Catalog.Names);

    /// <summary>An object's class, in lower case as Arkive's lists write it.</summary>
    public string ClassOf(int exportIndex) => ClassName(Catalog.Exports[exportIndex - 1].ClassIndex);

    /// <summary>The object an object is inside (0 when it is at the top of the package).</summary>
    public int OuterOf(int exportIndex) => Catalog.Exports[exportIndex - 1].OuterIndex;

    /// <summary>The numbers of every object of a class.</summary>
    public IEnumerable<int> ExportsOfClass(string className)
    {
        for (var index = 1; index <= Catalog.Exports.Count; index++)
            if (ClassOf(index).Equals(className, StringComparison.OrdinalIgnoreCase)) yield return index;
    }

    /// <summary>
    /// What a reference inside an object points at: an object of this package (a positive number) or one of another
    /// package (a negative number). Null for "nothing" and for numbers outside the tables.
    /// </summary>
    public ExportReference? Reference(int reference)
    {
        if (reference > 0 && reference <= Catalog.Exports.Count)
            return new ExportReference(Alias, NameOf(reference), ClassOf(reference), reference);
        if (reference >= 0 || -reference > Catalog.Imports.Count) return null;
        var import = Catalog.Imports[-reference - 1];
        var outer = import;
        for (var guard = 0; outer.OuterIndex < 0 && -outer.OuterIndex <= Catalog.Imports.Count && guard < 16; guard++)
            outer = Catalog.Imports[-outer.OuterIndex - 1];
        if (ReferenceEquals(outer, import)) return null;
        return new ExportReference(outer.ObjectName.Resolve(Catalog.Names).ToLowerInvariant(), import.ObjectName.Resolve(Catalog.Names),
            import.ClassName.Resolve(Catalog.Names).ToLowerInvariant(), 0);
    }

    /// <summary>
    /// Finds the object a reference points at in the package that holds it, following it out of this package when it
    /// is an import. Null when that package is not in the game or has no such object.
    /// </summary>
    public (ExportPackage Package, int ExportIndex)? Resolve(ExportReference reference)
    {
        if (reference.IsLocal) return (this, reference.ExportIndex);
        if (_game.OpenPackage(reference.Package) is not { } package) return null;
        for (var index = 1; index <= package.Catalog.Exports.Count; index++)
            if (package.NameOf(index).Equals(reference.Object, StringComparison.OrdinalIgnoreCase) &&
                (reference.Class.Length == 0 || package.ClassOf(index).Equals(reference.Class, StringComparison.OrdinalIgnoreCase)))
                return (package, index);
        package.Dispose();
        return null;
    }

    public void Dispose()
    {
        _stream?.Dispose();
        _stream = null;
    }

    private string ClassName(int classIndex)
    {
        if (classIndex < 0 && -classIndex <= Catalog.Imports.Count)
            return Catalog.Imports[-classIndex - 1].ObjectName.Resolve(Catalog.Names).ToLowerInvariant();
        if (classIndex > 0 && classIndex <= Catalog.Exports.Count)
            return Catalog.Exports[classIndex - 1].ObjectName.Resolve(Catalog.Names).ToLowerInvariant();
        return "class";
    }
}
