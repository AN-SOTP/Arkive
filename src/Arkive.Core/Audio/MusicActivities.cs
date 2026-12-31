using System.Text.RegularExpressions;

namespace Arkive.Core.Audio;

// Keys are the level identifiers in ZoneBase.LoadingSound, including the mode and
// ocean banks. Keep the map lookup independent of translated display strings.
internal static class MusicActivities
{
    public const string Dungeons = "Abyssal Dungeons";
    public const string Argos = "Abyss Raid · Argos";
    public const string Behemoth = "Epic Raid · Behemoth";
    public const string Kayangel = "Kayangel";
    public const string Ivory = "Ivory Tower of Chaos";
    private const string Guardians = "Guardian Raids";
    private const string Tarkal = "Assault Raid · Tarkal";
    private const string Final = "Kazeros Raid · Final Act · ";

    // ZoneBase 37001–37042. Each has a separate entrance and no internal checkpoints.
    private static readonly Dictionary<string, string> Dungeon = new()
    {
        ["gatepara"] = "Sea of Indolence", ["gatepara2"] = "Tranquil Karkosa", ["gatepara3"] = "Alaric's Sanctuary",
        ["gatepara_c_01"] = "Sea of Indolence", ["gatepara_c_02"] = "Tranquil Karkosa",
        ["gatepara_c_03"] = "Alaric's Sanctuary", ["elveria_ed_01"] = "Demon Beast Canyon",
        ["elveria_ed_02"] = "Necromancer's Origin", ["palacedp_ed_01"] = "Hall of the Twisted Warlord",
        ["palacedp_ed_02"] = "Hildebrandt Palace", ["arroganta_ed_01"] = "Road of Lament",
        ["arroganta_ed_02"] = "Forge of Fallen Pride", ["orehaw_ed_01"] = "Aira's Oculus", ["orehaw_ed_02"] = "Oreha Preveza"
    };

    // ZoneBase 30801–10, 30831/33, 30864 and 30881–87. Loading events and
    // cues often use different map names. No checkpoint order is implied here.
    private static (string Album, string Area)? RaidMap(string key) => key switch
    {
        "raid_mistracia" or "mistracia" or "mistracia_popup_start" => ("Abyss Raid · Mystic", "Mystracia"),
        "raid_dccastle" or "kaishuter" => ("Abyss Raid · Kaishuter", "Destroyed Chaos Sanctuary"),
        "raid" => (Guardians, "Frost Haven"),
        "raid_fog" => (Guardians, "Foggy Ridge"),
        "rad_redsanddst" or "raid_red" => (Guardians, "Red Sand Desert"),
        "rad_drlands" or "raid_drlands" => (Guardians, "Scarred Crimson Land"),
        "rad_landdrysc" or "raid_landdrysc" => (Guardians, "Woeful Drylands"),
        "raid_fogfore" or "fogfore" => (Guardians, "Aberrant Mist Forest"),
        "raid_ssswamp" or "ssswamp" => (Guardians, "Shadowed Swamp of Silence"),
        "rad_ruinton" or "ruinton" => (Guardians, "Faded Oblivion Ruins"),
        "rad_shatteredbs" or "shatteredbs" => (Guardians, "Fragmented Blood Scar"),
        "rad_landsv" or "landsv" => (Guardians, "The Pathless Lands"),
        "rad_event_winter" or "winterr" => (Guardians, "Winter event"),
        "raid_win" or "raid_lose" or "raid_last_1m" => (Guardians, "Shared"),
        _ => null
    };

    // SceneReplay 1204201–1204507, followed by zones 12046–12050, 11628 and 11614.
    private static readonly Dictionary<string, (int Order, string Area)> Story = new()
    {
        ["contland"] = (1, "Contaminated Land"), ["trisionf"] = (2, "Trixion · Light Tree"),
        ["castleabs"] = (3, "Abyssal Fortress"), ["fatechamber"] = (4, "Contract Chamber"),
        ["condeath"] = (5, "Diaspero Territory"), ["trix"] = (6, "Trixion · After the battle"),
        ["realmbyndgt"] = (7, "The World Beyond the Rift"), ["cradleodr"] = (8, "Cradle of Order"),
        ["colfaterania"] = (9, "Collapsing Petrania"), ["cerevictory"] = (10, "Allied Forces Site of Triumph"),
        ["bvictorysite"] = (11, "Velyonar Site of Triumph")
    };

