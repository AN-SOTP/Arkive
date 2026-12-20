using System.Buffers.Binary;
using System.Numerics;
using Arkive.Core.Discovery;
using Arkive.Core.Skills;

namespace Arkive.Core.BossAttacks;

public sealed record BossPlacement(long ZoneId, int NpcId, Vector3 Origin);

internal readonly record struct BossSpot(float X, float Y, float Z, float Facing);

public static class BossArenas
{
    public static (ZoneMap map, BossPlacement spawn)[] Locations(
        string packagesRoot, IEnumerable<GameZone> zones, IEnumerable<string> packages,
        IEnumerable<BossPlacement> placements, CancellationToken token)
    {
        var matches = placements.ToLookup(p => p.ZoneId);
        var selected = zones.Where(z => matches.Contains(z.Id)).ToList();
        var missing = matches.Select(g => g.Key).Except(selected.Select(z => z.Id)).ToHashSet();
        if (missing.Count > 0 && ZoneMapSidecar.FindArchive(packagesRoot) is { } archive)
        {
            foreach (var (zone, levels) in ZoneMapSidecar.ReadLevels(archive, missing, token))
                selected.Add(new GameZone(zone, $"Zone {zone} · {string.Join(", ", levels)}", levels));
        }
        return RankLocations(ZoneMap.Group(selected, packages), matches, missing);
    }

    internal static (ZoneMap map, BossPlacement spawn)[] RankLocations(IEnumerable<ZoneMap> maps,
        ILookup<long, BossPlacement> matches, IReadOnlySet<long> unnamed) =>
        maps.SelectMany(map => map.Zones.SelectMany(z => matches[z.Id]).Select(p => (map, spawn: p)))
            // Keep existing named defaults except where we can distinguish the actual fight from its intro.
            .OrderBy(c => c.spawn is { ZoneId: 37094, NpcId: 480813 } ? -1 : unnamed.Contains(c.spawn.ZoneId) ? 2 :
                c.spawn.ZoneId is 37803 or 37804 ? 1 : 0)
            .ThenBy(c => c.spawn.NpcId).ThenBy(c => c.spawn.ZoneId)
            .DistinctBy(c => (c.map.Key, c.spawn.Origin)).ToArray();

    public static IEnumerable<BossPlacement> EncounterPlacements(IReadOnlySet<long> ids, IReadOnlyList<BossPlacement> placements)
    {
        // The boss is placed off-centre once. The three stage markers sit on floor06,
        // floor24 and a second instance of floor06 in a different environment volume.
        if (ids.Contains(486101) && placements.Any(p => p is { ZoneId: 37543, NpcId: 486101 }))
        {
            var markers = placements.Where(p => p.ZoneId == 37543 && p.NpcId is >= 486121 and <= 486123)
                .Distinct().ToArray();
            if (markers.Length == 3 && markers.Select(p => p.NpcId).Distinct().Count() == 3 &&
                markers.Select(p => p.Origin).Distinct().Count() == 3)
                return markers.Concat(placements.Where(p => p.ZoneId != 37543 && ids.Contains(p.NpcId)));
        }
        return placements.Where(p => ids.Contains(p.NpcId));
    }

    public static string LocationName(ZoneMap map, BossPlacement spawn) => (spawn.ZoneId, spawn.NpcId) switch
    {
        (37543, 486121) => "Final Day · Phase 1 · Gold",
        (37543, 486122) => "Final Day · Phase 2 · Abyss",
        (37543, 486123) => "Final Day · Phase 3 · Red",
        (37803 or 37804, _) => "Thaemine's Despair",
        (37094, 480813) => "Phantom Astalgia · Gate 5 (legacy)",
        (37091, 480815) => "Phantom Astalgia · Raid intro",
        (37094, _) => "Phantom Astalgia · Final gates (legacy)",
        (37092, _) => "Phantom Astalgia · Middle gates (legacy)",
        _ => map.Name
    };

    public static BossPlacement CombatCentre(BossPlacement spawn, IEnumerable<(int Mesh, Vector3 Pivot)> floors)
    {
        var centres = floors.Where(f => Math.Abs(f.Pivot.Y - spawn.Origin.Y) < .35f &&
                                       Vector3.DistanceSquared(f.Pivot, spawn.Origin) < 144)
            .GroupBy(f => new Vector2(f.Pivot.X, f.Pivot.Z))
            .Where(group => group.Select(f => f.Mesh).Distinct().Count() >= 2)
            .Take(2).ToArray();
        if (centres.Length != 1) return spawn;
        var centre = centres[0].Key;
        return spawn with { Origin = new Vector3(centre.X, spawn.Origin.Y, centre.Y) };
    }

