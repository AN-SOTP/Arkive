using Arkive.Core.Assets;
using Arkive.Core.Particles;
using Arkive.Core.Skills;

namespace Arkive.SmokeTests;

internal static class SkillActionSmokeTests
{
    public static IReadOnlyList<SmokeTestCase> Cases { get; } =
    [
        new("reads a skill action's stages, effect timings, sockets and effect parameters", TestReader),
        new("updates local timing for source speeds and reads animation loop fields", TestPlayback),
        new("matches recorded trail templates by package, particle type and full object name", TestTrailTemplates),
        new("splits a skill action into the versions the preview offers", TestBranches),
    ];

    // A Guardian Clash-like action as the client serialises it: classes and names as length-prefixed strings (a
    // negative length is UTF-16), fields at fixed offsets between them.
    private static byte[] Action(string effectName = "Wing", bool attached = false, bool aligned = false,
        int rotationFlag = 0, int flagLength = 60, string socket = "B_Wing_Root", int placement = 0, int? loop = null)
    {
        var stream = new MemoryStream();
        var writer = new BinaryWriter(stream);
        void Text(string value) { writer.Write(value.Length + 1); writer.Write(Encoding.ASCII.GetBytes(value)); writer.Write((byte)0); }
        void Wide(string value) { writer.Write(-(value.Length + 1)); writer.Write(Encoding.Unicode.GetBytes(value)); writer.Write((short)0); }
        void Zeros(int count) => writer.Write(new byte[count]);
        Text("CEFActionObject"); writer.Write(0); writer.Write(49410); Wide("가디언즈 크래쉬");
        Zeros(32);
        Text("CEFActionStage"); Zeros(48); Wide("일반 상태"); writer.Write(1.1f); writer.Write(1f); Zeros(40);
        Text("CEFActionNotify_Anim"); Zeros(16); writer.Write(0f); writer.Write(0f); writer.Write(1.1f); Zeros(12);
        if (loop is int repeat)
        {
            Zeros(4); Text("Anim"); writer.Write(100);
            Text("SK_NotosCrash_01"); Zeros(8); Wide("FreezeStrongLoop"); Text("Other"); Zeros(8);
            writer.Write(1f); writer.Write(.1f); writer.Write(.1f);
            if (repeat >= 0) writer.Write(repeat);
        }
        else { Text("Anim"); Zeros(8); Text("SK_NotosCrash_01"); Zeros(24); }
        Text("CEFActionNotify_PlayParticleEffect"); Zeros(16); writer.Write(0.22f); writer.Write(0.22f); writer.Write(0f); Zeros(12);
        Text(effectName); Text("FX-01"); writer.Write(100); Zeros(16); writer.Write(aligned ? 1 : 0); Zeros(61); Text("CEFActionParticleData"); Zeros(36); Text("CEFParticleData"); Zeros(12);
        Text("ParticleSystem'FX_PC_DDK_03.Group.Par_S_DDK_NotosCrash_Wing_01'"); Zeros(8);
        writer.Write(attached ? 1 : 0); Zeros(4); writer.Write(rotationFlag); Zeros(4); writer.Write(placement);
        Zeros(flagLength - 28); Text(socket);
        // The effect's place: two 1.0s, an offset, a second offset (a height), a turn in whole rotation units, six
        // unused floats and a scale.
        Zeros(8); writer.Write(1f); writer.Write(1f);
        writer.Write(10f); writer.Write(0f); writer.Write(5f);
        writer.Write(0f); writer.Write(0f); writer.Write(150f);
        writer.Write(49152); writer.Write(0); writer.Write(16384);
        Zeros(24); writer.Write(1f); writer.Write(1f); writer.Write(2f); Zeros(12);
        Text("Color"); writer.Write(3); writer.Write(0f); writer.Write(0); writer.Write(4f); writer.Write(6f); writer.Write(10f); Zeros(32);
        Text("None"); writer.Write(0);
        Text("Lifetime"); writer.Write(1); writer.Write(0.4f); Zeros(48);
        Text("None"); writer.Write(0);
        Text("CEFActionNotify_Trails"); Zeros(16); writer.Write(.5f); writer.Write(.5f); writer.Write(.35f); Zeros(12);
        Text("EFData_AnimNotify_Trails'MN_Sample_AnimNotify_Trails.Motion_1'");
        Text("ParticleSystem'FX_Sample.Slash'"); Zeros(36);
        return stream.ToArray();
    }

