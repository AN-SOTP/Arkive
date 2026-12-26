using System.Text.Json;

namespace Arkive.Core.Mods;

public sealed record StoragePreferences(int PreviewGiB = 4, int AlternateMiB = 512)
{
    private static string FilePath(string root) => Path.Combine(root, "storage-preferences.json");
    public static StoragePreferences Read(string root)
    {
        try
        {
            var value = JsonSerializer.Deserialize<StoragePreferences>(File.ReadAllBytes(FilePath(root)));
            if (value is { PreviewGiB: 1 or 4 or 8 or 16, AlternateMiB: 0 or 512 or 1024 or 2048 }) return value;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
        return new();
    }

    public void Save(string root)
    {
        var path = FilePath(root);
        var temp = path + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(this));
            File.Move(temp, path, true);
        }
        finally { File.Delete(temp); }
    }
}

public sealed record StorageFolder(string Name, string Location, long Bytes, int Files);
public sealed record StorageInventory(StorageFolder[] Folders, long SharedBytes, int Skipped)
{
    public long Total => Folders.Sum(f => f.Bytes);
    public static StorageInventory Scan(string root, CancellationToken token = default,
        Action<StorageInventory, string>? report = null)
    {
        root = Path.GetFullPath(root);
        var links = new HashSet<ulong>();
        var rows = new Dictionary<string, StorageFolder>(StringComparer.OrdinalIgnoreCase);
        var pending = new Queue<(string Path, string Key)>();
        pending.Enqueue((root, "."));
        var skipped = 0;
        long shared = 0;
        var interval = System.Diagnostics.Stopwatch.StartNew();
        StorageInventory Snapshot() => new(rows.Values.OrderByDescending(r => r.Bytes).ToArray(), shared, skipped);

        // Batch sibling directories, never individual files. Limit outstanding results and
        // fold them in discovery order so the same category consistently owns a shared file.
        var options = new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = token };
        var batch = new (string Path, string Key)[256];
        var entries = Array.ConvertAll(batch, _ => new List<StorageDirectoryReader.Entry>());
        using var readers = new ThreadLocal<StorageDirectoryReader>(() => new());
        void Read(int i)
        {
            var list = entries[i];
            list.Clear();
            try
            {
                list.AddRange(readers.Value!.Read(batch[i].Path, token));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                list.Add(new(null, 0, 0, true));
            }
        }

        while (pending.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            var size = Math.Min(pending.Count, batch.Length);
            for (var i = 0; i < size; i++) batch[i] = pending.Dequeue();
            if (size == 1) Read(0);
            else Parallel.For(0, size, options, Read);
            for (var i = 0; i < size; i++)
            {
                token.ThrowIfCancellationRequested();
                var (path, key) = batch[i];
                long bytes = 0;
                var count = 0;
                foreach (var entry in entries[i])
                {
                    if (entry.Skipped) skipped++;
                    else if (entry.Directory is { } child)
                    {
                        var category = key switch
                        {
                            "." => child,
                            "cache" or "staging" => Path.Join(key, child),
                            _ => key
                        };
                        pending.Enqueue((Path.Join(path, child), category));
                    }
                    else if (entry.Id != 0 && !links.Add(entry.Id)) shared += entry.Bytes;
                    else
                    {
                        count++;
                        bytes += entry.Bytes;
                    }
                }
                if (count > 0)
                {
                    if (!rows.TryGetValue(key, out var row))
                    {
                        var name = key switch
                        {
                            "backups" => "Backups & recovery · protected",
                            "mods" => "Mod library · protected",
                            "." => "Settings & other files",
                            _ => key.Replace(Path.DirectorySeparatorChar.ToString(), " / ").Replace('-', ' ')
                        };
                        row = new(name, Path.GetFullPath(Path.Combine(root, key)), 0, 0);
                    }
                    rows[key] = row with { Bytes = row.Bytes + bytes, Files = row.Files + count };
                }
            }
            if (report != null && (interval.ElapsedMilliseconds >= 250 || batch[0].Path == root))
            {
                report(Snapshot(), batch[size - 1].Key);
                interval.Restart();
            }
        }
        return Snapshot();
    }
}
