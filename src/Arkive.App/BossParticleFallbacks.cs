using Arkive.Core.BossAttacks;

namespace Arkive.App;

/// <summary>
/// Preview only. These action records name systems absent from the Western packages.
/// Each fallback is restricted to the observed owner, skill and complete authored path.
/// Never apply this table to catalog searches, exports or edits.
/// </summary>
internal static class BossParticleFallbacks
{
    internal sealed record Source(string Asset, int Skill, int LaneSections = 0)
    {
        // SK15 marks the near corners of three consecutive sections. A replacement
        // ground burst is centred. Only shift when the stage confirms both edges.
        public float[]? PlaybackOffset(float[]? position, BossAttackStage? stage)
        {
            if (LaneSections == 0 || position is not [var x, var y, var z] || stage == null) return position;
            foreach (var area in BossAttackGround.Shapes(stage))
            {
                if (area is not { Kind: "hit", Angle: 0, Area: { Shape: BossAreaShape.Rectangle,
                        IsPlacedFromCaster: true, Range: > 0, Angle: > 0 } }) continue;
                var length = area.Area.Range / LaneSections;
                var section = (x - area.X) / length;
                if (section >= 0 && section < LaneSections && MathF.Abs(section - MathF.Round(section)) < .001f &&
                    MathF.Abs(y - area.Y - area.Area.Angle * .5f) < .01f)
                    return [x + length * .5f, area.Y, z];
            }
            return position;
        }
    }

    private const string Akkan = "FX_MN_TSLC_03_Z.Par_Z_TSLC_";
    private const string AkkanX = "FX_MN_TSLC_03_X.Par_X_TSLC_";
    private const string Mordum = "FX_MN_KZAN_00_R.Par_R_KZAN_00_";
    private const string Roar = "FX_MN_BOSS_02.RPAT.Par_V_";
    private const string Guardian = "FX_MN_BOSS_02.RPAT.Par_M_RPAT_";

    private sealed record Rule(string Owner, int[] Skills, Source Source);

