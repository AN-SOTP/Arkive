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
        new("boss arena placements validate the zone, actor names, coordinates and NPC count", TestArena),
        new("Final Day assembles one intact platform from the two fractured floor sets", TestFinalDay),
        new("boss arena platform sections require all four distinct rotations at one origin", TestPlatform),
        new("boss arena alternates preserve spawn offsets and require matching geometry in different lighting", TestAlternates),
        new("boss attacks read a monster action's hits, ground warnings and conditional stage moves", TestAttack),
        new("boss attacks only launch explosions enabled for a damage check outcome", TestEnabledEffects),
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

    private static void TestArenaOrder()
    {
        static ZoneMap Map(long zone) => new($"map{zone}", [new GameZone(zone, "map", [])], []);
        BossPlacement[] placements = [new(37091, 480815, Vector3.Zero), new(37094, 480813, Vector3.One)];
        var choices = BossArenas.RankLocations([Map(37091), Map(37094)], placements.ToLookup(p => p.ZoneId),
            new HashSet<long> { 37094 });
        Assert(choices.Length == 2 && choices[0].spawn == placements[1] &&
            BossArenas.LocationName(choices[0].map, choices[0].spawn).Contains("Gate 5"), "intro before fight");
        placements = [new(37804, 480545, Vector3.Zero), new(37124, 480550, Vector3.One)];
        choices = BossArenas.RankLocations([Map(37804), Map(37124)], placements.ToLookup(p => p.ZoneId),
            new HashSet<long>());
        Assert(choices[0].spawn == placements[1], "practice before raid");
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
            writer.Write(new byte[32]);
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