    public static int AlbumOrder(string album) =>
        album.StartsWith(Final, StringComparison.Ordinal)
            ? Story.Values.FirstOrDefault(s => s.Area == album[Final.Length..]).Order : 0;

    private static string Key(string name)
    {
        if (!name.StartsWith("bgm_", StringComparison.Ordinal)) return name;
        var key = name[4..];
        // The level suffix itself can contain "_m", as in _level_mogurobosszone.
        int end = key.IndexOf("_level_", StringComparison.Ordinal);
        if (end < 0) end = key.IndexOf("_m", StringComparison.Ordinal);
        return end < 0 ? key : key[..end];
    }

    public static string? Collection(string name, string set)
    {
        if (!set.StartsWith("s_bgm_", StringComparison.OrdinalIgnoreCase)) return null;
        if (set.Contains("raid", StringComparison.OrdinalIgnoreCase)) return "Raids";
        string key = Key(name);
        if (set.Equals("s_bgm_mode2", StringComparison.OrdinalIgnoreCase) &&
            key is "catheralh_ed_01" or "catheralh_ed_02") return Dungeons;
        if (set.Equals("s_bgm_mode", StringComparison.OrdinalIgnoreCase))
        {
            if (key is "temple" or "raid_temple" or "desertedar" or "behen" || RaidMap(key) != null) return "Raids";
            if (key is "hgnellasia_ed" or "cradleel_ed" or "dchaosa_ed" or "cgardena_ed" || Dungeon.ContainsKey(key))
                return Dungeons;
        }
        if (key == "rad_shads" && set.Equals("s_bgm_limlake_s", StringComparison.OrdinalIgnoreCase)) return "Raids";
        return set.Equals("s_bgm_ocean2", StringComparison.OrdinalIgnoreCase) && Dungeon.ContainsKey(key) ? Dungeons : null;
    }

    public static RaidPosition? OtherPosition(string name, int cue)
    {
        var key = Key(name);
        if (Dungeon.TryGetValue(key, out var dungeon)) return new(0, 0, cue, null, dungeon);
        if (RaidMap(key) is { } map) return new(0, 0, cue, map.Area, map.Album);
        if (key == "rad_shads") return new(0, 0, cue, "Tarkal, Flame of Darkness", Tarkal);
        // On maps with multiple checkpoints the boundary is estimated from the named
        // approach, ready and boss events. Preserve retired encounters outside live routes.
        switch (key)
        {
            case "temple": case "raid_temple":
                // The bank numbers the final battle M06, before its M07 introduction.
                int gate = name.Contains("final_phase") || cue == 7 ? 3 : cue >= 4 ? 2 : 1;
                return new(gate, 0, cue, "Temple of Reconstructed Memory", Argos);
            case "catheralh_ed_01": return new(1, 0, cue, "Archbishop Arcenos", "Horizon Cathedral");
            case "catheralh_ed_02": return new(2, 0, cue, "Arcenos, Vanguard of Fanaticism", "Horizon Cathedral");
            case "holyrg_ed": return new(1, 0, cue, "Belgardin, Arbiter of Death", "Shadow Raid · Belgardin");
            case "dkragma_ed": return new(2, 0, cue, "Phaetus An Kragma", "Shadow Raid · Belgardin");
            case "desertedar": return new(1, 0, cue, "Neglected Ancient Ruin", Behemoth);
            case "behen": return new(2, 0, cue, "Behemoth's Hideout", Behemoth);
            case "heartrb_ed": return cue < 4 ? new(1, 0, cue, "Leader Lugaru, Destroyer Lucas") :
                new(2, 0, cue, "Demon Beast Commander Valtan");
            case "gardentp_ed": return cue switch
            {
                0 => new(0, 0, cue, "Vykas"),
                < 4 => new(1, 0, cue, name.Contains("inquebusdream") ? "Nightmarish Morphe" : "Incubus Morphe", RaidMusic.VykasLegacy),
                < 8 => new(1, 0, cue, "Covetous Devourer Vykas"),
                _ => new(2, 0, cue, "Covetous Legion Commander Vykas")
            };
            case "midnightc_ed": return cue switch
            {
                < 6 => new(1, 0, cue, "Saydon"), < 11 => new(2, 0, cue, "Kakul"),
                _ => new(3, 0, cue, "Kakul-Saydon")
            };
            // Zone 37101. M03 ends the guard encounter and restores the same
            // preparation playlist that M04 starts for the current first gate.
            case "hgnellasia_ed": return cue switch
            {
                0 => new(0, 0, cue, null, Kayangel),
                < 4 => new(1, 0, cue, "Skygate Nelasia", RaidMusic.KayangelLegacy),
                _ => new(1, 0, cue, "Tienis", Kayangel)
            };
            case "cradleel_ed": return cue < 6 ? new(2, 0, cue, "Prunya", Kayangel) : new(3, 0, cue, "Lauriel", Kayangel);
            case "dchaosa_ed": return cue < 5 ? new(1, 0, cue, "Kaltaya, the Blooming Chaos", Ivory) :
                new(2, 0, cue, "Rakathus, the Lurking Arrogance", Ivory);
            case "cgardena_ed": return cue switch
            {
                0 => new(0, 0, cue, null, Ivory),
                >= 2 and <= 4 => new(3, 0, cue, "Firehorn", RaidMusic.IvoryLegacy),
                _ => new(3, 0, cue, "Lazaram, the Trailblazer", Ivory)
            };
        }
        var prefix = key.Split('_', 2)[0];
        if (Story.TryGetValue(prefix, out var scene) && (key.EndsWith("_1end") || key.EndsWith("_d") || key == "fatechamber"))
            return new(0, 0, cue, null, Final + scene.Area);
        return null;
    }

