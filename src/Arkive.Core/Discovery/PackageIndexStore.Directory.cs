using System.Text.Json;

namespace Arkive.Core.Discovery;

public sealed partial class PackageIndexStore
{
    private sealed record PackageDirectory(string Root, IReadOnlyDictionary<string, string> Files,
        ILookup<string, string> Caches);

    private readonly object _directoryLock = new();
    private string? _directoryRoot;
    private Task<PackageDirectory>? _directoryTask;

    private void InvalidatePackageDirectory()
    {
        lock (_directoryLock) _directoryTask = null;
    }

    private Task<PackageDirectory> PackageDirectoryAsync(string rootPath, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootPath));
        lock (_directoryLock)
        {
            // Cancelling one preview must not abort the lookup for a second preview.
            // An invalidated scan can finish for its original callers, never republish itself.
            if (_directoryTask is not { IsFaulted: false, IsCanceled: false } ||
                !root.Equals(_directoryRoot, StringComparison.OrdinalIgnoreCase))
            {
                _directoryRoot = root;
                _directoryTask = Task.Run(() => ReadPackageDirectory(root));
            }
            return _directoryTask.WaitAsync(token);
        }
    }

    // Search routing includes every object reference in the game. Viewers only need
    // the live UPK names and, for maps, the exact cache files for their dependencies.
    private PackageDirectory ReadPackageDirectory(string root)
    {
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var routes = new List<(string Name, string Path)>();
        void Add(string source, string alias, string physical, string? cache)
        {
            files.TryAdd(alias, source);
            if (cache is null) return;
            foreach (var name in GameAssetMetadataIndex.PackageNameVariants(alias))
                routes.Add((name, cache));
            if (!alias.Equals(physical, StringComparison.OrdinalIgnoreCase))
                foreach (var name in GameAssetMetadataIndex.PackageNameVariants(physical))
                    routes.Add((name, cache));
        }

        var compressed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (Directory.Exists(_cacheDirectory))
        {
            foreach (var path in EnumerateCacheFiles())
            {
                var fileName = Path.GetFileName(path);
                if (fileName.IndexOf('.') == 32 && TryParseCompressedCacheFileName(path, out _, out _))
                {
                    compressed[fileName[..32]] = path;
                    continue;
                }

                // Older indexes carry the source path and alias only inside the document.
                try
                {
                    using var stream = OpenCacheRead(path);
                    var doc = JsonSerializer.Deserialize<PackageIndexDocument>(stream, JsonOptions);
                    if (doc is { Error: null } && IsUnder(doc.SourcePath, root) && File.Exists(doc.SourcePath))
                        Add(doc.SourcePath, doc.PackageAlias, doc.PhysicalPackageName, path);
                }
                catch (Exception ex) when (ex is JsonException or IOException or InvalidDataException)
                {
                    // A broken legacy entry does not prevent a live package lookup.
                }
            }
        }

        if (Directory.Exists(root))
        {
            foreach (var file in new DirectoryInfo(root).EnumerateFiles("*.upk", SearchOption.AllDirectories)
                         .OrderBy(f => f.FullName, StringComparer.OrdinalIgnoreCase))
            {
                string? cache = null;
                if (compressed.TryGetValue(GetCachePrefix(file.FullName), out var path))
                {
                    var parts = Path.GetFileName(path).Split('.');
                    if (parts[1].Equals($"{file.Length:X16}", StringComparison.OrdinalIgnoreCase) &&
                        parts[2].Equals($"{file.LastWriteTimeUtc.Ticks:X16}", StringComparison.OrdinalIgnoreCase))
                    {
                        if (parts[4].Equals("E", StringComparison.OrdinalIgnoreCase)) continue;
                        cache = path;
                    }
                }
                Add(file.FullName, LostArkPackageName.GetDisplayName(file.Name),
                    Path.GetFileNameWithoutExtension(file.Name), cache);
            }
        }

        return new(root, files, routes.ToLookup(r => r.Name, r => r.Path, StringComparer.Ordinal));
    }
}
