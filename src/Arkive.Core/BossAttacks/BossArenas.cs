using System.Buffers.Binary;
using System.Numerics;
using Arkive.Core.Discovery;
using Arkive.Core.Skills;

namespace Arkive.Core.BossAttacks;

public enum ArenaPlatform { Default, SplitA, SplitB, Intact, Inner, Centre, Ruined }

public sealed record BossPlacement(long ZoneId, int NpcId, Vector3 Origin)
{
    /// <summary>Deployment yaw in degrees, from game +X towards +Y (viewer +Z).</summary>
    public float Facing { get; init; }
    public string? EnvironmentEvent { get; init; }
    public string? EnvironmentBlend { get; init; }
    public ArenaPlatform Platform { get; init; }

    // The preview actor faces +X. Map geometry, lights and fixed spots all need the
    // inverse of its initial heading. The actor's animation can turn independently.
    public Matrix4x4 ToLocalRotation => Matrix4x4.CreateRotationY(Facing * (MathF.PI / 180));
}

internal readonly record struct BossSpot(float X, float Y, float Z, float Facing)
{
    public BossSpot RelativeTo(BossPlacement home)
    {
        var local = Vector3.TransformNormal(new Vector3(X, Z, Y) - home.Origin * 100, home.ToLocalRotation);
        return new(local.X, local.Z, local.Y, (Facing - home.Facing + 360) % 360);
    }
}

public static partial class BossArenas
{
    public static (ZoneMap map, BossPlacement spawn)[] Locations(
        string packagesRoot, IEnumerable<GameZone> zones, IEnumerable<string> packages,
        IEnumerable<BossPlacement> placements, CancellationToken token)
    {
        var matches = placements.ToLookup(p => p.ZoneId);
        var catalogue = zones as IReadOnlyCollection<GameZone> ?? zones.ToArray();
        var selected = catalogue.Where(z => matches.Contains(z.Id)).ToList();
        var missing = matches.Select(g => g.Key).Except(selected.Select(z => z.Id)).ToHashSet();
        if (missing.Count > 0 && ZoneMapSidecar.FindArchive(packagesRoot) is { } archive)
        {
            foreach (var (zone, levels) in ZoneMapSidecar.ReadLevels(archive, missing, token))
            {
                // These legacy wings still have deployments but only the main zone has a translated name.
                var parent = zone switch { 37072 => 37071, 37092 or 37094 => 37091, _ => 0 };
                var name = parent == 0 ? null : catalogue.FirstOrDefault(z => z.Id == parent)?.Name;
                selected.Add(new GameZone(zone, name ?? $"Zone {zone} · {string.Join(", ", levels)}", levels));
            }
        }
        return RankLocations(ZoneMap.Group(selected, packages), matches, missing);
    }

    internal static (ZoneMap map, BossPlacement spawn)[] RankLocations(IEnumerable<ZoneMap> maps,
        ILookup<long, BossPlacement> matches, IReadOnlySet<long> unnamed) =>
        maps.SelectMany(map => map.Zones.SelectMany(z => matches[z.Id]).Select(p => (map, spawn: p)))
            // Action files can be shared between a raid, a story instance and a practice
            // room. Some legacy raids still have DeployData but no translated zone row.
            .OrderBy(c => EncounterRank(c.spawn, unnamed.Contains(c.spawn.ZoneId)))
            .ThenBy(c => c.spawn.Platform).ThenBy(c => c.spawn.NpcId).ThenBy(c => c.spawn.ZoneId)
            .DistinctBy(c => (c.map.Key, c.spawn.Origin)).SelectMany(EncounterPhases).ToArray();

