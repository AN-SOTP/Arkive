using Arkive.Core.Audio;
using Arkive.Core.Extraction;

namespace Arkive.SmokeTests;

internal static class SoundSmokeTests
{
    public static IReadOnlyList<SmokeTestCase> Cases { get; } =
    [
        new("unscrambles WwiseAudioPackage content at any offset", TestCipherOffsets),
        new("names loose music files the way the client does", TestLooseFileNames),
        new("writes PCM .wem files the format reader understands, and fits music length", TestPcmWem),
        new("names sounds, replaces a packaged clip and a loose music file, and restores both byte for byte", TestReplaceAndRestore),
        new("fits music segments and their intro to a replacement's length and restores the bank byte for byte", TestFitMusicLength),
        new("reads Jukebox music artwork without requiring newer game tables", TestMusicCovers),
        new("groups music only for equivalent playback and preserves all event uses", TestMusicRecordings),
        new("searches music for actual gates without matching event fragments or source digits", TestMusicSearch),
        new("links music to exact levels, triggers and scene handoffs", TestMusicReferences),
        new("maps raid and dungeon checkpoints, story areas and verified music titles", TestMusicActivities),
        new("names Akkan raid music by boss form and separates the Red Moon from the hard clear", TestAkkanMusic),
        new("preserves the Lightqueller music sequence and loops Ready at the last source frame", TestLightquellerMusic),
        new("orders raid gates by map, separates endings and resolves resumed playlists", TestRaidGates),
        new("preserves Brelshaza battle music and separates original gates from current gates", TestBrelshazaMusic),
        new("renders full raid cycles, repeated intros and exact phase boundaries", TestRaidTimeline),
        new("renders music markers, repeats, cross-segment tails and tagged exports", TestMusicTimeline),
        new("matches localized attack voices within one bank without changing the replacement catalogue", TestAttackVoices),
        new("keeps favourite sounds by name and finds them with or without a search", TestFavourites),
    ];

