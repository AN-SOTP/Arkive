using System.IO.Compression;
using System.Text.Json;
using Arkive.Core.GameData;

namespace Arkive.Core.Discovery;

public sealed record LibraryItemIcon(string Model, string Key)
{
    public static async Task<IReadOnlyDictionary<long, LibraryItemIcon>> LoadAsync(GameDataArchive archive,
        string cache, string scratch, CancellationToken token)
    {
        var stamp = archive.GameStamp();
        var path = Path.Combine(cache, "item-icons-v1.json.gz");
        if (File.Exists(path))
        {
            try
            {
                using var input = new GZipStream(File.OpenRead(path), CompressionMode.Decompress);
                var saved = JsonSerializer.Deserialize<Index>(input);
                if (saved is { Items: not null } && saved.Length == stamp.Length && saved.Written == stamp.WriteUtcTicks)
                    return saved.Items;
            }
            catch (Exception e) when (e is IOException or InvalidDataException or JsonException) { }
        }

        token.ThrowIfCancellationRequested();
        using var folder = new GameDataArchive.WorkFolder(scratch);
        const string table = "EFTable_Item.db";
        var db = folder.File(table);
        if (Path.GetPathRoot(db) is { Length: 3 } drive && new DriveInfo(drive).AvailableFreeSpace < 256L << 20)
            throw new IOException("Not enough scratch space to read the item icons.");
        await archive.ExtractGameDatabaseAsync(table, db, token).ConfigureAwait(false);
        var items = Read(db, token);
        token.ThrowIfCancellationRequested();
        if (stamp != archive.GameStamp()) throw new IOException("Item data changed during icon lookup.");
        Directory.CreateDirectory(cache);
        var temp = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            using (var output = new GZipStream(File.Create(temp), CompressionLevel.Fastest))
                JsonSerializer.Serialize(output, new Index(stamp.Length, stamp.WriteUtcTicks, items));
            token.ThrowIfCancellationRequested();
            File.Move(temp, path, true);
        }
        finally { File.Delete(temp); }
        return items;
    }

    private sealed record Index(long Length, long Written, Dictionary<long, LibraryItemIcon> Items);

    internal static Dictionary<long, LibraryItemIcon> Read(string path, CancellationToken token)
    {
        using var connection = GameDataTables.Open(path, readOnly: true);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT PrimaryKey, Model, Icon, IconIndex FROM Item WHERE Model <> '' AND Icon <> '' AND IconIndex IS NOT NULL";
        using var rows = command.ExecuteReader();
        var items = new Dictionary<long, LibraryItemIcon>();
        while (rows.Read())
        {
            token.ThrowIfCancellationRequested();
            var key = FormattableString.Invariant($"{rows.GetString(2).ToLowerInvariant()}_{rows.GetInt64(3)}");
            items.TryAdd(rows.GetInt64(0), new(rows.GetString(1), key));
        }
        return items;
    }
}
