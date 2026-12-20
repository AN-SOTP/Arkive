using Arkive.Core.Audio;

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
        new("maps raid and dungeon checkpoints, story areas and verified music titles", TestMusicActivities),
        new("orders raid gates by map, separates endings and resolves resumed playlists", TestRaidGates),
        new("renders full raid cycles, repeated intros and exact phase boundaries", TestRaidTimeline),
        new("renders music markers, repeats, cross-segment tails and tagged exports", TestMusicTimeline),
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
            RaidMusic.Position("bgm_cgardena_ed_m03_battle_firehorn").Gate == 0,
            "A dungeon gate or legacy encounter was misplaced");
        Assert(Album("bgm_bvictorysite_1end_mscene01_gloriousending", "kazerothraid_finalact").EndsWith("Velyonar Site of Triumph") &&
            Album("bgm_cerevictory_1end_m04_scene_victorydeclaration", "kazerothraid_finalact").EndsWith("Allied Forces Site of Triumph"),
            "Sites of Triumph were confused");
        var intro = new SoundEvent("bgm_valhatrond_ed_04_m06_prop_startfinalkamen", "s_bgm_commanderraid", 1, [162876655,796872884]);
        Assert(MusicActivities.Label("bgm_valhatrond_ed_04_m03_scene_meetagainkamen", "", "") == "Thaemine Approaches" &&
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
        static MusicEntry Cue(string suffix, uint source)
        {
            var sound = new SoundEvent("bgm_death_" + suffix, "s_bgm_kazerothraid_finalact", source, [source]);
            var (group, album, stage) = MusicLibrary.Classify(sound);
            return new(RaidMusic.Title(sound.Name) ?? sound.Name, album, group, stage,
                [new MusicVersion("Timed", sound, [new(source, ExitMs: 10)])]);
        }
        Assert(RaidMusic.Position("bgm_pandemcl_ed_02_m05_battle_illiakan1stphase").Gate == 2 &&
            RaidMusic.Position("bgm_pandemcl_ed_02_m08_ready3").Gate == 3 &&
            RaidMusic.Position("bgm_astalgiap_ed_02_m05_battle_ashutarote").Area == "Ashtarot" &&
            RaidMusic.Position("bgm_astalgiap_ed_02_m06_ready_toprimevalnightmare").Gate == 3 &&
            RaidMusic.Position("bgm_astalgiap_ed_01_m19_ready_2ndgate").Gate == 0 &&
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
        MusicEntry[] cues = [end, hidden, extra, normal, fight, first, act4, start, Cue("04_m02_keepgoing", 5),
            Cue("06_m02_field_clearzone", 9), Cue("04_m04_scene_meetkazeroth_skipend", 10),
            Cue("04_m03_ready", 11) with { SetupOnly = true }];
        Assert(act4.Album != end.Album && first.Album == end.Album && first.Raid.Gate == 1 && end.Raid.Gate == 2 &&
            end.Title.Contains("Diaspero Collapses") && end.SearchText.Contains("fallingcastle", StringComparison.OrdinalIgnoreCase),
            "Lost the map, scene or original event name");
        Assert(RaidMusic.InOrder(new[] { end, extra, fight, first, normal }).SequenceEqual([first, fight, normal, extra, end]),
            "Cue numbers from separate maps were interleaved");
        Assert(RaidMusic.GateQueue(cues, fight, false).SequenceEqual([start, fight, normal, end]) &&
            RaidMusic.GateQueue(cues, end, true).SequenceEqual([start, fight, hidden, extra, end]),
            "Gate route included another gate, alternative, duplicate, skip, setup or aftermath");
        Assert(RaidMusic.ActiveTarget([new(1, 0x0300, 22), new(2, 0x0400, 33), new(3, 0x0200, 33)]) == 22 &&
            RaidMusic.ActiveTarget([new(1, 0x0400, 33), new(2, 0x0300, 22)]) == null &&
            RaidMusic.ActiveTarget([new(1, 0x0400, 33), new(2, 0x0600, 33)]) == null,
            "A muted, paused or ambiguous playlist was treated as the active cue");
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
        Assert(incomplete.ResolveSources(WwiseId("test_partial")) is { Available.Count: 1, Missing: 1 },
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

    private static byte[] BuildPackage()
    {
        var bank = BuildBank();
        var wem = VorbisWem(44100, 1);
        const int headerLength = 100;
        using var stream = new MemoryStream();
        var writer = new BinaryWriter(stream);
        writer.Write("AKPK"u8);
        writer.Write(headerLength - 8);
        writer.Write(1);
        writer.Write(20); // language map
        writer.Write(24); // banks
        writer.Write(24); // streamed files
        writer.Write(4);  // externals
        writer.Write(1);
        writer.Write(12);
        writer.Write(0);
        writer.Write("s\0f\0x\0\0\0"u8);
        writer.Write(1);
        WriteEntry(writer, 5000, (uint)bank.Length, headerLength);
        writer.Write(1);
        WriteEntry(writer, SourceId, (uint)wem.Length, (uint)(headerLength + bank.Length));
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

    private static byte[] BuildBank()
    {
        var objects = new List<byte[]>
        {
            HircObject(2, SoundId, [.. Source(SourceId, 0, (uint)VorbisWem(44100, 1).Length), .. NodeBase()]),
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
        return [.. "BKHD"u8, .. BitConverter.GetBytes(8), .. BitConverter.GetBytes(WwiseBank.SupportedVersion), .. BitConverter.GetBytes(5000),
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
