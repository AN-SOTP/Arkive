using Arkive.Core.Discovery;

namespace Arkive.Core.Extraction;

/// <summary>
/// A map as an export takes it: its name, the game zones that play on it, and every level package it is made of (the
/// persistent level, its streaming levels, cutscene sets, cameras, terrain).
/// </summary>
public sealed record ZoneLevelSet(string Name, IReadOnlyList<long> ZoneIds, IReadOnlyList<string> ZoneNames, IReadOnlyList<string> PersistentLevels,
    IReadOnlyList<string> Levels)
{
    /// <summary>A map's cinematic sets are its levels named scene.</summary>
    public bool IsCutscene(string level) => PersistentLevels.Any(persistent =>
    {
        var stem = persistent.EndsWith("_ps", StringComparison.OrdinalIgnoreCase) ? persistent[..^2] : persistent + "_";
        return level.StartsWith(stem, StringComparison.OrdinalIgnoreCase) && level[stem.Length..].StartsWith("scene", StringComparison.OrdinalIgnoreCase);
    });
}

/// <summary>Finds the level packages of game zones and of maps named by their persistent level.</summary>
public static class ZoneLevels
{
    /// <summary>
    /// The maps the given zones play on, from the game's level data. Zones that share their levels (a gate and its
    /// harder version) come back as one map.
    /// </summary>
    /// <exception cref="ArgumentException">The game has no zone of one of the numbers.</exception>
    public static IReadOnlyList<ZoneLevelSet> ForZones(ExportGame game, IReadOnlyCollection<long> zoneIds, CancellationToken cancellationToken = default)
    {
        var zones = ZoneMapSidecar.ReadZones(game.PackagesDirectory, cancellationToken: cancellationToken);
        var chosen = new List<GameZone>();
        foreach (var id in zoneIds.Distinct())
            chosen.Add(zones.FirstOrDefault(zone => zone.Id == id) ?? throw new ArgumentException($"The game's level data has no zone {id}."));
        return chosen.GroupBy(zone => string.Join('|', zone.Levels.Select(level => level.ToLowerInvariant()).Order(StringComparer.Ordinal)))
            .Select(group => Build(game, group.Select(zone => zone.Id).ToArray(), group.Select(zone => zone.Name).ToArray(), group.First().Levels))
            .ToArray();
    }

    /// <summary>A map by its persistent level (lv_x_ps) or the part of the name all its levels share (lv_x).</summary>
    /// <exception cref="ArgumentException">The game has no level package of that name.</exception>
    public static ZoneLevelSet ForMap(ExportGame game, string level)
    {
        var persistent = level.EndsWith("_ps", StringComparison.OrdinalIgnoreCase) ? level : level + "_ps";
        var set = Build(game, [], [], [persistent]);
        if (set.Levels.Count == 0) throw new ArgumentException($"The game has no level packages named {level}.");
        return set;
    }

    private static ZoneLevelSet Build(ExportGame game, IReadOnlyList<long> ids, IReadOnlyList<string> names, IReadOnlyList<string> persistentLevels)
    {
        var levels = persistentLevels.SelectMany(persistent => ZoneMapSidecar.PackagesOf(persistent, game.PackageFiles.Keys))
            .Select(alias => alias.ToLowerInvariant()).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var first = persistentLevels.Count > 0 ? persistentLevels[0].ToLowerInvariant() : "map";
        return new ZoneLevelSet(first.EndsWith("_ps", StringComparison.Ordinal) ? first[..^3] : first, ids, names,
            persistentLevels.Select(persistent => persistent.ToLowerInvariant()).ToArray(), levels);
    }
}