    private static void TestPlayback()
    {
        static bool Loops(int? repeat) =>
            SkillActionReader.Read(Action(loop: repeat)).Single().Stages.Single().Notifies[0].LoopAnimation;
        Assert(Loops(1) && !Loops(0) && !Loops(2) && !Loops(null) && !Loops(-1),
            "an alternate string, truncated record or non-boolean loop flag was mishandled");
        var source = new SkillActionStage("cast", 3, .5f, [
            new("Anim", 0, 2, null, "Cast", null, []) { LoopAnimation = true },
            new("PlayParticleEffect", .5f, 1, null, "FX.P", null, [new("Lifetime", 1, 2, 0, 0, 0)]),
            new("AKEvent", .75f, 0, null, "voice", null, []),
            new("PlayDecalEffect", 1, 2, null, null, null, []) { Decal = new(1, 1001, .25f, 1, .5f) { Modes = [4] } },
        ]);
        var played = source.ForPlayback();
        Assert(played is { Duration: 6, Rate: .5f } && played.Notifies is [
            { Duration: 4, LoopAnimation: true }, { Start: 1, Duration: 2, Parameters: [{ Value: 2 }] },
            { Start: 1.5f }, { Start: 2, Duration: 4, Decal: { FadeIn: .5f, Time: 2, FadeOut: 1, Modes: [4] } }],
            "stage, sound, effect trigger and decal fades should share a clock while system parameters stay intact");
        Assert(source.Duration == 3 && source.Notifies[1].Start == .5f && source.Notifies[3].Decal?.Time == 1 &&
            (source with { Rate = 2 }).ForPlayback().Duration == 1.5f, "playback mutated the catalogue");
        foreach (var bad in new[] { 0f, -.5f, 1e-8f, 10000f, float.NaN, float.PositiveInfinity })
            Assert((source with { Rate = bad }).ForPlayback() is { Rate: 1, Duration: 3 },
                "invalid playback speed changed the clock");
    }

    private static void TestReader()
    {
        var actions = SkillActionReader.Read(Action());
        Assert(actions.Count == 1 && actions[0].Id == 49410 && actions[0].Name == "가디언즈 크래쉬", "the action's id or name was not read");
        var stage = actions[0].Stages.Single();
        Assert(stage.Name == "일반 상태" && Math.Abs(stage.Duration - 1.1f) < 1e-6 && stage.Rate == 1, "the stage's name or length was not read");
        Assert(stage.Notifies.Count == 3 && stage.Notifies[0] is { Kind: "Anim", Asset: "SK_NotosCrash_01" },
            "the animation notify was not read: " + string.Join(", ", stage.Notifies.Select(notify => $"{notify.Kind}:{notify.Asset}")));
        var effect = stage.Notifies[1];
        static bool Aligned(string name, bool attach, bool flag) =>
            SkillActionReader.Read(Action(name, attach, flag)).Single().Stages.Single().Notifies[1].ActorAligned;
        Assert(!Aligned("Beam", true, true) && !Aligned("Wing", true, true) &&
            !Aligned("beam", false, true) && !Aligned("beam", true, false),
            "a beam label and group flags alone must not override the particle's socket orientation");
        static bool FollowsActor(int value, int length, bool attach = true) =>
            SkillActionReader.Read(Action("1", attach, rotationFlag: value, flagLength: length))
                .Single().Stages.Single().Notifies[1].ActorAligned;
        Assert(FollowsActor(1, 56) && FollowsActor(1, 60) && !FollowsActor(1, 60, false) &&
            !FollowsActor(0, 60) && !FollowsActor(2, 60) && !FollowsActor(1, 52),
            "absolute rotation depends on the attached component layout, independently of the track label");
        static bool WorldLaunch(string bone, int value, bool attached = false, int length = 56) =>
            SkillActionReader.Read(Action(attached: attached, flagLength: length, socket: bone, placement: value))
                .Single().Stages.Single().Notifies[1].ActorAligned;
        Assert(WorldLaunch("B_EffectRoot", 1) && WorldLaunch("b_effectworldzero", 1, length: 60) &&
            WorldLaunch("B_Root", 1) && !WorldLaunch("B_EffectRoot", 0) && !WorldLaunch("B_EffectRoot", 2) &&
            !WorldLaunch("B_EffectRoot", 1, true) && !WorldLaunch("FX_Mouth_01", 1) &&
            !WorldLaunch("B_EffectRoot", 1, length: 52),
            "detached world launches must retain actor axes only for recognised root origins and layouts");
        Assert(effect.IsParticle && Math.Abs(effect.Start - 0.22f) < 1e-6 && effect.Name == "Wing" &&
               effect.ParticlePath == "FX_PC_DDK_03.Group.Par_S_DDK_NotosCrash_Wing_01" &&
               effect.Asset == "FX_PC_DDK_03.Par_S_DDK_NotosCrash_Wing_01" && effect.Socket == "B_Wing_Root" && effect.Group == "FX-01",
            $"the effect notify was not read: start={effect.Start} name={effect.Name} set={effect.Group} asset={effect.Asset} socket={effect.Socket}");
        Assert(effect.Parameters.Count == 2 && effect.Parameters[0] is { Name: "Color", IsVector: true, X: 4, Y: 6, Z: 10 } &&
               effect.Parameters[1] is { Name: "Lifetime", IsVector: false } && Math.Abs(effect.Parameters[1].Value - 0.4f) < 1e-6,
            "the effect's parameters were not read");
        Assert(effect.Offset is [10, 0, 5] && effect.Lift is [0, 0, 150] && effect.Rotation is [270, 0, 90] && effect.Scale is [1, 1, 2],
            "the effect's offset, height, turn or scale was not read: " +
            $"offset={Show(effect.Offset)} lift={Show(effect.Lift)} rotation={Show(effect.Rotation)} scale={Show(effect.Scale)}");
        Assert(stage.Notifies[2] is { TrailTrack: "MN_Sample_AnimNotify_Trails.Motion_1", Asset: "FX_Sample.Slash",
            Attach: true, Start: .5f, Duration: .35f, Socket: null }, "lost recorded trail motion or material");
        Assert(actions[0].ParticleSystems.SequenceEqual(["FX_PC_DDK_03.Par_S_DDK_NotosCrash_Wing_01", "FX_Sample.Slash"]), "the action's effects were not listed");
        var choices = SkillTrailIndex.ForSystem([
            new("FX_Sample.Slash", "Hero.Side", "Hero", 2),
            new("fx_sample.SLASH", "Hero.Up", "Hero", 1),
            new("FX_Sample.Slash", "hero.side", "Hero", 3),
            new("FX_Other.Slash", "Hero.Down", "Hero", 0),
            new("FX_Sample.Slash_2", "Hero.Up2", "Hero", 0)
        ], "fx_sample", "slash");
        Assert(choices.Select(b => b.Track).SequenceEqual(["Hero.Up", "Hero.Side"]),
            "standalone trails must match the whole package and system, without duplicate paths");
    }