    public static BossPlacement[] AlternatePlatforms(BossPlacement spawn, IReadOnlyList<ZoneSceneArena> arenas)
    {
        static Vector3 Centre(ZoneSceneArena arena) => new(arena.Centre[0], arena.Centre[1], arena.Centre[2]);
        var platforms = arenas.Where(a => a.Centre is [_, _, _] && a.Pieces >= 4 && a.Size > 0).ToArray();
        var home = platforms.MinBy(a => Vector3.DistanceSquared(Centre(a), spawn.Origin));
        if (home == null) return [];
        var offset = spawn.Origin - Centre(home);
        if (offset.Length() > home.Size * .1f || Math.Abs(offset.Y) > 1) return [];
        return platforms.Where(a => a.Environment != home.Environment && a.Pieces == home.Pieces
                && Math.Abs(a.Size - home.Size) <= home.Size * .01f
                && Vector3.Distance(Centre(a), Centre(home)) > home.Size)
            .Select(a => spawn with { Origin = Centre(a) + offset }).Distinct().ToArray();
    }

    // The intact Final Day floor is split across two mesh families. A later cinematic
    // repeats some sections with different materials. Require one coherent, complete set.
    public static int[] FinalDayFloor(IReadOnlyList<(string Key, int Material, Matrix4x4 Transform)> pieces)
    {
        const string prefix = "bg_rad_kazeroth_n.bg_rad_kazeroth_floor";
        var keys = Enumerable.Range(0, 27).Select(i => "20" + Suffix(i))
            .Concat(Enumerable.Range(0, 11).Select(i => "21" + Suffix(i)))
            .Select(s => prefix + s + "_sm").ToArray();
        static string Suffix(int i) => i == 0 ? "" : ((char)('a' + i - 1)).ToString();

        var candidates = pieces.Index().ToLookup(p => p.Item.Key, StringComparer.OrdinalIgnoreCase);
        foreach (var (_, anchor) in candidates[keys[0]])
        {
            var origin = anchor.Transform;
            if (anchor.Material < 0 || origin.M22 <= 0) continue;
            var selected = new List<int>();
            foreach (var key in keys)
            {
                var matches = candidates[key].Where(p => p.Item.Material == anchor.Material &&
                    Vector3.DistanceSquared(p.Item.Transform.Translation, origin.Translation) < .0025f &&
                    Vector3.DistanceSquared(Vector3.TransformNormal(Vector3.UnitX, p.Item.Transform),
                        Vector3.TransformNormal(Vector3.UnitX, origin)) < .0001f &&
                    Vector3.DistanceSquared(Vector3.TransformNormal(Vector3.UnitZ, p.Item.Transform),
                        Vector3.TransformNormal(Vector3.UnitZ, origin)) < .0001f &&
                    Vector3.DistanceSquared(Vector3.TransformNormal(Vector3.UnitY, p.Item.Transform),
                        Vector3.TransformNormal(Vector3.UnitY, origin)) < .0001f).Take(2).ToArray();
                if (matches.Length != 1) break;
                selected.Add(matches[0].Index);
            }
            if (selected.Count == keys.Length) return selected.ToArray();
        }
        return [];
    }

    public static int[] PlatformQuarters(IReadOnlyList<Matrix4x4> transforms)
    {
        if (transforms.Count < 4) return [];
        var indices = new[] { -1, -1, -1, -1 };
        var first = transforms[0];
        var axis = Vector3.Normalize(Vector3.TransformNormal(Vector3.UnitX, first));
        for (var i = 0; i < transforms.Count; i++)
        {
            var m = transforms[i];
            if (Vector3.DistanceSquared(m.Translation, first.Translation) > .01f) continue;
            var direction = Vector3.Normalize(Vector3.TransformNormal(Vector3.UnitX, m));
            var dot = Vector3.Dot(axis, direction);
            var cross = Vector3.Cross(axis, direction).Y;
            int slot = dot > .9999f ? 0 : cross > .9999f ? 1 : dot < -.9999f ? 2 : cross < -.9999f ? 3 : -1;
            if (slot >= 0 && indices[slot] == -1) indices[slot] = i;
        }
        return indices.Contains(-1) ? [] : indices;
    }