    public static int Sequence(MusicEntry e)
    {
        var name = e.EventName;
        if (e.Album == Argos && e.Raid.Gate == 3)
            return name.Contains("readyfor") ? 1 : name.Contains("final_phase") ? 2 : 3;
        if (e.Raid.Cue == 0 && !name.Contains("_m00")) return int.MaxValue;
        return e.Raid.Cue;
    }

    private const string AkkanMap = "pandemcl_ed_02_";
    private const string RedMoon = AkkanMap + "m11_scene_illiakan2ndphasedeath";
    internal const string KartheonSkip = RedMoon + "_skipend";

    internal const string SwordIntro = "bgm_valhatrond_ed_03_m06_battle_sword";
    internal const string SwordScene = "bgm_valhatrond_ed_03_m07_scene_kamenwithsword";
    internal const string SwordBattle = SwordScene + "_battlemusicstart";
    private const string LightquellerBattle = "Thaemine the Lightqueller · Battle";

    // Some numbered battle events have no audio actions. The preceding
    // cutscene actually starts the battle playlist on its enabled timeline.
    public static string? BattleTransition(string name) => name switch
    {
        "bgm_gardentp_ed_m10_mscene_biackiss_awaken_skipend" => "Vykas · Awakened battle",
        "bgm_cradleel_ed_m08_scene_lauriellastphase_skipend" => "Lauriel · Phase 2",
        "bgm_sennarb_ed_02_m05_scene_to2ndphase_skipend" => "Brelshaza · Phase 2",
        "bgm_sennarb_ed_02_m07_scene_to3rdphase_skipend" => "Brelshaza · Phase 3",
        "bgm_valhatrond_ed_01_m09_scene_3rdphaseentry_skipend" => "Killineza · Phase 3",
        SwordBattle => LightquellerBattle,
        "bgm_valhatrond_ed_03_m13_scene_shadowworld_skipend" => "Thaemine · Shadow world battle",
        "bgm_valhatrond_ed_04_m07_scene_2ndfakeclear_skipend" => "Thaemine · Eclipse",
        "bgm_pandemcl_ed_01_m10_scene_bossattackingpriests_skipend" => "Maurug · Phase 2",
        _ => null
    };

