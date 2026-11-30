using Arkive.Core.Extraction;

namespace Arkive.SmokeTests;

/// <summary>The one-step zone kit: how it finds what belongs with a map.</summary>
internal static class ZoneKitSmokeTests
{
    internal static IReadOnlyList<SmokeTestCase> Cases { get; } =
    [
        new("finds a character's family, its other packages, its effects and its skill files for a zone kit", TestFamilies),
    ];

    private static void TestFamilies()
    {
        Assert(ZoneKitPlanner.Family("mn_abcd_00") == "abcd" && ZoneKitPlanner.Family("wp_mn_abcd_01") == "abcd" &&
               ZoneKitPlanner.Family("FX_MN_ABCD_00_K") == "abcd" && ZoneKitPlanner.Family("mn_abcd_00-1") == "abcd" &&
               ZoneKitPlanner.Family("np_abcd_00") is null && ZoneKitPlanner.Family("cine_prob_08") is null,
            "a character package's family is not read from its name");
        string[] packages =
        [
            "mn_abcd_00", "MN_ABCD_02", "mn_abcd_00_ani", "mn_abcd_00_animnotify_trails", "wp_mn_abcd_00", "sk_mn_abcd_00",
            "fx_mn_abcd_00", "fx_mn_abcd_00_k", "mn_abcde_00", "wp_mn_abcde_00", "fx_mn_abcde_00", "np_abcd_00", "s_mob_abcd1",
        ];
        var characters = ZoneKitPlanner.CharacterPackages(packages, "abcd");
        Assert(characters.SequenceEqual(["mn_abcd_00", "mn_abcd_00_ani", "mn_abcd_02", "sk_mn_abcd_00", "wp_mn_abcd_00"]),
            "the family's packages are wrong (a longer family name or the trails crept in): " + string.Join(',', characters));
        var effects = ZoneKitPlanner.EffectPackagesOf(packages, "abcd");
        Assert(effects.SequenceEqual(["fx_mn_abcd_00", "fx_mn_abcd_00_k", "mn_abcd_00_animnotify_trails"]),
            "the family's effect packages are wrong: " + string.Join(',', effects));
        var actions = ZoneKitPlanner.ActionFilesOf(characters);
        Assert(actions.SequenceEqual(["MN_ABCD_00", "MN_ABCD_02"]), "skill files are not named after the bodies alone: " + string.Join(',', actions));
    }
}
