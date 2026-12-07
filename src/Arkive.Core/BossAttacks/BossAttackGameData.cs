using Arkive.Core.Databases;
using Arkive.Core.GameData;
using Arkive.Core.Skills;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Arkive.Core.BossAttacks;

/// <summary>
/// Reads bosses and their attacks from the game folder: the NPC table and the hit table from data2.lpk (copied once
/// into a cache folder named after data2.lpk's size and date, as they are large), the action files from data3.lpk and
/// the projectile files from data1.lpk. One instance serves one game folder; calls are serialised.
/// </summary>
public sealed class BossAttackGameData : IDisposable
{
    private const string Tables = "EFGame_Extra/ClientData/TableData/";
    private const string ProjectileFolder = "/XMLData/Projectile/";
    private readonly object _gate = new();
    private readonly string _data1;
    private readonly string _data3;
    private readonly string _folder;
    private readonly Dictionary<string, LostArkDataEntry> _actions;
    private readonly Dictionary<long, LostArkDataEntry> _projectileFiles;
    private readonly Dictionary<long, BossHit?> _hits = [];
    private readonly Dictionary<long, BossProjectile?> _projectiles = [];
    private readonly Dictionary<int, (string, string)?> _decals = [];
    private readonly Dictionary<string, IReadOnlyList<BossAttack>> _attacks = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _data2;
    private SqliteConnection? _hitTable;
    private SqliteConnection? _decalTable;

    private BossAttackGameData(string data1, string data2, string data3, string folder,
        Dictionary<string, LostArkDataEntry> actions, Dictionary<long, LostArkDataEntry> projectileFiles)
    {
        (_data1, _data2, _data3, _folder, _actions, _projectileFiles) = (data1, data2, data3, folder, actions, projectileFiles);
    }

    /// <summary>The action files in data3.lpk, by name (MN_CNBG_00).</summary>
    public IReadOnlyCollection<string> ActionFiles => _actions.Keys;