    private static readonly Dictionary<string, string> Scenes = new()
    {
        ["temple_m03_1st_phase"] = "Argos · Phase 1",
        ["temple_m04_2nd_phase"] = "Argos · Phase 2",
        ["temple_m02_scene_readyfor_1st_phase"] = "Argos · Phase 1 intro",
        ["temple_m04_scene_readyfor_2nd_phase"] = "Argos · Phase 2 intro",
        ["temple_m03_scene_1st_phaseclear"] = "Argos · End of phase 1",
        ["temple_m06_scene_2nd_phaseclear"] = "Argos · End of phase 2",
        ["temple_m05_midboss"] = "Argos · Mid-boss",
        ["temple_m05_scene_midbossclear"] = "Argos · Mid-boss defeated",
        ["catheralh_ed_01_m02_scene_meetarcenos"] = "Encounter with Arcenos",
        ["catheralh_ed_01_m03_battle_archbishoparcenos"] = "Archbishop Arcenos · Battle",
        ["catheralh_ed_02_m02_scene_transformarcenos"] = "Arcenos Transforms",
        ["catheralh_ed_02_m03_battle_sylmaelarcenos"] = "Arcenos · Battle",
        ["catheralh_ed_02_m04_scene_ringthebell"] = "Ringing the Bell",
        ["catheralh_ed_02_m05_scene_arcenosdeath"] = "Defeat Arcenos",
        ["contland_d_m03_scene_airship"] = "Airship Rising Overhead",
        ["contland_d_m04_scene_mystic"] = "Adventurer Soaring on a Mystic",
        ["trisionf_d_m01_scene_akrasia"] = "Beatrice Overlooking Arkesia",
        ["trisionf_d_m03_scene_tree"] = "Blooming Light Tree",
        ["trisionf_d_m04_scene_castleabyss"] = "To the Abyssal Fortress",
        ["castleabs_d_m01_scene_castleentry"] = "Abyssal Fortress Adventurer",
        ["castleabs_d_m03_scene_disappearingtree"] = "Dwindling Light Tree",
        ["castleabs_d_m04_scene_castleinsideentry"] = "Enter the Cradle of Doom",
        ["castleabs_d_m06_scene_meetbogakk"] = "Demon Hatchery",
        ["castleabs_d_m08_scene_estherappear"] = "Sidereal Arrival",
        ["castleabs_d_m10_scene_burninghatchery"] = "Burning Hatchery",
        ["fatechamber_m03_scene_amancontract"] = "Armen Forced into a Contract",
        ["fatechamber_m06_scene_amanillusion"] = "Armen Suffering Hallucinations",
        ["fatechamber_m07_scene_amanstruggle"] = "Bound Armen's Final Struggle",
        ["fatechamber_m09_scene_castleabyss"] = "Emerging Fortress of Destruction",
        ["bvictorysite_1end_mscene01_gloriousending"] = "Glorious Ending",
        ["bvictorysite_1end_mscene02_newbeginning"] = "New Beginning",
        ["bvictorysite_1end_mscene99_viewpoint_bridge"] = "Viewpoint · Bridge",
        ["bvictorysite_1end_mscene99_viewpoint_monument"] = "Viewpoint · Monument",
        ["cerevictory_1end_m01_scene_endofwar1"] = "End of the War · Part 1",
        ["cerevictory_1end_m02_scene_endofwar2"] = "End of the War · Part 2",
        ["cerevictory_1end_m04_scene_victorydeclaration"] = "Declaration of Victory",
        ["condeath_1end_m01_scene_storysummary"] = "The story so far",
        ["condeath_1end_m03_scene_tracefall"] = "Following the fall",
        ["condeath_1end_m05_scene_risingabyssflame"] = "Rising Abyssal Flame",
        ["condeath_1end_m06_scene_frozenwall"] = "Frozen Wall",
        ["condeath_1end_m07_scene_amanresonance"] = "Armen's Resonance",
        ["condeath_1end_m10_scene_basiliusandveronica"] = "Basilius and Veronica",
        ["condeath_1end_m11_scene_runclaudia"] = "Claudia Runs",
        ["condeath_1end_m13_scene_amanreveal"] = "Armen Revealed",
        ["trix_1end_m00_scene_arrivingtrision"] = "Arrival in Trixion",
        ["trix_1end_m02_scene_unleashedark"] = "Unleashing the Ark",
        ["trix_1end_m06_scene_meettheark"] = "Encounter with the Ark",
        ["trix_1end_m09_scene_arkpower"] = "Power of the Ark",
        ["trix_1end_m10_scene_deathpero"] = "Diaspero",
        ["trix_1end_m12_beyondcrack"] = "Beyond the Rift",
        ["realmbyndgt_1end_m01_worldend"] = "World's End",
        ["realmbyndgt_1end_m04_branchesandcradle"] = "Branches and the Cradle",
        ["realmbyndgt_1end_m06_esthertocradle"] = "Sidereals at the Cradle",
        ["cradleodr_1end_m01_scene_meetkazeroth"] = "Encounter with Kazeros",
        ["cradleodr_1end_m03_scene_fallingpc"] = "The Adventurer Falls",
        ["cradleodr_1end_m04_1_scene_kazerothattack"] = "Kazeros Attacks",
        ["cradleodr_1end_m05_scene_arrivingground"] = "Landing",
        ["cradleodr_1end_m07_scene_syandy"] = "Shandi",
        ["cradleodr_1end_m08_scene_destroykazeroth"] = "Destruction of Kazeros",
        ["cradleodr_1end_m10_scene_orderfragment"] = "Fragment of Order",
        ["colfaterania_1end_m01_scene_collapsingfaterania"] = "Collapsing Petrania",
        ["colfaterania_1end_m07_scene_sacrifice"] = "Sacrifice",
        ["heartrb_ed_m05_mscene_valtanrevive"] = "Valtan Returns to Life",
        ["heartrb_ed_m09_mscene_valtandead"] = "Valtan Ripped to Shreds",
        ["gardentp_ed_m02_mscene_inquebusappear"] = "Morphe's Entrance",
        ["hgnellasia_ed_m02_battle_guardofthefirmament"] = "Guard of the Firmament · Battle",
        ["cgardena_ed_m04_finish_firehorn"] = "Firehorn · Defeat",
        ["orehaw_ed_02_level_mogurobosszone"] = "Moguro · Battle",
        ["kaishuter_m04_lastbattle"] = "Kaishuter · Final battle",
        ["kaishuter_m02_mscene_gotophase4"] = "Kaishuter · Transition to phase 4",
        ["kaishuter_m03_newspace"] = "Kaishuter · New area",
        ["rad_shads_m06_scene_to2phase"] = "Tarkal · Transition to phase 2",
        ["mistracia_m02_1st_phase"] = "Mystic · Phase 1",
        ["mistracia_m01_scene_appear"] = "Mystic · Encounter",
        ["mistracia_m01_scene_appear_end"] = "Mystic · Encounter ends",
        ["mistracia_m03_scene_1stappear"] = "Mystracia · First appearance",
        ["mistracia_m03_scene_1stappear_end"] = "Mystracia · First appearance ends",
        ["mistracia_m04_scene_arrival_end"] = "Mystracia · Arrival ends",
        ["raid_m01_aman_scene"] = "Frost Haven · Armen",
        ["gardentp_ed_m10_mscene_biackiss_awaken"] = "Vykas Awakens",
        ["raid_win"] = "Raid victory",
        ["raid_lose"] = "Raid defeat",
        ["raid_last_1m"] = "Final minute",
        ["mistracia_popup_start"] = "Mystracia · Opening",
        ["palacedp_ed_01_m04_bosszone"] = "Hall of the Twisted Warlord · Boss battle",
        ["palacedp_ed_02_m08_boss_finalphase"] = "Hildebrandt Palace · Final phase",
        ["gatepara_c_03_m10_scene_start_p2"] = "Alaric · Phase 2 intro",
        ["gatepara_c_03_m11_battle_arkadia_p2"] = "Alaric · Phase 2 battle",
        ["sennarb_ed_02_m07_scene_to3rdphase"] = "Brelshaza · Transition to phase 3",
        ["gardentp_ed_m05_mscene_biackissappear"] = "Vykas Reveals Herself",
        ["gardentp_ed_m07_mscene_biackiss_hairdown"] = "To Desire's Birth",
        ["gardentp_ed_m12_mscene_biackissdead"] = "Desire Swallows Vykas",
        ["midnightc_ed_m02_scene_movetocircus"] = "The Circus Begins",
        ["midnightc_ed_m06_scene_movetobook"] = "Saydon Moves on to the Next Chapter",
        ["midnightc_ed_m11_scene_movetodarkcircus"] = "Kakul and Saydon · Genre Change",
        ["midnightc_ed_m18_scene_fakeclear"] = "Kakul and Saydon · Clear Postponed",
        ["midnightc_ed_m20_scene_finish"] = "Say Goodbye to Kakul and Saydon",
        ["astalgiap_ed_02_m04_scene_ashutarote_appear"] = "Ashtarot's Entrance",
        ["astalgiap_ed_02_m07_scene_primevalnightmare_appear"] = "Nightmare Born from Primal Chaos",
        ["pandemcl_ed_01_m01_scene_entry"] = "Enter Corrupt Lord's Pandemonium",
        ["pandemcl_ed_01_m04_scene_meetmaurg"] = "Reunion with Griefbringer",
        ["pandemcl_ed_02_m04_scene_meetilliakan1stphase"] = "Empowered Akkan",
        ["valhatrond_ed_01_m01_scene_entry"] = "Dark Baratron",
        ["valhatrond_ed_01_m05_scene_meetkhilinesa"] = "Encounter with Killineza",
        ["valhatrond_ed_01_m14_scene_khilinesadeath"] = "Killineza's Fall",
        ["valhatrond_ed_02_m01_scene_entry"] = "Edge of Darkness",
        ["valhatrond_ed_02_m04_scene_meetvalinak"] = "Encounter with Valinak",
        ["valhatrond_ed_02_m08_scene_valinakdeath"] = "Valinak's End",
        ["valhatrond_ed_03_m01_scene_enrty3rd"] = "To Thaemine",
        ["valhatrond_ed_03_m05_scene_meetkamen"] = "Encounter with Thaemine",
        ["valhatrond_ed_03_m03_scene_warptoready"] = "Thaemine the Lightqueller · Warp",
        ["valhatrond_ed_03_m03_scene_warptoready2_jump"] = "Thaemine the Lightqueller · Jump",
        ["valhatrond_ed_03_m11_scene_expansion"] = "Area Expansion",
        ["valhatrond_ed_03_m13_scene_shadowworld"] = "The Dark Side",
        ["valhatrond_ed_03_m15_scene_ending3rd"] = "Sidereal Assembly",
        ["valhatrond_ed_04_m03_scene_meetagainkamen"] = "Thaemine Revisited",
        ["valhatrond_ed_04_m05_scene_fakeclear"] = "Thaemine, Monarch of Darkness",
        ["valhatrond_ed_04_m06_prop_startfinalkamen"] = "Thaemine, Conqueror of Stars",
        ["valhatrond_ed_04_m07_scene_2ndfakeclear"] = "Apocalyptic Poem",
        ["valhatrond_ed_04_m09_scene_ending4th"] = "Return to Arkesia",
        ["desertedar_m01_scene_entry"] = "The Abandoned Ancient Ruin",
        ["desertedar_m03_scene_behemothappear"] = "Encounter with Behemoth",
        ["desertedar_m08_scene_finish"] = "Behemoth Retreating",
        ["behen_m02_scene_entry"] = "Behemoth's Hideout",
        ["behen_m07_scene_behimothclear"] = "Disappearing Chaos Storms",
        ["sennarb_ed_01_m01_scene_entry"] = "Valley of Piercing Screams",
        ["sennarb_ed_01_m03_scene_abrelshudfreeze"] = "Brelshaza Freezes Kurzan",
        ["sennarb_ed_01_m08_scene_narokappear"] = "Narok the Butcher",
        ["sennarb_ed_01_m12_scene_narokclear"] = "Narok's Doom",
        ["sennarb_ed_02_m01_scene_entry"] = "Nightmare-Tainted Sennir Basin",
        ["sennarb_ed_02_m03_scene_meetabrelshud"] = "Brelshaza Gets in the Way",
        ["sennarb_ed_02_m09_scene_abrelshud_clear"] = "Barrier in Kurzan",
        ["aeuvekv_ed_01_m01_scene_entry"] = "Demonstration Operation",
        ["aeuvekv_ed_01_m04_scene_meetilliakan"] = "Enter Akkan",
        ["aeuvekv_ed_01_m09_scene_illiakanclear"] = "End of an Evil Destiny",
        ["aeuvekv_ed_02_m01_scene_entry"] = "Giant's Counterstrike",
        ["aeuvekv_ed_02_m05_scene_meetegir"] = "Aegir, the Oppressor",
        ["aeuvekv_ed_02_m14_scene_egirclear"] = "Aegir's Destruction",
        ["antaresm_ed_01_m04_scene_kamenappear"] = "Thaemine, Master of Darkness",
        ["antaresm_ed_01_m06_scene_infernasappear"] = "Infernas, the Creature of Darkness",
        ["antaresm_ed_02_m01_scene_entry2ndgate"] = "Great War of the Guardians",
        ["antaresm_ed_02_m04_scene_meetnightlea"] = "Naitreya, the Blossoming Fear",
        ["antaresm_ed_02_m07_scene_absorbvelganus"] = "The Predator That Absorbed Velganos",
        ["antaresm_ed_03_m04_scene_meetmordoom"] = "Mordum, the Abyssal Punisher",
        ["antaresm_ed_03_m11_scene_clear3rdgate"] = "Vairgrys's Return",
        ["froztc_m01_scene_entry"] = "Sian's Memorial and Sacria's Invasion",
        ["froztc_m03_scene_sercaappear"] = "Witch of Agony, Serca Appears",
        ["froztc_m05_scene_sercadead"] = "Fallen Serca",
        ["froztc_m07_scene_corvuthappear"] = "A Shadow Reveals Itself",
        ["froztc_m09_scene_corvuthdead"] = "Vanishing Shadow"
    };

