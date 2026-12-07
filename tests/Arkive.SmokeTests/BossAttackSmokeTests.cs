using Arkive.Core.BossAttacks;
using Arkive.Core.Skills;

namespace Arkive.SmokeTests;

/// <summary>Boss Attacks: a monster action's hits, warnings and stage moves, its projectiles, and readable titles.</summary>
internal static class BossAttackSmokeTests
{
    public static IReadOnlyList<SmokeTestCase> Cases { get; } =
    [
        new("boss attacks read a monster action's hits, ground warnings and conditional stage moves", TestAttack),
        new("boss attacks read a projectile's delayed hits and place them where the projectile lands", TestProjectile),
        new("boss attack titles put the developers' Korean names into English", TestTitles),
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
            .Combat("MonsterMoveNextStageConditionChangeTarget", 3.2f, 0.1f, 100, 2, 1, 2)
            .Text("CEFActionStage").Zeros(48).Text("StageName").Floats(2.8f, 1).Zeros(40)
            .Notify("Anim", 0, 2.8f).Text("Anim").Zeros(8).Text("Att_Battle_6_02").Zeros(24)
            .Combat("PlayDecalEffect", 0.8f, 1.5f, 6002, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 430630605, 0, 0, 0)
            .Combat("MonsterMoveNextStageConditionMultipleProbability", 2f, 0.1f, 2, 30, 0, 70, 2)
            .Text("CEFActionStage").Zeros(48).Text("StageName").Floats(3.1f, 1).Zeros(40)
            .Notify("Anim", 0, 3.1f).Text("Anim").Zeros(8).Text("Att_Battle_6_03").Zeros(24)
            .Combat("Effect", 2f, 0.1f, 1, 1, 430630605)
            .Bytes;
        var actions = SkillActionReader.Read(data);
        var notifies = actions.Single().Stages.SelectMany(stage => stage.Notifies).ToArray();
        Assert(notifies.Count(notify => notify.SkillEffectId == 430630601) == 1 && notifies.Count(notify => notify.SkillEffectId == 430630605) == 1,
            "an Effect notify's hit was not read: " + string.Join(", ", notifies.Select(notify => $"{notify.Kind}:{notify.SkillEffectId}")));
        var decal = notifies.Single(notify => notify.Kind == "PlayDecalEffect").Decal;
        Assert(decal is { DecalId: 6002, SkillEffectId: 430630605 }, $"the ground warning was not read: {decal}");

        var attacks = BossAttackReader.Read(actions, id => Hits.GetValueOrDefault(id),
            id => id == 6002 ? ("부채꼴", "FanShape") : null, _ => null);
        var attack = attacks.Single();
        Assert(attack is { Number: 6, Title: "No. 6 · forked cloak" }, $"the attack's title was not read: {attack.Title}");
        var first = attack.Stages[0];
        Assert(first.Anim == "Att_Battle_6_01" && first.Events.Any(item => item is { Kind: "hit", Start: 2.35f, Hit.Id: 430630601 }),
            "the first stage's hit was not listed");
        Assert(first.Exit is { Condition: "ChangeTarget", Stages: [1, 2] } && Math.Abs(first.End - 3.2f) < 1e-5,
            $"the first stage's split was not read: {first.Exit?.Condition} {string.Join(",", first.Exit?.Stages ?? [])}");
        var second = attack.Stages[1];
        Assert(second.Events.Any(item => item is { Kind: "warning", Hit.Area.Shape: BossAreaShape.Fan, Decal: "FanShape", DecalName: "부채꼴" }),
            "the ground warning was not listed with its shape");
        Assert(second.Exit is { Condition: "MultipleProbability", Stages: [0, 2], Chances: [30, 70] },
            $"a random split was not read: {string.Join(",", second.Exit?.Stages ?? [])} {string.Join(",", second.Exit?.Chances ?? [])}");
        Assert(attack.Stages[2].Exit is null && attack.HitCount == 2, "the last stage should end the attack with its own hit");

        var ground = BossAttackGround.Shapes(attack.Stages[1]);
        Assert(ground.Single() is { Kind: "warning", Angle: 67 }, "the warning's ground area was not placed");
    }

    private static void TestProjectile()
    {
        // A FixArea projectile: a timer, then a hit whose delay sits 64 bytes after the hit's class.
        var data = new Writer()
            .Text("CEFSequenceSummonsProjectileFixArea").Zeros(100)
            .Text("CEFSequenceSummonsActionTimer").Ints(1)
            .Text("CEFSequenceSummonsActionSkillEffect").Ints(0, 1, 1, 1, 1, 0, 1, 0).Ints(430630312).Zeros(28).Floats(0.6f, 1).Zeros(8)
            .Bytes;
        var projectile = BossAttackReader.ReadProjectile(430630311, data, id => Hits.GetValueOrDefault(id));
        Assert(projectile is { Kind: "FixArea", Delayed: true } && projectile.Hits.Single() is { Hit.Id: 430630312 } hit && Math.Abs(hit.Delay - 0.6f) < 1e-5,
            $"the projectile's hit was not read: {projectile?.Kind} {string.Join(",", projectile?.Hits.Select(item => $"{item.Hit.Id}@{item.Delay}") ?? [])}");

        // Fired 5 m to the boss's right and facing right, its hit 2 m ahead of it lands 2 m further right.
        var stage = new BossAttackStage(0, "Main", 3, "Att_Battle_3_02",
            [new BossAttackEvent("projectile", 1.35f, 0) { Hit = Hits[430630314], Projectile = projectile }]);
        var landing = BossAttackGround.Shapes(stage).Single();
        Assert(landing.Kind == "hit" && Math.Abs(landing.Start - 1.95f) < 1e-4 && Math.Abs(landing.X) < 1e-3 && Math.Abs(landing.Y - 700) < 1e-3,
            $"the projectile's hit was not placed where it lands: {landing}");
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