    /// <summary>Opens the game folder of <paramref name="packagesRoot"/> (EFGame\ReleasePC\Packages).</summary>
    /// <param name="cacheRoot">Where the copied tables are kept; older copies there are removed.</param>
    public static BossAttackGameData Open(string packagesRoot, string cacheRoot, CancellationToken cancellationToken = default)
    {
        var game = Path.GetFullPath(Path.Combine(packagesRoot, "..", ".."));
        var data1 = Path.Combine(game, "data1.lpk");
        var data2 = Path.Combine(game, "data2.lpk");
        var data3 = Path.Combine(game, "data3.lpk");
        foreach (var archive in new[] { data1, data2, data3 })
            if (!File.Exists(archive)) throw new FileNotFoundException($"The game folder has no {Path.GetFileName(archive)}.", archive);
        var info = new FileInfo(data2);
        var stamp = $"{info.Length:x}-{info.LastWriteTimeUtc.Ticks:x}";
        var folder = Path.Combine(cacheRoot, stamp);
        Directory.CreateDirectory(folder);
        foreach (var old in Directory.EnumerateDirectories(cacheRoot).Where(path => !Path.GetFileName(path).Equals(stamp, StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                Directory.Delete(old, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
        Dictionary<string, LostArkDataEntry> actions;
        using (var stream = File.OpenRead(data3))
            actions = SkillEffectNameSidecar.FindActionFiles(LostArkDataArchive.ReadEntries(stream, cancellationToken))
                .GroupBy(entry => Path.GetFileNameWithoutExtension(entry.Path), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
        var projectiles = new Dictionary<long, LostArkDataEntry>();
        using (var stream = File.OpenRead(data1))
            foreach (var entry in LostArkDataArchive.ReadEntries(stream, cancellationToken))
                if (entry.Path.Contains(ProjectileFolder, StringComparison.OrdinalIgnoreCase) &&
                    long.TryParse(Path.GetFileNameWithoutExtension(entry.Path), out var id))
                    projectiles.TryAdd(id, entry);
        return new BossAttackGameData(data1, data2, data3, folder, actions, projectiles);
    }

    /// <summary>
    /// The bosses with an action file: NPCs of grade 6 and up, one entry per action file, named after the NPCs that use
    /// it (in <paramref name="language"/>). Invisible helpers (MN_ISTM, which carry a boss's name for its mechanics) are left out.
    /// The NPC and text tables are large (the text table is about 500 MB), so they are copied out only to make the list,
    /// which is kept in the cache folder instead.
    /// </summary>
    public IReadOnlyList<BossEntry> Bosses(string language = "English", CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            var saved = Path.Combine(_folder, $"bosses2-{string.Concat(language.Where(char.IsAsciiLetterOrDigit))}.json");
            try
            {
                if (File.Exists(saved) && JsonSerializer.Deserialize<BossEntry[]>(File.ReadAllText(saved)) is { Length: > 0 } known) return known;
            }
            catch (JsonException)
            {
            }
            string? npcTable = null, textTable = null;
            try
            {
                npcTable = Table("EFTable_Npc.db", cancellationToken);
                textTable = Table("EFTable_GameMsg.db", cancellationToken);
                var bosses = ReadBosses(npcTable, textTable, language, cancellationToken);
                File.WriteAllText(saved, JsonSerializer.Serialize(bosses));
                return bosses;
            }
            finally
            {
                SqliteConnection.ClearAllPools();
                foreach (var table in new[] { npcTable, textTable }.OfType<string>()) File.Delete(table);
            }
        }
    }

    private IReadOnlyList<BossEntry> ReadBosses(string npcTable, string textTable, string language, CancellationToken cancellationToken)
    {
        var npcs = new List<(long Id, string Key, string Model, int Grade, string Group)>();
        using (var connection = GameDataTables.Open(npcTable, readOnly: true))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT PrimaryKey, Name, Model, Grade, OriginalActionObjectGroupName FROM Npc WHERE Grade >= 6";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var group = reader.IsDBNull(4) ? string.Empty : reader.GetString(4);
                if (group.Length == 0 || !_actions.ContainsKey(group) || group.StartsWith("MN_ISTM", StringComparison.OrdinalIgnoreCase)) continue;
                npcs.Add((reader.GetInt64(0), reader.IsDBNull(1) ? string.Empty : reader.GetString(1),
                    reader.IsDBNull(2) ? string.Empty : reader.GetString(2), reader.GetInt32(3), group));
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        var wanted = npcs.Select(npc => npc.Key).Where(key => key.Length > 0).ToHashSet(StringComparer.Ordinal);
        using (var connection = GameDataTables.Open(textTable, readOnly: true))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = $"SELECT KEY, MSG FROM \"GameMsg_{language.Replace("\"", "")}\" WHERE KEY LIKE 'tip.name.%'";
            using var reader = command.ExecuteReader();
            while (reader.Read())
                if (wanted.Contains(reader.GetString(0)) && reader.GetString(1).Trim() is { Length: > 0 } message)
                    names[reader.GetString(0)] = message;
        }
        return npcs.GroupBy(npc => npc.Group, StringComparer.OrdinalIgnoreCase).Select(group =>
        {
            // Named after the NPCs that use the file: the highest grade first, a real name before the developers' test
            // names (Petus_Test), then the name most of them go by. The other names stay searchable.
            var named = group.Where(npc => names.ContainsKey(npc.Key)).ToArray();
            var ranked = named.GroupBy(npc => names[npc.Key]).OrderByDescending(item => item.Max(npc => npc.Grade))
                .ThenBy(item => IsTestName(item.Key) ? 1 : 0).ThenByDescending(item => item.Count()).ToArray();
            var name = ranked.FirstOrDefault()?.Key ?? group.Key;
            var top = ranked.FirstOrDefault()?.OrderByDescending(npc => npc.Grade).First() ?? group.OrderByDescending(npc => npc.Grade).First();
            return new BossEntry(name, _actions[group.Key].Path.Split('/')[^1][..^4], top.Model, top.Grade,
                group.Select(npc => npc.Id).Order().ToArray()) { OtherNames = ranked.Skip(1).Select(item => item.Key).ToArray() };
        }).OrderBy(boss => boss.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(boss => boss.ActionFile, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static bool IsTestName(string name) =>
        name.Contains('_') || name.Contains("test", StringComparison.OrdinalIgnoreCase) || name.Contains("테스트", StringComparison.Ordinal);

    /// <summary>The attacks in an action file (MN_CNBG_00); empty when the game has no such file.</summary>
    public IReadOnlyList<BossAttack> Attacks(string actionFile, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (!_actions.TryGetValue(actionFile, out var entry)) return [];
            if (_attacks.TryGetValue(actionFile, out var read)) return read;
            IReadOnlyList<SkillAction> actions;
            using (var stream = File.OpenRead(_data3))
                actions = SkillActionReader.Read(LostArkDataArchive.Read(stream, entry));
            cancellationToken.ThrowIfCancellationRequested();
            var (hitIds, decalIds) = BossAttackReader.References(actions);
            LoadHits(hitIds, cancellationToken);
            // Projectiles name hits of their own, and sometimes further projectiles.
            using (var data1 = File.OpenRead(_data1))
            {
                for (var depth = 0; depth < 3; depth++)
                {
                    var files = _hits.Values.OfType<BossHit>().Where(hit => hit.Kind == BossHitKind.Projectile && !_projectiles.ContainsKey(hit.Reference))
                        .Select(hit => hit.Reference).Distinct().ToArray();
                    if (files.Length == 0) break;
                    var bytes = files.Where(_projectileFiles.ContainsKey).ToDictionary(id => id, id => LostArkDataArchive.Read(data1, _projectileFiles[id]));
                    var named = new HashSet<long>();
                    foreach (var data in bytes.Values)
                        BossAttackReader.ReadProjectile(0, data, hit => { named.Add(hit); return null; });
                    LoadHits(named, cancellationToken);
                    foreach (var id in files)
                        _projectiles[id] = bytes.TryGetValue(id, out var data) ? BossAttackReader.ReadProjectile(id, data, Hit) : null;
                }
            }
            LoadDecals(decalIds, cancellationToken);
            // The last few bosses' attacks are kept: the viewer asks again for each attack it plays in 3D.
            if (_attacks.Count >= 4) _attacks.Clear();
            return _attacks[actionFile] = BossAttackReader.Read(actions, Hit, Decal, id => _projectiles.GetValueOrDefault(id));
        }
    }

    private BossHit? Hit(long id) => _hits.GetValueOrDefault(id);

    private (string Description, string Look)? Decal(int id) => _decals.GetValueOrDefault(id);

    private void LoadHits(IEnumerable<long> ids, CancellationToken cancellationToken)
    {
        var missing = ids.Where(id => !_hits.ContainsKey(id)).Distinct().ToArray();
        if (missing.Length == 0) return;
        _hitTable ??= GameDataTables.Open(Table("EFTable_SkillEffect.db", cancellationToken), readOnly: true);
        foreach (var batch in missing.Chunk(400))
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var command = _hitTable.CreateCommand();
            command.CommandText = "SELECT PrimaryKey, Key, ValueA, ValueB, AreaType, AreaRange, AreaRemoveRange, AreaAngle, AreaOffsetX, " +
                                  "AreaOffsetY, AreaOffsetAngle, AreaOrigin, HitType, AreaOriginOption, AreaOriginOption1 FROM SkillEffect WHERE PrimaryKey IN (" +
                                  string.Join(',', batch) + ") ORDER BY PrimaryKey, SecondaryKey";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var id = reader.GetInt64(0);
                if (_hits.ContainsKey(id)) continue;
                var key = reader.GetInt32(1);
                var kind = key switch
                {
                    1 or 2 => BossHitKind.Damage,
                    12 => BossHitKind.Projectile,
                    15 => BossHitKind.Summon,
                    7 => BossHitKind.Status,
                    8 => BossHitKind.StatusRemoved,
                    _ => BossHitKind.Other,
                };
                var shape = reader.GetInt32(4) is var type and >= 0 and <= 3 ? (BossAreaShape)type : BossAreaShape.None;
                var area = new BossHitArea(shape, reader.GetFloat(5), reader.GetFloat(6), reader.GetFloat(7), reader.GetFloat(8),
                    reader.GetFloat(9), reader.GetFloat(10), reader.GetInt32(11)) { OriginNear = reader.GetFloat(13), OriginFar = reader.GetFloat(14) };
                // A row that takes a status off names it in its second value; the others name what they point at in the first.
                var reference = kind switch
                {
                    BossHitKind.Projectile or BossHitKind.Summon or BossHitKind.Status => reader.GetInt64(2),
                    BossHitKind.StatusRemoved => reader.GetInt64(3),
                    _ => 0,
                };
                _hits[id] = new BossHit(id, key, kind, reader.GetInt64(2), reference, area, reader.GetInt32(12));
            }
        }
        foreach (var id in missing) _hits.TryAdd(id, null);
    }

    private void LoadDecals(IEnumerable<int> ids, CancellationToken cancellationToken)
    {
        var missing = ids.Where(id => !_decals.ContainsKey(id)).Distinct().ToArray();
        if (missing.Length == 0) return;
        _decalTable ??= GameDataTables.Open(Table("EFTable_SkillDecal.db", cancellationToken), readOnly: true);
        using var command = _decalTable.CreateCommand();
        command.CommandText = $"SELECT PrimaryKey, DecalDesc, DecalKey FROM SkillDecal WHERE PrimaryKey IN ({string.Join(',', missing)})";
        using var reader = command.ExecuteReader();
        while (reader.Read())
            _decals[reader.GetInt32(0)] = (reader.IsDBNull(1) ? string.Empty : reader.GetString(1), reader.IsDBNull(2) ? string.Empty : reader.GetValue(2).ToString() ?? string.Empty);
        foreach (var id in missing) _decals.TryAdd(id, null);
    }

    // The table's cached copy, extracted from data2.lpk the first time.
    private string Table(string name, CancellationToken cancellationToken)
    {
        var path = Path.Combine(_folder, name);
        if (File.Exists(path)) return path;
        var partial = path + ".partial";
        if (File.Exists(partial)) File.Delete(partial);
        LostArkDatabaseArchive.Extract(_data2, Tables + name, partial, cancellationToken);
        File.Move(partial, path, overwrite: true);
        return path;
    }

    public void Dispose()
    {
        _hitTable?.Dispose();
        _decalTable?.Dispose();
        SqliteConnection.ClearAllPools();
    }
}
