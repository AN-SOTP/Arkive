using System.Numerics;
using Arkive.Core.BossAttacks;
using Arkive.Core.Discovery;
using Arkive.Core.Mods;
using Arkive.Core.Skills;

namespace Arkive.SmokeTests;

/// <summary>Boss Attacks: a monster action's hits, warnings and stage moves, its projectiles, and readable titles.</summary>
internal static class BossAttackSmokeTests
{
    public static IReadOnlyList<SmokeTestCase> Cases { get; } =
    [
        new("boss arenas prefer the legacy Gate 5 fight over the intro and raid spawns over practice", TestArenaOrder),
        new("boss snapshots apply combat layer events to lights and meshes without modifying the map", TestArenaLayers),
        new("prefers the placed boss over its detached parts and keeps guardian cameos separate", TestPlacedLook),
        new("reads placed breakables using deployment coordinates and exact prop models", TestArenaProps),
        new("boss arena placements validate the zone, actor names, coordinates and NPC count", TestArena),
        new("Aegir requires opposing rooms, centred footprints and complete platform bands", TestAegir),
        new("Palace and Ivory Tower floors require a complete local stage", TestStageFloors),
        new("Astalgia selects the complete nine-tile floor at the final boss, excluding lower copies", TestAstalgia),
        new("Final Day assembles one intact platform from the two fractured floor sets", TestFinalDay),
        new("boss arena platform sections require all four distinct rotations at one origin", TestPlatform),
        new("boss arena alternates preserve spawn offsets and require matching geometry in different lighting", TestAlternates),
        new("boss attacks read a monster action's hits, ground warnings and conditional stage moves", TestAttack),
        new("boss attacks only launch explosions enabled for a damage check outcome", TestEnabledEffects),
        new("particle playback skips disabled takes and reads socketed effect meshes", TestParticlePlayback),
        new("direct hits and warnings rotate independently when a pattern reuses a skill row", TestActionTurns),
        new("timed moves use the stage's recorded destination, including backward jumps", TestStageLinks),
        new("boss attack status and area tests include a bounded no-match branch", TestBranchFallback),
        new("boss attack variants keep their own branch targets and Just Guard warnings", TestVariants),
        new("boss attack Nightmare warnings preserve modes and only copy matching casts", TestNightmareWarnings),
        new("boss attack difficulty evidence separates names, changes and unknown modes", TestDifficulties),
        new("boss attacks read a projectile's timers, repeats and flight and place its hits where it lands", TestProjectile),
        new("boss attacks place timed nested particle systems in the projectile frame", TestProjectileEffects),
        new("boss attack titles put the developers' Korean names into English", TestTitles),
        new("a monster's look gives each socketed part its socket and its own animations", TestLookParts),
    ];

    private static void TestAstalgia()
    {
        var centre = Matrix4x4.CreateRotationY(MathF.PI / 2) * Matrix4x4.CreateTranslation(865.31f, 615.04f, 932.48f);
        var spawn = new Vector3(864.96f, 620.15f, 932.32f);
        var tiles = new List<(string Key, int Material, Matrix4x4 Transform)>();
        foreach (var floor in new[] { -1, 0, -2 })
            for (var i = 0; i < 9; i++)
            {
                var tile = i == 0 ? "" : ((char)('a' + i - 1)).ToString();
                tiles.Add(($"bg_rad_abrelshud_e.bg_rad_abrelshud_floor18{tile}_sm", 3,
                    Matrix4x4.CreateTranslation(new Vector3(i / 3 - 1, floor, 1 - i % 3) * 10.24f) * centre));
            }
        Assert(BossArenas.AstalgiaFloor(spawn, tiles).SequenceEqual(Enumerable.Range(9, 9)), "wrong storey");
        tiles.Add(tiles[10]);
        Assert(BossArenas.AstalgiaFloor(spawn, tiles).Length == 0, "ambiguous tile");
        tiles.RemoveAt(tiles.Count - 1);
        tiles[10] = (tiles[10].Key, 3, tiles[11].Transform);
        Assert(BossArenas.AstalgiaFloor(spawn, tiles).Length == 0, "incomplete grid");
    }

    private static void TestFinalDay()
    {
        const string prefix = "bg_rad_kazeroth_n.bg_rad_kazeroth_floor";
        var transform = Matrix4x4.CreateScale(1, 2, 1) * Matrix4x4.CreateRotationY(.7f);
        var pieces = new List<(string, int, Matrix4x4)>();
        foreach (var (family, count) in new[] { (20, 26), (21, 10) })
        {
            pieces.Add(($"{prefix}{family}_sm", 7, transform));
            for (var i = 0; i < count; i++) pieces.Add(($"{prefix}{family}{(char)('a' + i)}_sm", 7, transform));
        }
        pieces.Insert(0, (prefix + "21b_sm", 9, transform));
        Assert(BossArenas.FinalDayFloor(pieces).SequenceEqual(Enumerable.Range(1, 38)), "picked mismatched floor");
        pieces[^1] = (pieces[^1].Item1, 7, transform * Matrix4x4.CreateTranslation(0, 3, 0));
        Assert(BossArenas.FinalDayFloor(pieces).Length == 0, "assembled an incomplete platform");
    }

    private static void TestStageFloors()
    {
        var origin = new BossPlacement(37022, 493604, new(100, 20, -200));
        var board = Enumerable.Range(0, 192).Select(i => ("palace.bg_rhd_palacedp_floor01e_sm", 0,
            Matrix4x4.CreateTranslation(origin.Origin + new Vector3(i % 12 * 1.28f, 0, i / 12 * 1.28f)))).ToArray();
        Assert(BossArenas.StageFloor(origin, board).Length == 192 && BossArenas.StageFloor(origin, board[..^1]).Length == 0,
            "the Queen's board was incomplete");
        board[1] = board[0];
        Assert(BossArenas.StageFloor(origin, board).Length == 0, "two checkerboard tiles occupied the same square");
        var pieces = Enumerable.Range(0, 43).Select(i => ($"scene.bg_cine_rhd_palacedp_floormeteo_sm{i:D2}", 0,
            Matrix4x4.CreateTranslation(origin.Origin - new Vector3(i % 5, i % 12, 0)))).ToArray();
        var bridge = origin with { NpcId = 493606 };
        Assert(BossArenas.StageFloor(bridge, pieces).Length == 43 &&
               BossArenas.StageFloor(bridge, [.. pieces, pieces[3]]).Length == 0 &&
               BossArenas.StageFloor(bridge with { ZoneId = 37091 }, pieces).Length == 0, "ambiguous meteor bridge");
        var ring = Enumerable.Range(0, 16).Select(i =>
        {
            var angle = (i % 8) * MathF.PI / 4;
            return (i < 8 ? "scene.bg_vol_itchaos_floor01d_damage01_sm" : "scene.bg_vol_itchaos_floor01e_sm", 0,
                Matrix4x4.CreateTranslation(origin.Origin + new Vector3(MathF.Cos(angle), 0, MathF.Sin(angle)) * 10.08f));
        }).ToArray();
        var tower = origin with { ZoneId = 37112, NpcId = 494831 };
        Assert(BossArenas.StageFloor(tower, ring).Length == 16 &&
               BossArenas.StageFloor(tower, ring[1..]).Length == 0, "unpaired tower sectors");
        ring[15] = ring[14];
        Assert(BossArenas.StageFloor(tower, ring).Length == 0, "tower caps did not match the ring");
    }

    private static void TestArenaLayers()
    {
        const string layer = "lv_kismet_layer_hidden_base";
        const string active = "lv_kismet_layer_hidden_snake";
        const string combat = "37502_confront_02_progress";
        var batch = new ZoneSceneBatch(0, [], new(0, 1)) { ActorLayer = layer };
        var lamp = new ZoneSceneLight([], [], [], 1, 1, 1, 0, 0, 1) { ActorLayer = layer };
        var scene = new ZoneMapScene(ZoneMapScene.CurrentVersion, "map", [], 0, [], [], [],
            [batch, batch with { Mesh = 1, ActorLayer = layer + "," + active }, batch with { Mesh = 2, ActorLayer = null }],
            [], [], 0, 3, 0)
        {
            Lights = [lamp, lamp with { ActorLayer = active }],
            LayerCommands = [new(combat, layer, false), new(combat, active, true), new("other", layer, true)]
        };
        var spawn = new BossPlacement(37502, 485082, Vector3.Zero);
        var filtered = BossArenas.CombatScene(scene, spawn);
        Assert(filtered.Batches.Select(b => b.Mesh).SequenceEqual([1, 2]) && filtered.Lights.Single().ActorLayer == active,
            "a transition mesh or light covered the encounter");
        Assert(scene.Batches.Count == 3 && scene.Lights.Count == 2 &&
               ReferenceEquals(scene, BossArenas.CombatScene(scene, spawn with { ZoneId = 123 })),
            "the full map or a different encounter lost a layer");
        var ambiguous = scene with { LayerCommands = [.. scene.LayerCommands, new(combat, layer, true)] };
        Assert(BossArenas.CombatScene(ambiguous, spawn) == ambiguous, "ambiguous layer visibility was inferred");
    }

