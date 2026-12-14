namespace Arkive.Core.Mods;

/// <summary>
/// Reads a store's working-copy records several at a time. Read one after another, about a thousand small records took
/// 5 to 6 s at launch when none was cached yet; the mesh stores already read theirs this way.
/// </summary>
internal static class WorkingRecordReader
{
    // _packages and _r contain build revisions, not editable projects.
    public static Task<string[]> ProjectManifestPathsAsync(
        string root, string fileName, CancellationToken cancellationToken) =>
        ManifestPathsAsync(root, fileName, cancellationToken, skipRevisionFolders: true);

    // Working-copy stores must include every folder, including names starting with an underscore.
    public static async Task<string[]> ManifestPathsAsync(
        string root, string fileName, CancellationToken cancellationToken, bool skipRevisionFolders = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var top = Directory.GetFiles(root, fileName);
        var folders = Directory.EnumerateDirectories(root)
            .Where(path => !skipRevisionFolders || !Path.GetFileName(path).StartsWith('_')).ToArray();
        var nested = new string[folders.Length][];
        await Parallel.ForEachAsync(Enumerable.Range(0, folders.Length),
            new ParallelOptions { MaxDegreeOfParallelism = Math.Min(Environment.ProcessorCount, 6), CancellationToken = cancellationToken },
            (index, _) =>
            {
                nested[index] = Directory.GetFiles(folders[index], fileName, SearchOption.AllDirectories);
                return ValueTask.CompletedTask;
            }).ConfigureAwait(false);
        var files = nested.SelectMany(paths => paths);
        // Keep the original breadth-first enumeration for ties in the stores' timestamp sort.
        if (!skipRevisionFolders)
            files = files.OrderBy(path => path.AsSpan().Count(Path.DirectorySeparatorChar));
        return [.. top, .. files];
    }

    /// <summary>
    /// Reads every path with <paramref name="read"/> and returns the records in the order of <paramref name="paths"/>,
    /// so callers sort exactly as they did when reading in turn. A record whose read throws an exception that
    /// <paramref name="skip"/> accepts is left out (one damaged record must not hide the others); any other exception
    /// ends the load, as it did before.
    /// </summary>
    public static async Task<List<T>> ReadAllAsync<TSource, T>(
        IReadOnlyList<TSource> paths,
        Func<TSource, CancellationToken, Task<T>> read,
        Func<Exception, bool> skip,
        CancellationToken cancellationToken)
        where T : class
    {
        var records = new T?[paths.Count];
        await Parallel.ForEachAsync(Enumerable.Range(0, paths.Count),
            new ParallelOptions { MaxDegreeOfParallelism = Math.Min(Environment.ProcessorCount, 16), CancellationToken = cancellationToken },
            async (index, token) =>
            {
                try
                {
                    records[index] = await read(paths[index], token).ConfigureAwait(false);
                }
                catch (Exception exception) when (skip(exception))
                {
                }
            }).ConfigureAwait(false);
        return records.OfType<T>().ToList();
    }
}