    public static IReadOnlyList<BossPlacement> Read(string packagesRoot, CancellationToken token)
    {
        var archive = ZoneMapSidecar.FindArchive(packagesRoot);
        if (archive == null) return [];
        using var stream = File.OpenRead(archive);
        var result = new List<BossPlacement>();
        foreach (var entry in LostArkDataArchive.ReadEntries(stream, token))
        {
            token.ThrowIfCancellationRequested();
            if (!entry.Path.EndsWith("/DeployData.loa", StringComparison.OrdinalIgnoreCase)) continue;
            var parts = entry.Path.Split('/');
            if (!int.TryParse(parts[^2], out var zone)) continue;
            try { result.AddRange(Parse(LostArkDataArchive.Read(stream, entry), zone)); }
            catch (InvalidDataException) { }
        }
        return result;
    }

    internal static IReadOnlyDictionary<int, BossSpot> ReadSpots(string packages, long zone, CancellationToken token)
    {
        if (ZoneMapSidecar.FindArchive(packages) is not { } archive) return new Dictionary<int, BossSpot>();
        using var stream = File.OpenRead(archive);
        var entry = LostArkDataArchive.ReadEntries(stream, token)
            .FirstOrDefault(e => e.Path.EndsWith($"/{zone}/DeployData.loa", StringComparison.OrdinalIgnoreCase));
        return entry == null ? new Dictionary<int, BossSpot>() : ParseSpots(LostArkDataArchive.Read(stream, entry), zone);
    }

    internal static Dictionary<int, BossSpot> ParseSpots(ReadOnlySpan<byte> data, long zone)
    {
        static int Int(ReadOnlySpan<byte> bytes) => BinaryPrimitives.ReadInt32LittleEndian(bytes);
        var spots = new Dictionary<int, BossSpot>();
        if (data.Length < 16 || Int(data) != 0x3f800000 || Int(data[4..]) != 3 ||
            Int(data[8..]) != zone || Int(data[12..]) != zone) return spots;
        ReadOnlySpan<byte> marker = "\u0014\0\0\0CEFDeployActor_Spot\0"u8;
        var seen = new HashSet<int>();
        while (!data.IsEmpty)
        {
            var index = data.IndexOf(marker);
            if (index < 0) break;
            data = data[(index + marker.Length)..];
            if (data.Length < 72) break;
            var count = Int(data[44..]);
            if (count is < -2048 or > 2048) continue;
            var bytes = count < 0 ? -2 * count : count;
            if (data.Length < 72 + bytes || count != 0 && data[47 + bytes] != 0 || count < 0 && data[46 + bytes] != 0) continue;
            var group = Int(data[(52 + bytes)..]);
            if (group <= 0) continue;
            // One group can contain a whole pool of server-selected positions. Never pick its first member.
            if (!seen.Add(group)) { spots.Remove(group); continue; }
            var x = BinaryPrimitives.ReadSingleLittleEndian(data);
            var y = BinaryPrimitives.ReadSingleLittleEndian(data[4..]);
            var z = BinaryPrimitives.ReadSingleLittleEndian(data[8..]);
            if (Int(data[(56 + bytes)..]) == 1 && float.IsFinite(x + y + z))
                spots[group] = new(x, y, z, (Int(data[16..]) & 65535) * (360f / 65536));
        }
        return spots;
    }

    public static IReadOnlyList<BossPlacement> Parse(ReadOnlySpan<byte> data, int zone)
    {
        static int Int(ReadOnlySpan<byte> bytes) => BinaryPrimitives.ReadInt32LittleEndian(bytes);
        static float Metres(ReadOnlySpan<byte> bytes) => BinaryPrimitives.ReadSingleLittleEndian(bytes) * .01f;
        if (data.Length < 16 || Int(data) != 0x3f800000 || Int(data[4..]) != 3 ||
            Int(data[8..]) != zone || Int(data[12..]) != zone) return [];

        ReadOnlySpan<byte> marker = "\u0013\0\0\0CEFDeployActor_NPC\0"u8;
        var placements = new List<BossPlacement>();
        while (!data.IsEmpty)
        {
            var index = data.IndexOf(marker);
            if (index < 0) break;
            data = data[(index + marker.Length)..];
            if (data.Length < 104) break;
            // The actor name is a signed UE string count, including the terminator when non-empty.
            var count = Int(data[44..]);
            if (count is < -2048 or > 2048) continue;
            var bytes = count < 0 ? -2 * count : count;
            if (data.Length < 104 + bytes || count != 0 && data[47 + bytes] != 0 ||
                count < 0 && data[46 + bytes] != 0 || Int(data[(96 + bytes)..]) != 1) continue;
            var npc = Int(data[(100 + bytes)..]);
            var origin = new Vector3(Metres(data), Metres(data[8..]), Metres(data[4..]));
            if (npc > 0 && origin.LengthSquared() < 1e10f) placements.Add(new(zone, npc, origin));
        }
        return placements;
    }
}