    private static void TestAegir()
    {
        var main = new BossPlacement(37512, 485300, new(100, 0, 200)) { Facing = 225 };
        var centre = main with { NpcId = 485324, Origin = Vector3.Zero };
        var points = new List<BossPlacement> { main, centre, centre with { NpcId = 485330 } };
        foreach (var x in new[] { 800, 1700 })
        {
            var end = main with { NpcId = 485325, Origin = new(x, -13, 0) };
            points.Add(end);
            points.Add(end with { Facing = 45, Origin = end.Origin + new Vector3(-8, 0, 8) });
        }
        for (var i = 0; i < 8; i++)
        {
            var foot = centre with { NpcId = 485323, Facing = i * 45 };
            var extent = i % 2 == 0 ? 7.25f : 5.1f;
            points.Add(foot with { Origin = -extent * Vector3.TransformNormal(Vector3.UnitX, Matrix4x4.Transpose(foot.ToLocalRotation)) });
        }
        IReadOnlySet<long> ids = new HashSet<long> { 485300 };
        var spawns = BossArenas.EncounterPlacements(ids, points.AsEnumerable().Reverse().ToArray()).ToArray();
        ZoneMap map = new("egir", [new(37512, "egir", [])], []);
        var phases = BossArenas.RankLocations([map], spawns.ToLookup(p => p.ZoneId), new HashSet<long>());
        Assert(phases.Length == 7 && phases[0].spawn == main && phases[1].spawn.EnvironmentBlend == "Light" &&
            phases[2].spawn.Origin == new Vector3(1696, -13, 4) && phases[3].spawn.Origin == new Vector3(796, -13, 4) &&
            phases.Select(x => BossArenas.LocationName(x.map, x.spawn)).Distinct().Count() == 7, "lost Aegir stages");
        Assert(BossArenas.EncounterPlacements(ids, points[..^1]).Count() == 3 &&
            BossArenas.EncounterPlacements(ids, [.. points, points[4] with { Origin = Vector3.One }]).Count() == 2,
            "incomplete or ambiguous deployment markers");
        var parts = (from c in "defg" from i in Enumerable.Range(0, 4)
                     select ($"bg_rad_egir_a.bg_rad_egir_floor01{c}_sm", 3,
                         Matrix4x4.CreateRotationY((i * 2 + 1) * MathF.PI / 4))).ToArray();
        Assert(BossArenas.AegirFloor(phases[4].spawn, parts).Length == 16 &&
            BossArenas.AegirFloor(phases[5].spawn, parts).Length == 8 &&
            BossArenas.AegirFloor(phases[6].spawn, parts).Length == 0, "wrong Aegir ring");
        Assert(BossArenas.AegirFloor(phases[4].spawn, parts[1..]).Length == 0 &&
            BossArenas.AegirFloor(phases[4].spawn, [.. parts, parts[0]]).Length == 0,
            "overlapping or incomplete floor");
        parts[0].Item3.M11 = float.NaN;
        Assert(BossArenas.AegirFloor(phases[4].spawn, parts).Length == 0, "invalid ring transform");
    }

    private static void TestArenaOrder()
    {
        var ledge = new BossPlacement(37072, 480904, new Vector3(-188.85f, 25.79f, -230.52f)) { Facing = 225 };
        var duplicate = ledge with { Origin = ledge.Origin + new Vector3(.0001f, .217f, 0) };
        var ids = new HashSet<long> { 480904 };
        Assert(BossArenas.EncounterPlacements(ids, [duplicate, ledge]).SequenceEqual([ledge]), "duplicate Akkan ledge");
        Assert(BossArenas.EncounterPlacements(ids, [duplicate with { Facing = 90 }, ledge]).Count() == 2,
            "lost distinct deployment angle");
        var cube = new BossPlacement(37092, 480811, new(-735, .538f, -1133.63f));
        var above = cube with { Origin = cube.Origin + new Vector3(0, .066f, 0) };
        var cubeIds = new HashSet<long> { cube.NpcId };
        Assert(BossArenas.EncounterPlacements(cubeIds, [cube, above]).SequenceEqual([cube]) &&
            BossArenas.EncounterPlacements(cubeIds, [cube, above with { Facing = 90 }]).Count() == 2,
            "Astalgia cube duplicated or distinct angle lost");
        static ZoneMap Map(long zone) => new($"map{zone}", [new GameZone(zone, "map", [])], []);
        var sharedLevel = new ZoneMap("level", [new(37804, "Practice", []),
            new(37545, "Land of Death and Order", []), new(37512, "Reverberating Molten Cave", [])], []);
        var kazeros = new BossPlacement(37545, 486301, Vector3.Zero);
        Assert(BossArenas.LocationName(sharedLevel, kazeros) == "Land of Death and Order · Gold platform" &&
            BossArenas.LocationName(sharedLevel, kazeros with { Platform = ArenaPlatform.Ruined }) == "Land of Death and Order · Red platform" &&
            BossArenas.LocationName(sharedLevel, new(37512, 485300, Vector3.Zero)) == "Reverberating Molten Cave · Main platform" &&
            BossArenas.LocationName(sharedLevel, new(37804, 480545, Vector3.Zero)) == "Practice",
            "arena label used a boss name or the first zone instead of its deployment");
        BossPlacement[] placements = [new(37091, 480815, Vector3.Zero), new(37094, 480813, Vector3.One)];
        var choices = BossArenas.RankLocations([Map(37091), Map(37094)], placements.ToLookup(p => p.ZoneId),
            new HashSet<long> { 37094 });
        Assert(choices.Length == 2 && choices[0].spawn == placements[1] &&
            BossArenas.LocationName(choices[0].map, choices[0].spawn).Contains("Gate 5"), "intro before fight");
        placements = [new(37804, 480545, Vector3.Zero), new(37124, 480550, Vector3.One)];
        choices = BossArenas.RankLocations([Map(37804), Map(37124)], placements.ToLookup(p => p.ZoneId),
            new HashSet<long>());
        Assert(choices[0].spawn == placements[1], "practice before raid");
        placements = [new(37124, 480580, Vector3.Zero), new(37124, 480580, Vector3.Zero),
            new(37804, 480547, Vector3.One)];
        choices = BossArenas.RankLocations([Map(37124), Map(37804)], placements.ToLookup(p => p.ZoneId), new HashSet<long>());
        Assert(choices.Length == 3 && choices[0].spawn.EnvironmentEvent == "env_off" &&
            choices[1].spawn.EnvironmentEvent == "env_on" && choices[2].spawn.EnvironmentEvent == null &&
            choices[0].spawn.Origin == choices[1].spawn.Origin, "the two tar arena moods were merged or leaked");
        placements = [new(30866, 620501, Vector3.Zero), new(37121, 480406, Vector3.One)];
        choices = BossArenas.RankLocations([Map(30866), Map(37121)], placements.ToLookup(p => p.ZoneId), new HashSet<long>());
        Assert(choices.Select(c => c.spawn.EnvironmentBlend).SequenceEqual([null, "Light", "TonemapperScale", "Rain", "Thunder"]),
            "weather or lighting phases were merged or leaked");
        BossPlacement[] apeiron = [
            new(37522, 485502, new(-1934.676f, 117.14f, -1891.0472f)) { Facing = 225 },
            new(37522, 485540, new(-1934.676f, 116.89f, 1495.0326f)) { Facing = 225 },
            new(37522, 485541, new(-1934.676f, 116.89f, 1495.0326f)) { Facing = 225 },
            new(37522, 485505, new(-1928.524f, 116.89f, 1488.897f)) { Facing = 135 },
            new(37522, 485505, new(-1941.2511f, 116.89f, 1489.0533f)) { Facing = 45 },
            new(37522, 485505, new(-1941.0946f, 116.89f, 1501.7803f)) { Facing = 315 },
            new(37522, 485505, new(-1928.3676f, 116.89f, 1501.624f)) { Facing = 225 }
        ];
        var brel = new HashSet<long> { 485502, 485505 };
        var rooms = BossArenas.EncounterPlacements(brel, apeiron).ToLookup(p => p.ZoneId);
        choices = BossArenas.RankLocations([Map(37522)], rooms, new HashSet<long>());
        Assert(choices.Length == 6 && choices[0].spawn == apeiron[0] && choices[1].spawn == apeiron[1] &&
            choices.Select(c => BossArenas.LocationName(c.map, c.spawn)).Distinct().Count() == 6,
            "Phantom Apeiron lost a phase or an outer spawn");
        Assert(BossArenas.EncounterPlacements(brel, apeiron[..^1]).Count() == 4 &&
            BossArenas.EncounterPlacements(brel, [.. apeiron[..2], apeiron[2] with { Origin = Vector3.One }, .. apeiron[3..]]).Count() == 5,
            "inferred a centre from incomplete or conflicting phase markers");

        BossPlacement[] killineza = [new(37121, 480404, Vector3.Zero), new(37121, 480406, new(7,0,0)) { Facing = 195 },
            new(37121, 480407, new(0,1,35)) { Facing = 195 }];
        IReadOnlySet<long> actors = new HashSet<long> { 480406, 480407 };
        Assert(BossArenas.EncounterPlacements(actors, killineza).Single() == (killineza[1] with { Origin = Vector3.Zero }) &&
            BossArenas.EncounterPlacements(actors, killineza[1..]).Count() == 2, "Killineza centre or missing marker");
        var practice = killineza.Select(p => p with { ZoneId = 37817 }).ToArray();
        var corrected = BossArenas.EncounterPlacements(actors, [.. practice, .. killineza]).ToArray();
        var common = new ZoneMap("shared", [new(37121, "raid", []), new(37817, "practice", [])], []);
        choices = BossArenas.RankLocations([common], corrected.ToLookup(p => p.ZoneId), new HashSet<long>());
        Assert(corrected.Length == 2 && choices.Length == 2 &&
               choices.All(c => c.spawn.ZoneId == 37121 && c.spawn.Origin == Vector3.Zero) &&
               choices[1].spawn.EnvironmentBlend == "Light", "practice retained a copy over the abyss");
        Assert(BossArenas.EncounterPlacements(actors, [.. practice[1..], .. killineza]).Count() == 3,
            "used a different zone's Killineza marker");
        BossPlacement[] kragma = [new(37572, 460301, Vector3.Zero), new(37572, 460302, new(.03f,0,0)),
            new(37572, 460312, new(-45,0,0)), new(37572, 460312, new(5,22.5f,6)) { Facing = 225 }];
        actors = new HashSet<long> { 460312, 460316 };
        var cardinal = kragma[2] with { NpcId = 460316 };
        Assert(BossArenas.EncounterPlacements(actors, [..kragma, cardinal]).Single() == (kragma[3] with { Origin = Vector3.Zero }) &&
            BossArenas.EncounterPlacements(actors, [..kragma, cardinal with { Origin = Vector3.One }]).Count() == 2 &&
            BossArenas.EncounterPlacements(actors, kragma[1..]).Count() == 2, "Kragma ring or missing second anchor");
        placements = [new(30832, 634006, Vector3.Zero), new(37051, 42060001, Vector3.One)];
        choices = BossArenas.RankLocations([Map(30832), Map(37051)], placements.ToLookup(p => p.ZoneId),
            new HashSet<long> { 37051 });
        Assert(choices.Length == 2 && choices[0].spawn == placements[1], "Valtan raid lost to a temple copy");
        placements = [new(12325, 320109, Vector3.One), new(37562, 486801, Vector3.Zero)];
        choices = BossArenas.RankLocations([Map(12325), Map(37562)], placements.ToLookup(p => p.ZoneId), new HashSet<long>());
        Assert(choices.Length == 2 && choices[0].spawn == placements[1], "story placement before raid");
        foreach (var (field, npc, other, extra) in new (long, int, long, int)[]
        {
            (37042, 494408, 10591, 154190), (37012, 493213, 11152, 216030), (37022, 493605, 10191, 112001),
            (30802, 623031, 30865, 620504), (30806, 620285, 59072, 573706), (30803, 620145, 37101, 494550)
        })
        {
            placements = [new(other, extra, Vector3.Zero), new(field, npc, Vector3.One)];
            choices = BossArenas.RankLocations([Map(other), Map(field)], placements.ToLookup(p => p.ZoneId), new HashSet<long>());
            Assert(choices.Length == 2 && choices[0].spawn == placements[1], $"wrong dungeon or Guardian field for {npc}");
        }
    }