    // Literal event descriptions for cues with no uniquely matching replay or music title.
    private static readonly Dictionary<string, string> Descriptions = new()
    {
        ["scene_moodchange"] = "Change of mood", ["scene_3rdphaseentry"] = "Phase 3 entrance",
        ["scene_weaknessfail1phase"] = "Phase 1 · Failed stagger", ["scene_weaknessfail2phase"] = "Phase 2 · Failed stagger",
        ["scene_giantcrawlingup"] = "The giant rises", ["scene_giantstroke"] = "Giant strike",
        ["scene_entersectionb"] = "Entry to section B",
        ["scene_openthedoor"] = "Opening the door", ["scene_beforedestroy_whitemood"] = "Before destruction",
        ["scene_finishprologue"] = "Prologue ending", ["scene_5thgatestart"] = "Opening",
        ["scene_primevalnightmare_finish"] = "The Seed of a Nightmare Is Sown",
        ["scene_primevalnightmare_finish_normal"] = "Normal ending", ["scene_finishhard"] = "Hard ending",
        ["scene_viewchange"] = "Change of perspective", ["viewchange"] = "Change of perspective",
        ["continuoustrack"] = "Continuous music", ["scene_2phase"] = "Phase 2",
        ["scene_1phaseend"] = "End of phase 1", ["scene_2phasestart"] = "Start of phase 2",
        ["scene_3phasestart"] = "Start of phase 3", ["scene_midphasestart"] = "Mid-phase transition",
        ["scene_clearhiddenphase"] = "Hidden phase ending", ["scene_tohiddenphase"] = "Transition to hidden phase",
        ["scene_appearance"] = "Appearance", ["scene_entrytoilliakan"] = "Approach to Akkan",
        ["scene_movespace"] = "Relocation", ["scene_destroywallfirst"] = "First wall falls",
        ["scene_destroywallsecond"] = "Second wall falls", ["scene_bossattackingpriests"] = "Attack on the priests",
        ["scene_movetomaze"] = "Into the maze", ["scene_movetobook"] = "Into the book",
        ["scene_movetobook_musicstart"] = "Into the book · Music start",
        ["scene_movetocircus_musicstart"] = "Into the circus · Music start",
        ["scene_movetobookfrommaze"] = "Return from the maze", ["scene_bingobox"] = "Bingo",
        ["scene_arrivaloftransporter"] = "Transporter arrives", ["scene_awakeningoftien"] = "Tienis awakens",
        ["scene_knightmoving"] = "Knights on the move", ["scene_lauriellastphase"] = "Final phase",
        ["scene_grandsight"] = "Grand vista", ["scene_albionend"] = "Albion · Finale",
        ["scene_2nd_boss_dead_continue"] = "After the second boss", ["quest_battleend"] = "End of battle",
        ["mscene_hugemonster"] = "Giant monster", ["mscene_deathmonster"] = "Monster defeated",
        ["mscene_beautifulspot_start"] = "Scenic overlook", ["scene_towardaman"] = "Towards Armen",
        ["scene_estherappear_swordcrossedstart"] = "Sidereals · Crossing swords",
        ["scene_risingabyssflame_end"] = "Abyssal Flame · Ending", ["scene_deathpero_end"] = "Diaspero · Ending",
        ["field_afterrescueaman"] = "After rescuing Armen", ["field_evergrace"] = "Vairgrys",
        ["field_insidecaslte"] = "Inside the fortress", ["field_whiteroom"] = "White room",
        ["field_lightchurch"] = "Church of Light", ["field_mentalspace"] = "Inner world",
        ["devilcreepwall"] = "Demons on the wall", ["clearzone"] = "Aftermath"
    };

