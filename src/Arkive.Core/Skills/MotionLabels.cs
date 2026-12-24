using Arkive.Core.GameData;

namespace Arkive.Core.Skills;

/// <summary>Labels are optional. Resolve only keys for the selected actions, not the whole message table.</summary>
public sealed class MotionLabels : IDisposable
{
    private readonly Dictionary<(bool Common, int Id), (string Name, string Command)> _keys = [];
    private readonly Dictionary<int, int> _props = [];
    private readonly Microsoft.Data.Sqlite.SqliteConnection _messages;
    private readonly Microsoft.Data.Sqlite.SqliteCommand _lookup;

    public static async Task<MotionLabels> OpenAsync(GameDataArchive archive, CancellationToken token) =>
        new(await archive.GameDatabaseAsync("EFTable_CommonAction.db", token).ConfigureAwait(false),
            await archive.GameDatabaseAsync("EFTable_Skill.db", token).ConfigureAwait(false),
            await archive.GameDatabaseAsync("EFTable_Prop.db", token).ConfigureAwait(false),
            await archive.GameDatabaseAsync("EFTable_GameMsg.db", token).ConfigureAwait(false), token);

    public MotionLabels(string common, string skills, string props, string messages, CancellationToken token)
    {
        ReadKeys(common, true, token);
        ReadKeys(skills, false, token);
        using var db = GameDataTables.Open(props, readOnly: true);
        using var query = db.CreateCommand();
        query.CommandText = "SELECT CommonActionIndex, COUNT(*) FROM Prop WHERE CommonActionIndex>0 GROUP BY CommonActionIndex";
        using var rows = query.ExecuteReader();
        while (rows.Read()) _props[rows.GetInt32(0)] = rows.GetInt32(1);
        _messages = GameDataTables.Open(messages, readOnly: true);
        _lookup = _messages.CreateCommand();
        _lookup.CommandText = "SELECT MSG FROM GameMsg_English WHERE KEY=$key LIMIT 1";
        _lookup.Parameters.AddWithValue("$key", "");
    }

    private void ReadKeys(string path, bool common, CancellationToken token)
    {
        using var db = GameDataTables.Open(path, readOnly: true);
        using var query = db.CreateCommand();
        query.CommandText = common
            ? "SELECT [PrimaryKey],Name,SocialCommand FROM CommonAction"
            : "SELECT [PrimaryKey],Name,'' FROM Skill";
        using var rows = query.ExecuteReader();
        while (rows.Read())
        {
            token.ThrowIfCancellationRequested();
            var id = rows.GetInt64(0);
            if (id is < 0 or > int.MaxValue) continue;
            var key = (common, (int)id);
            var old = _keys.GetValueOrDefault(key);
            _keys[key] = (rows.IsDBNull(1) || rows.GetString(1) == "" ? old.Name ?? "" : rows.GetString(1),
                rows.IsDBNull(2) || rows.GetString(2) == "" ? old.Command ?? "" : rows.GetString(2));
        }
    }

    public MotionLabel Find(string file, int id)
    {
        string Localise(string? key)
        {
            if (string.IsNullOrWhiteSpace(key)) return "";
            _lookup.Parameters[0].Value = key.ToLowerInvariant();
            return _lookup.ExecuteScalar() as string ?? "";
        }
        bool common = file == AnimationCatalogue.Common;
        var keys = _keys.GetValueOrDefault((common, id));
        return new(Localise(keys.Name), Localise(keys.Command), common ? _props.GetValueOrDefault(id) : 0);
    }

    public void Dispose()
    {
        _lookup.Dispose();
        _messages.Dispose();
    }
}