    private static void TestMusicCovers()
    {
        var file = Path.Combine(fixtureDirectory, "music-covers.db");
        using var db = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
            { DataSource = file, Pooling = false }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            CREATE TABLE GameMsg_English (key TEXT, msg TEXT);
            INSERT INTO GameMsg_English VALUES ('tip.name.jukebox_music_1', 'Test song');
            CREATE TABLE TownMusic (PrimaryKey INTEGER, MusicName TEXT, AlbumName TEXT, PlayMusic TEXT,
                MusicLength INTEGER, MusicSortIndex INTEGER);
            INSERT INTO TownMusic VALUES (1000, 'tip.name.jukebox_music_1', '', 'set.track', 3000, 1);
            """;
        command.ExecuteNonQuery();
        var old = JukeboxSong.Read(file, file, default).Single();
        Assert(old.Title == "Test song" && old.CoverIndex == null, "A missing cover column lost the song");
        command.CommandText = """
            ALTER TABLE TownMusic ADD COLUMN Icon TEXT;
            ALTER TABLE TownMusic ADD COLUMN IconIndex INTEGER;
            UPDATE TownMusic SET Icon = 'TownMusic', IconIndex = 0;
            INSERT INTO TownMusic VALUES (1001, '', '', 'set.other', 4000, 2, 'Other', 24);
            """;
        command.ExecuteNonQuery();
        var songs = JukeboxSong.Read(file, file, default);
        Assert(songs.Count == 2 && songs[0].CoverIndex == 0 && songs[1].CoverIndex == null,
            "Index zero was lost or another atlas was mistaken for a Jukebox cover");
        foreach (var alias in new[] { "efui_iconatlas_t", "commanderraid_11", "kazerothraid_37532" })
            Assert(Arkive.Core.Discovery.LostArkPackageName.TryDecodeFileName(
                Arkive.Core.Discovery.LostArkPackageName.EncodedStem(alias), out var actual) && actual == alias,
                "Artwork alias did not round trip");
    }

    private static void TestMusicRecordings()
    {
        static MusicEntry Entry(string name, MusicPart[] parts, bool loops = true, int? repeat = null)
        {
            var evt = new SoundEvent(name, "s_bgm_all", SoundCatalog.WwiseId(name), parts.Select(p => p.Source).ToArray());
            return new("Same display name", "Area", "Areas", "", [new MusicVersion("Version", evt, parts, loops, repeat)]);
        }
        var skip = Entry("bgm_zone_skip", [new(55, ExitMs: 6000)]);
        var ready = Entry("bgm_zone_ready", [new(55, ExitMs: 6000)]);
        var copy = Entry("bgm_zone_other", [new(77, ExitMs: 6000)]);
        var different = new[]
        {
            Entry("bgm_zone_different", [new(66, ExitMs: 6000)]),
            Entry("bgm_zone_once", [new(55, ExitMs: 6000)], false),
            Entry("bgm_zone_trim", [new(55, BeginTrimMs: 1, ExitMs: 6000)]),
            Entry("bgm_zone_exit", [new(55, ExitMs: 5999)]),
            Entry("bgm_zone_twice", [new(55, ExitMs: 6000, Repetitions: 2)]),
            Entry("bgm_zone_cycle", [new(55), new(77)], true, 0),
            Entry("bgm_zone_intro", [new(55), new(77)], true, 1)
        };
        var list = MusicRecording.Group([skip, ready, copy, .. different], new Dictionary<uint, uint> { [77] = 55 });
        Assert(list.Length == different.Length + 1 && list[0].Events.SequenceEqual([ready, copy, skip]) &&
            list[0].Events.Select(e => e.Versions[0].Key).Distinct().Count() == 3,
            "A playback difference was lost or identical events did not share a recording");
    }

    private static void TestMusicSearch()
    {
        static MusicEntry Cue(string name, uint source)
        {
            var sound = new SoundEvent(name, "s_bgm_commanderraid", source, [source]);
            var (group, album, stage) = MusicLibrary.Classify(sound);
            return new(name, album, group, stage, [new("Clip", sound, [new(source)])]);
        }

        var target = Cue("bgm_valhatrond_ed_04_m04_battle_kamen", 12345);
        var wrong = Cue("bgm_valhatrond_ed_01_m04_battle_ending4th", 44);
        foreach (var term in new[] { "Thaemine G4", "gate 4 thaemine", "Gate:4 battle", "g04", "GATE4" })
        {
            var query = new MusicQuery(term);
            Assert(query.HasGate && query.Matches(target) && !query.Matches(wrong), $"Wrong result for {term}");
        }
        Assert(new MusicQuery("44").Matches(wrong) && new MusicQuery(wrong.EventName).Matches(wrong) &&
            !new MusicQuery("G4 -battle").Matches(target) && new MusicQuery("battle -g1").Matches(target) &&
            !new MusicQuery("G1 G4").Matches(target), "Music search broke IDs, event names or exclusions");
        var hidden = Cue("bgm_death_05_m01_scene_entry", 1);
        var normal = Cue("bgm_death_04_m11_1_scene_clear_normal", 2);
        var gate = new MusicQuery("G2");
        Assert(gate.Matches(normal) && !gate.Matches(hidden) && !gate.Matches(normal, true) && gate.Matches(hidden, true),
            "Gate search mixed two routes");
        var last = Cue("bgm_death_06_m01_scene_fallingcastle", 3);
        Assert(new MusicQuery("Denouement G2 Hard+").Matches(last) &&
            !new MusicQuery("Denouement solo").Matches(last) &&
            new MusicQuery("Denouement 2-2").Matches(hidden) && !new MusicQuery("Denouement 2-2").Matches(last) &&
            new MusicQuery("Denouement gate 2-3").Matches(last), "Difficulty or subgate search mixed endings");
    }

    private static void TestMusicReferences()
    {
        const string set = "s_bgm_commanderraid";
        const string first = "bgm_valhatrond_ed_04_m07_scene_2ndfakeclear";
        const string second = first + "_skipend";
        MusicReference At(string name, double time) => new(37124, "Dark Baratron", "level", "scene06a",
            set + "." + name, "interpdata_3", Track: 482, Seconds: time, Replay: 3712126, Scene: "Apocalyptic Poem");
        var a = At(first, 0);
        var b = At(second, 140.00386);
        var reference = new MusicReferenceIndex([a, a, b]);
        Assert(reference.All.Count == 2 && reference.For(new(first, set.ToUpperInvariant(), 1, [])).Single() == a &&
            reference.For(new(first, "s_bgm_other", 1, [])).Length == 0, "A different sound set inherited a scene");
        var scene = new MusicEntry("Scene", "Thaemine", "Raids", "Cutscene",
            [new MusicVersion("Full", new(first, set, 1, [11]), [new(11, ExitMs: 162126)]) { PlaylistId = 22 }])
            { Assignments = [a] };
        var handoff = new MusicEntry("Transition", "Thaemine", "Raids", "Cutscene",
            [new MusicVersion("Intro", new(second, set, 2, [12, 13]), [new(12, ExitMs: 8), new(13, ExitMs: 12)], true) { PlaylistId = 33 }])
            { Assignments = [b] };
        Assert(new MusicQuery("Dark Baratron 3712126").Matches(scene), "Lost the zone or replay title in search");
        List<MusicEntry> pair = [scene, handoff];
        RaidMusic.LinkTransitions(pair, _ => [new(1, 0x0100, 22), new(2, 0x0400, 33), new(3, 0x0200, 33), new(4, 0x0300, 33)]);
        var gate = RaidMusic.GateQueue(pair, scene, false);
        var timed = RaidMusic.QueueVersion(pair[0], pair[1]);
        Assert(gate.Count == 2 && pair[1].IsSceneHandoff && timed.Parts[0].ExitMs == 140003.86 &&
            timed.Key != scene.Versions[0].Key && RaidMusic.QueueVersion(pair[0], null).Parts[0].ExitMs == 162126,
            "Scheduled transition was dropped or replaced the standalone cue");
        var pcm = new MusicPcm(1000, 1, new short[162126]);
        var timeline = new MusicTimeline(timed, [pcm], 1);
        Assert(timeline.Frames == 140004 && timeline.TailFrames == 0, "Timed transition bled into the next cue");
        foreach (var mismatch in new[] { b with { Track = 483 }, b with { Zone = 37123 }, b with { Object = "other" } })
        {
            List<MusicEntry> separate = [scene, handoff with { Assignments = [mismatch] }];
            RaidMusic.LinkTransitions(separate, _ => [new(1, 0x0100, 22), new(2, 0x0400, 33)]);
            Assert(RaidMusic.GateQueue(separate, scene, false).SequenceEqual([scene]), "Unrelated timelines were joined");
        }
        List<MusicEntry> noStop = [scene, handoff];
        RaidMusic.LinkTransitions(noStop, _ => [new(1, 0x0400, 33)]);
        Assert(!noStop[1].IsSceneHandoff, "A second play action alone established a handoff");

        const string lauriel = "bgm_cradleel_ed_m08_scene_lauriellastphase";
        MusicEntry Kayangel(string name, uint playlist, bool loop, double seconds) =>
            new("Lauriel", "Kayangel", "Abyssal Dungeons", "Cutscene",
                [new MusicVersion("Music", new(name, "s_bgm_mode", playlist, [playlist]),
                    [new(playlist, ExitMs: 14000)], loop) { PlaylistId = playlist }])
                { Assignments = [At(name, seconds) with { Zone = 37102, Event = "s_bgm_mode." + name }] };
        var start = Kayangel(lauriel, 22, false, 0);
        var phase = Kayangel(lauriel + "_skipend", 33, true, 8.85);
        List<MusicEntry> kayangel = [start, phase];
        RaidMusic.LinkTransitions(kayangel, _ => [new(1, 0x0100, 22), new(2, 0x0300, 33)]);
        Assert(RaidMusic.GateQueue(kayangel, start, false).Count == 2 &&
            RaidMusic.QueueVersion(kayangel[0], kayangel[1]).Parts[0].ExitMs == 8850 &&
            new MusicQuery("Kayangel G3 Battle").Matches(kayangel[1]), "Lauriel's second phase was lost");
        var conflict = phase.Assignments[0] with { Zone = 37814, Seconds = 9 };
        List<MusicEntry> differentTimes = [
            start with { Assignments = [.. start.Assignments, start.Assignments[0] with { Zone = 37814 }] },
            phase with { Assignments = [.. phase.Assignments, conflict] }];
        RaidMusic.LinkTransitions(differentTimes, _ => [new(1, 0x0100, 22), new(2, 0x0300, 33)]);
        Assert(!differentTimes[1].IsSceneHandoff, "Conflicting scene times were silently combined");

        var bytes = new byte[210];
        BitConverter.GetBytes(37124).CopyTo(bytes, 8);
        var unit = "CEFSequenceTriggerUnit\0"u8;
        unit.CopyTo(bytes.AsSpan(12));
        BitConverter.GetBytes(10004).CopyTo(bytes, 12 + unit.Length + 4);
        "CEFSeqTN_Action_SceneEvent\0"u8.CopyTo(bytes.AsSpan(60));
        BitConverter.GetBytes(10).CopyTo(bytes, 60 + 115);
        "37124_599\0"u8.CopyTo(bytes.AsSpan(60 + 119));
        Assert(MusicSceneLinks.TriggerEvents(bytes, 37124)[10004].Single() == "37124_599" &&
            !MusicSceneLinks.TriggerEvents(bytes, 1).Any() && !MusicSceneLinks.TriggerEvents(bytes.AsSpan(0, 182), 37124).Any(),
            "Trigger map zone, string bounds or remote identity lost");
    }

    private static void TestMusicActivities()
    {
        static string Album(string name, string set = "mode") =>
            MusicLibrary.Classify(new(name, "s_bgm_" + set, 1, [1])).Album;
        Assert(Album("bgm_temple_m03_1st_phase") == "Abyss Raid · Argos" &&
            Album("bgm_desertedar_m02_keepgoing") == Album("bgm_behen_m02_scene_entry") &&
            Album("bgm_behen_m02_scene_entry") == "Epic Raid · Behemoth" &&
            Album("bgm_templetruth_m01_field") != "Abyss Raid · Argos", "Activity lookup was too broad or missed a gate");
        Assert(Album("bgm_hgnellasia_ed_m04_ready") == "Kayangel" &&
            Album("bgm_catheralh_ed_02_m01_ready", "mode2") == "Horizon Cathedral" &&
            RaidMusic.Position("bgm_cradleel_ed_m07_battle_lauriel_1stphase").Gate == 3 &&
            RaidMusic.Position("bgm_orehaw_ed_01_m02_kikerabattle").Gate == 0 &&
            RaidMusic.Position("bgm_cgardena_ed_m03_battle_firehorn") is { Legacy: true, Gate: 3 },
            "A dungeon gate or legacy encounter was misplaced");
        Assert(Album("bgm_orehaw_ed_02_level_mogurobosszone") == "Oreha Preveza" &&
            Album("bgm_kaishuter_m04_lastbattle") == "Abyss Raid · Kaishuter" &&
            Album("raid_mistracia") == Album("bgm_mistracia_m03_keepgoing") &&
            Album("bgm_raid_red_m00") == "Guardian Raids" &&
            Album("bgm_rad_shads_m05_battle_1phase_tarkal", "limlake_s") == "Assault Raid · Tarkal" &&
            Album("bgm_rad_desha_m03_battle_narhashi", "limlake_s") != "Assault Raid · Tarkal",
            "Raid lookup missed a map or consumed an unrelated zone");
        static MusicEntry Cue(string name, uint source, bool part = false)
        {
            var sound = new SoundEvent(name, name.Contains("gardentp") ? "s_bgm_commanderraid" : "s_bgm_mode", source, [source]);
            var (group, album, stage) = MusicLibrary.Classify(sound);
            return new(MusicActivities.Label(name, album, stage), album, group, stage,
                [new MusicVersion("Cue", sound, [new(source, ExitMs: 5000)]) { Component = part }]);
        }
        var morphe = Cue("bgm_gardentp_ed_m03_battle_inquebus_in", 1);
        var dream = Cue("bgm_gardentp_ed_m03_battle_inquebusdream_in", 2);
        var vykas = Cue("bgm_gardentp_ed_m04_keepgoing2", 3);
        var guard = Cue("bgm_hgnellasia_ed_m02_battle_guardofthefirmament", 4);
        var transporter = Cue("bgm_hgnellasia_ed_m03_scene_arrivaloftransporter", 5);
        var tienis = Cue("bgm_hgnellasia_ed_m04_ready", 5);
        var firehorn = Cue("bgm_cgardena_ed_m03_battle_firehorn", 6);
        var lazaram = Cue("bgm_cgardena_ed_m05_ready_lazalam", 7);
        MusicEntry[] raids = [morphe, dream, vykas, guard, transporter, tienis, firehorn, lazaram];
        Assert(morphe.Title.StartsWith("Incubus Morphe") && dream.Title.StartsWith("Nightmarish Morphe") &&
            RaidMusic.GateQueue(raids, dream, false).SequenceEqual([morphe, dream]) &&
            RaidMusic.GateQueue(raids, guard, false).SequenceEqual([guard, transporter]) &&
            RaidMusic.GateQueue(raids, tienis, false).SequenceEqual([tienis]) &&
            RaidMusic.GateQueue(raids, firehorn, false).SequenceEqual([firehorn]) &&
            RaidMusic.GateQueue(raids, lazaram, false).SequenceEqual([lazaram]), "Legacy and current gates mixed");
        Assert(!new MusicQuery("Vykas G1").Matches(morphe) && new MusicQuery("Vykas G1").Matches(vykas) &&
            new MusicQuery("Morphe G1").Matches(dream) && new MusicQuery("Kayangel Legacy G1").Matches(guard) &&
            new MusicQuery("G1").Matches(guard, legacyAlbum: true) && !new MusicQuery("Kayangel G1").Matches(guard) &&
            !new MusicQuery("Ivory Tower G3").Matches(firehorn), "Retired gates polluted current gate searches");
        var separate = Cue("bgm_gardentp_ed_m05_mscene_biackissappear", 8, true);
        Assert(RaidMusic.GateQueue([vykas, separate], vykas, false).SequenceEqual([vykas]), "A single layer entered the gate queue");
        var plan = guard.Versions[0];
        Assert(ActivityPlaylists.SamePlayback(plan, plan with { PlaylistId = 42 }) &&
            !ActivityPlaylists.SamePlayback(plan, plan with { Loops = true }) &&
            !ActivityPlaylists.SamePlayback(plan, plan with { Parts = [new(4, ExitMs: 4999)] }),
            "Parallel playlists with different markers or repeats were treated as interchangeable");
        Assert(Album("bgm_bvictorysite_1end_mscene01_gloriousending", "kazerothraid_finalact").EndsWith("Velyonar Site of Triumph") &&
            Album("bgm_cerevictory_1end_m04_scene_victorydeclaration", "kazerothraid_finalact").EndsWith("Allied Forces Site of Triumph"),
            "Sites of Triumph were confused");
        var intro = new SoundEvent("bgm_valhatrond_ed_04_m06_prop_startfinalkamen", "s_bgm_commanderraid", 1, [162876655,796872884]);
        Assert(MusicActivities.Label("bgm_valhatrond_ed_04_m03_scene_meetagainkamen", "", "") == "Thaemine Revisited" &&
            MusicActivities.Label(intro.Name, "", "") == "Thaemine, Conqueror of Stars" &&
            RaidMusic.Title("bgm_death_04_m08_battle_kazeroth_3rdphase") == "Kazeros, The Great Evil" &&
            RaidMusic.Title("bgm_death_04_m05_battle_kazeroth") == "Archdemon Kazeros · Battle",
            "Raid track names were lost or applied to the wrong cue");
        var song = new SoundEvent("bgm_jukebox_m151_2d_play", "s_bgm_jukebox_150", 2, [165787105]);
        var entries = new List<MusicEntry>
        {
            new("Gate 4", "Legion Raid · Thaemine", "Raids", "Gate 4", [new("Intro", intro, [new(162876655), new(796872884)], true)]),
            new("Thaemine, Conqueror of Stars", "Legion Raid", "Jukebox", "#5027", [new("2D", song, [new(165787105)])], 5027)
        };
        JukeboxMatches.Apply(entries, new Dictionary<uint, uint>());
        Assert(entries[0].Title == "Gate 4" && entries[0].MatchedSong == null,
            "A similar-sounding introduction was named without an exact source link");
        var single = new SoundEvent("bgm_test", "s_bgm_all", 3, [50]);
        entries.Add(new("Unknown", "Region", "Areas", "", [new("Clip", single, [new(50)])]));
        var aliases = new Dictionary<uint, uint> { [162876655] = 165787105, [50] = 165787105 };
        JukeboxMatches.Apply(entries, aliases);
        Assert(entries[0].Title == "Gate 4" && entries[0].Versions[0].SourceTitle!.Contains("#5027") &&
            entries[0].SearchText.Contains(intro.Name) && entries[0].Versions[0].Parts.Length == 2 &&
            entries[2].Title == entries[1].Title && entries[2].SearchText.Contains(single.Name),
            "An exact Jukebox link lost its source or named an entire arrangement after one part");
        Assert(Album("bgm_memories_mbprop_anothersalvation") == "Music Box of Memories" &&
            MusicBoxTitles.Parse("Listen to \"Second Salvation.\"") == "Second Salvation" &&
            MusicBoxTitles.Parse("Last Picnic will play.") == "Last Picnic" &&
            MusicBoxTitles.Parse("Playing \"Unbending Flower\".") == "Unbending Flower" &&
            MusicBoxTitles.Parse("Approach the music box.") == null, "Music Box title parsing guessed or missed a prompt");
    }

    private static void TestRaidGates()
    {
        static MusicEntry Cue(string suffix, uint source, params MusicReference[] links)
        {
            var sound = new SoundEvent("bgm_death_" + suffix, "s_bgm_kazerothraid_finalact", source, [source]);
            var (group, album, stage) = MusicLibrary.Classify(sound);
            return new(MusicActivities.Label(sound.Name, album, stage, links), album, group, stage,
                [new MusicVersion("Timed", sound, [new(source, ExitMs: 10)])]) { Assignments = links };
        }
        Assert(RaidMusic.Position("bgm_pandemcl_ed_02_m05_battle_illiakan1stphase").Gate == 2 &&
            RaidMusic.Position("bgm_pandemcl_ed_02_m08_ready3").Gate == 3 &&
            RaidMusic.Position("bgm_astalgiap_ed_02_m05_battle_ashutarote").Area == "Ashtarot" &&
            RaidMusic.Position("bgm_astalgiap_ed_02_m06_ready_toprimevalnightmare").Gate == 3 &&
            RaidMusic.Position("bgm_astalgiap_ed_01_m19_ready_2ndgate") is { Legacy: true, Gate: 2 } &&
            RaidMusic.Position("bgm_froztc_m08_battle_corvuth").Gate == 2,
            "Shared maps mixed up checkpoint or legacy bosses");
        var end = Cue("06_m01_scene_fallingcastle", 1);
        var normal = Cue("04_m11_1_scene_clear_normal", 2);
        var hidden = Cue("04_m12_2_scene_clear_tohiddengate", 3);
        var extra = Cue("05_m03_scene_meetkazeroth", 4);
        var start = Cue("04_m01_scene_entry", 5);
        var fight = Cue("04_m05_battle_kazeroth", 6);
        var first = Cue("03_m04_battle_kazeroth_1stphase", 7);
        var act4 = Cue("02_m01_scene_entry", 8);
        var reversal = Cue("05_m05_monsterskill_kazeroth_light_start", 12);
        var replay = new MusicReference(37545, "Land of Death and Order", "level", "scene",
            "s_bgm_kazerothraid_finalact.bgm_death_05_m06_scene_tohl", "timeline", Track: 1, Seconds: 0,
            Replay: 3755112, Scene: "Brilliance of Twisted Order");
        var finalHour = Cue("05_m06_scene_tohl", 13, replay);
        var protector = Cue("05_m07_battle_kazeroth_hl", 14);
        var skip = Cue("05_m06_scene_tohl_skip", 14);
        Assert(reversal.Title == "Kazeros · Time Reversal · Mechanic" && finalHour.Title == "The Final Hour" &&
            skip.Title == "The Final Hour · Skip" && protector.Title == "Protector of Order Kazeros" &&
            new MusicQuery("Brilliance of Twisted Order").Matches(finalHour) &&
            new MusicQuery("The Final Hour").Matches(finalHour),
            "Denouement lost its listening titles or original replay search");
        var second = new MusicQuery("Denouement 2-2");
        var third = new MusicQuery("Denouement Gate 2-3");
        Assert(reversal.Stage == "Gate 2-2 · 05 · Mechanic" && second.Matches(reversal) && !third.Matches(reversal) &&
            finalHour.Stage == "Gate 2-3 · 06 · Cutscene" && skip.Stage == "Gate 2-3 · 06 · Skip" &&
            protector.Stage == "Gate 2-3 · 07 · Battle" &&
            new[] { finalHour, skip, protector, end }.All(e => third.Matches(e) && !second.Matches(e)),
            "Denouement labels and search must switch to Gate 2-3 at The Final Hour");
        MusicEntry[] cues = [end, hidden, extra, normal, fight, first, act4, start, Cue("04_m02_keepgoing", 5),
            reversal, finalHour, skip, protector,
            Cue("06_m02_field_clearzone", 9), Cue("04_m04_scene_meetkazeroth_skipend", 10),
            Cue("04_m03_ready", 11) with { SetupOnly = true }];
        Assert(act4.Album != end.Album && first.Album == end.Album && first.Raid.Gate == 1 && end.Raid.Gate == 2 &&
            end.Title.Contains("Diaspero Collapses") && end.SearchText.Contains("fallingcastle", StringComparison.OrdinalIgnoreCase),
            "Lost the map, scene or original event name");
        Assert(RaidMusic.InOrder(new[] { end, extra, fight, first, normal }).SequenceEqual([first, fight, normal, extra, end]),
            "Cue numbers from separate maps were interleaved");
        Assert(RaidMusic.GateQueue(cues, fight, false).SequenceEqual([start, fight, normal]) &&
            RaidMusic.GateQueue(cues, end, true).SequenceEqual([start, fight, hidden, extra, finalHour, protector, end]),
            "Gate route included another gate, alternative, duplicate, skip, setup or aftermath");
        Assert(RaidMusic.ActiveTarget([new(1, 0x0300, 22), new(2, 0x0400, 33), new(3, 0x0200, 33)]) == 22 &&
            RaidMusic.ActiveTarget([new(1, 0x0400, 33), new(2, 0x0300, 22)]) == null &&
            RaidMusic.ActiveTarget([new(1, 0x0400, 33), new(2, 0x0600, 33)]) == null,
            "A muted, paused or ambiguous playlist was treated as the active cue");
    }

    private static void TestBrelshazaMusic()
    {
        static MusicEntry Cue(string name, uint source)
        {
            var evt = new SoundEvent(name, name.StartsWith("bgm_global_") ? "s_music_global" : "s_bgm_commanderraid", source, [source]);
            var (group, album, stage) = MusicLibrary.Classify(evt);
            return new(RaidMusic.Title(name) ?? name, album, group, stage, [new("Test", evt, [new(source, ExitMs: 1000)])]);
        }
        var outside = Cue(BrelshazaMusic.Outside, 1);
        var inside = Cue("bgm_astalgiap_ed_01_m21_battle_2ndgate_1p_inside", 2);
        var oldFifth = Cue("bgm_astalgiap_ed_04_m03_battle_5thgate_abrelshud", 3);
        var ashtarot = Cue("bgm_astalgiap_ed_02_m05_battle_ashutarote", 4);
        var ready = Cue("bgm_global_astalgiap_ed_04_m07_ready_6thgate", 5);
        var fight = Cue("bgm_astalgiap_ed_04_m08_battle_6thgate_abrelshud", 6);
        var next = Cue(BrelshazaMusic.Continuation, 7);
        MusicEntry[] all = [next, inside, fight, ashtarot, ready, oldFifth, outside, Cue(BrelshazaMusic.OutsideStart, 1)];
        Assert(fight.Raid.Gate == 4 && next.Stage.Contains("Battle") && ready.Album == fight.Album &&
            RaidMusic.GateQueue(all, fight, false).SequenceEqual([ready, fight, next]), "Missing final combat or original G5 leaked into G4");
        var local = Cue("bgm_astalgiap_ed_04_m07_ready_6thgate", 5);
        var global = ready with { Assignments = [new(37094, "Phantom Astalgia", "level", "map", ready.EventName, "ready")] };
        Assert(RaidMusic.GateQueue([local, global, fight], fight, false).SequenceEqual([global, fight]) &&
            MusicRecording.Preference(global) < MusicRecording.Preference(local), "The assigned ready event was hidden by its alias");
        Assert(oldFifth.Raid.Gate == 5 && oldFifth.Album == RaidMusic.BrelshazaLegacy && oldFifth.Title.Contains("Monarch of Nightmares") &&
            RaidMusic.GateQueue(all, oldFifth, false).SequenceEqual([oldFifth]) &&
            RaidMusic.GateQueue(all, outside, false).SequenceEqual([outside, inside]) &&
            RaidMusic.GateQueue(all, ashtarot, false).SequenceEqual([ashtarot]), "Original gates were combined or duplicated");
        Assert(!new MusicQuery("Brelshaza G2").Matches(outside) && new MusicQuery("Brelshaza G2").Matches(ashtarot) &&
            new MusicQuery("Brelshaza Legacy G2").Matches(inside) && new MusicQuery("G2").Matches(inside, legacyAlbum: true),
            "Legacy search overrode the current G2");
        SoundAction[] prepared = [new(1, 0x400, 10), new(2, 0x400, 11), new(3, 0x400, 12), new(4, 0x600, 11)];
        SoundAction[] change = [new(5, 0x600, 12), new(6, 0x700, 11), new(7, 0x600, 10)];
        SoundAction[] restore = [new(8, 0x700, 12), new(9, 0x600, 11), new(10, 0x700, 10)];
        Assert(BrelshazaMusic.SplitBattle([10,11,12], prepared, change, restore, out var live, out var alt) &&
            live.SequenceEqual((uint[])[10,12]) && alt == 11 &&
            !BrelshazaMusic.SplitBattle([10,11,12], prepared[..3], change, restore, out _, out _) &&
            !BrelshazaMusic.SplitBattle([10,11,12], prepared, change, restore[..2], out _, out _) &&
            !BrelshazaMusic.SplitBattle([10,11], prepared, restore, change, out _, out _),
            "The foreground and illusion mixes need reciprocal switches and a confirmed initial mute");
    }

    private static void TestRaidTimeline()
    {
        var story = new SoundEvent("bgm_cradleodr_1end_m07_scene_syandy", "s_bgm_kazerothraid_finalact", 2, [100]);
        var place = MusicLibrary.Classify(story);
        Assert(place.Group == "Raids" && place.Album.EndsWith("Cradle of Order") &&
               MusicLibrary.AreaNote(story.Name)!.Contains("End of the Abyss") && MusicLibrary.AreaNote("cradleodr_1end_other") != null &&
               MusicLibrary.AreaNote("bgm_cradleodr_1endless") == null, "Cradle of Order location match was missing or too broad");
        var sound = new SoundEvent("bgm_valhatrond_ed_04_m04_battle_kamen", "s_bgm_commanderraid", 7, [101, 102]);
        var a = new MusicPart(101, ExitMs: 2, SegmentMs: 3, Repetitions: 5);
        var b = new MusicPart(102, ExitMs: 2, SegmentMs: 3);
        var first = new MusicPcm(1000, 1, [10, 20, 1]);
        var other = new MusicPcm(1000, 1, [50, 60, 2]);
        var cycle = new MusicVersion("Full cycle", sound, [a, b, a], true, 0);
        var timeline = new MusicTimeline(cycle, [first, other, first], 2);
        Assert(timeline.IntroFrames == 0 && timeline.LoopFrames == 22 && timeline.Frames == 44 &&
               timeline.Boundaries.SequenceEqual(Enumerable.Range(0, 22).Select(i => i * 2)),
               "A repeated segment or parent cycle was omitted");
        var all = new short[44];
        timeline.Render(0, all);
        Assert(all[0] == 10 && all[10] == 51 && all[12] == 12 && all[22] == 11 && all[32] == 51 && all[34] == 12,
            "The cycle lost a tail or repeated just its last source");
        var sample = new short[1];
        for (int i = 0; i < all.Length; i++)
        {
            timeline.Render(i, sample);
            Assert(sample[0] == all[i], "Seeking changed the mix around a raid cue");
        }
        timeline.Render(0, sample, continuingLoop: true);
        Assert(sample[0] == 11, "Continuous cycle lost its final segment's tail");
        var intro = new MusicVersion("Two-part intro", sound, [a with { Repetitions = 2 }, b], true);
        var cue = new MusicTimeline(intro, [first, other], 2);
        var result = new short[8];
        cue.Render(0, result);
        Assert(cue.IntroFrames == 4 && cue.LoopFrames == 2 &&
               result.SequenceEqual((short[])[10,20,11,20,51,60,52,60]), "Repeated intro changed the loop point");
        Assert(MusicLibrary.Classify(new("bgm_valhatrond_ed_04_m05_scene_fakeclear", sound.Set, 8, [101])).Stage.EndsWith("Cutscene") &&
               MusicLibrary.Classify(new("bgm_valhatrond_ed_04_m07_scene_2ndfakeclear_skipend", sound.Set, 9, [101])).Stage.EndsWith("Skip"),
            "Alternate scene exits were reported as a victory");
    }

    private static void TestAkkanMusic()
    {
        const string map = "bgm_pandemcl_ed_02_";
        const string replay = "Akkan and the Disappearing Red Moon";
        const string redMoon = "m11_scene_illiakan2ndphasedeath";
        const string defeat = "m14_scene_giantilliakan3rdphasedeath";
        MusicEntry Cue(string suffix, uint source, string? scene = null)
        {
            var sound = new SoundEvent(map + suffix, "s_bgm_commanderraid", source, [source]);
            var (group, album, stage) = MusicLibrary.Classify(sound);
            MusicReference[] links = scene == null ? [] : [new(37072, "Pandemonium", "level", "scene",
                sound.Set + "." + sound.Name, "timeline", Track: 1, Seconds: 0, Scene: scene)];
            return new(MusicActivities.Label(sound.Name, album, stage, links), album, group, stage,
                [new("Test", sound, [new(source, ExitMs: 1000)])]) { Assignments = links };
        }

        var first = Cue("m05_battle_illiakan1stphase", 1046402577);
        var blinded = Cue("m06_scene_illiakan1stphasedeath", 9619762, "Blinded Akkan");
        var commander = Cue("m10_battle_illiakan2ndphase", 347832076);
        var solo = Cue("m10_battle_illiakan2ndphase_fromsolo", 903772615);
        var moon = Cue(redMoon, 2025324, replay);
        var skip = Cue(redMoon + "_skipend", 690955226);
        var giant = Cue("m13_battle_giantilliakan3rdphase", 690955226);
        var clear = Cue(defeat, 452506959);
        MusicEntry[] all = [first, blinded, commander, solo, moon, skip, giant, clear];
        Assert(RaidMusic.GateQueue(all, first, false).Select(e => e.Title)
            .SequenceEqual(["Lord of Degradation Akkan", "Blinded Akkan"]), "Akkan Gate 2 titles changed");
        Assert(RaidMusic.GateQueue(all, commander, false).Select(e => e.Title).SequenceEqual([
            "Plague Legion Commander Akkan", "Akkan and the Red Moon", "Lord of Kartheon Akkan",
            "Lord of Kartheon Akkan · Defeat"]), "Akkan Gate 3 titles or queue order changed");
        Assert(solo.Title == commander.Title && skip.Title == giant.Title && clear.Location == giant.Title &&
            Cue(defeat, 452506959, replay).Title == clear.Title && Cue(redMoon, 2025324).Title == moon.Title,
            "Akkan variants or replay references changed the listening titles");
        Assert(new MusicQuery(replay).Matches(moon) && new MusicQuery("Kartheon G3").Matches(giant) &&
            first.Stage.Contains("Phase 1") && commander.Stage.Contains("Phase 2") && giant.Stage.Contains("Phase 3"),
            "Akkan lost scene search, form search or phase metadata");
        var other = new SoundEvent("bgm_aeuvekv_ed_01_m05_battle_illiakan1phase", "s_bgm_commanderraid", 1, [1]);
        var (_, otherAlbum, otherStage) = MusicLibrary.Classify(other);
        Assert(MusicActivities.Label(other.Name, otherAlbum, otherStage) == "Akkan, Lord of Death · Phase 1",
            "Legion Raid titles leaked into Aegir");
    }

    private static void TestLightquellerMusic()
    {
        const string prefix = "bgm_valhatrond_ed_03_";
        const string sword = prefix + "m07_scene_kamenwithsword";
        const string set = "s_bgm_commanderraid";
        var full = new MusicPart(7, ExitMs: 167598, SegmentMs: 167598);
        MusicEntry Cue(string name, uint id, MusicPart part, bool loop = true)
        {
            var sound = new SoundEvent(name, set, id, [part.Source]);
            var (group, album, stage) = MusicLibrary.Classify(sound);
            return new(MusicActivities.Label(name, album, stage), album, group, stage,
                [new MusicVersion("Music", sound, [part], loop) { PlaylistId = id }]);
        }
        MusicReference At(string name, double seconds) => new(37123, "Dark Baratron", "level", "scene01a",
            set + "." + name, "interpdata_0", Track: 254, Seconds: seconds, Scene: "The Sword of Thaemine");
        var ready = Cue(prefix + "m04_ready", 10, full);
        var key = ready.Versions[0].Key;
        var intro = Cue(prefix + "m06_battle_sword", 11, new(8, ExitMs: 33461));
        var approach = Cue(sword, 12, new(9, ExitMs: 16398), false) with { Assignments = [At(sword, 0)] };
        var battle = Cue(sword + "_battlemusicstart", 13, new(10, ExitMs: 150963)) with
            { Assignments = [At(sword + "_battlemusicstart", 10.697)] };
        var copy = Cue(prefix + "m06_battle_sword", 10, full);
        var shifted = Cue(prefix + "m04_ready", 15, full with { PlayAtMs = 200 });
        var shorter = Cue(prefix + "m04_ready", 16, new(7, ExitMs: 2000, SegmentMs: 2000));
        var other = Cue(prefix + "m02_field", 17, full);
        var once = Cue(prefix + "m04_ready", 18, full, false);
        var multi = Cue(prefix + "m04_ready", 19, full);
        multi.Versions[0] = multi.Versions[0] with { Parts = [full, full] };
        var brief = Cue(prefix + "m04_ready", 20, new(7, ExitMs: 100000, SegmentMs: 100000));
        var trimmed = Cue(prefix + "m04_ready", 21, full with { EndTrimMs = -50 });
        var formats = new Dictionary<uint, WemFormat> { [7] = new(WemFormat.Pcm, 1, 1000, 99623) };
        ActivityPlaylists.BoundReadyLoops([ready, copy, shifted, shorter, other, once, multi, brief, trimmed], formats);
        var version = ready.Versions[0];
        Assert(version.Key == key && version.Parts[0].ExitMs == 99623 &&
            version.Parts.SequenceEqual(copy.Versions[0].Parts) && shifted.Versions[0].Parts[0].ExitMs == full.ExitMs &&
            shorter.Versions[0].Parts[0].ExitMs == 2000 && other.Versions[0].Parts[0] == full &&
            once.Versions[0].Parts[0] == full && multi.Versions[0].Parts[0] == full &&
            brief.Versions[0].Parts[0].ExitMs == 100000 && trimmed.Versions[0].Parts[0].ExitMs == full.ExitMs,
            "Ready loop padding leaked into playback or an authored timing was changed");
        var pcm = new short[99623];
        pcm[0] = 1500;
        pcm[^1] = 2;
        var timeline = new MusicTimeline(version, [new MusicPcm(1000, 1, pcm)], 2);
        var seam = new short[2];
        timeline.Render(pcm.Length - 1, seam);
        Assert(timeline.Frames == 2 * pcm.Length && seam.SequenceEqual((short[])[2, 1500]),
            "Ready lost its quiet last sample or inserted silence before the next play");
        List<MusicEntry> entries = [battle, approach, ready, intro];
        RaidMusic.LinkTransitions(entries, _ => [new(1, 0x0100, 12), new(2, 0x0400, 13)]);
        var queue = RaidMusic.GateQueue(entries, ready, false);
        Assert(queue.Select(e => e.Title).SequenceEqual(new[] { "Ready", "Intro", "Approach", "Battle" }
                .Select(phase => "Thaemine the Lightqueller · " + phase)) &&
            queue[2].Stage.Contains("Cutscene") && queue[3].IsSceneHandoff &&
            new MusicQuery("The Sword of Thaemine").Matches(queue[2]),
            "Lightqueller titles, sword replay link or battle handoff changed");
    }

    private static void TestMusicTimeline()
    {
        var sound = new SoundEvent("bgm_test", "s_bgm_all", 1, [2, 1]);
        var version = new MusicVersion("Intro + loop", sound,
            [new(1, -1, 1, 0, 0, 2, 3), new(2, 0, 0, 0, 0, 2, 3)], true);
        var intro = new MusicPcm(1000, 1, [99, 1, 2, 3]);
        var loop = new MusicPcm(1000, 1, [10, 20, 30]);
        var arrangement = new MusicTimeline(version, [intro, loop], 3);
        var result = new short[9];
        arrangement.Render(0, result, includeTail: true);
        Assert(result.SequenceEqual((short[])[1, 2, 13, 20, 40, 20, 40, 20, 30]), "cue offsets or loop tails were lost");
        Assert(arrangement.Peaks(8, default).SequenceEqual(result.Take(8).Select(s => s / 32768d)),
            "Waveform did not match mixed audio at the loop boundaries");
        var samples = new short[48000 * 2];
        samples[500 * 2 + 1] = short.MinValue;
        samples[36000 * 2] = 16384;
        var stereo = new MusicTimeline(new("Clip", sound, [new(1)]), [new(48000, 2, samples)], 1);
        Assert(stereo.Peaks(4, default).SequenceEqual([1d, 0, 0, .5]),
            "Waveform missed a stereo transient or filled a silent bar");
        // Downsampling must preserve the 3 kHz tone and reject a 19 kHz tone above the new Nyquist limit.
        var tones = new short[4800 * 2];
        for (int i = 0; i < tones.Length / 2; i++)
        {
            tones[i * 2] = (short)Math.Round(16384 * Math.Sin(i * Math.Tau * 3000 / 48000));
            tones[i * 2 + 1] = (short)Math.Round(16384 * Math.Sin(i * Math.Tau * 19000 / 48000));
        }
        var converted = new MusicTimeline(new("Clip", sound, [new(1)]), [new(48000, 2, tones)], 1, 22050);
        var down = new float[converted.Frames * 2];
        converted.RenderFloat(0, down);
        var seek = new float[800];
        converted.RenderFloat(193, seek);
        Assert(converted.ConvertedRate && converted.Frames == 2205 && down.AsSpan(386, 800).SequenceEqual(seek),
            "Rate conversion drifted after seeking");
        for (int i = 128; i < converted.Frames - 128; i++)
            Assert(Math.Abs(down[i * 2] - .5 * Math.Sin(i * Math.Tau * 3000 / 22050)) < .00005 &&
                Math.Abs(down[i * 2 + 1]) < .00005, "Rate conversion changed the passband or aliased high frequencies");
        arrangement.Render(2, result.AsSpan(0, 2), continuingLoop: true);
        Assert(result[0] == 40 && result[1] == 20, "a repeated loop replayed the tail of the intro");
        arrangement.Render(2, result.AsSpan(0, 6), fadeFrames: 2);
        Assert(result[0] == 13 && result[1] == 20 && result[4] == 20 && result[5] == 0, "seeking or fading changed the wrong samples");
        Assert(intro.Similarity(intro, default) > 0.999 && intro.Similarity(loop with { Rate = 8000 }, default) == 0,
            "recording comparison failed");

        var raid = MusicLibrary.Classify(new("bgm_valhatrond_ed_01_m06_battle_khilinesa1stphase", "s_bgm_commanderraid", 1, [1]));
        Assert(raid.Group == "Raids" && raid.Album.Contains("Thaemine") && raid.Stage.Contains("Gate 1") &&
               raid.Stage.Contains("Phase 1") && raid.Stage.Contains("Battle"), "raid stage or encounter was lost");

        var pcm = new MusicPcm(44100, 2, Enumerable.Range(0, 20000).Select(i => (short)(i - 10000)).ToArray());
        var single = new MusicTimeline(new("2D", sound, [new(2)]), [pcm], 1);
        var tags = new MusicTags("Test title", "Test album", sound.Name, "2D");
        var wav = Path.Combine(fixtureDirectory, "music.wav");
        var flac = Path.Combine(fixtureDirectory, "music.flac");
        MusicExport.Save(wav, single, tags, 0, false, false, default);
        Assert(MusicPcm.Load(wav, default).Samples.SequenceEqual(pcm.Samples), "WAV samples changed");
        MusicExport.Save(flac, single, tags, 0, false, false, default);
        var bytes = File.ReadAllBytes(flac);
        Assert(bytes.AsSpan(0, 4).SequenceEqual("fLaC"u8) && bytes.AsSpan().IndexOf("TITLE=Test title"u8) > 0 &&
               bytes.AsSpan(26, 16).SequenceEqual(System.Security.Cryptography.MD5.HashData(
                   System.Runtime.InteropServices.MemoryMarshal.AsBytes(pcm.Samples.AsSpan()))), "FLAC tags or checksum changed");
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        try
        {
            MusicExport.Save(flac, single, tags, 1, false, true, cancelled.Token);
            throw new InvalidOperationException("cancelled export completed");
        }
        catch (OperationCanceledException)
        {
            Assert(File.ReadAllBytes(flac).SequenceEqual(bytes), "cancelled export damaged existing file");
        }
    }

    private static void TestAttackVoices()
    {
        var root = Path.Combine(fixtureDirectory, "attack-voices");
        Directory.CreateDirectory(root);
        void Add(string name, string language, uint source, uint bank = 5000) =>
            File.WriteAllBytes(Path.Combine(root, name + ".pck"),
                WwiseAudioFile.Scramble(BuildPackage(language, source, bank)));
        Add("a", "English(US)", SourceId);
        Add("b", "korean", 7040001);
        Add("c", "korean", 7040002, 5001);
        var catalog = SoundCatalog.Build(root, []);
        var id = WwiseId("test_event");
        var choices = catalog.AttackVoices([id, id])[SourceId];
        Assert(choices.Count == 2 && choices["english(us)"].SourceId == SourceId &&
            choices["korean"].SourceId == 7040001 && choices["korean"].Files.Single().Language == "korean",
            "localized source did not match its bank and node");
        Assert(catalog.ResolveSources(id).Available.SequenceEqual([SourceId]) &&
            catalog.AttackVoices([WwiseId("not_in_bank")]).Count == 0,
            "a voice preview changed the default event or exposed unrelated clips");
        Add("d", "korean", 7040003);
        Assert(!SoundCatalog.Build(root, []).AttackVoices([id])[SourceId].ContainsKey("korean"),
            "ambiguous translated media should use the default");
    }

    private static void TestFavourites()
    {
        var root = Path.Combine(fixtureDirectory, "sounds-favourites", "WwiseAudioPackage");
        Directory.CreateDirectory(root);
        File.WriteAllBytes(Path.Combine(root, "TESTPACKAGE.pck"), WwiseAudioFile.Scramble(BuildPackage()));
        File.WriteAllBytes(Path.Combine(root, LostArkAudioFileNames.ForSource(MusicSourceId)), WwiseAudioFile.Scramble(VorbisWem(44100, 2)));
        var catalog = SoundCatalog.Build(root, [("test_event", "s_test"), ("test_music", "s_test")]);

        // Saved names come back as a set: blanks dropped, spaces trimmed, one name whatever its case.
        var favourites = SoundFavourites.Read([" test_event ", "TEST_EVENT", "", null, "gone_after_update"]);
        Assert(favourites.Count == 2 && favourites.Contains("Test_Event") && favourites.Contains("gone_after_update"),
            $"saved favourites were read as {string.Join(", ", favourites)}");
        string[] Names(IEnumerable<SoundEvent> events) => events.Select(item => item.Name).ToArray();
        Assert(Names(catalog.SearchAmong(favourites, string.Empty, 10)).SequenceEqual(["test_event"]),
            "an empty search did not show every favourite the game still has");
        Assert(Names(catalog.SearchAmong(favourites, "event", 10)).SequenceEqual(["test_event"]) &&
               catalog.SearchAmong(favourites, "music", 10).Count == 0, "the search did not narrow the favourites");
        Assert(catalog.SearchAmong(new HashSet<string>(), string.Empty, 10).Count == 0, "no favourites listed sounds");

        Assert(SoundFavourites.Toggle(favourites, "test_music") && !SoundFavourites.Toggle(favourites, "TEST_EVENT"),
            "a favourite was not added, or not removed by another spelling");
        Assert(Names(catalog.SearchAmong(favourites, string.Empty, 10)).SequenceEqual(["test_music"]),
            "the favourites did not follow an add and a remove");
        var saved = SoundFavourites.ToSaved(favourites);
        Assert(saved.SequenceEqual(["gone_after_update", "test_music"]) && SoundFavourites.Read(saved).SetEquals(favourites),
            $"favourites did not save and read back: {string.Join(", ", saved)}");
    }

    private static void TestCipherOffsets()
    {
        var content = Enumerable.Range(0, 854 * 300).Select(index => (byte)(index * 31 + 7)).ToArray();
        var scrambled = WwiseAudioFile.Scramble(content);
        Assert(WwiseAudioCipher.HasMarker(scrambled), "scrambled file has no marker");
        Assert(!scrambled.AsSpan(4, 64).SequenceEqual(content.AsSpan(0, 64)), "content was not scrambled");
        // Reading a slice must give the same bytes as unscrambling the whole file, across the key and counter wraps.
        foreach (var offset in new[] { 0, 1, 853, 854, 854 * 254 + 3, 854 * 255, 854 * 256 - 1 })
        {
            var slice = scrambled.AsSpan(4 + offset, 900).ToArray();
            WwiseAudioCipher.Apply(slice, offset);
            Assert(slice.AsSpan().SequenceEqual(content.AsSpan(offset, 900)), $"slice at {offset} did not unscramble");
        }
    }

    private static void TestLooseFileNames()
    {
        (uint Id, string Name)[] known =
        [
            (583232, "WHIBIBCQF2F29ZUBUBOQR.wem"),
            (3498061, "IPOHX34CXL8CIP9C0H9FS.wem"),
            (10093369, "4XXOII3OC5CLFFIL9W90U.wem"),
            (543099088, "WPIXOOXHHCDFCLLC889GU.wem"),
        ];
        foreach (var (id, name) in known)
            Assert(LostArkAudioFileNames.ForSource(id) == name, $"{id} was named {LostArkAudioFileNames.ForSource(id)}, not {name}");
    }

    private static void TestPcmWem()
    {
        var samples = Enumerable.Range(0, 22050 * 2).Select(index => (short)(index % 2000 - 1000)).ToArray();
        var wem = WemAudio.WritePcmWem(samples, 2, 22050);
        var format = WemAudio.ReadFormat(wem);
        Assert(format is { IsPcm: true, Channels: 2, SampleRate: 22050, SampleCount: 22050 }, $"PCM .wem read back as {format}");
        var wav = WemAudio.PcmWemToWav(wem);
        Assert(WemAudio.ReadFormat(wav) is { Codec: "PCM", SampleCount: 22050 }, "PCM .wem did not convert to .wav");
        var longer = WemAudio.FitLength(samples, 2, 11025, 22050);
        Assert(longer.Length == 11025 * 2 && longer[^1] == 0 && longer[0] == samples[0], "longer audio was not cut with a fade");
        var shorter = WemAudio.FitLength(samples, 2, 44100, 22050);
        Assert(shorter.Length == 44100 * 2 && shorter[^1] == 0 && shorter[100] == samples[100], "shorter audio was not padded");
    }

    private const uint SoundId = 1001, ActionId = 1002, SourceId = 777001, TrackId = 1101, MusicActionId = 1102, MusicSourceId = 583232;

    private static void TestReplaceAndRestore()
    {
        var root = Path.Combine(fixtureDirectory, "sounds", "WwiseAudioPackage");
        var data = Path.Combine(fixtureDirectory, "sounds", "data");
        Directory.CreateDirectory(root);
        var packagePath = Path.Combine(root, "TESTPACKAGE.pck");
        var loosePath = Path.Combine(root, LostArkAudioFileNames.ForSource(MusicSourceId));
        File.WriteAllBytes(packagePath, WwiseAudioFile.Scramble(BuildPackage()));
        var incomplete = SoundCatalog.Build(root, []);
        Assert(incomplete.ResolveSources(WwiseId("not_in_banks")) is { HasPlayTarget: false, Missing: 0 },
            "absent event looks like a missing file");
        Assert(incomplete.ResolveSources(WwiseId("test_music")) is { HasPlayTarget: true, Available.Count: 0, Missing: 1 },
            "missing loose track was not identified");
        Assert(incomplete.ResolveSources(WwiseId("test_partial")) is { Available: [SourceId], Missing: 1, MissingIds: [MusicSourceId] },
            "partly available event looks like a single-source cue");
        File.WriteAllBytes(loosePath, WwiseAudioFile.Scramble(VorbisWem(44100, 2)));
        var originalPackage = File.ReadAllBytes(packagePath);
        var originalLoose = File.ReadAllBytes(loosePath);

        var catalog = SoundCatalog.Build(root, [("test_event", "s_test"), ("test_music", "s_test"), ("not_in_banks", "s_test")]);
        Assert(catalog.EventCount == 2, $"catalog named {catalog.EventCount} events, not 2");
        var effect = catalog.Search("test event", 10).Single();
        var music = catalog.Search("music", 10).Single();
        Assert(effect.SourceIds.SequenceEqual([SourceId]) && music.SourceIds.SequenceEqual([MusicSourceId]), "events did not lead to their clips");
        var clip = catalog.Clip(SourceId)!;
        var musicClip = catalog.Clip(MusicSourceId)!;
        Assert(!clip.IsMusic && musicClip.IsMusic && musicClip.Files.Single().IsLoose, "clip kinds or locations are wrong");
        Assert(SoundCatalog.ReadFormat(clip) is { Codec: "Vorbis", Duration.TotalSeconds: 1 }, "packaged clip length was not read");

        var service = new SoundReplacementService(data, new NoGame());
        var effectWem = WemAudio.WritePcmWem(new short[22050], 1, 44100);
        service.ReplaceAsync(clip, effect.Name, "short.wav", effectWem).GetAwaiter().GetResult();
        Assert(service.GetStatus(SourceId) == SoundReplacementStatus.Replaced, "packaged clip is not replaced");
        Assert(SoundCatalog.ReadFormat(clip) is { IsPcm: true, SampleCount: 22050 }, "packaged clip does not play the replacement");
        var field = clip.BankFields.Single();
        using (var package = WwiseAudioFile.Open(packagePath))
        {
            Assert(BinaryPrimitives.ReadUInt32LittleEndian(package.Read(field.PluginIdOffset, 4)) == WwiseBank.PcmPluginId &&
                   BinaryPrimitives.ReadUInt32LittleEndian(package.Read(field.InMemorySizeOffset, 4)) == effectWem.Length,
                "the bank still describes the old clip");
        }

        // Replacing again restores first, so the package grows by one copy only.
        service.ReplaceAsync(clip, effect.Name, "short2.wav", effectWem).GetAwaiter().GetResult();
        Assert(new FileInfo(packagePath).Length <= originalPackage.Length + effectWem.Length + 1, "a second replace stacked audio");

        var musicWem = WemAudio.WritePcmWem(WemAudio.FitLength(new short[88200 * 2], 2, 44100, 44100), 2, 44100);
        service.ReplaceAsync(musicClip, music.Name, "song.mp3", musicWem).GetAwaiter().GetResult();
        Assert(service.GetStatus(MusicSourceId) == SoundReplacementStatus.Replaced &&
               SoundCatalog.ReadFormat(musicClip) is { IsPcm: true, SampleCount: 44100 }, "loose music was not replaced at its length");

        service.RestoreAsync(SourceId).GetAwaiter().GetResult();
        var backup = service.LoadState().Replacements.Single(item => item.SourceId == MusicSourceId).LooseFiles.Single().BackupPath;
        File.Move(backup, backup + ".held");
        try
        {
            service.RestoreAsync(MusicSourceId).GetAwaiter().GetResult();
            throw new InvalidOperationException("the missing loose audio backup was ignored");
        }
        catch (InvalidDataException)
        {
            Assert(service.LoadState().Replacements.Single().SourceId == MusicSourceId, "the failed restore lost its record");
        }
        File.Move(backup + ".held", backup);
        service.RestoreAsync(MusicSourceId).GetAwaiter().GetResult();
        Assert(File.ReadAllBytes(packagePath).AsSpan().SequenceEqual(originalPackage), "the package is not byte-identical after restore");
        Assert(File.ReadAllBytes(loosePath).AsSpan().SequenceEqual(originalLoose), "the loose music is not byte-identical after restore");
        Assert(service.LoadState() is { Replacements.Count: 0, Packages.Count: 0 }, "restore left replacement records behind");
    }

    // A song: a playlist that plays an intro segment once, then loops a second segment. Another segment plays two
    // tracks of one clip together, which cannot follow a new length.
    private const uint LoopSourceId = 543099088, IntroSourceId = 3498061, SharedSourceId = 10093369;
    private const uint LoopTrackId = 1201, IntroTrackId = 1202, SharedTrackA = 1203, SharedTrackB = 1204;
    private const uint LoopSegmentId = 1301, IntroSegmentId = 1302, SharedSegmentId = 1303, PlaylistId = 1401, SongActionId = 1402;

    private static void TestFitMusicLength()
    {
        var root = Path.Combine(fixtureDirectory, "sounds-fit", "WwiseAudioPackage");
        var data = Path.Combine(fixtureDirectory, "sounds-fit", "data");
        Directory.CreateDirectory(root);
        var packagePath = Path.Combine(root, "TESTPACKAGE.pck");
        File.WriteAllBytes(packagePath, WwiseAudioFile.Scramble(BuildPackage()));
        foreach (var source in new[] { LoopSourceId, IntroSourceId, SharedSourceId })
            File.WriteAllBytes(Path.Combine(root, LostArkAudioFileNames.ForSource(source)), WwiseAudioFile.Scramble(VorbisWem(88200, 2)));
        var originalPackage = File.ReadAllBytes(packagePath);
        var loopPath = Path.Combine(root, LostArkAudioFileNames.ForSource(LoopSourceId));
        var originalLoop = File.ReadAllBytes(loopPath);

        var catalog = SoundCatalog.Build(root, [("test_song", "s_test")]);
        var song = catalog.Search("test song", 10).Single();
        Assert(song.SourceIds.Order().SequenceEqual(new[] { LoopSourceId, IntroSourceId }.Order()), "the song did not lead to its two clips");
        var loop = catalog.Clip(LoopSourceId)!;
        Assert(loop.MusicFit is { Placements.Count: 2, Intros: [{ SourceId: IntroSourceId }] } &&
               catalog.Clip(IntroSourceId)!.MusicFit is { Placements.Count: 1, Intros.Count: 0 } &&
               catalog.Clip(SharedSourceId) is { IsMusic: true, MusicFit: null },
            "music timing was not found, or a segment playing a clip twice was offered for fitting");

        var service = new SoundReplacementService(data, new NoGame());
        var wem = WemAudio.WritePcmWem(new short[44100 * 3 * 2], 2, 44100);
        try
        {
            service.ReplaceAsync(catalog.Clip(SharedSourceId)!, "shared", "song.wav", wem, fitBankToLength: true).GetAwaiter().GetResult();
            throw new InvalidOperationException("a clip whose segment plays other audio was fitted");
        }
        catch (InvalidOperationException exception) when (exception.Message.Contains("cannot follow", StringComparison.Ordinal))
        {
        }
        var backup = Path.Combine(data, "backups", "sounds", LoopSourceId.ToString(), Path.GetFileName(loopPath));
        Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
        byte[] stale = [9, 4, 2];
        File.WriteAllBytes(backup, stale);
        try
        {
            service.ReplaceAsync(loop, song.Name, "blocked.wav", wem, fitBankToLength: true).GetAwaiter().GetResult();
            throw new InvalidOperationException("a stale backup did not prevent replacement");
        }
        catch (InvalidDataException)
        {
            Assert(File.ReadAllBytes(packagePath).SequenceEqual(originalPackage) &&
                   File.ReadAllBytes(loopPath).SequenceEqual(originalLoop) && File.ReadAllBytes(backup).SequenceEqual(stale) &&
                   service.LoadState().Replacements.Count == 0, "a failed preflight changed live data, the backup or the journal");
        }
        File.WriteAllBytes(backup, originalLoop);
        var record = service.ReplaceAsync(loop, song.Name, "song.wav", wem, fitBankToLength: true).GetAwaiter().GetResult();
        var bank = ReadBank(packagePath);
        Assert(bank.MusicSegments[1310] is { Duration: 3000, ExitCue: 3000 } &&
               bank.MusicClips[1210] is [{ PlayAt: 0, BeginTrim: 0, SourceDuration: 3000 }],
            "the other placement of the same source kept its old timing");
        Assert(record.OriginalMusicLengthMs == 2000 &&
               bank.MusicSegments[LoopSegmentId] is { Duration: 3000, ExitCue: 3000 } &&
               bank.MusicClips[LoopTrackId] is [{ SourceId: LoopSourceId, PlayAt: 0, BeginTrim: 0, EndTrim: 0, SourceDuration: 3000 }],
            "the looping segment was not fitted to the replacement's three seconds");
        Assert(bank.MusicSegments[IntroSegmentId] is { Duration: 3000, ExitCue: 3000 } &&
               bank.MusicClips[IntroTrackId] is [{ SourceId: LoopSourceId, PlayAt: 0, BeginTrim: 0, SourceDuration: 3000 }] &&
               bank.MusicTracks[IntroTrackId] is [{ Source: { SourceId: LoopSourceId, PluginId: WwiseBank.PcmPluginId } }],
            "the intro was not pointed at the replacement and fitted to it");
        Assert(bank.MusicSegments[SharedSegmentId] is { Duration: 2000 }, "a segment the replacement does not play was changed");
        try
        {
            service.ReplaceAsync(catalog.Clip(IntroSourceId)!, song.Name, "intro.wav", wem, fitBankToLength: true).GetAwaiter().GetResult();
            throw new InvalidOperationException("the intro was replaced over the song that now plays in its place");
        }
        catch (InvalidOperationException exception) when (exception.Message.Contains("Restore it first", StringComparison.Ordinal))
        {
        }

        // A catalog read while the song is fitted sees the intro playing it; replacing again still fits the intro.
        var reread = SoundCatalog.Build(root, [("test_song", "s_test")]).Clip(LoopSourceId)!;
        Assert(reread.MusicFit is { Placements.Count: 3, Intros.Count: 0 }, "the fitted intro was not seen as playing the song");
        service.ReplaceAsync(reread, song.Name, "song2.wav", WemAudio.WritePcmWem(new short[44100 * 2], 2, 44100), fitBankToLength: true)
            .GetAwaiter().GetResult();
        bank = ReadBank(packagePath);
        Assert(bank.MusicSegments[1310] is { Duration: 1000, ExitCue: 1000 } &&
               bank.MusicSegments[LoopSegmentId] is { Duration: 1000, ExitCue: 1000 } &&
               bank.MusicSegments[IntroSegmentId] is { Duration: 1000 } &&
               bank.MusicClips[IntroTrackId] is [{ SourceId: LoopSourceId, SourceDuration: 1000 }] &&
               service.LoadState().Replacements.Single().OriginalMusicLengthMs == 2000,
            "replacing a fitted song again did not fit it and its intro to the new length");

        service.RestoreAsync(LoopSourceId).GetAwaiter().GetResult();
        Assert(File.ReadAllBytes(packagePath).AsSpan().SequenceEqual(originalPackage) &&
               File.ReadAllBytes(loopPath).AsSpan().SequenceEqual(originalLoop),
            "the bank or the music is not byte-identical after restoring a fitted replacement");
    }

    private static WwiseBank ReadBank(string packagePath)
    {
        using var audio = WwiseAudioFile.Open(packagePath);
        var entry = WwisePackage.Read(packagePath, audio).Entries.Single(item => item.Section == WwisePackageSection.SoundBank);
        return WwiseBank.Parse(audio.Read(entry.DataOffset, (int)entry.Size));
    }

    private static byte[] MusicTrack(uint id, uint parent, uint sourceId, double playAt, double beginTrim, double duration) =>
        HircObject(11, id,
        [
            0, .. BitConverter.GetBytes(1), .. Source(sourceId, 2, 0),
            .. BitConverter.GetBytes(1), .. BitConverter.GetBytes(id), .. BitConverter.GetBytes(sourceId), .. BitConverter.GetBytes(0),
            .. BitConverter.GetBytes(playAt), .. BitConverter.GetBytes(beginTrim), .. BitConverter.GetBytes(0d), .. BitConverter.GetBytes(duration),
            .. BitConverter.GetBytes(1), .. BitConverter.GetBytes(0), .. NodeBase(parent),
        ]);

    /// <summary>A music segment: node parameters, its tracks, meter, no stingers, its length and entry and exit cues.</summary>
    private static byte[] MusicSegment(uint id, uint parent, uint[] tracks, double duration, double exitCue) =>
        HircObject(10, id,
        [
            0, .. NodeBase(parent), .. BitConverter.GetBytes(tracks.Length), .. tracks.SelectMany(BitConverter.GetBytes),
            .. BitConverter.GetBytes(1000d), .. BitConverter.GetBytes(0d), .. BitConverter.GetBytes(120f), 4, 4, 0,
            .. BitConverter.GetBytes(0), .. BitConverter.GetBytes(duration), .. BitConverter.GetBytes(2),
            .. BitConverter.GetBytes(43573010u), .. BitConverter.GetBytes(0d), .. BitConverter.GetBytes(0),
            .. BitConverter.GetBytes(1539036744u), .. BitConverter.GetBytes(exitCue), .. BitConverter.GetBytes(0),
        ]);

    private static byte[] PlaylistItem(uint segment, uint itemId, uint children, short loop) =>
    [
        .. BitConverter.GetBytes(segment), .. BitConverter.GetBytes(itemId), .. BitConverter.GetBytes(children),
        .. BitConverter.GetBytes(segment == 0 ? 0 : -1), .. BitConverter.GetBytes(loop), .. BitConverter.GetBytes(loop),
        .. BitConverter.GetBytes(loop), .. BitConverter.GetBytes(50000), 0, 0, 0, 0,
    ];

    private static byte[] BuildPackage(string language = "sfx", uint sourceId = SourceId, uint bankId = 5000)
    {
        var bank = BuildBank(sourceId, bankId);
        var wem = VorbisWem(44100, 1);
        var name = System.Text.Encoding.Unicode.GetBytes(language + '\0');
        var headerLength = 92 + name.Length;
        using var stream = new MemoryStream();
        var writer = new BinaryWriter(stream);
        writer.Write("AKPK"u8);
        writer.Write(headerLength - 8);
        writer.Write(1);
        writer.Write(12 + name.Length); // language map
        writer.Write(24); // banks
        writer.Write(24); // streamed files
        writer.Write(4);  // externals
        writer.Write(1);
        writer.Write(12);
        writer.Write(0);
        writer.Write(name);
        writer.Write(1);
        WriteEntry(writer, bankId, (uint)bank.Length, (uint)headerLength);
        writer.Write(1);
        WriteEntry(writer, sourceId, (uint)wem.Length, (uint)(headerLength + bank.Length));
        writer.Write(0);
        Assert(stream.Length == headerLength, "test package header has the wrong size");
        writer.Write(bank);
        writer.Write(wem);
        return stream.ToArray();
    }

    private static void WriteEntry(BinaryWriter writer, uint id, uint size, uint start)
    {
        writer.Write(id);
        writer.Write(1u);
        writer.Write(size);
        writer.Write(start);
        writer.Write(0u);
    }

    private static byte[] BuildBank(uint sourceId, uint bankId)
    {
        var objects = new List<byte[]>
        {
            HircObject(2, SoundId, [.. Source(sourceId, 0, (uint)VorbisWem(44100, 1).Length), .. NodeBase()]),
            HircObject(3, ActionId, [.. BitConverter.GetBytes((ushort)0x0403), .. BitConverter.GetBytes(SoundId), 0]),
            HircObject(4, WwiseId("test_event"), [1, .. BitConverter.GetBytes(ActionId)]),
            HircObject(11, TrackId,
            [
                0, .. BitConverter.GetBytes(1), .. Source(MusicSourceId, 2, 0),
                .. BitConverter.GetBytes(1), .. BitConverter.GetBytes(0), .. BitConverter.GetBytes(MusicSourceId), .. BitConverter.GetBytes(0),
                .. BitConverter.GetBytes(0d), .. BitConverter.GetBytes(0d), .. BitConverter.GetBytes(0d), .. BitConverter.GetBytes(1000d),
                .. BitConverter.GetBytes(1), .. BitConverter.GetBytes(0), .. NodeBase(),
            ]),
            HircObject(3, MusicActionId, [.. BitConverter.GetBytes((ushort)0x0403), .. BitConverter.GetBytes(TrackId), 0]),
            HircObject(4, WwiseId("test_music"), [1, .. BitConverter.GetBytes(MusicActionId)]),
            HircObject(4, WwiseId("test_partial"), [2, .. BitConverter.GetBytes(ActionId), .. BitConverter.GetBytes(MusicActionId)]),
            MusicTrack(1210, 1310, LoopSourceId, -50, 50, 2000),
            MusicSegment(1310, 0, [1210], 2000, 1800),
            MusicTrack(LoopTrackId, LoopSegmentId, LoopSourceId, 0, 0, 2000),
            MusicTrack(IntroTrackId, IntroSegmentId, IntroSourceId, -500, 500, 2000),
            MusicTrack(SharedTrackA, SharedSegmentId, SharedSourceId, 0, 0, 2000),
            MusicTrack(SharedTrackB, SharedSegmentId, SharedSourceId, 0, 1000, 2000),
            MusicSegment(LoopSegmentId, PlaylistId, [LoopTrackId], 2000, 1800),
            MusicSegment(IntroSegmentId, PlaylistId, [IntroTrackId], 1500, 1500),
            MusicSegment(SharedSegmentId, 0, [SharedTrackA, SharedTrackB], 2000, 2000),
            HircObject(13, PlaylistId,
            [
                0, .. NodeBase(), .. BitConverter.GetBytes(2), .. BitConverter.GetBytes(IntroSegmentId), .. BitConverter.GetBytes(LoopSegmentId),
                .. BitConverter.GetBytes(3),
                .. PlaylistItem(0, 9001, 2, 1), .. PlaylistItem(IntroSegmentId, 9002, 0, 1), .. PlaylistItem(LoopSegmentId, 9003, 0, 0),
            ]),
            HircObject(3, SongActionId, [.. BitConverter.GetBytes((ushort)0x0403), .. BitConverter.GetBytes(PlaylistId), 0]),
            HircObject(4, WwiseId("test_song"), [1, .. BitConverter.GetBytes(SongActionId)]),
        };
        byte[] hirc = [.. BitConverter.GetBytes(objects.Count), .. objects.SelectMany(item => item)];
        return [.. "BKHD"u8, .. BitConverter.GetBytes(8), .. BitConverter.GetBytes(WwiseBank.SupportedVersion), .. BitConverter.GetBytes(bankId),
                .. "HIRC"u8, .. BitConverter.GetBytes(hirc.Length), .. hirc];
    }

    private static uint WwiseId(string name) => SoundCatalog.WwiseId(name);

    private static byte[] Source(uint sourceId, byte streamType, uint inMemorySize) =>
        [.. BitConverter.GetBytes(WwiseBank.VorbisPluginId), streamType, .. BitConverter.GetBytes(sourceId), .. BitConverter.GetBytes(inMemorySize), 0];

    private static byte[] NodeBase(uint parent = 0) => [0, 0, 0, .. BitConverter.GetBytes(0), .. BitConverter.GetBytes(parent), 0, 0];

    private static byte[] HircObject(byte type, uint id, byte[] body) =>
        [type, .. BitConverter.GetBytes(body.Length + 4), .. BitConverter.GetBytes(id), .. body];

    /// <summary>A Wwise Vorbis-style header (format 0xFFFF, sample count in the extra data) with filler audio.</summary>
    private static byte[] VorbisWem(int samples, int channels)
    {
        var fmt = new byte[0x42];
        BinaryPrimitives.WriteUInt16LittleEndian(fmt, 0xFFFF);
        BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(2), (ushort)channels);
        BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(4), 44100);
        BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(0x18), (uint)samples);
        var audio = Enumerable.Range(0, 3000).Select(index => (byte)(index * 13)).ToArray();
        byte[] body = [.. "WAVE"u8, .. "fmt "u8, .. BitConverter.GetBytes(fmt.Length), .. fmt, .. "data"u8, .. BitConverter.GetBytes(audio.Length), .. audio];
        return [.. "RIFF"u8, .. BitConverter.GetBytes(body.Length), .. body];
    }

    private sealed class NoGame : IModDeploymentProcessGuard
    {
        public IReadOnlyList<string> FindBlockingProcesses() => [];
    }
}