    private static void TestAlternates()
    {
        var spawn = new BossPlacement(9, 10, new Vector3(3, 1, -2));
        Arkive.Core.Discovery.ZoneSceneArena[] arenas =
        [
            new([0, 1, 0], 97, 14, 0), new([500, 2, 600], 97.2f, 14, 2),
            new([200, 1, 400], 97, 14, 0), new([300, 1, 300], 97, 15, 1),
            new([400, 1, 200], 99, 14, 1), new([2, 1, 4], 97, 14, 2)
        ];
        var ids = new HashSet<long> { 486101 };
        BossPlacement[] phases = [new(37543, 486101, Vector3.One), new(37543, 486121, Vector3.Zero),
            new(37543, 486122, Vector3.UnitX), new(37543, 486123, Vector3.UnitZ), new(37544, 486123, Vector3.UnitY)];
        Assert(BossArenas.EncounterPlacements(ids, phases).SequenceEqual(phases[1..4]), "Abyss Lord phase markers");
        Assert(BossArenas.EncounterPlacements(ids, phases[..3]).Single() == phases[0], "missing marker lost the recorded spawn");
        var choices = BossArenas.AlternatePlatforms(spawn, arenas);
        Assert(choices.Length == 1 && choices[0] == (spawn with { Origin = new Vector3(503, 2, 598) }), "incorrect alternate");
        Assert(BossArenas.AlternatePlatforms(spawn with { Origin = new Vector3(0, 4, 0) }, arenas).Length == 0, "unrelated floor");
        Assert(BossArenas.AlternatePlatforms(spawn, []).Length == 0, "missing arena");
        var death = spawn with { ZoneId = 37545, NpcId = 486301 };
        Assert(BossArenas.AlternatePlatforms(death, arenas)[0].Platform == ArenaPlatform.Default,
            "unrelated floor at a different height");
        arenas[1] = arenas[1] with { Centre = [500, 1, 600] };
        Assert(BossArenas.AlternatePlatforms(death, arenas).Single() ==
            (death with { Origin = new(503, 1, 598), Platform = ArenaPlatform.Ruined }), "lost the second Death Incarnate volume");
        var floor = new Vector3(-2, .8f, 3);
        Assert(BossArenas.CombatCentre(spawn, [(1, floor), (2, floor), (3, floor)]).Origin == new Vector3(-2, 1, 3), "shared floor centre");
        Assert(BossArenas.CombatCentre(spawn, [(1, floor), (1, floor)]) == spawn, "duplicate floor");
        Assert(BossArenas.CombatCentre(spawn, [(1, floor), (2, floor + Vector3.UnitY)]) == spawn, "other floor height");
    }

    private static void TestPlatform()
    {
        var sections = new[] { 1, 1, 3, 0, 2 }.Select(i => Matrix4x4.CreateRotationY(i * MathF.PI / 2) *
            Matrix4x4.CreateScale(-1, 1, 1)).ToArray();
        var quarters = BossArenas.PlatformQuarters(sections);
        Assert(quarters.Length == 4 && quarters.Distinct().Count() == 4 && !quarters.Contains(1), "duplicate platform section");
        Assert(BossArenas.PlatformQuarters(sections[..4]).Length == 0, "accepted missing platform section");
        sections[4].Translation = Vector3.UnitX;
        Assert(BossArenas.PlatformQuarters(sections).Length == 0, "combined different platform origins");
        sections[4] = Matrix4x4.CreateRotationY(2.9f) * Matrix4x4.CreateScale(-1, 1, 1);
        Assert(BossArenas.PlatformQuarters(sections).Length == 0, "accepted misaligned platform section");
    }

    private static void TestPlacedLook()
    {
        var raid = BossArenas.EncounterRank(new BossPlacement(37111, 494703, default));
        var boss = BossAttackGameData.ChooseBoss("MN_VORC_00", [
            new(494726, "Part", "broken", 6, 0), new(494727, "Part", "broken", 6, 0),
            new(283000, "Story", "story", 6, 0), new(494703, "Rakathus", "intact", 6, raid)]);
        Assert(boss.Model == "intact" && boss.Name == "Rakathus" && boss.OtherNames.Count == 2 &&
            boss.NpcIds.Count == 4, "deployed model lost to more numerous separated parts");
        var guardian = BossAttackGameData.ChooseBoss("Guardian", [
            new(1, "Guardian", "field", 7, 0), new(2, "Cameo", "raid", 6, raid)]);
        Assert(guardian.Model == "field", "lower grade cameo replaced a guardian");
        var tied = BossAttackGameData.ChooseBoss("shared", [
            new(914, "First", "first", 6, 0), new(33, "Second", "second", 6, 0)]);
        Assert(tied.Name == "First", "an arbitrary numeric ID reordered a tie outside the raids");
    }

    private static void TestArenaProps()
    {
        Assert(BossArenas.PropKey("EFDLProp_ITR_02306.ITR_02306") == "itr_02306.itr_02306_sk"
            && BossArenas.PropKey("EFDLProp_ITR_02306.ITR_02307") == null
            && BossArenas.PropKey("EFDLProp_ITR_0/306.ITR_0/306") == null, "inexact prop name");
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        writer.Write(1f);
        writer.Write(3);
        writer.Write(37051);
        writer.Write(37051);
        writer.Write(20);
        writer.Write("CEFDeployActor_Prop\0"u8);
        writer.Write(350f);
        writer.Write(-700f);
        writer.Write(200f);
        writer.Write(0);
        writer.Write(16384);
        writer.Write(new byte[24]);
        writer.Write(-2);
        writer.Write("A\0\0\0"u8);
        writer.Write(new byte[48]);
        writer.Write(1);
        writer.Write(375325);
        writer.Write(new byte[356]);
        var bytes = buffer.ToArray();
        var prop = BossArenas.PropPlacements(bytes, 37051).Single();
        Assert(prop.Id == 375325 && prop.World.Translation == new Vector3(3.5f, 2, -7) &&
            Vector3.Distance(Vector3.TransformNormal(Vector3.UnitX, prop.World), Vector3.UnitZ) < .001f, "prop transform");
        Assert(BossArenas.PropPlacements(bytes, 37052).Count == 0 &&
            BossArenas.PropPlacements(bytes.AsSpan(0, bytes.Length - 1), 37051).Count == 0, "wrong zone or short prop");
    }

    private static void TestArena()
    {
        static byte[] Record(int count, int actors = 1, float x = 150)
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write(1f);
            writer.Write(3);
            writer.Write(999);
            writer.Write(999);
            writer.Write(19);
            writer.Write("CEFDeployActor_NPC\0"u8);
            writer.Write(x);
            writer.Write(-200f);
            writer.Write(300f);
            writer.Write(0);
            writer.Write(-24576); // Signed yaw of 225 degrees, as on Lord of Kartheon.
            writer.Write(new byte[24]);
            writer.Write(count);
            if (count == -2) writer.Write("A\0\0\0"u8);
            if (count == 2) writer.Write("A\0"u8);
            writer.Write(new byte[48]);
            writer.Write(actors);
            writer.Write(1001);
            return stream.ToArray();
        }

