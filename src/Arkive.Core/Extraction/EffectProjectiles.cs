using Arkive.Core.Skills;
using Arkive.Core.Tweaks;

namespace Arkive.Core.Extraction;

/// <summary>A projectile a skill fires: the file it is described in, its parts in order, and the effects and sounds it plays.</summary>
/// <param name="SkillEffects">The skill's hits (EFTable_SkillEffect rows) that fire it.</param>
/// <param name="Parts">The projectile file's parts in the order the file lists them (CEFSequenceSummonsActionCreateFX...).</param>
/// <param name="Systems">The particle systems it plays, as package.object, in the order they appear.</param>
public sealed record EffectProjectile(int Id, string Source, IReadOnlyList<long> SkillEffects, IReadOnlyList<string> Parts,
    IReadOnlyList<string> Systems, IReadOnlyList<string> Sounds);

/// <summary>
/// Finds the projectiles a skill fires. A skill's hits are the rows of EFTable_SkillEffect (in data2.lpk) numbered
/// from the skill's id times 100 (a monster's) or times 10 (a player's); a row whose Key is 12 fires the projectile its
/// ValueA names, and the projectile is described in Common_Extra/XMLData/Projectile/ID.loa in data1.lpk.
/// </summary>
internal sealed class EffectProjectiles : IDisposable
{
    private const int ProjectileKey = 12;
    private readonly Dictionary<long, int> _fires;
    private readonly Dictionary<int, LostArkDataEntry> _files;
    private readonly Dictionary<int, EffectProjectile?> _read = [];
    private readonly FileStream _data1;

    private EffectProjectiles(Dictionary<long, int> fires, Dictionary<int, LostArkDataEntry> files, FileStream data1)
    {
        _fires = fires;
        _files = files;
        _data1 = data1;
    }

    /// <summary>
    /// Reads the table of hits and the list of projectile files. The table is copied out of data2.lpk into
    /// <paramref name="workFolder"/> while it is read and deleted afterwards. Null, with the reason, when the game
    /// folder lacks either archive.
    /// </summary>
    public static EffectProjectiles? Open(ExportGame game, string workFolder, out string? problem, CancellationToken cancellationToken)
    {
        var data1 = Path.Combine(game.EfGameDirectory, "data1.lpk");
        var data2 = Path.Combine(game.EfGameDirectory, "data2.lpk");
        problem = !File.Exists(data1) ? "The game folder has no data1.lpk, where projectiles are described."
            : !File.Exists(data2) ? "The game folder has no data2.lpk, where the skills' hits are listed." : null;
        if (problem is not null) return null;
        try
        {
            var fires = CombatPowerTable.WithDatabases(data2, workFolder, ["EFTable_SkillEffect.db"], connection =>
            {
                var rows = new Dictionary<long, int>();
                using var command = connection.CreateCommand();
                command.CommandText = $"SELECT PrimaryKey, ValueA FROM SkillEffect WHERE Key = {ProjectileKey} AND ValueA > 0";
                using var reader = command.ExecuteReader();
                while (reader.Read()) rows.TryAdd(reader.GetInt64(0), reader.GetInt32(1));
                return rows;
            });
            var stream = File.OpenRead(data1);
            var files = new Dictionary<int, LostArkDataEntry>();
            foreach (var entry in LostArkDataArchive.ReadEntries(stream, cancellationToken))
                if (entry.Path.Contains("/Projectile/", StringComparison.OrdinalIgnoreCase) &&
                    int.TryParse(Path.GetFileNameWithoutExtension(entry.Path), out var id))
                    files.TryAdd(id, entry);
            return new EffectProjectiles(fires, files, stream);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or
                                              Microsoft.Data.Sqlite.SqliteException)
        {
            problem = $"The skills' projectiles could not be read: {exception.Message}";
            return null;
        }
        finally
        {
            try { if (Directory.Exists(workFolder) && !Directory.EnumerateFileSystemEntries(workFolder).Any()) Directory.Delete(workFolder); }
            catch (IOException) { }
        }
    }

    /// <summary>The projectiles a skill fires, each once with every hit that fires it.</summary>
    public IReadOnlyList<EffectProjectile> ForSkill(int skillId)
    {
        var found = new SortedDictionary<int, List<long>>();
        foreach (var scale in new long[] { 100, 10 })
            for (var hit = skillId * scale; hit < (skillId + 1L) * scale; hit++)
                if (_fires.TryGetValue(hit, out var projectile))
                {
                    if (!found.TryGetValue(projectile, out var hits)) found[projectile] = hits = [];
                    if (!hits.Contains(hit)) hits.Add(hit);
                }
        var result = new List<EffectProjectile>();
        foreach (var (id, hits) in found)
            result.Add(Read(id) is { } read ? read with { SkillEffects = hits }
                : new EffectProjectile(id, string.Empty, hits, [], [], []));
        return result;
    }

    private EffectProjectile? Read(int id)
    {
        if (_read.TryGetValue(id, out var known)) return known;
        EffectProjectile? projectile = null;
        if (_files.TryGetValue(id, out var entry))
        {
            try
            {
                var strings = SkillActionReader.Strings(LostArkDataArchive.Read(_data1, entry));
                projectile = new EffectProjectile(id, "data1.lpk:" + entry.Path, [],
                    strings.Where(text => text.StartsWith("CEF", StringComparison.Ordinal)).ToArray(),
                    Paths(strings, "ParticleSystem'"), Paths(strings, "AkEvent'"));
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or ArgumentException)
            {
                projectile = null;
            }
        }
        return _read[id] = projectile;
    }

    // "ParticleSystem'FX_Pkg.Group.Par_X'" -> "FX_Pkg.Par_X": systems are named by package and object.
    private static string[] Paths(IReadOnlyList<string> strings, string prefix) =>
        strings.Where(text => text.StartsWith(prefix, StringComparison.Ordinal) && text.EndsWith('\'') && text.Length > prefix.Length + 1)
            .Select(text =>
            {
                var parts = text[prefix.Length..^1].Split('.');
                return parts.Length <= 2 ? string.Join('.', parts) : parts[0] + "." + parts[^1];
            })
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    public void Dispose() => _data1.Dispose();
}