    private static IEnumerable<(ZoneMap map, BossPlacement spawn)> EncounterPhases((ZoneMap map, BossPlacement spawn) item)
    {
        // One deployment for both stages of the tar arena. Do not infer a
        // phase from a skill name, since the same animations play in each.
        if (item.spawn is { ZoneId: 37124, NpcId: 480580 })
        {
            yield return (item.map, item.spawn with { EnvironmentEvent = "env_off" });
            yield return (item.map, item.spawn with { EnvironmentEvent = "env_on" });
        }
        else if (item.spawn is { ZoneId: 30866, NpcId: 620501 })
        {
            // basic_env_on, dark_env_on and darker_env_on drive three named
            // environment blends on the same Gate 2 floor.
            foreach (var blend in new[] { "TonemapperScale", "Rain", "Thunder" })
                yield return (item.map, item.spawn with { EnvironmentBlend = blend });
        }
        else
        {
            yield return item;
            if (item.spawn is { ZoneId: 37121 or 37817, NpcId: 480406 } or { ZoneId: 37512, NpcId: 485300 })
                yield return (item.map, item.spawn with { EnvironmentBlend = "Light" });
            if (item.spawn.Platform == ArenaPlatform.Intact)
            {
                yield return (item.map, item.spawn with { Platform = ArenaPlatform.Inner });
                yield return (item.map, item.spawn with { Platform = ArenaPlatform.Centre });
            }
        }
    }