        foreach (int count in new[] { 0, -2, 2 })
        {
            var data = Record(count);
            var location = BossArenas.Parse(data, 999).Single();
            Assert(location.NpcId == 1001 && location.ZoneId == 999 &&
                location.Origin == new Vector3(1.5f, 3, -2), "wrong actor or viewer-space position");
            Assert(location.Facing == 225 &&
                Vector3.Distance(Vector3.TransformNormal(Vector3.Normalize(new Vector3(-1, 0, -1)), location.ToLocalRotation),
                    Vector3.UnitX) < .00001f, "the arena does not face the same way as the attack");
            var relative = new BossSpot(50, -300, 350, 45).RelativeTo(location);
            Assert(Math.Abs(relative.X - MathF.Sqrt(20000)) < .001f && Math.Abs(relative.Y) < .001f &&
                relative.Z == 50 && relative.Facing == 180, "fixed world spot shifted away from its platform");
            Assert(BossArenas.Parse(data, 998).Count == 0, "accepted another zone's placement");
            for (int end = 0; end < data.Length; end++)
                Assert(BossArenas.Parse(data.AsSpan(0, end), 999).Count == 0, "accepted truncated placement");
        }
        var badName = Record(-2);
        using var points = new MemoryStream();
        using var writer = new BinaryWriter(points);
        writer.Write(Record(0).AsSpan(0, 16));
        void Point(int group)
        {
            writer.Write(20);
            writer.Write("CEFDeployActor_Spot\0"u8);
            writer.Write(100f);
            writer.Write(-200f);
            writer.Write(300f);
            writer.Write(0);
            writer.Write(16384);
            writer.Write(new byte[24]);
            writer.Write(-2);
            writer.Write("A\0\0\0"u8);
            foreach (var value in new[] { 171, group, 1, 0, 1, 0 }) writer.Write(value);
        }
        Point(14);
        Point(13);
        Point(13);
        var spotData = points.ToArray();
        var spots = BossArenas.ParseSpots(spotData, 999);
        Assert(spots.Count == 1 && spots[14] == new BossSpot(100, -200, 300, 90), "incorrect or ambiguous arena point");
        Assert(BossArenas.ParseSpots(spotData, 998).Count == 0, "arena point from wrong zone");
        for (var end = 0; end < 116; end++)
            Assert(BossArenas.ParseSpots(spotData.AsSpan(0, end), 999).Count == 0, "accepted truncated point");
        badName[16 + 23 + 51] = 1;
        foreach (var invalid in new[] { badName, Record(int.MinValue), Record(0, 2), Record(0, x: float.NaN) })
            Assert(BossArenas.Parse(invalid, 999).Count == 0, "accepted ambiguous or malformed placement");
    }

    private sealed class Writer
    {
        private readonly MemoryStream _stream = new();
        private readonly BinaryWriter _writer;

        public Writer() => _writer = new BinaryWriter(_stream);

        public Writer Text(string value) { _writer.Write(value.Length + 1); _writer.Write(Encoding.ASCII.GetBytes(value)); _writer.Write((byte)0); return this; }

        public Writer Wide(string value) { _writer.Write(-(value.Length + 1)); _writer.Write(Encoding.Unicode.GetBytes(value)); _writer.Write((short)0); return this; }

        public Writer Zeros(int count) { _writer.Write(new byte[count]); return this; }

        public Writer Ints(params int[] values) { foreach (var value in values) _writer.Write(value); return this; }

        public Writer Floats(params float[] values) { foreach (var value in values) _writer.Write(value); return this; }

        // A notify's 40-byte header: its start at 16 and its length at 24.
        public Writer Notify(string kind, float start, float length) => Text("CEFActionNotify_" + kind).Zeros(12).Ints(1).Floats(start, 0, length).Zeros(12);

        // A combat notify's name, 44 bytes after its class, and its values after a 100.
        public Writer Combat(string kind, float start, float length, params int[] values) =>
            Notify(kind, start, length).Zeros(4).Text("notify").Ints([100, .. values]).Zeros(8);

        public byte[] Bytes => _stream.ToArray();
    }

    private static readonly IReadOnlyDictionary<long, BossHit> Hits = new Dictionary<long, BossHit>
    {
        [430630601] = new(430630601, 1, BossHitKind.Damage, 31320, 0, new BossHitArea(BossAreaShape.Fan, 900, 0, 90, 0, 0, 90, 0), 5),
        [430630605] = new(430630605, 1, BossHitKind.Damage, 43500, 0, new BossHitArea(BossAreaShape.Fan, 600, 0, 135, 0, 0, 67, 0), 6),
        [430630314] = new(430630314, 12, BossHitKind.Projectile, 430630311, 430630311, new BossHitArea(BossAreaShape.None, 0, 0, 0, 0, 500, 90, 0), 1),
        [430630312] = new(430630312, 2, BossHitKind.Damage, 13050, 0, new BossHitArea(BossAreaShape.Circle, 100, 0, 0, 200, 0, 0, 0), 5),
    };

    private static void TestDifficulties()
    {
        var boss = new BossEntry("Test", "MN_TEST", "Model", 6, [10]);
        var hit = Hits[430630601];
        BossAttack attack = new(12, "attack", "attack", null,
            [new(0, "Stage", 1, null, [new("hit", 0, 1) { Hit = hit, Modes = [0, 4] }])]);
        BossDifficultyIndex.Rule[] rules =
        [
            new(10, 12, 1, 2, 0, hit.Id, 401),
            new(10, 12, 1, 5, 2, hit.Id, 402),
            new(10, 12, 2, 5, 3, 0, 0),
            new(10, 12, 1, 0, 0, 987, 403),
            new(11, 12, 2, 1, 0, 0, 0),
        ];
        var index = new BossDifficultyIndex(rules, [(10, "Hell")]);
        var entries = index.Catalogue(boss, [attack, attack with { Id = 13, Name = "스킬_헬전용" },
            attack with { Id = 14, Name = "스킬_하드노멀" }, attack with { Id = 15, Name = "헬파이어" }]);
        Assert(entries[0].Difficulties is [{ Mode: "Extreme Hard", Evidence: "rule" }, { Mode: "Extreme Normal", Evidence: "variant" },
            { Mode: "Hell", Evidence: "variant" }], "wrong NPC, rank, hit or difficulty");
        Assert(entries[1].Difficulties is [{ Mode: "Hell", Evidence: "exclusive" }] &&
            entries[2].Difficulties is [{ Mode: "Hard", Evidence: "label" }, { Mode: "Normal", Evidence: "label" }] &&
            entries[3].Difficulties.Count == 0, "classified a warning or an unrelated word");
        Assert(BossAttackTitles.Read("스킬38_차원 가르기_호겁").Title.Contains("dimensional cleave") &&
            BossAttackTitles.Read("스킬40번_서리 바람 후 폭발_호겁").Title.Contains("frost wind then explosion"),
            "translated a compound attack in the wrong order");
        var unknown = new BossDifficultyIndex(rules, [(10, "Hell"), (10, "Nightmare")]);
        var exclusive = index.Catalogue(boss, [attack with { Id = 16, Name = "하드_전용" },
            attack with { Id = 17, Name = "익스트림_하드_전용" }, attack with { Id = 18, Name = "익스트림 노말 난이도" }]);
        Assert(exclusive[0].Difficulties is [{ Mode: "Hard", Evidence: "exclusive" }] &&
            exclusive[1].Difficulties is [{ Mode: "Extreme Hard", Evidence: "exclusive" }] &&
            exclusive[2].Difficulties is [{ Mode: "Extreme Normal", Evidence: "label" }], "split a compound difficulty name");
        Assert(unknown.Catalogue(boss, [attack]).Single().Difficulties.Count == 2, "assumed a reused mode number");
        foreach (var (file, id, name) in new (string, int, string)[]
        {
            ("MN_KZAY_00", 4299912, "40_에기르_기원참 던지기(호겁 분신용)"),
            ("MN_KZAY_00", 4299908, "46_에기르_가드 내려치기_대기"),
            ("MN_CUAS_03", 4275244, "스킬16_환영과 프로켈_그로기_호겁"),
            ("MN_CUAS_05", 4275361, "스킬4_그로기_스킬38번 전용"),
            ("MN_KZAN_00", 4285596, "스킬 61번_강력한 좌우측 내려치기_3지파"),
            ("MN_CNCT_00", 4301347, "카제로스_12번_가짜카운터_호겁"),
            ("MN_CNCU_00", 4300086, "50_카제로스 최종_관통찌르기")
        })
        {
            var pattern = attack with { Id = id, Name = name };
            Assert(index.Catalogue(boss with { ActionFile = file }, [pattern]).Single().Difficulties
                .Any(d => d is { Mode: "Extreme", Evidence: "candidate" }), $"missing Extreme candidate {file} {id}");
            Assert(index.Catalogue(boss with { ActionFile = "MN_CNCS_00" }, [pattern]).Single().Difficulties
                .All(d => d.Mode != "Extreme"), "Gate 1 included in a Gate 2 event");
        }
        var centre = attack with { Id = 4299910, Name = "16_에기르_승룡봉_중앙 돌진용" };
        Assert(index.Catalogue(boss with { ActionFile = "MN_KZAY_00" }, [centre]).Single().Difficulties.Count == 0,
            "treated the shared centre charge as an Extreme addition");
        var overlap = new BossDifficultyIndex([new(10, 0, 1, 5, 2, hit.Id, 401), new(10, 12, 2, 5, 2, 0, 0)], []);
        Assert(overlap.Catalogue(boss, [attack]).Single().Difficulties is [{ Evidence: "rule" }],
            "a shared effect obscured a direct skill rule");
        var shadow = new BossDifficultyIndex([new(10, 0, 1, 0, 0, hit.Id, 99), new(10, 0, 1, 1, 0, hit.Id, 77)], [(10, "Nightmare")]);
        Assert(shadow.Catalogue(boss, [attack]).Single().Difficulties.Any(d => d is { Mode: "Nightmare", Evidence: "candidate" }),
            "missed a possible base effect");
    }

    private static void TestEnabledEffects()
    {
        int[] ids = [430003407, 430003451, 430003452, 430003453];
        for (var mask = 0; mask < 8; mask++)
        {
            var writer = new Writer().Text("CEFActionObject").Ints(0, 4300084).Wide("Fusion").Zeros(20)
                .Ints(1, 1, 1).Text("CEFActionStage").Zeros(48).Text("Main").Floats(2, 1).Zeros(28).Ints(-1)
                .Zeros(12).Ints(5).Notify("Anim", 0, 2).Text("Anim").Zeros(8).Text("Cast").Zeros(24);
            var expected = new List<long>();
            for (var i = 0; i < ids.Length; i++)
            {
                var enabled = i == 0 || (mask & (1 << (i - 1))) != 0;
                if (enabled) expected.Add(ids[i]);
                writer.Text("CEFActionNotify_Effect").Zeros(12).Ints(enabled ? 1 : 0).Floats(0, 0, .1f)
                    .Ints(0, 1, 0, 0).Text("notify").Ints(100, 1, 1, ids[i]).Zeros(8);
            }
            var actions = SkillActionReader.Read(writer.Bytes);
            Assert(actions.Single().Notifies.Count() == 5, "lost the source notify order");
            Assert(BossAttackReader.References(actions).Hits.SetEquals(expected), "loaded a disabled effect");
            var attack = BossAttackReader.Read(actions, id => Hits[430630314] with { Id = id }, _ => null, _ => null).Single();
            Assert(attack.Stages.Single().Events.Where(e => e.Kind == "projectile").Select(e => e.Hit!.Id).SequenceEqual(expected),
                $"wrong fusion explosions for failure mask {mask}");
        }
    }

    private static void TestNightmareWarnings()
    {
        var writer = new Writer().Text("CEFActionObject").Ints(0, 4306515).Wide("grab").Zeros(20);
        void Stage(string animation, int count) =>
            writer.Text("CEFActionStage").Zeros(48).Text("Main").Floats(2, 1).Zeros(28).Ints(-1).Zeros(12).Ints(count)
                .Notify("Anim", 0, 2).Text("Anim").Zeros(8).Text(animation).Zeros(24);

        writer.Ints(3, 1, 1);
        Stage("Cast", 2);
        writer.Combat("Effect", 1, .1f, 1, 1, 430630601).Ints(1, 2, 1);
        Stage("Cast", 3);
        writer.Notify("PlayDecalEffect", .3f, .7f).Zeros(4).Text("notify").Ints(100, 6002).Zeros(56)
            .Ints(430630601).Zeros(24).Ints(2, 0, 4);
        writer.Combat("Effect", 1, .1f, 1, 1, 430630601).Ints(1, 3, 1);
        Stage("Different", 2);
        writer.Combat("Effect", 1, .1f, 1, 1, 430630601);
        var bytes = NightmareWarnings.Build(writer.Bytes);
        var stages = SkillActionReader.Read(bytes).Single().Stages;
        Assert(stages[0].Notifies.Single(n => n.Decal != null) is { Start: .3f, Decal.Modes: [2] } &&
            stages[1].Notifies.Single(n => n.Decal != null).Decal!.Modes is [0, 4, 2] &&
            stages[2].Notifies.All(n => n.Decal == null), "warning leaked between casts or difficulties");
        Assert(stages.All(s => s.Notifies.Single(n => n.SkillEffectId == 430630601).Start == 1), "hit changed");
        Assert(NightmareWarnings.Build(bytes).SequenceEqual(bytes), "repeated application changed warnings");
    }

    private static void TestVariants()
    {
        var writer = new Writer().Text("CEFActionObject").Ints(0, 4306516).Wide("wings").Zeros(20);
        void Stage(int next) =>
            writer.Text("CEFActionStage").Zeros(48).Text("Main").Floats(2, 1).Zeros(28).Ints(next).Zeros(16)
                .Notify("Anim", 0, 2).Text("Anim").Zeros(8).Text("Cast").Zeros(24);

        writer.Ints(2, 1, 1);
        Stage(-1);
        writer.Combat("Effect", 1, .1f, 1, 1, 430630601);
        writer.Combat("MonsterMoveNextStageConditionChangeTarget", 1.5f, .1f, 100, 2, 1, 0);
        writer.Ints(1, 3, 3);
        Stage(1);
        Stage(-1);
        writer.Combat("MonsterMoveNextStageConditionChangeTarget", .3f, .1f, 100, 2, -1, 2);
        Stage(-1);
        writer.Combat("PlayDecalEffect", 0, 1, 6002, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 430630601, 0, 0, 0, 0, 0, 0, 0);
        var attack = BossAttackReader.Read(SkillActionReader.Read(writer.Bytes), id => Hits.GetValueOrDefault(id),
            _ => ("저스트 가드 전용데칼", "FanShape"), _ => null).Single();
        Assert(attack.VariantStarts is [0, 1] && attack.Stages[0].Events.First().Warned == false, "variants shared warnings");
        Assert(attack.Stages[0].Exit?.Stages is [BossAttackEvent.EndVariant, 0], "branch crossed into the next variant");
        Assert(attack.Stages[1].Exit?.Stages is [2] && attack.Stages[2].Exit?.Stages is [-1, 3] &&
            attack.Stages[3].Events.Single().JustGuard, "missed the second variant's guard");
        Stage(-1);
        Assert(SkillActionReader.Read(writer.Bytes).Single().VariantStarts is [0], "trusted invalid variant counts");
    }

    private static void TestStageLinks()
    {
        var writer = new Writer().Text("CEFActionObject").Ints(0, 4265112).Wide("cast").Zeros(32);
        void Stage(string clip, float duration, int next) =>
            writer.Text("CEFActionStage").Zeros(48).Text("Main").Floats(duration, 1).Zeros(28).Ints(next).Zeros(16)
                .Notify("Anim", 0, duration).Text("Anim").Zeros(8).Text(clip).Zeros(24);

        Stage("Att_Battle_4_01", 1.2f, 2);
        writer.Combat("MonsterMoveNextStage", 1.1f, 0);
        Stage("Att_Battle_4_02", 1.5f, -1);
        writer.Combat("Effect", .1f, .2f, 1, 1, 430630314);
        Stage("Att_Battle_4_03", 3.4f, 1);
        writer.Combat("MonsterMoveNextStage", 3f, 0);
        Stage("alternate", 1, 99);
        Stage("loop", 1, 0);
        var attack = BossAttackReader.Read(SkillActionReader.Read(writer.Bytes), id => Hits.GetValueOrDefault(id),
            _ => null, _ => null).Single();
        var stages = attack.Stages;
        Assert(stages[0] is { End: 1.1f, Exit.Stages: [2] } && stages[0].Events.Count == 1, "lost the windup or its start time");
        Assert(stages[2] is { End: 3f, Exit.Stages: [1] } &&
            stages[1].Exit is null && stages[1].Events[0] is { Kind: "projectile", Start: .1f },
            "lost the release motion or changed the launch time");
        Assert(stages.Skip(3).All(stage => stage.Exit is null), "continued into an alternate, invalid stage or loop");
    }

    private static void TestBranchFallback()
    {
        var w = new Writer().Text("CEFActionObject").Ints(0, 4300084).Wide("branch").Zeros(20).Ints(2, 1, 1);
        void Stage(int target) => w.Text("CEFActionStage").Zeros(48).Ints(0).Floats(2, 1).Zeros(28).Ints(target).Zeros(16)
            .Notify("Anim", 0, 2).Text("Anim").Zeros(8).Text("Cast").Zeros(24);
        Stage(1);
        w.Combat("MonsterMoveNextStage", 1f, 0);
        w.Ints(1, 5, 5);
        Stage(-1);
        w.Combat("MonsterMoveNextStageConditionMultipleStatusEffect", .5f, 0,
            2, 0, 430004854, 1, 0, 100, 1, 0, 430004855, 1, 0, 100, 2, 3);
        Stage(-1);
        w.Combat("MonsterMoveNextStageConditionMultipleCheckArea", .5f, 0,
            1, 0, 1, 0, 20, 60, 0, 1500, 0, 0, 0, 0, 0, 2, 4);
        Stage(-1);
        w.Combat("MonsterMoveNextStageConditionMultipleStatusEffect", .5f, 0, 1, 0, 430004856, 1, 0, 100, 4, 99);
        Stage(1);
        w.Combat("MonsterMoveNextStage", .75f, 0);
        Stage(-1);
        var stages = BossAttackReader.Read(SkillActionReader.Read(w.Bytes), _ => null, _ => null, _ => null).Single().Stages;
        Assert(stages[0].Exit?.Stages is [] && stages[3].Exit is { Stages: [5], HasFallback: false },
            "a malformed destination crossed a variant or discarded valid choices");
        Assert(stages[1].Exit is { Stages: [2, 3, 4], HasFallback: true } &&
            stages[2].Exit is { Stages: [3, 5], HasFallback: true }, "lost the no-match branch");
        Assert(stages[4] is { Duration: 2f, End: .75f, Exit.Stages: [2] },
            "unnamed stage lost its variant-local destination");
    }

    private static void TestParticlePlayback()
    {
        var writer = new Writer()
            .Text("CEFActionObject").Ints(0, 1001).Wide("Scythe").Zeros(32)
            .Text("CEFActionStage").Zeros(48).Text("Main").Floats(3, 1).Zeros(40)
            .Notify("Anim", 0, 3).Text("Anim").Zeros(8).Text("Cast").Zeros(24)
            .Notify("PlayParticleEffect", .5f, 1).Text("ParticleSystem'FX_Test.Group.Mist'").Zeros(128)
            .Text("CEFActionNotify_PlayParticleEffect").Zeros(16).Floats(2, 0, 8).Zeros(12)
            .Text("ParticleSystem'FX_Test.Group.Disabled'").Zeros(128)
            .Notify("PlayCameraParticleEffect", .5f, 4).Text("ParticleSystem'FX_Test.Group.Camera'").Zeros(128);
        void Mount(float scale) => writer.Notify("PlaySkeletalMesh", 0, 3).Zeros(24)
            .Text("SkeletalMesh'MN_Test.Mesh.WP_Test_SK'").Text("AnimSet'MN_Test.Ani.WP_Test_R_Ani'")
            .Zeros(12).Text("Cast").Floats(1, 0, 0).Ints(1, 0, 1, 1).Zeros(24).Floats(scale, 1, 1).Zeros(12).Text("WP_1").Zeros(12);
        Mount(1);
        Mount(2);
        writer.Notify("PlaySkeletalMesh", 0, 3).Text("SkeletalMesh'MN_Test.Mesh.WP_Test_SK'");
        var action = SkillActionReader.Read(writer.Bytes).Single();
        Assert(action.ParticleSystems.Count() == 3 && action.Notifies.Where(n => n.IsPlaybackParticle).ToArray()
            is [{ ParticlePath: "FX_Test.Group.Mist" }], "a disabled or camera cue entered playback or an editor record was lost");
        var mounts = action.Notifies.Where(n => n.Mount != null).Select(n => n.Mount!.Value).ToArray();
        Assert(mounts is [{ Clip: "Cast", Weapon: { BattleSocket: "WP_1", Mesh.Object: "WP_Test_SK", AnimSetName: "WP_Test_R_Ani" } }],
            "a socketed animation lost its owner or accepted a scaled or incomplete mesh");
        var attack = BossAttackReader.Read([action], _ => null, _ => null, _ => null).Single();
        Assert(attack.Stages.Single().VisualEnd == 1.5f, "a disabled or camera cue extended the attack");
    }

    private static void TestActionTurns()
    {
        var data = new Writer()
            .Text("CEFActionObject").Ints(0, 4104007).Wide("Branch").Zeros(32)
            .Text("CEFActionStage").Zeros(48).Text("Main").Floats(3, 1).Zeros(40)
            .Notify("Anim", 0, 3).Text("Anim").Zeros(8).Text("Att_Battle_15_01").Zeros(24)
            .Combat("PlayDecalEffect", 0, 1, 2001, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 410400701, 315, 0, 0, 0, 0, 0, 1, 4)
            .Combat("Effect", 1, .1f, 1, 1, 410400701, -45)
            .Combat("Effect", 2, .1f, 1, 1, 410400701, 45)
            .Combat("Effect", 2.5f, .1f, 1, 1, 410400701, int.MaxValue)
            .Bytes;
        var row = new BossHit(410400701, 2, BossHitKind.Damage, 1, 0, new(BossAreaShape.Fan, 2000, 0, 110, 200, 0, 45, 0), 5);
        var stage = BossAttackReader.Read(SkillActionReader.Read(data), _ => row, _ => null, _ => null).Single().Stages.Single();
        var cast = BossAttackGround.Shapes(stage);
        Assert(cast is [{ Kind: "warning", Angle: 360 }, { Angle: 0 }, { Angle: 90 }, { Angle: 45 }] &&
            Math.Abs(cast[2].X) < .001 && Math.Abs(cast[2].Y - 200) < .001 && row.Area.OffsetAngle == 45,
            "a per-cast turn changed the base row, lost the row angle or failed to rotate the offset");
        Assert(stage.Events.Where(e => e.Kind == "hit").ToArray() is
            [{ Warned: true, Modes: [4] }, { Warned: false }, { Warned: false }],
            "a warning for one spoke leaked onto the others or missed an equivalent angle");

        var circle = row with { Area = row.Area with { Shape = BossAreaShape.Circle, OffsetX = 0 } };
        var all = BossAttackReader.Read(SkillActionReader.Read(data), _ => circle, _ => null, _ => null).Single();
        Assert(all.Stages.Single().Events.Where(e => e.Kind == "hit").All(e => e.Warned == true),
            "turns separated identical centred circles");
    }

    private static void TestAttack()
    {
        var data = new Writer()
            .Text("CEFActionObject").Ints(0, 4306306).Wide("벨가르딘_6번_갈래 망토").Zeros(32)
            .Text("CEFActionStage").Zeros(48).Text("Main").Floats(3.5f, 1).Zeros(40)
            .Notify("Anim", 0, 3.5f).Text("Anim").Zeros(8).Text("Att_Battle_6_01").Zeros(24)
            .Combat("Effect", 2.35f, 0.1f, 1, 1, 430630601)
            .Combat("HidePawn", 0, 1.5f, 1, 0, 0, 1, 0, 0, 0, 0, 3, 9, 0, 9, 1, 9, 2)
            .Combat("HidePawn", 1.5f, 2, 0, 0, 0, 1, 0, 0, 0, 0, 2, 8, 3, 9, 0)
            .Combat("HidePawn", 2, 1, 1, 0, 0, 1, 0, 0, 0, 0, 4, 9, 2)
            .Combat("HidePawn", 2.2f, 1.2f, 1, 0, 1, 1, 1, 0, 0, 0, 0)
            // A hit the developers left a note on: the note comes before the notify's name.
            .Notify("Effect", 1f, 0.1f).Wide("메모").Text("Notify").Ints(100, 1, 1, 430630605).Zeros(8)
            .Combat("MonsterMoveNextStageConditionChangeTarget", 3.2f, 0.1f, 100, 2, 1, 2)
            .Text("CEFActionStage").Zeros(48).Text("StageName").Floats(2.8f, 1).Zeros(40)
            .Notify("Anim", 0, 2.8f).Text("Anim").Zeros(8).Text("Att_Battle_6_02").Zeros(24)
            // A warning ends with the game modes it is listed for: a count, then the modes.
            .Combat("PlayDecalEffect", 0.8f, 1.5f, 6002, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 430630605, 0, 0, 0, 0, 0, 0, 2, 0, 4)
            .Combat("MonsterMoveNextStageConditionMultipleProbability", 2f, 0.1f, 2, 30, 0, 70, 2)
            .Text("CEFActionStage").Zeros(48).Text("StageName").Floats(3.1f, 1).Zeros(40)
            .Notify("Anim", 0, 3.1f).Text("Anim").Zeros(8).Text("Att_Battle_6_03").Zeros(24)
            .Combat("Effect", 2f, 0.1f, 1, 1, 430630605)
            // Moves back to the first stage when its hit lands, and otherwise stays (-1) until the stage ends.
            .Combat("MonsterMoveNextStageConditionSkillEffectHit", 2.5f, 0.1f, 100, 2, 0, -1, 1, 430630605)
            .Bytes;
        var actions = SkillActionReader.Read(data);
        var notifies = actions.Single().Stages.SelectMany(stage => stage.Notifies).ToArray();
        Assert(notifies.Where(n => n.Kind == "HidePawn").ToArray() is
            [{ HideParts: true, MeshParts: [0, 1, 2] }, { Start: 1.5f, HideParts: false, MeshParts: [0] },
                { MeshParts.Count: 0, HideActor: false }, { MeshParts.Count: 0, HideActor: true }],
            "mesh visibility mixed part types or read past a truncated list");
        Assert(notifies.Count(notify => notify.SkillEffectId == 430630601) == 1 && notifies.Count(notify => notify.SkillEffectId == 430630605) == 2,
            "an Effect notify's hit was not read: " + string.Join(", ", notifies.Select(notify => $"{notify.Kind}:{notify.SkillEffectId}")));
        var decal = notifies.Single(notify => notify.Kind == "PlayDecalEffect").Decal;
        Assert(decal is { DecalId: 6002, SkillEffectId: 430630605, Modes: [0, 4] }, $"the ground warning or its game modes were not read: {decal}");

        var attacks = BossAttackReader.Read(actions, id => Hits.GetValueOrDefault(id),
            id => id == 6002 ? ("부채꼴", "FanShape") : null, _ => null);
        var attack = attacks.Single();
        Assert(attack is { Number: 6, Title: "No. 6 · forked cloak" }, $"the attack's title was not read: {attack.Title}");
        var first = attack.Stages[0];
        Assert(first.Anim == "Att_Battle_6_01" && first.Events.Any(item => item is { Kind: "hit", Start: 2.35f, Hit.Id: 430630601 }) &&
               first.Events.Any(item => item is { Kind: "hit", Start: 1f, Hit.Id: 430630605 }),
            "the first stage's hits were not listed, the one with a note included");
        Assert(first.Exit is { Condition: "ChangeTarget", Stages: [1, 2] } && Math.Abs(first.End - 3.2f) < 1e-5,
            $"the first stage's split was not read: {first.Exit?.Condition} {string.Join(",", first.Exit?.Stages ?? [])}");
        var second = attack.Stages[1];
        Assert(second.Events.Any(item => item is { Kind: "warning", Hit.Area.Shape: BossAreaShape.Fan, Decal: "FanShape", DecalName: "부채꼴" }),
            "the ground warning was not listed with its shape");
        // The warning draws the row two of the hits deal, in the modes it is listed for; the third hit has none.
        Assert(second.Events.Single(item => item.Kind == "warning").Modes is [0, 4] &&
               first.Events.Single(item => item.Hit?.Id == 430630601) is { Warned: false } &&
               first.Events.Single(item => item.Hit?.Id == 430630605) is { Warned: true, Modes: [0, 4] } &&
               attack is { DirectHits: 3, WarnedHits: 0, ModeWarnedHits: 2, WarningModes: [0, 4] },
            $"the hits were not matched to their ground warning: {attack.DirectHits} hits, {attack.WarnedHits} warned, {attack.ModeWarnedHits} in some modes");
        Assert(second.Exit is { Condition: "MultipleProbability", Stages: [0, 2], Chances: [30, 70] },
            $"a random split was not read: {string.Join(",", second.Exit?.Stages ?? [])} {string.Join(",", second.Exit?.Chances ?? [])}");
        Assert(attack.Stages[2].Exit is { Condition: "SkillEffectHit", Stages: [0, -1], Hit.Id: 430630605 } && attack.HitCount == 3,
            $"a move that may stay in its stage was not read: {string.Join(",", attack.Stages[2].Exit?.Stages ?? [])}");

        var raw = actions.Single();
        var faster = raw with { Stages = raw.Stages.Select(s => s with { Rate = 2 }).ToArray() };
        var fast = BossAttackReader.Read([faster], id => Hits.GetValueOrDefault(id), _ => null, _ => null).Single();
        Assert(fast.Stages[0] is { Duration: 1.75f, End: 1.6f } &&
            fast.Stages[0].Events.Any(item => item is { Kind: "hit", Start: .5f }) &&
            fast.Stages[1].Events.Any(item => item is { Kind: "warning", Start: .4f, Duration: .75f }) &&
            fast.Stages[1].Exit?.Stages is [0, 2], "boss path, warning or direct hit disagreed with playback speed");

        var ground = BossAttackGround.Shapes(attack.Stages[1]);
        Assert(ground.Single() is { Kind: "warning", Angle: 67 }, "the warning's ground area was not placed");
    }

    private static void TestProjectileEffects()
    {
        var bytes = new Writer().Text("CEFSequenceSummonsProjectileFixArea").Zeros(60)
            .Text("CEFSequenceSummonsActionTimer").Ints(1)
            .Text("CEFSequenceSummonsActionCreateFX").Text("CEFProjectileParticleData").Text("CEFParticleData")
            .Text("ParticleSystem'FX_Test.Group.Pulse-1'").Zeros(68).Floats(1, 1, 250, 0, 10).Zeros(48).Floats(1, 1, 1)
            .Ints(0, 1, 1, 1, 1, 0).Floats(0.5f).Ints(2).Floats(0.25f).Ints(0)
            .Text("CEFSequenceSummonsActionCreateFX").Text("CEFProjectileParticleData").Text("ParticleSystem'FX_Post.Flash'").Bytes;
        var child = BossAttackReader.ReadProjectile(430630311, bytes, _ => null)!;
        Assert(child.Effects is [{ Particle: { Asset: "FX_Test.Pulse-1", Offset: [250, 0, 10] }, Delay: 0.5f, Repeats: 2, Interval: 0.25f }],
            "a timed particle system was lost, or a screen effect was included");
        var row = Hits[430630314];
        var root = new BossProjectile(1, "FixArea", [new BossProjectileHit(1, row)], true);
        var placed = ProjectileEffects.Place(root, row.Area, _ => child);
        Assert(placed is [{ Delay: 1.5f, Angle: 180 }, { Delay: 1.75f }] &&
               Math.Abs(placed[0].X + 500) < 0.01 && Math.Abs(placed[0].Y + 500) < 0.01,
            "a child effect did not inherit its parent's delay, facing and position");
        Assert(ProjectileEffects.Place(root, row.Area, _ => root).Count == 0, "recursive projectile loop was not stopped");
        Assert(ProjectileEffects.Place(child with { Lifetime = .5f }, row.Area, _ => null) is [{ Delay: .5f }],
            "expiry should include the impact but not a later repeat");
        Assert(ProjectileEffects.Place(root with { Lifetime = .5f }, row.Area, _ => child).Count == 0,
            "a child was launched by an expired area");
        Assert(ProjectileEffects.Place(child with { Effects = [new(child.Effects[0].Particle, 0, 100_000, 0)] }, row.Area, _ => null).Count <= 256,
            "unbounded projectile effect expansion");

        var missile = BossAttackReader.ReadProjectile(2, new Writer()
            .Text("CEFSequenceSummonsProjectileMissile")
            .Text("CEFProjectileParticleData").Text("ParticleSystem'FX.Launch'")
            .Text("CEFProjectileParticleData").Text("ParticleSystem'FX.Impact'")
            .Text("CEFProjectileParticleData").Zeros(60)
            .Floats(1, 50).Ints(300, 1000, 1000).Floats(2).Ints(1500, 0, 0, 0).Ints(1)
            .Text("CEFSequenceSummonsActionSkillEffect").Zeros(40)
            .Text("CEFProjectileParticleData").Text("ParticleSystem'FX.Flight'").Bytes, _ => null)!;
        var flight = ProjectileEffects.Place(missile, row.Area, _ => null);
        var volley = new Writer().Text("CEFActionObject").Ints(0, 4306303).Wide("Volley").Zeros(32)
            .Text("CEFActionStage").Zeros(48).Text("Main").Floats(3, 1).Zeros(40)
            .Notify("Anim", 0, 3).Text("Anim").Zeros(8).Text("Cast").Zeros(24)
            .Combat("Effect", .1f, .1f, 1, 1, 430630314, -115)
            .Combat("Effect", .1f, .1f, 1, 1, 430630314, 120)
            .Combat("Effect", .1f, .1f, 1, 1, 430630314, 0).Bytes;
        var shots = BossAttackReader.Read(SkillActionReader.Read(volley), _ => row with { OffsetAngleRandom = 330 },
            _ => null, _ => missile).Single().Stages.Single().Events;
        Assert(shots.Select(e => e.Launch?.Angle).SequenceEqual([-25, 210, 90]) &&
            shots.All(e => e.Launch is { X: 0, Y: 500 } && e.Hit?.OffsetAngleRandom == 330 &&
                e.Effects.All(fx => fx.Angle == e.Launch.Angle)) &&
            shots.Select(e => e.Launch?.Seed).Distinct().Count() == 3, "lost a volley angle or rotated its spawn offset");
        var impact = shots[2].Effects.Single(fx => fx.Particle.Asset == "FX.Impact");
        var fixedShots = BossAttackReader.Read(SkillActionReader.Read(volley), _ => row, _ => null,
            id => id == row.Reference ? root with { Hits = [new(1, row with { Reference = 80 })] } : child).Single();
        var first = fixedShots.Stages.Single().Events.First();
        Assert(first.Launch is { Angle: -25 } origin && Math.Abs(origin.X + 500) < .01 && Math.Abs(origin.Y) < .01 &&
            first.Spawns is [{ Angle: 65, Delay: 1 }] && first.Effects.First().Angle == 65 &&
            BossAttackSet.Of([fixedShots]).Projectiles.ContainsKey(child.Id), "stationary turn moved its origin or missed its child");
        var summons = new List<BossSpawn>();
        var npc = new BossProjectileHit(.2f, row with { Kind = BossHitKind.Summon }) { Interval = .5f, Repeats = 3 };
        ProjectileEffects.Place(root with { Hits = [npc], Lifetime = 1 }, row.Area, _ => null, spawns: summons);
        Assert(summons is [{ Delay: .2f, Projectile: null }, { Delay: .7f }], "timed summon repeats ignored expiry");
        Assert(summons.All(s => !s.PositionKnown), "assumed an unknown summon spawns on its caster");
        var actorHit = npc.Hit with { Area = row.Area with { OffsetX = 0, OffsetY = 0, OffsetAngle = 0 },
            Summon = new(1200, -625, 180) };
        var at = BossSpawn.Summon(actorHit, .2f, 50, 100, 90);
        Assert(at.PositionKnown && Math.Abs(at.X - 675) < .01 && Math.Abs(at.Y - 1300) < .01 && at.Angle == 270,
            "summon rotated its own offset or lost the parent's facing");
        var direct = BossAttackReader.Read(SkillActionReader.Read(volley), _ => actorHit, _ => null, _ => null).Single();
        Assert(direct.Stages.Single().Events.All(e => e.Spawns is [{ PositionKnown: false }]),
            "coincident copies were stacked in a single position");
        npc = npc with { Hit = actorHit };
        summons.Clear();
        ProjectileEffects.Place(root with { Hits = [npc] }, row.Area with { Origin = 1 }, _ => null, spawns: summons);
        Assert(summons.Count == 3 && summons.All(s => !s.PositionKnown), "target-relative summons were placed at a known location");
        var landed = row with { Kind = BossHitKind.Damage, Area = row.Area with { Shape = BossAreaShape.Circle, OffsetY = 0, OffsetAngle = 0 } };
        var areaChild = child with { Kind = "FixArea", Hits = [new BossProjectileHit(.2f, landed) { Repeats = 4, Interval = .5f }], Lifetime = .8f };
        var nested = first.Spawns!.Single() with { Projectile = areaChild };
        var stage = fixedShots.Stages.Single() with { Events = [first with { Spawns = [nested] }] };
        Assert(BossAttackGround.Shapes(stage) is [{ Angle: 65 } ground] && Math.Abs(ground.Start - 1.3f) < .001f &&
            Math.Abs(ground.Duration - BossAttackGround.HitFlash - .5f) < .001f, "nested area landed outside the timer or lost its angle");
        foreach (var padding in new[] { 0, 4, 8 })
        {
            var trace = BossAttackReader.ReadProjectile(3, new Writer().Text("CEFSequenceSummonsProjectileTrace")
                .Text("CEFProjectileParticleData").Text("ParticleSystem'FX.Trace'")
                .Text("CEFProjectileParticleData").Text("ParticleSystem'FX.Collision'")
                .Text("CEFProjectileParticleData").Zeros(60)
                .Floats(1, 5, 5).Ints(0, 0).Floats(2).Ints(1500, 0, 0, 0).Zeros(padding).Ints(1)
                .Text("CEFSequenceSummonsActionSkillEffect").Zeros(40)
                .Text("CEFProjectileParticleData").Text("ParticleSystem'FX.Start'").Bytes, _ => null)!;
            Assert(trace is { Speed: 1500, Lifetime: 2 } && ProjectileEffects.Place(trace, row.Area, _ => null)
                is [{ TraceAge: 0, Speed: 1500 }, { TraceAge: null, Speed: 0 }], "trace motion, origin, or collision guessed incorrectly");
        }
        Assert(Math.Abs(impact.X) < .01 && Math.Abs(impact.Y - 3500) < .01, "expiry did not follow the missile from its launch point");
        Assert(flight.Count == 3 && flight.Any(f => f.Particle.Asset == "FX.Flight" && f.Speed == 1500 && f.Duration == 2) &&
            flight.Any(f => f.Particle.Asset == "FX.Impact" && f.Delay == 2 && f.Speed == 0 && Math.Abs(f.Y - 3000) < 0.01),
            "the missile lost its flight effect or its expiry point");
    }

    private static void TestProjectile()
    {
        static int[] Hit(int index, int row, int flag) => [0, 0, 1, 1, 1, 1, 0, index, row, flag];
        var overlapping = new Writer().Text("CEFSequenceSummonsProjectileFixArea").Zeros(60)
            .Text("CEFSequenceSummonsActionTimer").Ints(1)
            .Text("CEFSequenceSummonsActionTimer").Ints(1)
            .Text("CEFSequenceSummonsActionSkillEffect").Ints(Hit(1, 430630312, 0))
            .Ints(0, 1, 1, 1, 1, 0).Floats(.25f).Ints(3).Floats(.1f).Ints(0)
            .Ints(0, 1, 1, 1, 1, 0).Floats(.5f).Ints(2).Floats(1).Ints(0).Bytes;
        Assert(BossAttackReader.ReadProjectile(3, overlapping, id => Hits.GetValueOrDefault(id))?.Hits is
            [{ Delay: .75f, Repeats: 3, Interval: .1f }, { Delay: 1.75f, Repeats: 3, Interval: .1f }],
            "a nested timer lost the outer repeat or inner cadence");
        // A FixArea that lives 3 seconds: ten values, then its list of three actions. A timer plays its hit three
        // times from 0.6 s, 0.4 s apart; a hit outside any timer lands at once; a second timer holds a hit and an
        // action whose length Arkive does not know, so its own values are found by their shape.
        var data = new Writer()
            .Text("CEFSequenceSummonsProjectileFixArea").Zeros(60)
            .Floats(1, 25).Ints(0, 700, 700).Floats(3).Ints(0, 0, 0, 0)
            .Ints(3)
            .Text("CEFSequenceSummonsActionTimer").Ints(1)
            .Text("CEFSequenceSummonsActionSkillEffect").Ints(Hit(1, 430630312, 0))
            .Ints(0, 1, 1, 1, 1, 0).Floats(0.6f).Ints(3).Floats(0.4f).Ints(0)
            .Text("CEFSequenceSummonsActionSkillEffect").Ints(Hit(2, 430630601, 1))
            .Text("CEFSequenceSummonsActionTimer").Ints(2)
            .Text("CEFSequenceSummonsActionSkillEffect").Ints(Hit(3, 430630605, 0))
            .Text("CEFSequenceSummonsActionCameraShake").Ints(0, 0, 1, 1, 1, 1, 0).Zeros(33)
            .Ints(0, 1, 1, 1, 1, 0).Floats(1.5f).Ints(1).Floats(1).Ints(1)
            .Zeros(16)
            .Bytes;
        var projectile = BossAttackReader.ReadProjectile(430630311, data, id => Hits.GetValueOrDefault(id));
        var read = string.Join(", ", projectile?.Hits.Select(item => $"{item.Hit.Id}@{item.Delay}x{item.Repeats}/{item.Interval}") ?? []);
        Assert(projectile is { Kind: "FixArea", Delayed: true, Certain: true, Speed: 0, Lifetime: 3 }, $"the projectile was not read: {projectile}");
        Assert(read == "430630601@0x1/0, 430630312@0.6x3/0.4, 430630605@1.5x1/0", $"the projectile's hits were not read with their timers: {read}");

        // The projectile's row turns it right and puts it 5 m to its own right, which is behind the boss; its hit 2 m
        // ahead of it lands 2 m to the boss's right of there, and keeps landing for its repeats.
        var stage = new BossAttackStage(0, "Main", 3, "Att_Battle_3_02",
            [new BossAttackEvent("projectile", 1.35f, 0) { Hit = Hits[430630314], Projectile = projectile }]);
        var landing = BossAttackGround.Shapes(stage).Single(shape => shape.Area.Range == 100);
        Assert(landing.Kind == "hit" && Math.Abs(landing.Start - 1.95f) < 1e-4 && Math.Abs(landing.X + 500) < 1e-2 && Math.Abs(landing.Y - 200) < 1e-2 && Math.Abs(landing.Angle - 90) < 1e-3 &&
               Math.Abs(landing.Duration - (BossAttackGround.HitFlash + 0.8f)) < 1e-4,
            $"the projectile's hit was not placed where and while it lands: {landing}");

        // A missile gives its speed and how long it flies; its hit lands when it meets someone.
        var missile = BossAttackReader.ReadProjectile(430630311, new Writer()
            .Text("CEFSequenceSummonsProjectileMissile").Zeros(60)
            .Floats(1, 50).Ints(300, 1000, 1000).Floats(5).Ints(1500, 0, 0, 0)
            .Ints(1)
            .Text("CEFSequenceSummonsActionSkillEffect").Ints(Hit(1, 430630312, 1))
            .Zeros(16)
            .Bytes, id => Hits.GetValueOrDefault(id));
        Assert(missile is { Kind: "Missile", Speed: 1500, Lifetime: 5, Delayed: false } && missile.Hits.Single().Hit.Id == 430630312,
            $"the missile was not read: {missile}");
    }

    private static void TestLookParts()
    {
        // A boss with a sword in each of two sockets and a coffin that has an AnimSet of its own; a stray value that
        // reads as text sits between the coffin's paths, before its socket.
        var look = CharacterLooks.ReadModelLook("EFDLChar_MN_TEST_00.MN_TEST_00",
        [
            "EFDLChar_MN_TEST_00.MN_TEST_00", "CEFData_DefaultMesh", "SkeletalMesh'MN_TEST_00.Mesh.MN_TEST_00_SK'",
            "MaterialInstanceConstant'MN_TEST_00.Mat.Red_MI'", "MaterialInstanceConstant'WP_TEST.Mat.Blue_MI'",
            "AnimSet'MN_TEST_00.Ani.MN_TEST_00_Ani'", "WP_1", "WP_2", "wp_4",
            "CEFParticleData", "ParticleSystem'FX_MN_TEST_00.Glow'", "Core",
            "CEFParticleData", "ParticleSystem'FX_MN_TEST_00.Glow'", "Core",
            "CEFParticleData", "ParticleSystem'FX_MN_TEST_00.Face'", "B_Head",
            "CEFData_MeshLookInfo", "CEFData_PartsMesh", "NONE",
            "CEFData_MeshLookInfo", "CEFData_PartsMesh", "SkeletalMesh'WP_MN_TEST_00.Mesh.WP_MN_TEST_00_SK'",
            "MaterialInstanceConstant'WP_MN_TEST_00.Mat.WP_MN_TEST_00_MI'", "WP_1",
            "CEFData_MeshLookInfo", "CEFData_PartsMesh", "SkeletalMesh'WP_MN_TEST_00.Mesh.WP_MN_TEST_00_SK'", "WP_2",
            "CEFData_MeshLookInfo", "CEFData_PartsMesh", "SkeletalMesh'WP_MN_TEST_01.Mesh.WP_MN_TEST_01_SK'", "?",
            "MaterialInstanceConstant'WP_MN_TEST_01.Mat.WP_MN_TEST_01_MI'", "AnimSet'WP_MN_TEST_01.Ani.WP_MN_TEST_01_Ani'",
            "PhysicsAsset'WP_MN_TEST_01.Ani.WP_MN_TEST_01_Physics'", "wp_4", "NONE", "NONE",
        ]);
        var parts = string.Join(", ", look.Weapons.Select(weapon => $"{weapon.Mesh.Object}@{weapon.BattleSocket}:{weapon.AnimSetName}"));
        Assert(look.Parts.Count == 0 && parts == "WP_MN_TEST_00_SK@WP_1:, WP_MN_TEST_00_SK@WP_2:, WP_MN_TEST_01_SK@wp_4:WP_MN_TEST_01_Ani",
            $"the socketed parts were not read with their sockets and animations: {parts} (and {look.Parts.Count} joined to the body)");
        Assert(look.Weapons[2].AnimSetPackage == "WP_MN_TEST_01", "the part's AnimSet package was not read");
        Assert(look.Materials["MN_TEST_00_SK"] is [{ Object: "Red_MI" }, { Package: "WP_TEST", Object: "Blue_MI" }],
            "the look's ordered materials were merged with another mesh");
        Assert(look.Weapons.Select(w => w.PartIndex).SequenceEqual([1, 2, 3]), "an absent mesh renumbered the look's parts");
        var armour = new Writer().Text("CEFData_PartsMesh").Text("NONE")
            .Text("CEFData_PartsMesh").Text("SkeletalMesh'MN_TEST_00.Mesh.Wing'").Zeros(52).Text("Dead")
            .Text("CEFData_PartsMesh").Text("SkeletalMesh'MN_TEST_00.Mesh.Plate'").Text("A")
            .Text("MaterialInstanceConstant'MN_TEST_00.Mat.Plate_MI'").Zeros(52).Text("opacity")
            .Text("CEFData_PartsMesh").Text("SkeletalMesh'WP_TEST.Mesh.Pole'").Zeros(36).Text("wp_1").Bytes;
        var joined = CharacterLooks.ReadLookData("MN_TEST_00", armour);
        var region = new Writer().Text("CEFData_DefaultMesh").Text("SkeletalMesh'MN_TEST_00.Mesh.Body'").Ints(2)
            .Text("MaterialInstanceConstant'MN_TEST_00.Mat.Body_MI'")
            .Text("MaterialInstanceConstant'MN_TEST_00.Mat.Eyes_MI'")
            .Text("CEFParticleData").Text("ParticleSystem'FX_TEST.Aura'").Text("Head")
            .Text("CEFData_MeshLookInfo").Text("CEFData_PartsMesh").Text("SkeletalMesh'MN_TEST_00.Mesh.Armour'")
            .Ints(5, 0, 0).Text("MaterialInstanceConstant'MN_TEST_01.Mat.Red_MI'").Ints(0, 0)
            .Text("CEFParticleData").Text("ParticleSystem'FX_TEST.Impact'").Text("FX_Parts_A_01").Bytes;
        var plated = CharacterLooks.ReadLookData("MN_TEST_00", region);
        Assert(plated.Materials["Body"] is [{ Object: "Body_MI" }, { Object: "Eyes_MI" }] &&
            plated.Materials["Armour"] is [null, null, { Package: "MN_TEST_01", Object: "Red_MI" }, null, null],
            "an empty or two-slot counted assignment shifted a look material");
        Assert(plated.Attachments is [{ Asset: "FX_TEST.Aura" }] && plated.Effects.Contains("FX_TEST.Impact"),
            "a conditional armour event fired when the actor appeared or disappeared from the browser");
        static SkillActionStage Switch(string anim, int part) => new("switch", 1.5f, 1,
        [
            new("Anim", 0, 1.5f, null, anim, null, []),
            new("HidePawn", .32f, .65f, null, null, null, []) { HideParts = true, MeshParts = [1 - part] },
            new("HidePawn", .41f, .75f, null, null, null, []) { HideParts = true, MeshParts = [part] }
        ]);
        var enter = Switch("Idle_Status1_Start_1", 0);
        var exit = Switch("Idle_Status1_End_1", 1);
        var states = SkillCatalog.EquipmentStates([enter, exit, Switch("Idle_Status2_Start_1", 1) with { Duration = 3 }]);
        Assert(states.Count == 2 && states["status1"] is [0] && states["battle"] is [1] &&
            SkillCatalog.EquipmentStates([enter, exit, Switch("Idle_Status1_Start_1", 1)]).Count == 0,
            "a brief or conflicting hide was used to infer an equipment stance");
        Assert(joined.Parts.Values.Select(p => p.PartIndex).SequenceEqual([1, 2]) &&
            joined.Weapons is [{ PartIndex: 3, BattleSocket: "wp_1" }], "material events were mistaken for sockets");
        Assert(look.Attachments is [{ Socket: "Core", Attach: true }, { Socket: "Core" }, { Socket: "B_Head", Asset: "FX_MN_TEST_00.Face" }],
            "the repeated socket bindings or head effect were lost");
        var bytes = new Writer().Text("CEFParticleData").Text("ParticleSystem'FX_TEST.Face'").Text("B_Head")
            .Zeros(8).Floats(1, 1, 7, -12, -4).Zeros(48).Floats(.1f, .1f, .1f)
            .Text("CEFParticleData").Text("ParticleSystem'FX_TEST.Glow'").Text("Core").Zeros(8)
            .Text("CEFParticleData").Text("ParticleSystem'FX_TEST.Glow'").Text("Core")
            .Zeros(8).Floats(1, 1).Zeros(60).Floats(.5f, .5f, .5f).Bytes;
        var attached = CharacterLooks.ReadLookData("test", bytes).Attachments;
        Assert(attached is [{ Offset: [7, -12, -4], Scale: [.1f, .1f, .1f] }, { Scale: null }, { Scale: [.5f, .5f, .5f] }],
            "a look particle lost its socket transform or borrowed the next one's scale");
    }

    private static void TestTitles()
    {
        Assert(BossAttackTitles.Read("벨가르딘_19번_심판") == ("No. 19 · judgment", 19), "a numbered attack's title was not read");
        Assert(BossAttackTitles.Read("벨가르딘_3번_어검술_우측").Title == "No. 3 · sword technique, right", "the parts after the number were not put into English");
        Assert(BossAttackTitles.Read("벨가르딘_10번_석관 떨구기_검관 소환").Title == "No. 10 · sarcophagus drop, sword coffin summon",
            "two listed words written together were not split");
        Assert(BossAttackTitles.Read("벨가르딘_기타_좌측 선회") == ("Belgardin, misc, left turn", null), "an unnumbered name was not read");
        Assert(BossAttackTitles.Read("뜻모를_말") == ("뜻모를, 말", null), "words not on the list should stay as they are");
    }
}
