namespace Arkive.App;

// Only resource names and composition choices live here. Pixel data and atlas coordinates
// come from this installation. The scene is also the fallback if a panorama is unavailable.
internal sealed record MusicArtwork(string Scene, string Caption = "", string? Portrait = null, int Focus = 0,
    string? Panorama = null, int Position = 49, double MaxAspect = double.PositiveInfinity, bool Score = false)
{
    public static MusicArtwork For(string section, string? album = null, int gate = 0)
    {
        if (section == "By location")
        {
            if (album == null) return Collections["Areas"] with { Caption = "Level assignments" };
            var label = album.Split(" · ").Last();
            var art = label switch
            {
                "10501" => "Elgacia", "11001" => "Tortoyk", "11401" => "Punika",
                "11102" => "North Vern", "10201" => "Rethramis", "50143" => "Ocean3",
                _ => null
            };
            return (art == null ? Collections["All music"] : Albums[art]) with { Caption = $"Zone {label}" };
        }
        if (album == null) return Collections.GetValueOrDefault(section) ?? Collections["All music"];
        if (album == Arkive.Core.Audio.RaidMusic.BrelshazaLegacy && gate == 2)
            return new("commanderraid_04", "Prokel and Prokel’s Spiritual Echo");
        if (album == Arkive.Core.Audio.RaidMusic.BrelshazaLegacy && gate == 5)
            return new("commanderraid_06", "Brelshaza, Monarch of Nightmares", Portrait: "card_legend_01_5", Focus: 132);
        if (gate > 0 && Gates.TryGetValue(album, out var gates) && gate <= gates.Length) return gates[gate - 1];
        return Albums.GetValueOrDefault(album) ?? Collections["Other"];
    }

    public int ScenePosition => Scene switch
    {
        "commanderraid_10" or "anihc_10712_0" => 51, "commanderraid_11" => 40, "commanderraid_07" => 42,
        "ergasia_10501" or "shadow_37571" or "raid_30832" => 44, "ergasia_10591" => 48,
        "ergasia_10593" or "kazeroth_37543" => 43, "epicraid_02" or "partending_11614" or "partending_11628" => 38,
        "shadow_37572" => 42, "arthemis_10201" or "liner_common_0" => 39, "kazeroth_37544" => 46,
        _ => 49
    };

    private static readonly Dictionary<string, MusicArtwork> Collections = new()
    {
        ["All music"] = new("island_59050", "Library", Score: true),
        ["Raids"] = new("commanderraid_10", "Encounters"),
        ["Abyssal Dungeons"] = new("edengate_37003", "Dungeons"),
        ["Areas"] = new("arthemis_10201", "Arkesia"),
        ["Login"] = new("trision_10001", "Login themes"),
        ["Islands & ocean"] = new("liner_common_0", "Voyages"),
        ["Intro + loop"] = new("trision_10006", "Playback format"),
        ["Other"] = new("liner_common_5", "More music"),
    };

    // IntegrateGuide backgrounds and Arkive's existing wide illustrations take priority for
    // whole activities. Older encounters without a checkpoint use representative card art.
    private static readonly Dictionary<string, MusicArtwork> Albums = new()
    {
        ["Abyss Raid · Argos"] = new("raid_30832", "All gates", Portrait: "bossmon_img_3", Focus: 125),
        ["Abyss Raid · Mystic"] = new("raid_30831", "Mystracia"),
        ["Abyss Raid · Kaishuter"] = new("raid_30862", "Destroyed Chaos Sanctuary"),
        ["Guardian Raids"] = new("raid_30801", "Hunting grounds and shared music"),
        ["Assault Raid · Tarkal"] = new("limlake_south_11501", "Flame of Darkness"),
        ["Epic Raid · Behemoth"] = new("epicraid_01", "All gates", Panorama: "integrateguide_bg_2", Position: 56),
        ["Kazeros Raid · Act 4 · Fortress of Destruction"] = new("kazeroth_37541", "All gates", Panorama: "integrateguide_bg_6", Position: 12, MaxAspect: 8.4),
        ["Kazeros Raid · Aegir"] = new("commanderraid_14", "All gates", Panorama: "integrateguide_bg_3", Position: 21, MaxAspect: 9.2),
        ["Kazeros Raid · Brelshaza"] = new("kazerothraid_05", "All gates", Panorama: "integrateguide_bg_4", Position: 8),
        ["Kazeros Raid · Denouement · Final Day"] = new("kazeroth_37543", "All gates", Panorama: "integrateguide_bg_7", Position: 24),
        ["Kazeros Raid · Echidna"] = new("commanderraid_12", "All gates", Panorama: "integrateguide_bg_1", Position: 7),
        ["Kazeros Raid · Final Act · Abyssal Fortress"] = new("kazeroth_omen_12044"),
        ["Kazeros Raid · Final Act · Allied Forces Site of Triumph"] = new("partending_11628"),
        ["Kazeros Raid · Final Act · Collapsing Petrania"] = new("partending_12048"),
        ["Kazeros Raid · Final Act · Contaminated Land"] = new("kazeroth_omen_12042"),
        ["Kazeros Raid · Final Act · Contract Chamber"] = new("kazeroth_omen_12045"),
        ["Kazeros Raid · Final Act · Cradle of Order"] = new("partending_12048"),
        ["Kazeros Raid · Final Act · Diaspero Territory"] = new("partending_12046"),
        ["Kazeros Raid · Final Act · The World Beyond the Rift"] = new("partending_12048"),
        ["Kazeros Raid · Final Act · Trixion · After the battle"] = new("trision_10001"),
        ["Kazeros Raid · Final Act · Trixion · Light Tree"] = new("trision_10001"),
        ["Kazeros Raid · Final Act · Velyonar Site of Triumph"] = new("partending_11614"),
        ["Kazeros Raid · Mordum"] = new("kazerothraid_37531", "All gates", Panorama: "integrateguide_bg_5", Position: 31, MaxAspect: 7.1),
        ["Legion Raid · Akkan"] = new("commanderraid_07", "All gates", Portrait: "bossmon_img_27", Focus: 143),
        ["Legion Raid · Brelshaza"] = new("commanderraid_04", "All gates", Panorama: "brelshaza-classic", Position: 28),
        [Arkive.Core.Audio.RaidMusic.BrelshazaLegacy] = new("commanderraid_04", "Original gates 2 and 5", Panorama: "brelshaza-classic", Position: 28),
        ["Legion Raid · Kakul-Saydon"] = new("commanderraid_03", "All gates", Portrait: "bossmon_img_20", Focus: 142),
        ["Legion Raid · Thaemine"] = new("commanderraid_08", "All gates", Panorama: "thaemine-darkness-unleashed", Position: 4, MaxAspect: 9.3),
        ["Legion Raid · Valtan"] = new("commanderraid_01", "All gates", Portrait: "bossmon_img_15", Focus: 122),
        ["Legion Raid · Vykas"] = new("commanderraid_02", "All gates", Panorama: "vykas", Position: 20, MaxAspect: 6.3),
        [Arkive.Core.Audio.RaidMusic.VykasLegacy] = new("commanderraid_02", "Original gate 1 · Morphe"),
        ["Shadow Raid · Belgardin"] = new("shadow_37571", "All gates", Panorama: "integrateguide_bg_17", Position: 12),
        ["Shadow Raid · Serca"] = new("shadow_37551", "All gates", Panorama: "integrateguide_bg_8", Position: 20),
        ["Aira's Oculus"] = new("epicgate_37041", "Lost Seto", Portrait: "bossmon_img_5", Focus: 135),
        ["Alaric's Sanctuary"] = new("edengate_37003", "Guardian Alaric", Portrait: "card_epic_07_2", Focus: 131),
        ["Demon Beast Canyon"] = new("epicgate_37011"),
        ["Forge of Fallen Pride"] = new("epicgate_37032", "Kaishur", Portrait: "card_epic_04_0", Focus: 148),
        ["Hall of the Twisted Warlord"] = new("epicgate_37021", "Phantom Legion King", Portrait: "card_rare_08_5", Focus: 137),
        ["Hildebrandt Palace"] = new("epicgate_37022", "Brelshaza", Portrait: "card_legend_01_5", Focus: 132),
        ["Horizon Cathedral"] = new("epicgate_37561", "All gates", Panorama: "integrateguide_bg_15", Position: 14),
        ["Ivory Tower of Chaos"] = new("voldaik_11212", "All gates", Panorama: "voldaik_11201", Position: 8, MaxAspect: 7.15),
        [Arkive.Core.Audio.RaidMusic.IvoryLegacy] = new("voldaik_11252", "Original gate 3 · Firehorn", Portrait: "card_uncommon_09_1", Focus: 115),
        [Arkive.Core.Audio.RaidMusic.KayangelLegacy] = new("ergasia_10593", "Original gate 1 · Skygate Nelasia", Panorama: "kayangel", Position: 10, MaxAspect: 8.4),
        ["Kayangel"] = new("ergasia_10593", "All gates", Panorama: "kayangel", Position: 10, MaxAspect: 8.4),
        ["Necromancer's Origin"] = new("epicgate_37012", "Sigmund the Immortal", Portrait: "card_epic_02_2", Focus: 121),
        ["Oreha Preveza"] = new("epicgate_37042", "Corrupted Albion", Portrait: "bossmon_img_7", Focus: 122),
        ["Road of Lament"] = new("epicgate_37031", "Kyzra", Portrait: "card_rare_09_1", Focus: 177),
        ["Sea of Indolence"] = new("edengate_37001"),
        ["Tranquil Karkosa"] = new("edengate_37002"),
        ["Anikka"] = new("anihc_10712_0", "Delphi Township"),
        ["Arthetine"] = new("arthetine_10401", "Origins of Stern"),
        ["Cadarum"] = new("cadarum_12301"),
        ["East Luterra"] = new("luteran_10801", "Luterra Castle"),
        ["Elgacia"] = new("ergasia_10501", "Ereonnor"),
        ["Feiton"] = new("faton_10901_0", "Kalaja"),
        ["North Kurzan"] = new("kurzan_b_12011", "Abidos Garrison"),
        ["North Vern"] = new("bern_11102", "Vern Castle"),
        ["Pleccia"] = new("plecce_11801"),
        ["Punika"] = new("papunika_11401", "Nia Village"),
        ["Rethramis"] = new("arthemis_10201", "Prideholme"),
        ["Rimeria"] = new("limlake_south_11501", "Shae"),
        ["Rohendel"] = new("rohendel_10101", "Rothun"),
        ["Rowen"] = new("lowen_11711", "Fang River"),
        ["Shushire"] = new("shushire_10361", "Frostpeak Temple"),
        ["South Kurzan"] = new("kurzan_elnead_11901", "Elnead"),
        ["South Vern"] = new("bern_b_11611", "Candaria Territory"),
        ["Tortoyk"] = new("tortoyk_common_2", "Mokoko Village"),
        ["Trixion"] = new("trision_10001"),
        ["Voldis"] = new("voldaik_11201", "Kalinar"),
        ["West Luterra"] = new("luteran_10811", "Mount Zagoras"),
        ["Yorn"] = new("yorn_11301", "Great Castle"),
        ["Yudia"] = new("eudia_10611_0", "Saland Hill"),
        ["Login themes"] = new("trision_10001"),
        ["Ocean"] = new("island_50002", "Giant Mushroom Island"),
        ["Ocean2"] = new("island_50114", "Whispering Islet"),
        ["Ocean3"] = new("island_50143", "Indigo Island"),
        ["Music Box of Memories"] = new("memory_10030"),
    };

    // Gate order and portrait keys follow ZoneEpicGateCheckPointRewardDisplay.PhaseBossImage.
    // Focus is the subject's eye line in the source image. Gate 2's hidden route shares its portrait.
    private static readonly Dictionary<string, MusicArtwork[]> Gates = new()
    {
        ["Abyss Raid · Argos"] =
        [
            new("raid_30832", "Argos", Portrait: "bossmon_img_1", Focus: 125),
            new("raid_30832", "Argos", Portrait: "bossmon_img_2", Focus: 125),
            new("raid_30832", "Argos", Portrait: "bossmon_img_3", Focus: 125),
        ],
        ["Epic Raid · Behemoth"] =
        [
            new("epicraid_01", "Behemoth, the Storm Commander", Portrait: "bossmon_img_41", Focus: 136),
            new("epicraid_02", "Behemoth, Cruel Storm Slayer", Portrait: "bossmon_img_42", Focus: 126),
        ],
        ["Kazeros Raid · Act 4 · Fortress of Destruction"] =
        [
            new("kazeroth_37541", "Covetous Master Echidna", Portrait: "bossmon_img_44", Focus: 102),
            new("kazeroth_37542", "Armoche, Sentinel of the Abyss", Portrait: "bossmon_img_45", Focus: 95),
        ],
        ["Kazeros Raid · Aegir"] =
        [
            new("commanderraid_14", "Akkan, Lord of Death", Portrait: "bossmon_img_34", Focus: 144),
            new("commanderraid_15", "Aegir, the Oppressor", Portrait: "bossmon_img_35", Focus: 127),
        ],
        ["Kazeros Raid · Brelshaza"] =
        [
            new("kazerothraid_05", "Narok the Butcher", Portrait: "bossmon_img_36", Focus: 147),
            new("kazerothraid_05", "Phantom Manifester Brelshaza", Portrait: "bossmon_img_37", Focus: 117),
        ],
        ["Kazeros Raid · Denouement · Final Day"] =
        [
            new("kazeroth_37543", "Abyss Lord Kazeros", Portrait: "bossmon_img_46", Focus: 97),
            new("kazeroth_37544", "Archdemon Kazeros", Portrait: "bossmon_img_47", Focus: 98),
        ],
        ["Kazeros Raid · Echidna"] =
        [
            new("commanderraid_12", "Red Doom Narkiel", Portrait: "bossmon_img_32", Focus: 113),
            new("commanderraid_13", "Covetous Master Echidna", Portrait: "bossmon_img_33", Focus: 103),
        ],
        ["Kazeros Raid · Mordum"] =
        [
            new("kazerothraid_37531", "Thaemine, Master of Darkness", Portrait: "bossmon_img_38", Focus: 70),
            new("kazerothraid_37532", "Blossoming Fear, Naitreya", Portrait: "bossmon_img_39", Focus: 117),
            new("kazerothraid_37533", "Mordum, the Abyssal Punisher", Portrait: "bossmon_img_40", Focus: 130),
        ],
        ["Legion Raid · Akkan"] =
        [
            new("commanderraid_07", "Griefbringer Maurug", Portrait: "bossmon_img_25", Focus: 115),
            new("commanderraid_07", "Lord of Degradation Akkan", Portrait: "bossmon_img_26", Focus: 143),
            new("commanderraid_07", "Plague Legion Commander Akkan", Portrait: "bossmon_img_27", Focus: 143),
        ],
        ["Legion Raid · Brelshaza"] =
        [
            new("commanderraid_04", "Gehenna Helkasirs", Portrait: "bossmon_img_21", Focus: 163),
            new("commanderraid_05", "Ashtarot", Portrait: "bossmon_img_22", Focus: 115),
            new("commanderraid_05", "Primordial Nightmare", Portrait: "bossmon_img_23", Focus: 128),
            new("commanderraid_06", "Phantom Legion Commander Brelshaza", Portrait: "bossmon_img_24", Focus: 123),
        ],
        ["Legion Raid · Kakul-Saydon"] =
        [
            new("commanderraid_03", "Saydon", Portrait: "bossmon_img_18", Focus: 130),
            new("commanderraid_03", "Kakul", Portrait: "bossmon_img_19", Focus: 121),
            new("commanderraid_03", "Kakul-Saydon", Portrait: "bossmon_img_20", Focus: 142),
        ],
        ["Legion Raid · Thaemine"] =
        [
            new("commanderraid_08", "Killineza the Dark Worshipper", Portrait: "bossmon_img_28", Focus: 128),
            new("commanderraid_09", "Valinak, Knight of Darkness", Portrait: "bossmon_img_29", Focus: 144),
            new("commanderraid_10", "Thaemine the Lightqueller", Portrait: "bossmon_img_30", Focus: 109),
            new("commanderraid_11", "Darkness Legion Commander Thaemine", Portrait: "bossmon_img_31", Focus: 103),
        ],
        ["Legion Raid · Valtan"] =
        [
            new("commanderraid_01", "Leader Lugaru, Destroyer Lucas", Portrait: "bossmon_img_14", Focus: 123),
            new("commanderraid_01", "Demon Beast Commander Valtan", Portrait: "bossmon_img_15", Focus: 122),
        ],
        ["Legion Raid · Vykas"] =
        [
            new("commanderraid_02", "Covetous Devourer Vykas", Portrait: "bossmon_img_16", Focus: 103),
            new("commanderraid_02", "Covetous Legion Commander Vykas", Portrait: "bossmon_img_17", Focus: 112),
        ],
        ["Shadow Raid · Belgardin"] =
        [
            new("shadow_37571", "Belgardin, Arbiter of Death", Portrait: "bossmon_img_52", Focus: 111),
            new("shadow_37572", "Phaetus An Kragma", Portrait: "bossmon_img_53", Focus: 117),
        ],
        ["Shadow Raid · Serca"] =
        [
            new("shadow_37551", "Witch of Agony, Serca", Portrait: "bossmon_img_48", Focus: 120),
            new("shadow_37551", "Corvus Tul Rak", Portrait: "bossmon_img_49", Focus: 122),
        ],
        ["Horizon Cathedral"] =
        [
            new("epicgate_37561", "Archbishop Arcenos", Portrait: "bossmon_img_50", Focus: 91),
            new("epicgate_37562", "Arcenos, Vanguard of Fanaticism", Portrait: "bossmon_img_51", Focus: 105),
        ],
        ["Ivory Tower of Chaos"] =
        [
            new("voldaik_11251", "Kaltaya, the Blooming Chaos", Portrait: "bossmon_img_11", Focus: 115),
            new("voldaik_11251", "Rakathus, the Lurking Arrogance", Portrait: "bossmon_img_12", Focus: 121),
            new("voldaik_11252", "Lazaram, the Trailblazer", Portrait: "bossmon_img_13", Focus: 117),
        ],
        ["Kayangel"] =
        [
            new("ergasia_10591", "Tienis", Portrait: "bossmon_img_8", Focus: 139),
            new("ergasia_10593", "Prunya", Portrait: "bossmon_img_9", Focus: 125),
            new("ergasia_10593", "Lauriel", Portrait: "bossmon_img_10", Focus: 100),
        ],
    };
}
