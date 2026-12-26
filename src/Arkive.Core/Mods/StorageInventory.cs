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
    public static StorageInventory Scan(string root, CancellationToken token = default)
    {
        root = Path.GetFullPath(root);
        var links = new HashSet<(uint, uint, uint)>();
        var rows = new List<StorageFolder>();
        var pending = new Stack<DirectoryInfo>();
        pending.Push(new(root));
        var skipped = 0;
        long shared = 0;
        while (pending.TryPop(out var folder))
        {
            token.ThrowIfCancellationRequested();
            long bytes = 0;
            var count = 0;
            try
            {
                foreach (var entry in folder.EnumerateFileSystemInfos())
                {
                    token.ThrowIfCancellationRequested();
                    if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint)) { skipped++; continue; }
                    if (entry is DirectoryInfo child) { pending.Push(child); continue; }
                    var file = (FileInfo)entry;
                    try
                    {
                        if (ArkiveSupersededBuildCleanup.FileId(file.FullName) is { } id && !links.Add(id))
                        {
                            shared += file.Length;
                            continue;
                        }
                        count++;
                        bytes += file.Length;
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { skipped++; }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { skipped++; }
            if (count == 0) continue;
            var parts = Path.GetRelativePath(root, folder.FullName).Split(Path.DirectorySeparatorChar);
            var key = parts[0] is "staging" or "cache" && parts.Length > 1 ? Path.Join(parts[0], parts[1]) : parts[0];
            var name = key switch
            {
                "backups" => "Backups & recovery · protected",
                "mods" => "Mod library · protected",
                "." => "Settings & other files",
                _ => key.Replace(Path.DirectorySeparatorChar.ToString(), " / ").Replace('-', ' ')
            };
            rows.Add(new(name, Path.GetFullPath(Path.Combine(root, key)), bytes, count));
        }
        return new(rows.GroupBy(r => r.Location, StringComparer.OrdinalIgnoreCase).Select(g =>
            new StorageFolder(g.First().Name, g.Key, g.Sum(r => r.Bytes), g.Sum(r => r.Files)))
            .OrderByDescending(r => r.Bytes).ToArray(), shared, skipped);
    }
}