    // Negative ranks favour a boss's own fight. Use one rule for the arena
    // and the look picked from NPCs sharing the action file.
    internal static int EncounterRank(BossPlacement spawn, bool unnamed = false) => spawn switch
    {
        { ZoneId: 37094, NpcId: 480813 } => -3,
        { ZoneId: 37522, NpcId: 485505 } => -1, // Offer the main floors before the four side spawns.
        { ZoneId: 37051, NpcId: 42060001 or 42060002 or 42060003 or 42060015 } => -2,
        { ZoneId: >= 37050 and < 37600, NpcId: >= 480000 and < 490000 } => -2,
        { ZoneId: >= 37101 and <= 37112, NpcId: >= 494500 and < 495000 } => -2,
        { ZoneId: >= 37001 and <= 37042, NpcId: >= 490000 and < 494500 } => -1,
        // Prefer the Guardian's own field to a cameo during another fight, e.g.
        // Velganos on Behemoth's first gate. Keep the other placements selectable.
        { ZoneId: >= 30801 and <= 30807, NpcId: >= 620000 and < 624000 or >= 634100 and < 634300 } => -3,
        { ZoneId: >= 37800 and < 37900 } => 2,
        _ when unnamed => 1,
        _ => 0
    };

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
        if (ids.Contains(485502) && ids.Contains(485505))
        {
            // Phantom Apeiron: the boss is deployed in Phase 2 and only at the
            // four outer points in Phase 3. Two Phase 3 markers coincide at the
            // floor03 pivot. Keep the outer spawns for attacks cast from there.
            var stage = placements.Where(p => p.ZoneId == 37522).Distinct().ToArray();
            var sides = stage.Where(p => p.NpcId == 485505).ToArray();
            if (stage.Where(p => p.NpcId == 485540).ToArray() is [var centre] &&
                stage.Where(p => p.NpcId == 485541).ToArray() is [var second] &&
                Vector3.Distance(centre.Origin, second.Origin) < .1f && centre.Facing == second.Facing &&
                sides.Length == 4 && sides.Select(p => p.Facing).Distinct().Count() == 4 &&
                sides.All(p => Vector3.Distance(p.Origin, centre.Origin) is > 8.5f and < 9.5f &&
                               Math.Abs(p.Origin.Y - centre.Origin.Y) < .1f) &&
                // The side spawns average 0.33 m off the shared pivot.
                sides.Aggregate(Vector3.Zero, (sum, p) => sum + (p.Origin - centre.Origin)).Length() / sides.Length < .5f)
                return placements.Where(p => ids.Contains(p.NpcId)).Append(centre);
        }
        if (ids.Contains(485300))
            return placements.Where(p => ids.Contains(p.NpcId)).Concat(AegirPlatforms(placements));
        if (ids.Contains(480406) && ids.Contains(480407))
        {
            // Raid and practice both place 480407 over the abyss. Check each
            // zone's own markers before coalescing the two copies of the map.
            var matches = placements.Where(p => ids.Contains(p.NpcId));
            foreach (var stage in placements.Where(p => p.ZoneId is 37121 or 37817).Distinct().GroupBy(p => p.ZoneId))
            {
                if (stage.Where(p => p.NpcId == 480404).ToArray() is [var centre] &&
                    stage.Where(p => p.NpcId == 480406).ToArray() is [var first] &&
                    stage.Where(p => p.NpcId == 480407).ToArray() is [var remote] &&
                    first.Facing == remote.Facing && Math.Abs(first.Origin.Y - centre.Origin.Y) < .1f &&
                    Vector3.Distance(first.Origin, centre.Origin) is > 6 and < 8 &&
                    Vector3.Distance(remote.Origin, centre.Origin) is > 34 and < 36)
                    matches = matches.Where(p => p != remote).Select(p => p == first ? p with { Origin = centre.Origin } : p);
            }
            return matches;
        }
        if (ids.Contains(460312))
        {
            // Kragma: the Elder's staging points are 45 m off the platform or
            // 22 m in the air. Both encounter bosses share the centre of the
            // eight-actor ring in scene10b. Require both independent anchors.
            var stage = placements.Where(p => p.ZoneId == 37572).Distinct().ToArray();
            var elders = stage.Where(p => p.NpcId == 460312).ToArray();
            if (stage.Where(p => p.NpcId == 460301).ToArray() is [var first] &&
                stage.Where(p => p.NpcId == 460302).ToArray() is [var second] &&
                Vector3.Distance(first.Origin, second.Origin) < .1f &&
                elders.Select(p => p.Origin).Distinct().Count() == 2 &&
                elders.Any(p => Vector3.Distance(p.Origin, first.Origin) is > 44 and < 46) &&
                elders.Where(p => p.Origin.Y - first.Origin.Y is > 22 and < 23).ToArray() is [var elevated])
            {
                // 460316 shares the waiting position at the four cardinal headings.
                // Keep other copies if the game supplies a different location.
                var staging = elders.First(p => p.Origin != elevated.Origin).Origin;
                return placements.Where(p => ids.Contains(p.NpcId) &&
                        !(p.ZoneId == 37572 && (p.NpcId == 460312 || p.NpcId == 460316 && p.Origin == staging)))
                    .Append(elevated with { Origin = first.Origin });
            }
        }
        // Akkan's hidden ledge and Astalgia's middle-gate cube each have two
        // records a few cm apart vertically. Keep the lower one at floor height.
        if (ids.Contains(480904) || ids.Contains(480811))
        {
            var copies = placements.Where(p => ids.Contains(p.NpcId) &&
                p is { ZoneId: 37072, NpcId: 480904 } or { ZoneId: 37092, NpcId: 480811 }).Distinct().ToArray();
            if (copies.Length == 2 && copies[0].Facing == copies[1].Facing &&
                Math.Abs(copies[0].Origin.X - copies[1].Origin.X) < .01f &&
                Math.Abs(copies[0].Origin.Z - copies[1].Origin.Z) < .01f &&
                Math.Abs(copies[0].Origin.Y - copies[1].Origin.Y) is > 0 and < .25f)
            {
                var higher = copies.MaxBy(p => p.Origin.Y);
                return placements.Where(p => ids.Contains(p.NpcId) && p != higher);
            }
        }
        return placements.Where(p => ids.Contains(p.NpcId));
    }

    /// <summary>
    /// Choose a combat snapshot from direct Kismet events. A streamed level can contain both
    /// sides of a transition at once, including independent lights. Keep all data in the cached
    /// map and only filter the boss render, before finding the floor and uploading any geometry.
    /// </summary>
    public static ZoneMapScene CombatScene(ZoneMapScene map, BossPlacement spawn)
    {
        if (map.LayerCommands.Count == 0) return map;
        string[] events = (spawn.ZoneId, spawn.NpcId) switch
        {
            (30866, 620501) => ["30866_enter", "30866_groundcrack_reset"],
            (37051, _) => ["normal_mood"],
            (37121 or 37817, _) => ["venom_off"],
            (37123, _) => ["layer_color_show", "layer_mono_hide"],
            (37124, 480550) => ["d04_09_hide"],
            (37502, _) => ["37502_confront_02_progress"],
            (37512, 485300) when spawn.EnvironmentBlend == "Light" => ["dungeon_phase2_start", "deep space_move"],
            (37512, 485300 or 485325) => ["dungeon_phase2_start"],
            (37512, 485324) => ["3phase transform"],
            (37521, _) => ["37521_mapenter"],
            (37531, _) => ["37531_opening"],
            (37543, 486121) => ["dungeon_phase1_start"],
            (37543, 486122) => ["37543_03"],
            (37543, 486123) => ["37543_05"],
            (37544, _) => ["37544_01", "37544_07", "stage4_show"],
            (37545, 486301) when spawn.Platform == ArenaPlatform.Ruined => ["37545_06"],
            (37545, _) => ["37545_01"],
            _ => []
        };
        if (events.Length == 0) return map;
        var commands = map.LayerCommands.Where(c => events.Contains(c.Event, StringComparer.OrdinalIgnoreCase)).ToArray();
        var hidden = commands.Where(c => !c.Show).Select(c => c.Layer).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // If both inputs are reachable the order is unknown. Preserve ambiguous and untagged actors.
        var shown = commands.Where(c => c.Show).Select(c => c.Layer).ToHashSet(StringComparer.OrdinalIgnoreCase);
        hidden.ExceptWith(shown);
        if (hidden.Count == 0) return map;
        bool Active(string? layers)
        {
            if (layers is null) return true;
            if (!layers.Contains(',')) return !hidden.Contains(layers);
            var names = layers.Split(',', StringSplitOptions.TrimEntries);
            return names.Any(shown.Contains) || !names.Any(hidden.Contains);
        }
        return map with
        {
            Batches = map.Batches.Where(b => Active(b.ActorLayer)).ToArray(),
            Lights = map.Lights.Where(l => Active(l.ActorLayer)).ToArray(),
            Emitters = map.Emitters.Where(e => Active(e.ActorLayer)).ToArray()
        };
    }

    public static string LocationName(ZoneMap map, BossPlacement spawn)
    {
        // A single level can serve both raid and practice zones with different translations.
        var zone = map.Zones.FirstOrDefault(z => z.Id == spawn.ZoneId)?.Name ?? map.Name;
        var detail = (spawn.ZoneId, spawn.NpcId) switch
        {
            (37545, 486301) when spawn.Platform == ArenaPlatform.Ruined => "Red platform",
            (37545, 486301) => "Gold platform",
            (37543, 486121) => "Phase 1 · Gold",
            (37543, 486122) => "Phase 2 · Abyss",
            (37543, 486123) => "Phase 3 · Red",
            (37121 or 37817, 480406) when spawn.EnvironmentBlend == "Light" => "Red",
            (37121 or 37817, 480406) => "Blue",
            (37124, 480550) => "Gate 4-1",
            (37124, 480580) when spawn.EnvironmentEvent == "env_on" => "Gate 4-3 · Red",
            (37124, 480580) => "Gate 4-2 · Blue",
            (30865, 620500) => "Gate 1",
            (30866, 620501) when spawn.EnvironmentBlend == "Rain" => "Gate 2 · Rain",
            (30866, 620501) when spawn.EnvironmentBlend == "Thunder" => "Gate 2 · Thunder",
            (30866, 620501) => "Gate 2 · Clear",
            (37512, 485300) when spawn.EnvironmentBlend == "Light" => "Distorted space",
            (37512, 485300) => "Main platform",
            (37512, 485325) when spawn.Platform == ArenaPlatform.SplitA => "Split platform A",
            (37512, 485325) when spawn.Platform == ArenaPlatform.SplitB => "Split platform B",
            (37512, 485324) when spawn.Platform == ArenaPlatform.Intact => "Phase 3 · Intact",
            (37512, 485324) when spawn.Platform == ArenaPlatform.Inner => "Phase 3 · Inner ring",
            (37512, 485324) when spawn.Platform == ArenaPlatform.Centre => "Phase 3 · Centre",
            (37522, 485501) => "Phase 1",
            (37522, 485502) => "Phase 2",
            (37522, 485540) => "Phase 3 · Centre",
            (37522, 485505) => $"Phase 3 · Side ({spawn.Facing:0}°)",
            (37551, 460000) => "Serca",
            (37551, 460050) => "Corvus Tul Rak",
            (37502, 485080) => "Garden",
            (37502, 485081) => "Giant form",
            (37502, 485082) => "Underground",
            (37072, 480902) => "Gate 2",
            (37072, 480903 or 480956) => "Gate 3",
            (37072, 480904) => "Gate 3 Hard · Hidden phase",
            (37094, 480813) => "Gate 5 (legacy)",
            (37091, 480815) => "Raid intro",
            (37094, 480814) => "Gate 6 (original)",
            (37094, _) => "Final gates (legacy)",
            (37092, _) => "Middle gates (legacy)",
            _ => null
        };
        return detail is null ? zone : $"{zone} · {detail}";
    }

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
        var others = platforms.Where(a => a.Environment != home.Environment && a.Pieces == home.Pieces
                && Math.Abs(a.Size - home.Size) <= home.Size * .01f
                && Vector3.Distance(Centre(a), Centre(home)) > home.Size)
            .Select(a => spawn with { Origin = Centre(a) + offset }).Distinct().ToArray();
        // Land of Death and Order has matching gold and ruined floor25
        // assemblies. Keep the deployment offset on both. The second one
        // has its own light volume, Kismet layers and surface instances.
        if (spawn is { ZoneId: 37545, NpcId: 486301 } && others.Length == 1 &&
            home is { Pieces: 14, Size: > 95 and < 99 } && Math.Abs(others[0].Origin.Y - spawn.Origin.Y) < .1f)
            others[0] = others[0] with { Platform = ArenaPlatform.Ruined };
        return others;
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

    // The last Astalgia room stores the intact floor in a cinematic level. There
    // are several copies one storey apart. Require all nine distinct pieces in
    // their authored order at the deployment height before using any of them.
    public static int[] AstalgiaFloor(Vector3 spawn, IReadOnlyList<(string Key, int Material, Matrix4x4 Transform)> parts)
    {
        const string prefix = "bg_rad_abrelshud_e.bg_rad_abrelshud_floor18";
        const float side = 10.24f;
        var keys = Enumerable.Range(0, 9).Select(i => prefix + (i == 0 ? "" : ((char)('a' + i - 1)).ToString()) + "_sm").ToArray();
        var centres = parts.Where(p => p.Key.Equals(keys[4], StringComparison.OrdinalIgnoreCase) &&
            Vector3.DistanceSquared(p.Transform.Translation + Vector3.UnitY * (side / 2), spawn) < 1 &&
            Math.Abs(p.Transform.Translation.Y + side / 2 - spawn.Y) < .1f).Take(2).ToArray();
        if (centres.Length != 1) return [];
        var (_, material, transform) = centres[0];
        if (Vector3.DistanceSquared(Vector3.TransformNormal(Vector3.UnitY, transform), Vector3.UnitY) > .0001f ||
            Math.Abs(transform.GetDeterminant() - 1) > .001f) return [];
        var found = new int[9];
        for (var i = 0; i < keys.Length; i++)
        {
            var origin = Vector3.Transform(new Vector3(i / 3 - 1, 0, 1 - i % 3) * side, transform);
            var candidates = parts.Index().Where(p => p.Item.Material == material &&
                p.Item.Key.Equals(keys[i], StringComparison.OrdinalIgnoreCase) &&
                Vector3.DistanceSquared(p.Item.Transform.Translation, origin) < .0025f &&
                p.Item.Transform with { Translation = transform.Translation } == transform).Take(2).ToArray();
            if (candidates.Length != 1) return [];
            found[i] = candidates[0].Index;
        }
        return found;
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
            if (npc > 0 && origin.LengthSquared() < 1e10f)
                placements.Add(new(zone, npc, origin) { Facing = (Int(data[16..]) & 65535) * (360f / 65536) });
        }
        return placements;
    }
}