    public static string Label(string name, string album, string stage, MusicReference[]? links = null)
    {
        // Listening titles can differ from the replay. Keep the original scene
        // reference on the entry for search and the "Where this plays" panel.
        if (name == SwordIntro) return "Thaemine the Lightqueller · Intro";
        if (name == SwordScene) return "Thaemine the Lightqueller · Approach";
        if (name is SwordBattle or SwordScene + "_skip") return LightquellerBattle;
        var clean = name.StartsWith("bgm_") ? name[4..] : name;
        // Akkan's phase numbers distinguish named forms and stay in the cue
        // column. The Red Moon skip starts the same playlist as M13 (298949921).
        if (clean == RedMoon) return "Akkan and the Red Moon";
        if (clean.StartsWith(AkkanMap) && RaidMusic.Position(name).Area is { } boss)
        {
            if (clean is AkkanMap + "m05_battle_illiakan1stphase" or
                AkkanMap + "m10_battle_illiakan2ndphase" or AkkanMap + "m10_battle_illiakan2ndphase_fromsolo" or
                AkkanMap + "m13_battle_giantilliakan3rdphase" or KartheonSkip) return boss;
            if (clean == AkkanMap + "m14_scene_giantilliakan3rdphasedeath") return boss + " · Defeat";
        }

        var title = RaidMusic.Title(name) ?? EventLabel(name, clean, album, stage);
        // Replay 3755112 names the scene, not the listening track or its skip variant.
        if (clean is "death_05_m06_scene_tohl" or "death_05_m06_scene_tohl_skip") return title;
        if (links is not { Length: > 0 } || !name.Contains("_scene_") ||
            links.Select(r => r.Scene).OfType<string>().Distinct().ToArray() is not [var replay] ||
            title.Contains(replay, StringComparison.OrdinalIgnoreCase)) return title;
        return replay + (name switch
        {
            "bgm_death_03_m07_scene_to3rdphase_3rdphaseintro" => " · Phase 3 with intro",
            _ when name.EndsWith("_musicstart") => " · Music start",
            _ when name.EndsWith("_end") => " · Ending",
            _ when name.EndsWith("_normal") => " · Normal ending",
            _ when name.EndsWith("_battlemusicstart") => " · Battle start",
            _ => ""
        });
    }