    private static readonly Dictionary<string, Rule> Rules = new(StringComparer.OrdinalIgnoreCase)
    {
        // The other Att_Battle_17_02 takes use chest04 on FX_02. The newer cue still has that name.
        ["FX_MN_CNBG_00_P.Par_P_CNBG_Atk17_chest07"] =
            new("MN_CNBG_00", [4306317], new("FX_MN_CNBG_00_P.Par_P_CNBG_Atk17_chest04", 4306317)),
        // The older Hit at the same time and offset is disabled here, but plays in 4222906.
        ["FX_MN_LDAC_01.Par_P_LDAC_01_atk01_01"] =
            new("MN_LDAC_01", [4222959, 4222961, 4222962], new("FX_MN_LDAC_01.Par_Y_LDAC_01_atk01_01", 4222906)),

        // The StartControl charge at scale 3.5 and the strike 750 units forward.
        [Mordum + "Sk_53_01"] = new("MN_KZAN_00", [4285575, 4285576], new(Mordum + "Sk_59_01", 4285593)),
        [Mordum + "Sk_53_02"] = new("MN_KZAN_00", [4285575, 4285576], new(Mordum + "Sk_60_04", 4285594)),

        // The Ark Booster pause is a one-shot cue. Use the boss's own finite time burst.
        ["FX_BS_08.Par_V_utorial_TimeSpace_01"] = new("MN_CNCU_00", [43000056, 43000057, 43000058, 43000059],
            new("FX_MN_CNCU_00_J.Par_J_CNCU_SK36_Time_01_ReverseEnd", 4300053)),

        // The guardian's roar uses the RPAT group, even for the cue named RRAT.
        [Roar + "RPAT_Foot_dust_01"] = new("MN_RPAT_00", [538600], new(Guardian + "Traildust_01_LOC_INT", 538950)),
        [Roar + "RPAT_Cast_01"] = new("MN_RPAT_00", [538600], new(Guardian + "breathCast_01_1", 538904)),
        [Roar + "RPAT_Voice_02"] = new("MN_RPAT_00", [538600], new(Guardian + "Voice_01", 538919)),
        [Roar + "RRAT_sajahoo_shot_02"] = new("MN_RPAT_00", [538600], new(Guardian + "SandCast_03_LOC_INT", 538998)),
        [Roar + "RPAT_Voice_03"] = new("MN_RPAT_00", [538600], new(Guardian + "Voice_01", 538919)),
        [Roar + "RPAT_shot_exp_02"] = new("MN_RPAT_00", [538600], new(Guardian + "Sand_Exp_01_LOC_INT", 538954)),
        [Roar + "RPAT_shot_exp_01"] = new("MN_RPAT_00", [538600], new(Guardian + "Sand_Exp_03_LOC_INT", 538951)),
        [Roar + "RPAT_GR_exp_01"] = new("MN_RPAT_00", [538600], new(Guardian + "Sand_Exp_02_2_LOC_INT", 538960)),

        // Akkan's third form. Retain the mouth, hand and world transforms from SK14 / SK15.
        // Floor cues have no stop time, unlike the sustained breath and its three timed ground patches.
        [Akkan + "Sk14_01"] = new("MN_TSLC_03", [4242566], new(AkkanX + "Cast_07_01", 4242517)),
        [Akkan + "SK14_Breath_01"] = new("MN_TSLC_03", [4242566], new(AkkanX + "Beam_07_01", 4242517)),
        [Akkan + "SK14_floor01_1"] = new("MN_TSLC_03", [4242566], new(Akkan + "SwingDust_03_01", 4242503)),
        [Akkan + "SK14_floor01_2"] = new("MN_TSLC_03", [4242566], new(Akkan + "Dust_04", 4242522)),
        [Akkan + "SK14_Cast_01"] = new("MN_TSLC_03", [4242566], new(AkkanX + "Cast_06_01", 4242514)),
        [Akkan + "Sk14_EnergyBuster_01"] = new("MN_TSLC_03", [4242566], new(Akkan + "EnergyBuster_03_01", 4242527)),
        [Akkan + "SK14_Scratch_02"] = new("MN_TSLC_03", [4242566, 4242567], new(Akkan + "Scratch_02", 4242519)),
        [Akkan + "Sk15_02"] = new("MN_TSLC_03", [4242566], new(Akkan + "Sk06_03_01", 4242509)),
        [Akkan + "SK14_Ground_01"] = new("MN_TSLC_03", [4242566], new(Akkan + "Sk06_07", 4242522)),
        [Akkan + "Sk14_05"] = new("MN_TSLC_03", [4242566], new(Akkan + "Shout_001", 4242522)),
        [Akkan + "SK14_Crack_01"] = new("MN_TSLC_03", [4242567], new(Akkan + "Crack_02_01", 4242506)),
        [Akkan + "SK15_Cast_01"] = new("MN_TSLC_03", [4242568], new(AkkanX + "Cast_06_01", 4242514)),
        [Akkan + "SK15_Breath_02"] = new("MN_TSLC_03", [4242568], new(AkkanX + "Beam_07_01", 4242517)),
        [Akkan + "SK15_Breath_01"] = new("MN_TSLC_03", [4242568], new(AkkanX + "Beam_07_01", 4242517)),
        [Akkan + "Sk15_01"] = new("MN_TSLC_03", [4242568], new(Akkan + "Sk06_03_01", 4242509, LaneSections: 3)),
        [Akkan + "SK15_Cast_02"] = new("MN_TSLC_03", [4242568], new(AkkanX + "HandCast_16_05", 4242570)),
        [Akkan + "SK15_Atk_02_06"] = new("MN_TSLC_03", [4242568], new(Akkan + "Atk_02_06", 4242505)),
    };

    internal static Source? Lookup(string actionFile, int skill, string asset) =>
        Rules.TryGetValue(asset, out var rule) && rule.Owner.Equals(actionFile, StringComparison.OrdinalIgnoreCase) &&
        rule.Skills.Contains(skill) ? rule.Source : null;
}