    private static void TestTrailTemplates()
    {
        UnrealNameEntry[] names = [new(0, "FX_A", 0), new(1, "FX_B", 0), new(2, "Slash", 0), new(3, "ParticleSystem", 0)];
        UnrealObjectImport Entry(int index, int owner, int name, int type = 3, int number = 0) =>
            new(index, default, new(type, 0), owner, new(name, number));
        UnrealObjectImport[] imports =
        [
            Entry(-1, 0, 0), Entry(-2, 0, 1), Entry(-3, -1, 2), Entry(-4, -2, 2), Entry(-5, -1, 2, 0),
            Entry(-6, -1, 2, number: 1), Entry(-7, -7, 2), Entry(-8, int.MinValue, 2), Entry(-9, -3, 2)
        ];
        Assert(ParticleEffectModels.TrailTemplates(imports, names, "fx_a", "SLASH").SetEquals([-3, -9]),
            "direct template resolution crossed package, class or numbered name boundaries, or followed a broken outer");
    }

    private static string Show(float[]? values) => values is null ? "none" : string.Join(",", values);

    private static void TestBranches()
    {
        static SkillActionStage Stage(string name, string? anim) =>
            new(name, 1, 1, anim is null ? [] : [new SkillActionNotify("Anim", 0, 1, null, anim, null, [])]);
        // A state check, the normal form (three stages), the dragon form (same animations), then a rune version.
        var action = new SkillAction(1, "test", [
            Stage("StageName", null), Stage("Normal", "SK_A_01"), Stage("StageName", "SK_A_02"), Stage("StageName", "SK_A_03"),
            Stage("Dragon", "SK_A_01"), Stage("StageName", "SK_A_02"), Stage("StageName", "SK_A_03"),
            Stage("StageName", null), Stage("Main", "SK_A_Custom_01"), Stage("StageName", "SK_A_03"),
        ]);
        var branches = SkillCatalog.Branches(action);
        Assert(branches.Count == 2 && branches[0].Name == "Normal" && branches[0].Stages.Count == 3 &&
               branches[1].Name == "SK_A_Custom_01" && branches[1].Stages.Count == 2,
            "skill versions were not split as expected: " + string.Join(", ", branches.Select(branch => $"{branch.Name}({branch.Stages.Count})")));

        // A charged skill whose overcharge plays its charge again: the overcharged version keeps the opening.
        var charged = new SkillAction(2, "test", [
            Stage("Main", "SK_B_01"), Stage("Charge", "SK_B_02"), Stage("StageName", "SK_B_03"),
            Stage("OverCharge", "SK_B_02"), Stage("StageName", "SK_B_03"),
        ]);
        var versions = SkillCatalog.Branches(charged);
        Assert(versions.Count == 2 && versions[0].Stages.Count == 3 && versions[1].Name == "OverCharge" &&
               versions[1].Stages.Select(stage => stage.Name).SequenceEqual(["Main", "OverCharge", "StageName"]),
            "an overcharged version was not split off: " + string.Join(", ", versions.Select(branch => $"{branch.Name}({string.Join("/", branch.Stages.Select(stage => stage.Name))})")));
    }
}