    private static string EventLabel(string name, string clean, string album, string stage)
    {
        var core = Regex.Replace(clean, "_(skipend|endskip|skip|stopskip)$", "");
        if (Scenes.TryGetValue(core, out var scene)) return scene;
        var pos = RaidMusic.Position(name);
        string subject = pos.Area ?? album.Split(" · ")[^1];
        if (album == Guardians && name.StartsWith("bgm_raid_") && name.EndsWith("_m00")) return subject + " · Entry";
        if (album == Guardians && core.EndsWith("_m01")) return subject + " · Field";
        if (core.EndsWith("_standby")) return subject + " · Standby";
        if (pos.Cue == 0 && !name.Contains("_m00") && !name.Contains("_mscene") && !name.Contains("_level_")) return subject + " · Playlists";
        var suffix = Regex.Replace(core, @"^.*?_m(?:scene)?\d+_", "");
        if (Descriptions.TryGetValue(suffix, out var description)) return $"{subject} · {description}";
        string action = core switch
        {
            _ when core.Contains("weatherchange") => "Weather · " + MusicLibrary.Pretty(core.Split('_')[^1]),
            _ when core.Contains("readyfor_final_phase") => "Final phase intro",
            _ when core.Contains("final_phase") => "Final phase",
            _ when core.Contains("keepgoing") => "Approach",
            _ when core.Contains("ready") => "Ready",
            _ when core.EndsWith("_field") => "Field",
            _ when core.EndsWith("_scene_entry") || core.EndsWith("_entrance") => "Entrance",
            _ when core.EndsWith("_scene_clear") || core.EndsWith("_scene_finish") => "Victory",
            _ when (core.Contains("battle") || core.Contains("skill") || core.Contains("boss")) && stage.Contains("Phase ") => Regex.Match(stage, @"Phase \d+").Value,
            _ when core.Contains("battle") && !core.Contains("end") && !core.Contains("death") => "Battle",
            _ when core.Contains("bossdead") => "Boss defeated",
            _ when core.Contains("phaseup") => "Phase change",
            _ when core.Contains("midboss") => "Mid-boss",
            _ when core.Contains("boss2") => "Second boss",
            _ when core.EndsWith("_boss") => "Boss",
            _ when core.Contains("_scene_meet") || core.EndsWith("appear") => "Encounter",
            _ when core.Contains("_scene_defeat") || core.EndsWith("death") || core.EndsWith("dead") => "Defeat",
            _ => MusicLibrary.Pretty(Regex.Replace(core, @"^.*?_m(?:scene)?\d+_(?:m?scene_|prop_)?", ""))
        };
        return $"{subject} · {action}";
    }
}
