using Arkive.Core.BossAttacks;
using Arkive.Core.Skills;

namespace Arkive.SmokeTests;

/// <summary>Boss Attacks: a monster action's hits, warnings and stage moves, its projectiles, and readable titles.</summary>
internal static class BossAttackSmokeTests
{
    public static IReadOnlyList<SmokeTestCase> Cases { get; } =
    [
        new("boss attacks read a monster action's hits, ground warnings and conditional stage moves", TestAttack),
        new("boss attacks read a projectile's timers, repeats and flight and place its hits where it lands", TestProjectile),
        new("boss attack titles put the developers' Korean names into English", TestTitles),
        new("a monster's look gives each socketed part its socket and its own animations", TestLookParts),
    ];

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
        public Writer Notify(string kind, float start, float length) => Text("CEFActionNotify_" + kind).Zeros(16).Floats(start, 0, length).Zeros(12);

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

    private static void TestAttack()
    {
        var data = new Writer()
            .Text("CEFActionObject").Ints(0, 4306306).Wide("벨가르딘_6번_갈래 망토").Zeros(32)
            .Text("CEFActionStage").Zeros(48).Text("Main").Floats(3.5f, 1).Zeros(40)
            .Notify("Anim", 0, 3.5f).Text("Anim").Zeros(8).Text("Att_Battle_6_01").Zeros(24)
            .Combat("Effect", 2.35f, 0.1f, 1, 1, 430630601)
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

    private static void TestProjectile()
    {
        static int[] Hit(int index, int row, int flag) => [0, 0, 1, 1, 1, 1, 0, index, row, flag];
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
            "AnimSet'MN_TEST_00.Ani.MN_TEST_00_Ani'", "WP_1", "WP_2", "wp_4",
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
