using Arkive.Core.Interface;
using Arkive.Core.Interface.Abc;
using Arkive.Core.Tweaks;

namespace Arkive.SmokeTests;

internal static class TweakSmokeTests
{
    internal static IReadOnlyList<SmokeTestCase> Cases { get; } =
    [
        new("reads and writes ActionScript 3 code and movie tags byte for byte", TestAbcRoundTrip),
        new("hooks a movie method: keeps the original under a new name and calls the tweak handler after it", TestHookInjection),
        new("hooks before a method (able to skip it) and after it (able to change its result)", TestHookKinds),
        new("hooks one method for two tweaks: the second wrapper wraps the first, so both handlers run", TestTwoHooksOneMethod),
        new("exposes a private method to tweak code under its plain public name, bound to the same method", TestExpose),
        new("exposes a private field to tweak code through a public getter and setter", TestExposeField),
        new("skips the intro movies by moving them to a backup and puts them back exactly", TestIntroMovies),
        new("Audio Limits refuses changed game files and a running client without registering a mod", TestAudioLimits),
        new("ships tweak code with no astype and no typed nulls, and with its settings written in", TestShippedTweakCode),
        new("support combat power splits damage, buffs, care and meter effects from game tables", TestPower, GameData2),
        new("deletes tweak working edits left by replaced tweak mods and keeps everyone else's", TestStaleTweakDrafts),
        new("reads Data Bus messages and saves tweak switches and options changed in game", TestInGameSettings),
        new("keeps the buff stacking tweak's personal pins through live switches, reset and removal", TestBuffPriorities),
        new("groups buff stacking tweak variants by icon, duration and ID from data2.lpk", TestBuffTable, GameData2),
        new("keeps the market prices Market Price sends, the newest per item, for the next session", TestMarketPrices),
        new("works out astrogem processing odds from the game's weights and writes the table the advisor reads", TestAstrogemOdds),
        new("reads a game crash dump: the exception, where, the names on the stack and the tweak code it points into", TestGameCrash),
        new("turns Auto Pull Up's Data Bus reports into log lines and ignores unreadable ones", TestAutoPullUpReports),
        new("writes Spotify's state for the Spotify Player and reads its buttons, volume and moves", TestSpotifyPlayer),
        new("a Data Bus folder let go of while files are being read holds none of them and notes no more reads", TestSignalFolderDispose),
        new("keeps the HUD layout Edit UI sends, piece by piece, and clears it on Restore defaults", TestEditUiLayout),
        new("reads skills' stagger per hit, stagger tripods and the grade labels from the game's data2.lpk", TestSkillStagger, GameData2),
    ];

    private static void TestSpotifyPlayer()
    {
        var now = new SpotifyNowPlaying("Song\twith tab", "Artist", "Album\nline", SpotifyPlayback.Playing,
            TimeSpan.FromSeconds(83.7), TimeSpan.FromSeconds(225), SpotifyControls.PlayPause | SpotifyControls.Next |
            SpotifyControls.Previous | SpotifyControls.Seek | SpotifyControls.Shuffle, Shuffle: true, Repeat: null);
        var text = SpotifyPlayer.Describe(now, 55, "-12\t30\t1", 9, "ab12");
        Assert(text == "spotify\t9\nstate\tplaying\ntitle\tSong with tab\nartist\tArtist\nalbum\tAlbum line\ntime\t83\t225\n" +
                       "can\tpbnshk\nshuffle\ton\nrepeat\t\nvolume\t55\nart\tab12\nlayout\t-12\t30\t1\nend\t9\n",
            $"the Spotify Player file reads wrong: {text.Replace('\n', '|')}");
        var none = SpotifyPlayer.Describe(null, null, "junk", 10);
        Assert(none == "spotify\t10\nstate\tnone\nvolume\t\nlayout\t\t\t0\nend\t10\n", $"the file without Spotify reads wrong: {none.Replace('\n', '|')}");
        // The game lost every line after a Japanese title: the file stays ASCII, other letters spelled as \u and hex.
        var japanese = SpotifyPlayer.Describe(now with { Title = "追想の", Artist = "Beyoncé \\ Jay" }, 55, "", 3);
        Assert(japanese.Contains("\ntitle\t\\u8ffd\\u60f3\\u306e\n") && japanese.Contains("\nartist\tBeyonc\\u00e9 \\u005c Jay\n") &&
               japanese.All(character => character is '\t' or '\n' or (>= ' ' and <= '~')),
            $"the Spotify Player file isn't plain ASCII: {japanese.Replace('\n', '|')}");
        // Without a stop of its own and without seeking, Arkive can't stop, so the button isn't offered.
        var bare = now with { Controls = SpotifyControls.PlayPause };
        Assert(SpotifyPlayer.Describe(bare, null, "", 1).Contains("\ncan\tp\n"), "stop was offered without a way to stop");

        Assert(SpotifyPlayer.ReadRequest("playpause") == new SpotifyRequest(SpotifyCommand.PlayPause) &&
               SpotifyPlayer.ReadRequest("repeat") == new SpotifyRequest(SpotifyCommand.Repeat) &&
               SpotifyPlayer.ReadRequest("volume\t100") == new SpotifyRequest(Volume: 100) &&
               SpotifyPlayer.ReadRequest("layout\t-40\t12\t0") == new SpotifyRequest(Layout: "-40\t12\t0") &&
               SpotifyPlayer.ReadRequest("seek\t95") == new SpotifyRequest(Seek: 95) &&
               SpotifyPlayer.ReadRequest("art\tshown") == new SpotifyRequest(Art: "shown") &&
               SpotifyPlayer.ReadRequest("note\tpanel WindowBG_V2\tslider none") == new SpotifyRequest(Note: "panel WindowBG_V2 slider none") &&
               SpotifyPlayer.ReadRequest("error\tdraw: TypeError") == new SpotifyRequest(Error: "draw: TypeError"),
            "a Spotify Player message was read wrong");
        // Arkive once started its "is the tweak on and the game running" clock at long.MinValue: the subtraction
        // overflowed, the check never ran and the player said "Start Arkive" with Arkive open.
        Assert(SpotifyPlayer.IsDue(Environment.TickCount64, null, 5000) && SpotifyPlayer.IsDue(long.MaxValue, null, 5000) &&
               !SpotifyPlayer.IsDue(20_000, 16_000, 5000) && SpotifyPlayer.IsDue(21_000, 16_000, 5000),
            "the Spotify Player's state check isn't due when it should be");
        Assert(SpotifyPlayer.ReadRequest("seek\t-3") is null && SpotifyPlayer.ReadRequest("art\tmaybe") is null,
            "a jump or picture report the Spotify Player never sends was accepted");
        // The English client's fonts have Latin letters only: Japanese and Korean names are drawn by Arkive.
        Assert(SpotifyPlayer.NeedsDrawing("追想のディスペア") && SpotifyPlayer.NeedsDrawing("아이유") &&
               !SpotifyPlayer.NeedsDrawing("Beyoncé – Déjà Vu") && !SpotifyPlayer.NeedsDrawing("Mötley Crüe €"),
            "the check for names the game's font can't show is wrong");
        Assert(SpotifyPlayer.ImageLine("cover", 2, 1, [0xFF102030, 0x80FFFFFF]) == "image\tcover\t2\t1\tff10203080ffffff\n",
            "a picture line of art.txt reads wrong");
        // The game didn't draw pixel lines (round 6): the pictures go as PNG files named in art.txt's first line.
        Assert(SpotifyPlayer.PicturesLine("ab12", ["cover", "title"]) == "pictures\tab12\tcover\ttitle\n" &&
               SpotifyPlayer.PictureFile("cover", "ab12") == "cover-ab12.png",
            "art.txt's picture list or a picture's file name reads wrong");
        Assert(SpotifyPlayer.ReadRequest("volume\t101") is null && SpotifyPlayer.ReadRequest("volume\t-1") is null &&
               SpotifyPlayer.ReadRequest("layout\t1\t2\t3") is null && SpotifyPlayer.ReadRequest("layout\t99999\t0\t0") is null &&
               SpotifyPlayer.ReadRequest("play") is null && SpotifyPlayer.ReadRequest("") is null,
            "a message the Spotify Player never sends was accepted");
        // The tweak spells its messages on the Data Bus; Arkive reads them back whole.
        var bus = new TweakBus(Path.Combine(fixtureDirectory, "spotify-bus"));
        string? got = null;
        bus.Received += (channel, message) => got = channel + "|" + message;
        bus.Receive("go");
        foreach (var digit in TweakBus.Encode(SpotifyPlayer.Channel, "volume\t42"))
            bus.Receive(digit.ToString());
        bus.Receive("end");
        Assert(got == "spotify|volume\t42" && SpotifyPlayer.ReadRequest(got[8..]) == new SpotifyRequest(Volume: 42),
            $"the Spotify Player's volume message didn't come through the bus ({got})");
        Assert(TweakCatalog.Find(SpotifyPlayer.Tweak) is { Available: true, RestartOnly: false, Hooks.Count: 2 },
            "the Spotify Player isn't in the tweak catalog with its two minimap hooks");
    }

    // A window that closed while still holding its bus files made the next window on the same data folder fight it for
    // each one (every open waits for the holder to let go), which stalled that window for minutes.
    private static void TestSignalFolderDispose()
    {
        var folder = Path.Combine(fixtureDirectory, "signal-dispose");
        if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        var reads = 0;

        var files = TweakSignalFolder.Sets.SelectMany(set => TweakSignalFolder.Symbols
            .Select(symbol => Path.Combine(folder, TweakSignalFolder.FileName(set, symbol)))).ToArray();
        static void Open(string path)
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            stream.ReadByte();
        }
        var probe = 0;
        using var first = new TweakSignalFolder(folder, (_, path) =>
        {
            Interlocked.Increment(ref reads);
            if (path == files[0]) Interlocked.Increment(ref probe);
        });
        first.Start();
        var before = Volatile.Read(ref probe);
        Open(files[0]);
        Assert(Volatile.Read(ref probe) == before + 1, $"expected one read of the first bus file ({probe - before})");

        // Files keep being read (as the game does) while the folder is let go of.
        using var stop = new CancellationTokenSource();
        var reader = Task.Run(() =>
        {
            for (var at = 0; !stop.IsCancellationRequested; at++) Open(files[at % files.Length]);
        });
        Thread.Sleep(100);
        first.Dispose();
        stop.Cancel();
        Assert(reader.Wait(TimeSpan.FromSeconds(10)), "reading the bus files stalled while the folder was let go of");
        var noted = Volatile.Read(ref reads);
        var reopen = Task.Run(() => { foreach (var file in files) Open(file); });
        Assert(reopen.Wait(TimeSpan.FromSeconds(10)), "a bus file was still held after the folder was let go of");
        Thread.Sleep(100);
        Assert(Volatile.Read(ref reads) == noted, $"reads were noted after the folder was let go of ({noted} → {reads})");

        // The next watcher of the same folder takes every file and notes its reads.
        var again = 0;
        using var second = new TweakSignalFolder(folder, (_, path) =>
        {
            if (path == files[^1]) Interlocked.Increment(ref again);
        });
        var start = Task.Run(second.Start);
        Assert(start.Wait(TimeSpan.FromSeconds(10)), "watching the bus files again stalled");
        before = Volatile.Read(ref again);
        Open(files[^1]);
        Assert(Volatile.Read(ref again) == before + 1 && Volatile.Read(ref reads) == noted,
            $"after the folder was let go of, a read reached the wrong watcher (new {again}, old {reads - noted})");
    }

    private static void TestEditUiLayout()
    {
        var folder = Path.Combine(fixtureDirectory, "tweak-editui");
        if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        static string Path1(string folder) => Path.Combine(folder, Arkive.Core.Tweaks.EditUiLayout.FileName);
        string? Save(string text) => Arkive.Core.Tweaks.EditUiLayout.Save(folder, text);
        Assert(Save("set\tquickSlotFrame\t-120.5\t40\t1.1") == "quickSlotFrame moved" &&
               Save("set\tquickSlotFrame/hp\t0\t-60\t1") is not null &&
               Save("set\tpartyFrame\t300\t0\t0.75") is not null,
            "Edit UI did not take well-formed layout changes");
        Assert(Save("set\tbad name\t1\t1\t1") is null && Save("set\ta/b/c\t1\t1\t1") is null &&
               Save("set\tpartyFrame\t1\t1\t9") is null && Save("set\tpartyFrame\tNaN\t1\t1") is null && Save("move\tx") is null,
            "Edit UI took a malformed layout change");
        Assert(Save("clear\tpartyFrame") is not null, "Reset piece was not taken");
        var kept = Arkive.Core.Tweaks.EditUiLayout.Load(Path1(folder));
        Assert(kept.Count == 2 && kept["quickSlotFrame"].X == -120.5 && kept["quickSlotFrame"].Scale == 1.1 && kept["quickSlotFrame/hp"].Y == -60,
            "edit-ui.txt does not hold the moved pieces");
        var text = File.ReadAllText(Path1(folder));
        Assert(text == "quickSlotFrame\t-120.5\t40\t1.1\nquickSlotFrame/hp\t0\t-60\t1\n", "edit-ui.txt is not in the line format the tweak reads: " + text);
        Assert(Save("reset") is not null && Arkive.Core.Tweaks.EditUiLayout.Load(Path1(folder)).Count == 0, "Restore defaults left pieces in edit-ui.txt");
        Assert(Arkive.Core.Tweaks.TweakCatalog.Find(Arkive.Core.Tweaks.EditUiLayout.Tweak) is { Available: true } tweak &&
               tweak.Hooks.Count(hook => hook.ClassName == "ark.layout.LayoutSetter" && hook.Method == "reposition") == 2,
            "Edit UI is not in the catalog with its before and after layout hooks");
    }

    /// <summary>The installed game's data2.lpk, which a few tests read (never write).</summary>
    private const string GameData2Path = @"D:\SteamLibrary\steamapps\common\Lost Ark\EFGame\data2.lpk";

    private static SmokeTestPrerequisiteResult GameData2() => File.Exists(GameData2Path)
        ? SmokeTestPrerequisiteResult.Available
        : new(false, $"the game's data2.lpk is not at {GameData2Path}");

    private static void TestBuffPriorities()
    {
        var root = Path.Combine(fixtureDirectory, "buff-" + Guid.NewGuid().ToString("N"));
        var library = new ArkiveModLibrary(Path.Combine(root, "mods"), Path.Combine(root, "staging"));
        var service = new TweakModService(library, Path.Combine(root, "tweaks"), NoChunkProtectionProvider.Instance);
        var defaults = BuffPriorities.Read(service.LoadState());
        Assert(defaults.KeepSupport && defaults.Ids.Length == 0 && BuffPriorities.SupportIds.Distinct().Count() == 91,
            "An existing install should keep the support list without personal pins.");
        service.SaveBuffPriorities(new(false, [70000062, 32380, 32380, -1, 0]));
        Assert(!service.EveryTweak().Enabled.ContainsKey("buffstack"), "Saving the picker enabled a disabled tweak.");
        Assert(service.ApplyInGameChange("01\tbuffstack\t\t1") != null, "Couldn't enable Buff Icon Stacking.");
        Assert(service.ApplyInGameChange("02\textracurrency\t\t1") != null, "Couldn't enable another tweak.");
        var saved = BuffPriorities.Read(service.LoadState());
        Assert(!saved.KeepSupport && saved.Ids.SequenceEqual([32380, 70000062]), "Lost or duplicated IDs when enabled.");
        Assert(service.ApplyInGameChange("03\tbuffstack\tpriorityIds\t+999") == null, "Panel accepted an arbitrary ID.");
        service.SaveBuffPriorities(new(true, [521702]));
        using (var live = System.Text.Json.JsonDocument.Parse(File.ReadAllText(service.LivePath)))
        {
            var rootElement = live.RootElement;
            var choices = rootElement.GetProperty("tweaks").GetProperty("buffstack");
            Assert(choices.GetProperty("keepSupport").GetBoolean() && choices.GetProperty("priorityIds")[0].GetInt32() == 521702 &&
                   rootElement.GetProperty("on").GetProperty("extracurrency").GetBoolean(),
                "The desktop save didn't merge into live settings.");
        }
        service.BuildAsync(new TweakSettings(), root, []).GetAwaiter().GetResult();
        Assert(service.EveryTweak().Enabled["buffstack"]["priorityIds"][0].GetInt32() == 521702,
            "Removing tweaks lost the selection for the next install.");
        service.SaveBuffPriorities(new(true, []));
        Assert(service.LoadState().Kept["buffstack"]["priorityIds"].GetArrayLength() == 0,
            "Reset must override an existing baked list with an empty array.");
    }

    private static void TestPower()
    {
        var work = Path.Combine(fixtureDirectory, "support");
        var data = CombatPowerTable.Options(GameData2Path, work);
        string[] Lines(string key) => data[key].EnumerateArray().Select(v => v.GetString()!).ToArray();
        var rows = data["rows"].EnumerateArray().Select(v => v.GetInt32()).Chunk(5).ToArray();
        Assert(rows.Any(r => r is [2, 16, 2, 0, > 0]) && rows.Any(r => r is [2, 16, 3, 0, > 0]), "Missing care options.");
        var effects = Lines("bracelet").Select(v => v.Split('|')).ToArray();
        Assert(effects.Any(r => r is [_, not "0", not "0", "0"]) &&
               effects.Any(r => r is [_, "0", "0", not "0"]), "Bracelet roles were conflated.");
        Assert(Lines("engravings").Any(v => v.Contains("|2d|")) && Lines("meter").Any(v => v.Contains("metergain+")),
            "Missing defence or meter options.");
        Assert(CombatPowerTable.Options(GameData2Path, work)["bracelet"].GetRawText() == data["bracelet"].GetRawText(),
            "Combat power changed after reading the cached table.");
    }

    private static void TestBuffTable()
    {
        var rows = BuffPriorityTable.Read(GameData2Path, Path.Combine(fixtureDirectory, "buffs"), CancellationToken.None);
        var engraving = rows.Single(r => r.Ids.Contains(521701));
        Assert(engraving.Icon == "ability_235" && engraving.Ids.Contains(521702) && !engraving.Ids.Contains(13028) &&
               engraving.Matches("521702") && engraving.Matches(engraving.Name.ToLowerInvariant()),
            "Adrenaline variants did not group and search independently of unrelated namesakes.");
        Assert(rows.Single(r => r.Ids.Contains(211606)).Support && !rows.Any(r => r.Ids.Contains(210230)),
            "The picker confused a positive support buff and a brand.");
        Assert(rows.SelectMany(r => r.Ids).Distinct().Count() == rows.Sum(r => r.Ids.Length),
            "One buff ID appeared more than once.");
    }

    private static void TestSkillStagger()
    {
        var work = Path.Combine(fixtureDirectory, "skill-stagger");
        var options = Arkive.Core.Tweaks.SkillStaggerTable.Options(GameData2Path, work);
        var skills = options["skills"].EnumerateArray().Select(row => row.GetString()!).ToArray();
        string Skill(int id) => skills.SingleOrDefault(row => row.StartsWith($"{id}|", StringComparison.Ordinal)) ?? $"{id} missing";
        // id|grade|name|effect:stagger (a tripod's hit: effect:stagger:slot): Shield Shock, Rime Arrow (whose first
        // effect deals none), Flying Strike, and Fatal Sword, whose Shockwave (7) and Lights Out (8) tripods bring hits.
        Assert(Skill(49250).StartsWith("49250|1|Wing Lash|492500:105,", StringComparison.Ordinal), $"Wing Lash reads wrong: {Skill(49250)}");
        Assert(Skill(17100) == "17100|3|Shield Shock|171000:206,171010:69:5/6", $"Shield Shock reads wrong: {Skill(17100)}");
        Assert(Skill(37250).StartsWith("37250|3|Rime Arrow|372501:21,", StringComparison.Ordinal), $"Rime Arrow reads wrong: {Skill(37250)}");
        Assert(Skill(45210) == "45210|2|Flying Strike|452100:147,452110:147:1", $"Flying Strike reads wrong: {Skill(45210)}");
        Assert(Skill(45300) == "45300|4|Fatal Sword|453000:288,453010:72:7,453011:72:7,453020:230:8", $"Fatal Sword reads wrong: {Skill(45300)}");
        // Supreme Palm (24031) is a skill of its own, so its hit 240310 isn't Supreme Technique's (24030) tripod hit.
        Assert(Skill(24030) == "24030|3|Supreme Technique|240300:206", $"Supreme Technique reads wrong: {Skill(24030)}");
        // Laser Blade's 357710 has the id of 35771, a part of the skill with no grade of its own, so it stays Laser Blade's.
        Assert(Skill(35770).Contains(",357710:206:1,", StringComparison.Ordinal), $"Laser Blade reads wrong: {Skill(35770)}");
        // Slugshot staggers 19 per hit but shows no grade, so the tooltip has nothing to put the number beside.
        Assert(skills.All(row => !row.StartsWith("35760|", StringComparison.Ordinal)), "a skill without a stagger grade was listed");
        var tripods = options["tripods"].EnumerateArray().Select(row => row.GetString()!).ToArray();
        Assert(tripods.Contains("45210|8|Concussion|0:40"),
            $"Flying Strike's stagger tripod (452108, +40% on the whole skill) reads wrong: {string.Join(" / ", tripods.Where(row => row.StartsWith("45210|", StringComparison.Ordinal)))}");
        Assert(tripods.Contains("45300|8|Lights Out|"), "Fatal Sword's Lights Out, which brings a hit, is missing");
        Assert(tripods.Count(row => !row.EndsWith('|')) > 80, "fewer than 80 stagger tripods were read");
        var grades = options["grades"].EnumerateArray().Select(label => label.GetString()).ToArray();
        Assert(grades.SequenceEqual(["Stagger: Low", "Stagger: Mid", "Stagger: Mid-high", "Stagger: High", "Stagger: Max"]),
            $"the grade labels read wrong: {string.Join(" / ", grades)}");
        var frontal = options["frontal"].EnumerateArray().Select(label => label.GetString()).ToArray();
        Assert(frontal.Contains("Attack type: Frontal Attack") && !frontal.Contains("Attack type: Back Attack"),
            $"the frontal attack labels read wrong: {string.Join(" / ", frontal)}");
        // Overwhelm raises its skill's stagger by 5, 10, 20, 30 or 40% by grade; the tooltip's rune box shows which.
        var runes = options["runes"].EnumerateArray().Select(row => row.GetString()!).ToArray();
        Assert(runes.Contains("Overwhelm|On skill hit, Stagger Damage +20%.|20") && runes.Contains("Overwhelm|On skill hit, Stagger Damage +30%.|30") &&
               runes.Any(row => row.StartsWith("Vision|", StringComparison.Ordinal)) && runes.All(row => !row.StartsWith("Galewind|", StringComparison.Ordinal)),
            $"the stagger runes read wrong: {string.Join(" / ", runes)}");
        Assert(Directory.EnumerateFiles(work, "skill-stagger-*.json").Count() == 1 &&
               Directory.EnumerateFiles(work, "*.db").Count() == 0, "the table cache wasn't kept, or extracted tables were left behind");
        var again = Arkive.Core.Tweaks.SkillStaggerTable.Options(GameData2Path, work);
        Assert(again["skills"].GetArrayLength() == skills.Length, "the kept table reads differently");
    }

    private static void TestAutoPullUpReports()
    {
        static string? Line(string text) => Arkive.Core.Tweaks.TweakModService.DescribeAutoPullUp(text);
        Assert(Line("pulled\tclosed") == "Auto Pull Up: pulled up (Find Party window minimised or closed)." &&
               Line("stop\tfull\topen") == "Auto Pull Up: stopped, the party is full (Find Party window open)." &&
               Line("on") == "Auto Pull Up: ticked." && Line("stop\tno effect\tclosed")!.Contains("didn't grey") &&
               Line("hidden\tgone\twaiting")!.Contains("not loaded, Pull up greyed out") &&
               Line("pressed\tclosed")!.StartsWith("Auto Pull Up: pressed Pull up (Find Party window minimised") &&
               Line("blind\tno")!.Contains("don't reach the game") && Line("blind\tyes")!.Contains("seem to work"),
            "an Auto Pull Up report reads wrong");
        Assert(Line("pulled") is null && Line("") is null && Line("stop\tfull") is null && Line("blind\tmaybe") is null && Line("hidden\topen") is null,
            "an unreadable Auto Pull Up report was read");
    }

    /// <summary>
    /// A minidump shaped like the game's: an access violation in EFEngine.dll whose stack holds a return address and a
    /// pointer to a heap object that points at a symbol name inside a tweak class's loaded bytecode.
    /// </summary>
    private static void TestGameCrash()
    {
        const ulong engine = 0x1_8000_0000, stack = 0x15_0000, heap = 0x10_0000_0000;
        var symbol = "CharInfo_Equip_AbilityPage_BasicAbilityTitleBG"u8.ToArray();
        var abc = new byte[256];
        symbol.CopyTo(abc, 100);
        var heapBytes = new byte[512];
        BitConverter.GetBytes(heap + 0x100).CopyTo(heapBytes, 16); // object -> string inside the loaded code
        abc.AsSpan(100, 120).CopyTo(heapBytes.AsSpan(0x100));
        var stackBytes = new byte[0x200];
        BitConverter.GetBytes(engine + 0x113eb02).CopyTo(stackBytes, 0x28);
        BitConverter.GetBytes(heap).CopyTo(stackBytes, 0x40);

        var file = new List<byte>();
        var body = new byte[0x1000];
        void Put(int at, params ulong[] values) { foreach (var value in values) { BitConverter.GetBytes(value).CopyTo(body, at); at += 8; } }
        "MDMP"u8.CopyTo(body);
        BitConverter.GetBytes(4u).CopyTo(body, 8);
        BitConverter.GetBytes(0x20u).CopyTo(body, 12);
        BitConverter.GetBytes(1_793_000_000u).CopyTo(body, 20);
        uint[] directory = [3, 48 + 4, 0x100, 4, 108 + 4, 0x200, 6, 168, 0x300, 9, 16 + 32, 0x500];
        for (var index = 0; index < directory.Length; index++) BitConverter.GetBytes(directory[index]).CopyTo(body, 0x20 + index * 4);
        BitConverter.GetBytes(1u).CopyTo(body, 0x100); // one thread, its stack
        Put(0x104 + 24, stack);
        BitConverter.GetBytes((uint)stackBytes.Length).CopyTo(body, 0x104 + 32);
        BitConverter.GetBytes(1u).CopyTo(body, 0x200); // one module named at 0x280
        Put(0x204, engine);
        BitConverter.GetBytes(0x200_0000u).CopyTo(body, 0x204 + 8);
        BitConverter.GetBytes(0x280u).CopyTo(body, 0x204 + 20);
        var name = System.Text.Encoding.Unicode.GetBytes(@"D:\Lost Ark\Binaries\Win64\EFEngine.dll");
        BitConverter.GetBytes((uint)name.Length).CopyTo(body, 0x280);
        name.CopyTo(body, 0x284);
        BitConverter.GetBytes(0xC0000005u).CopyTo(body, 0x308); // exception: read of 0xffffffff7c3e5439
        Put(0x308 + 16, engine + 0x1138318);
        BitConverter.GetBytes(2u).CopyTo(body, 0x308 + 24);
        Put(0x308 + 32, 0, 0xffff_ffff_7c3e_5439);
        BitConverter.GetBytes(0x4D0u).CopyTo(body, 0x300 + 160);
        BitConverter.GetBytes(0x600u).CopyTo(body, 0x300 + 164);
        Put(0x600 + 0x98, stack); // context rsp
        Put(0x500, 2, 0x1000, stack, (ulong)stackBytes.Length, heap, (ulong)heapBytes.Length);
        file.AddRange(body);
        file.AddRange(stackBytes);
        file.AddRange(heapBytes);
        var path = Path.Combine(fixtureDirectory, "game-crash.dmp");
        File.WriteAllBytes(path, file.ToArray());

        var crash = Arkive.Core.Tweaks.GameCrashReader.Read(path, [("arkive/tweaks/Compare", abc)]);
        Assert(crash.Code == 0xC0000005 && crash.Where == "EFEngine.dll+0x1138318" && crash.Access == "read" &&
               crash.BadAddress == 0xffff_ffff_7c3e_5439, $"read the exception as {crash.CodeName} at {crash.Where}");
        Assert(crash.Frames.FirstOrDefault() == "EFEngine.dll+0x113eb02", "missed the return address: " + string.Join(" ", crash.Frames));
        Assert(crash.Tweaks.SequenceEqual(["Compare"]) &&
               crash.Clues.Contains("CharInfo_Equip_AbilityPage_BasicAbilityTitleBG (Compare)"),
            "missed the tweak code on the stack: " + string.Join(", ", crash.Clues));
        Assert(Arkive.Core.Tweaks.GameCrashReader.Describe(crash).Contains("Arkive tweak code on the stack: Compare", StringComparison.Ordinal),
            "the description leaves out the tweak");
    }

    /// <summary>
    /// Market Price sends "name|lowest|avg|last|bundle|source" lines (hundredths of a gold per bundle) on the "prices"
    /// channel; Arkive keeps the newest per item in prices.txt with the time, and every sighting in history.txt.
    /// </summary>
    private static void TestMarketPrices()
    {
        var folder = Path.Combine(fixtureDirectory, "tweak-prices");
        if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        var first = DateTimeOffset.FromUnixTimeMilliseconds(1_790_000_000_000);
        var taken = Arkive.Core.Tweaks.MarketPriceStore.Save(folder,
            "Destiny Destruction Stone|1200|1250|-1|10|market\nLv. 8 Doomfire Gem|95000000|-1|-1|1|auction\nbad line\n|1|1|1|1|market\nX|-1|-1|-1|1|market", first);
        Assert(taken == 2, $"took {taken} lines, expected the two good ones");
        Arkive.Core.Tweaks.MarketPriceStore.Save(folder, "Destiny Destruction Stone|1100|1240|1150|10|market", first.AddMinutes(5));
        var kept = Arkive.Core.Tweaks.MarketPriceStore.Load(Path.Combine(folder, Arkive.Core.Tweaks.MarketPriceStore.FileName));
        Assert(kept.Count == 2 && kept["Destiny Destruction Stone"].Lowest == 1100 && kept["Destiny Destruction Stone"].Last == 1150 &&
               kept["Destiny Destruction Stone"].SeenAt == first.AddMinutes(5).ToUnixTimeMilliseconds() &&
               kept["Lv. 8 Doomfire Gem"].Bundle == 1 && kept["Lv. 8 Doomfire Gem"].Source == "auction",
            "prices.txt does not hold the newest price per item");
        var text = File.ReadAllText(Path.Combine(folder, Arkive.Core.Tweaks.MarketPriceStore.FileName));
        Assert(text.Contains("Destiny Destruction Stone|1100|1240|1150|10|market|", StringComparison.Ordinal) && !text.Contains('\r'),
            "prices.txt is not in the line format the tweak reads: " + text);
        Assert(File.ReadAllLines(Path.Combine(folder, Arkive.Core.Tweaks.MarketPriceStore.HistoryName)).Length == 3, "history.txt missed a sighting");
        Assert(Arkive.Core.Tweaks.TweakBus.TryDecode(Arkive.Core.Tweaks.TweakBus.Encode("prices", "Oreha Fusion Material|-1|880|900|1|market"),
            out var channel, out var message) && channel == Arkive.Core.Tweaks.MarketPriceStore.Channel && message.EndsWith("|market", StringComparison.Ordinal),
            "a prices message did not survive the bus");
    }

    /// <summary>
    /// The astrogem odds with the game's own weights (group 4000) and grades: a last attempt checked against every
    /// ordered draw of four effects, more attempts and rerolls never hurting, and the encoded table reading back.
    /// </summary>
    private static void TestAstrogemOdds()
    {
        List<Arkive.Core.Tweaks.AstrogemEffect> effects = [];
        var id = 3000;
        foreach (var (type, option) in new[] { (2, 0), (3, 0), (4, 0), (4, 1) })
            foreach (var (delta, weight) in new[] { (1, 1165), (2, 440), (3, 175), (4, 45), (-1, 300) })
                effects.Add(new(++id, type, option, delta, weight));
        effects.AddRange([new(3033, 5, 0, 0, 325), new(3034, 5, 1, 0, 325), new(3036, 6, 0, 10000, 175), new(3038, 6, 0, -10000, 175),
            new(3039, 0, 0, 0, 175), new(3041, 7, 0, 1, 250), new(3042, 7, 0, 2, 75)]);
        var rules = new Arkive.Core.Tweaks.AstrogemRules(effects, [new(5, 0, 1, 900), new(7, 1, 1, 900), new(9, 2, 1, 900)], -10000, 10000);
        var target = Arkive.Core.Tweaks.AstrogemOdds.Target("w4p4");
        var table = Arkive.Core.Tweaks.AstrogemOdds.Compute(rules, target);

        // Last attempt at Willpower 3, Points 4: only Willpower +1 or +2 reaches 4+. Cost changes and extra rerolls
        // aren't offered on the last attempt, nor Willpower +3/+4 or option -1 at these levels.
        var offered = effects.Where(effect => effect.Type switch
        {
            2 => effect.ValueB is 1 or 2 or -1,
            3 => effect.ValueB is 1 or -1,
            4 => effect.ValueB > 0,
            6 or 7 => false,
            _ => true,
        }).ToArray();
        var included = new double[offered.Length];
        var worthIt = 0.0;
        void Draw(int depth, double chance, double left, List<int> taken)
        {
            if (depth == 4)
            {
                foreach (var index in taken) included[index] += chance;
                if (taken.Any(index => offered[index].Type == 2 && offered[index].ValueB > 0)) worthIt += chance;
                return;
            }
            for (var i = 0; i < offered.Length; i++)
            {
                if (taken.Contains(i)) continue;
                taken.Add(i);
                Draw(depth + 1, chance * offered[i].Weight / left, left - offered[i].Weight, taken);
                taken.RemoveAt(taken.Count - 1);
            }
        }
        Draw(0, 1, offered.Sum(effect => effect.Weight), []);
        var expected = Enumerable.Range(0, offered.Length)
            .Where(i => offered[i].Type == 2 && offered[i].ValueB > 0).Sum(i => included[i]) / 4;
        var index = table.Index(1, 0, 1, 3, 4, 1, 1);
        Assert(Math.Abs(table.NoReset.Chance[index] - expected) < 1e-9,
            $"last attempt chance {table.NoReset.Chance[index]:0.000000}, every draw gives {expected:0.000000}");
        // Processing is only worth its gold when the offer holds a way to the target; otherwise the best play is to stop.
        Assert(Math.Abs(table.NoReset.Gold[index] - worthIt) < 1e-9, $"last attempt gold {table.NoReset.Gold[index]:0.000000}, expected {worthIt:0.000000}");

        var fresh = table.Grades.Select(grade => grade.FreshChance).ToArray();
        Assert(fresh[0] is > 0.03 and < 0.06 && fresh[0] < fresh[1] && fresh[1] < fresh[2],
            $"fresh chances by grade: {string.Join(", ", fresh.Select(chance => chance.ToString("0.0000")))}");
        var later = table.Index(3, 0, 1, 2, 2, 1, 1);
        var withRerolls = table.Index(3, 2, 1, 2, 2, 1, 1);
        Assert(table.NoReset.Chance[withRerolls] >= table.NoReset.Chance[later] - 1e-12, "rerolls lowered the chance");
        Assert(table.Grades[2].WithReset!.Chance[later] >= table.NoReset.Chance[later] - 1e-12, "a reset in hand lowered the chance");
        Assert(table.NoReset.Chance[table.Index(2, 0, 1, 4, 4, 1, 1)] == 1, "a reached target isn't certain");

        const string digits = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz-_";
        var lines = Arkive.Core.Tweaks.AstrogemOdds.Encode(table).Split('\n');
        Assert(lines[0] == "arkive-astrogem 1" && lines[1] == "target w4p4 4 4 0" && lines[2] == "rules 5 4 3 -1 10000",
            $"table header: {string.Join(" | ", lines.Take(3))}");
        var none = lines.Single(line => line.StartsWith("table none ", StringComparison.Ordinal))["table none ".Length..];
        int Pair(int at) => digits.IndexOf(none[at]) * 64 + digits.IndexOf(none[at + 1]);
        Assert(Math.Abs(Pair(index * 4) / 4095.0 - table.NoReset.Chance[index]) <= 0.5 / 4095 &&
               Math.Abs(Pair(index * 4 + 2) / 200.0 - table.NoReset.Gold[index]) <= 0.5 / 200, "the encoded table reads back wrong");
    }

    /// <summary>
    /// The escape menu panel spells "settings" messages on the Data Bus; Arkive saves them to the tweak state (a tweak
    /// switched off keeps its options) and to live.json, which the game follows. Bad messages change nothing.
    /// </summary>
    private static void TestInGameSettings()
    {
        var spelled = Arkive.Core.Tweaks.TweakBus.Encode("settings", "0a1f\tlobbycp\t\t0 é Ω");
        Assert(Arkive.Core.Tweaks.TweakBus.TryDecode(spelled, out var channel, out var text) && channel == "settings" &&
               text == "0a1f\tlobbycp\t\t0 é Ω", $"the bus message did not decode: {spelled}");
        Assert(!Arkive.Core.Tweaks.TweakBus.TryDecode(spelled.Remove(6, 2), out _, out _), "a bus message with a missed read was accepted");
        var bus = new Arkive.Core.Tweaks.TweakBus(Path.GetTempPath());
        var heard = "";
        bus.Received += (_, message) => heard = message;
        foreach (var symbol in (string[])["go", .. Arkive.Core.Tweaks.TweakBus.Encode("x", "hi").Select(digit => digit.ToString()), "end"])
            bus.Receive(symbol);
        Assert(heard == "hi", "the bus reads between go and end were not put together");

        // With In-game Tweak Settings on, every interface tweak is built (the unticked ones start off); without it, only the ticked ones.
        var choices = new Arkive.Core.Tweaks.TweakSettings();
        choices.Enabled["lobbycp"] = [];
        Assert(Arkive.Core.Tweaks.TweakModService.BuiltTweaks(choices).Select(tweak => tweak.Id).SequenceEqual(["lobbycp"]),
            "a build without In-game Tweak Settings should hook only the ticked tweaks");
        choices.Enabled[Arkive.Core.Tweaks.TweakModService.SettingsTweak] = [];
        var everything = Arkive.Core.Tweaks.TweakModService.BuiltTweaks(choices);
        Assert(everything.Count == Arkive.Core.Tweaks.TweakCatalog.All.Count(tweak => tweak.Available && !tweak.RestartOnly) &&
               everything.All(tweak => tweak.Id != "fastlaunch"),
            "In-game Tweak Settings should build every interface tweak and no game-file one");

        var root = Path.Combine(fixtureDirectory, "tweak-settings");
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        var library = new ArkiveModLibrary(Path.Combine(root, "mods"), Path.Combine(root, "staging"));
        var service = new Arkive.Core.Tweaks.TweakModService(library, Path.Combine(root, "tweaks"), NoChunkProtectionProvider.Instance);
        var state = new Arkive.Core.Tweaks.TweakState();
        state.Settings.Enabled["extracurrency"] = new() { ["showLeapstones"] = System.Text.Json.JsonSerializer.SerializeToElement(false) };
        service.SaveState(state);
        Assert(service.ApplyInGameChange("0001\textracurrency\t\t0") is not null, "switching a tweak off was refused");
        state = service.LoadState();
        Assert(!state.Settings.Enabled.ContainsKey("extracurrency") && state.Kept["extracurrency"]["showLeapstones"].GetBoolean() == false,
            "a tweak switched off in game did not keep its options");
        Assert(service.ApplyInGameChange("0002\tboxtweaks\tconfirm\ttick") is not null &&
               service.ApplyInGameChange("0003\textracurrency\t\t1") is not null, "a choice or switching back on was refused");
        state = service.LoadState();
        Assert(state.Settings.Enabled["extracurrency"]["showLeapstones"].GetBoolean() == false && state.Kept.Count == 1 &&
               state.Kept["boxtweaks"]["confirm"].GetString() == "tick", "switching back on lost the options, or a choice was not kept");
        Assert(service.ApplyInGameChange("0004\tboxtweaks\tconfirm\tnonsense") is null &&
               service.ApplyInGameChange("0005\tfastlaunch\t\t1") is null && service.ApplyInGameChange("0006\tnope\t\t1") is null,
            "a bad choice, a game-file tweak or an unknown tweak was accepted");
        var live = File.ReadAllText(service.LivePath);
        using var parsed = System.Text.Json.JsonDocument.Parse(live);
        Assert(parsed.RootElement.GetProperty("ack").GetString() == "0003" &&
               parsed.RootElement.GetProperty("on").TryGetProperty("extracurrency", out _) &&
               !parsed.RootElement.GetProperty("on").TryGetProperty("boxtweaks", out _) &&
               parsed.RootElement.GetProperty("tweaks").GetProperty("boxtweaks").GetProperty("confirm").GetString() == "tick" &&
               !live.Contains("\\u", StringComparison.Ordinal),
            "live.json does not hold the switches, options and answered request, or has \\u escapes: " + live);

        // A pick-list message ("+" or "-" a choice) is refused for an option that is not a pick-list.
        Assert(service.ApplyInGameChange("0007\tboxtweaks\tconfirm\t-tick") is null, "a pick-list change to a single choice was accepted");

        // Choices saved for a tweak Arkive no longer has are dropped when the state is read, and left out of live.json.
        state = service.LoadState();
        state.Settings.Enabled["retired"] = new() { ["a"] = System.Text.Json.JsonSerializer.SerializeToElement(true) };
        state.Kept["retired2"] = [];
        service.SaveState(state);
        state = service.LoadState();
        Assert(!state.Settings.Enabled.ContainsKey("retired") && !state.Kept.ContainsKey("retired2") && state.Settings.Enabled.ContainsKey("extracurrency"),
            "a removed tweak's saved choices were kept, or a real one was dropped");
        service.SaveState(state);
        Assert(!File.ReadAllText(service.LivePath).Contains("retired", StringComparison.Ordinal), "live.json lists a removed tweak");

        // Install All Tweaks builds every tweak but switches on only the ones the player has on, with their options; a first
        // install has them all off. Remove All Tweaks keeps the options and which were on, for the next install.
        var all = service.EveryTweak();
        Assert(all.Enabled.Keys.Order().SequenceEqual(["extracurrency", Arkive.Core.Tweaks.TweakModService.SettingsTweak]) &&
               all.Enabled[Arkive.Core.Tweaks.TweakModService.SettingsTweak]["everything"].GetBoolean() &&
               all.Enabled["extracurrency"]["showLeapstones"].GetBoolean() == false,
            "Install All Tweaks should keep the player's switches and options: " + string.Join(", ", all.Enabled.Keys));
        var fresh = new Arkive.Core.Tweaks.TweakModService(library, Path.Combine(root, "fresh"), NoChunkProtectionProvider.Instance);
        Assert(fresh.EveryTweak().Enabled.Keys.SequenceEqual([Arkive.Core.Tweaks.TweakModService.SettingsTweak]),
            "a first Install All Tweaks should start with every tweak off");
        service.BuildAsync(new Arkive.Core.Tweaks.TweakSettings(), root, []).GetAwaiter().GetResult();
        service.BuildAsync(new Arkive.Core.Tweaks.TweakSettings(), root, []).GetAwaiter().GetResult();
        state = service.LoadState();
        Assert(state.Settings.Enabled.Count == 0 && state.Kept["extracurrency"]["showLeapstones"].GetBoolean() == false &&
               service.EveryTweak().Enabled.ContainsKey("extracurrency"),
            "Remove All Tweaks lost the options of the tweaks it took out, or which of them were on");

        // Faster Launch is installed on its own: one saved by an older build is dropped, and Install All never includes it.
        state = service.LoadState();
        state.Settings.Enabled["fastlaunch"] = [];
        state.OnBeforeRemove.Add("fastlaunch");
        service.SaveState(state);
        Assert(!service.LoadState().Settings.Enabled.ContainsKey("fastlaunch") && !service.EveryTweak().Enabled.ContainsKey("fastlaunch"),
            "Faster Launch was kept in the saved choices or put into Install All Tweaks");

        // The Logs Tab tweak is gone: a saved one is dropped, and its old folder of fetched logs is deleted.
        state = service.LoadState();
        state.Settings.Enabled["logs"] = [];
        service.SaveState(state);
        var oldLogs = Path.Combine(root, "tweaks", "player-logs", "signal");
        Directory.CreateDirectory(oldLogs);
        File.WriteAllText(Path.Combine(oldLogs, "ago"), "");
        service.DeleteOldPlayerLogs();
        Assert(Arkive.Core.Tweaks.TweakCatalog.Find("logs") is null && !service.LoadState().Settings.Enabled.ContainsKey("logs") &&
               !Directory.Exists(Path.Combine(root, "tweaks", "player-logs")),
            "the removed Logs Tab tweak was kept in the catalog or the saved choices, or its old folder was left");
    }

    /// <summary>
    /// Installing a tweak mod sets its movies up as working edits; older builds removed the mod but left those edits
    /// ticked, and the next build's mod then clashed with them ("The checked draft 'Tweaks: …' and mod 'Arkive Tweaks'
    /// both replace …"). Releasing deletes every tweak edit no other mod is bound to and leaves a player's own edits.
    /// </summary>
    private static void TestStaleTweakDrafts()
    {
        var root = Path.Combine(fixtureDirectory, "tweak-drafts");
        var packagePath = Path.Combine(root, "client", "EFGame", "ReleasePC", "Packages", "efui_test.upk");
        Directory.CreateDirectory(Path.GetDirectoryName(packagePath)!);
        InterfaceSmokeTests.WriteInterfaceMoviePackage(packagePath, InterfaceSmokeTests.BuildExport(InterfaceSmokeTests.BuildMovie("QuickSlot", compressed: false)));
        var environment = ArkiveModTestFixture.CreateEnvironment(Path.Combine(root, "data"));
        var store = environment.Edits.InterfaceMovies!;
        var export = new AssetCatalogReader(null, NoChunkProtectionProvider.Instance).Read(packagePath).Assets
            .Single(asset => asset.ClassName.Equals("EFSwfMovie", StringComparison.OrdinalIgnoreCase));
        var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(packagePath)));
        var stale = store.CreateAsync(packagePath, "efui_test", hash, export, Arkive.Core.Tweaks.TweakModService.DraftPrefix + "efui_test TestMovie")
            .GetAwaiter().GetResult();
        var own = store.CreateAsync(packagePath, "efui_test", hash, export, "My own HP bar edit").GetAwaiter().GetResult();
        var service = new Arkive.Core.Tweaks.TweakModService(environment.Library, Path.Combine(root, "tweaks"), NoChunkProtectionProvider.Instance)
        {
            Edits = environment.Edits,
        };
        var before = Arkive.Core.Diagnostics.StoreWalks.Current();
        var released = service.ReleaseDraftsAsync([]).GetAwaiter().GetResult();
        var walks = Arkive.Core.Diagnostics.StoreWalks.Since(before);
        Assert(walks?.Count == 1 && walks.GetValueOrDefault(Arkive.Core.Diagnostics.StoreWalks.InterfaceMovieEdits) == 1,
            "releasing tweak drafts should read only interface movie records, once");
        var packages = Path.GetDirectoryName(packagePath)!;
        var encoded = Path.Combine(packages, LostArkPackageName.EncodedStem("efui_test") + ".upk");
        File.Copy(packagePath, encoded);
        var found = TweakModService.FindTargets(packages, ["efui_test", "EFUI_TEST", "efui_missing"]);
        Assert(found.Count == 1 && found["EFUI_TEST"] == TweakModService.FindPackages(packages)["efui_test"],
            "direct tweak package lookup differed from the full scan");
        var left = ArkiveModEditSnapshot.LoadAsync(environment.Edits).GetAwaiter().GetResult();
        Assert(released == 1 && left.Find(stale.Manifest.EditId) is null && left.Find(own.Manifest.EditId) is { Included: true },
            $"stale tweak edits were not deleted, or the player's own edit was touched (released {released})");
    }

    /// <summary>
    /// The game's player froze on Haxe's typed nulls (pushnull then coerce/astype); the game's own code never has
    /// them. Every block Arkive adds must be free of astype and of pushnull followed by coerce.
    /// </summary>
    private static void TestShippedTweakCode()
    {
        var settings = new Arkive.Core.Tweaks.TweakSettings();
        settings.Enabled["lobbycp"] = [];
        settings.Enabled[BuffPriorities.Tweak] = [];
        // Text like a bracelet effect's: the default JSON writer would turn "+", "'" and "<" into \u escapes.
        settings.Enabled["cpgems"] = new() { ["bracelet"] = System.Text.Json.JsonSerializer.SerializeToElement(new[] { "crit+5%.can't<x>|450|0" }) };
        Assert(!settings.ToGameJson().Contains("\\u", StringComparison.Ordinal),
            $"the tweak settings have \\u escapes, which the game's JSON reading can't handle: {settings.ToGameJson()}");
        var blocks = Arkive.Core.Tweaks.TweakCode.ForSettings(Arkive.Core.Tweaks.TweakCode.LoadSwf(), settings);
        Assert(blocks.Count > 0 && blocks.All(block => block.AbcName.StartsWith(Arkive.Core.Tweaks.TweakCode.AbcName + "/")),
            "the tweak code blocks are missing or unnamed");
        var withSettings = 0;
        foreach (var block in blocks)
        {
            var abc = AbcFile.Read(block.AbcData);
            if (abc.Pool.Strings.Contains(settings.ToGameJson())) withSettings++;
            // Haxe's Boot adds String.charCodeAtHX (StringTools.trim and isSpace call it); Arkive's empty Boot doesn't.
            Assert(!abc.Pool.Strings.Contains("charCodeAtHX"),
                $"{block.AbcName} calls String.charCodeAtHX, which the game's player doesn't have (use Text.trim)");
            foreach (var body in abc.Bodies)
            {
                // Std.parseInt itself uses Math.isNaN, but no tweak may call it (checked in every other block).
                var bootCall = block.AbcName.EndsWith("/Std", StringComparison.Ordinal) ? null : BootOnlyCall(abc, body);
                Assert(bootCall is null, $"{block.AbcName} calls {bootCall}, which only Haxe's Boot sets up; Arkive's empty Boot " +
                    "leaves it undefined and the game's player throws Error #1006 (use __global__[\"isNaN\"] and the like)");
                var previous = -1;
                foreach (var start in AbcInstructions.Starts(body.Code))
                {
                    Assert(body.Code[start] != 0x86, $"{block.AbcName} still has an astype instruction");
                    Assert(!(previous >= 0 && body.Code[previous] == 0x20 && body.Code[start] == 0x80),
                        $"{block.AbcName} still has a typed null");
                    previous = start;
                }
            }
        }
        Assert(withSettings == 1, "the settings were not written into exactly one block");
        Assert(blocks.Any(b => b.AbcName.EndsWith("/PowerModel", StringComparison.Ordinal)) &&
               blocks.All(b => !AbcFile.Read(b.AbcData).Pool.Strings.Any(s => s.Contains("priced for support yet") || s == "Support: no CP yet")),
            "Rebuild support CP tweaks before shipping.");
        var support = "buffstack\u0002supportIds\u0002n\u0002" + string.Join(',', BuffPriorities.SupportIds);
        Assert(blocks.Any(block => AbcFile.Read(block.AbcData).Pool.Strings.Contains(support)),
            "A default buff stacking build lost its built-in support IDs.");
        var buffCode = AbcFile.Read(blocks.Single(b => b.AbcName.EndsWith("/BuffStack", StringComparison.Ordinal)).AbcData);
        Assert(new[] { "priorityIds", "keepSupport", "supportIds", "buffList" }.All(buffCode.Pool.Strings.Contains),
            "Rebuild the shipped tweak code after changing BuffStack.hx.");
        Assert(blocks.All(block => !AbcFile.Read(block.AbcData).Pool.Strings.Contains(Arkive.Core.Tweaks.TweakCode.TablesPlaceholder)),
            "the game tables' placeholder was left in the tweak code");

        // Big tables stay out of the settings every movie parses; the code splits them when a tweak asks (Options.table).
        var tables = Arkive.Core.Tweaks.TweakCode.Tables(new Dictionary<string, Dictionary<string, System.Text.Json.JsonElement>>
        {
            ["stagger"] = new()
            {
                ["skills"] = System.Text.Json.JsonSerializer.SerializeToElement(new[] { "45300|4|Fatal Sword|1:288", "45210|2|Flying Strike|" }),
                ["runes"] = System.Text.Json.JsonSerializer.SerializeToElement(Array.Empty<string>()),
            },
            ["cpgems"] = new()
            {
                ["rows"] = System.Text.Json.JsonSerializer.SerializeToElement(new[] { 2, 2, 12, 1000 }),
                ["mixed"] = System.Text.Json.JsonSerializer.SerializeToElement(new object[] { "a", 1 }),
            },
        });
        Assert(tables == "stagger\u0002skills\u0002s\u000245300|4|Fatal Sword|1:288\u000345210|2|Flying Strike|\u0001" +
            "stagger\u0002runes\u0002e\u0002\u0001cpgems\u0002rows\u0002n\u00022,2,12,1000\u0001cpgems\u0002mixed\u0002j\u0002[\"a\",1]",
            $"the game tables are written wrong: {tables.Replace('\u0001', '#').Replace('\u0002', '^').Replace('\u0003', '~')}");
    }

    /// <summary>
    /// Haxe's Boot puts isNaN, isFinite, NaN and the infinities on Math (and Std.parseInt uses them); the Spotify Player
    /// called Math.isNaN and threw Error #1006 in game. Finds a getlex of Math or Std followed, within the call that uses
    /// it, by one of those names, and returns it as "Math.isNaN" and the like; null when there is none.
    /// </summary>
    private static string? BootOnlyCall(AbcFile abc, AbcMethodBody body)
    {
        var banned = new Dictionary<string, string[]>
        {
            ["Math"] = ["isNaN", "isFinite", "NaN", "POSITIVE_INFINITY", "NEGATIVE_INFINITY"],
            ["Std"] = ["parseInt"],
        };
        string? owner = null;
        var since = 0;
        byte previous = 0;
        foreach (var start in AbcInstructions.Starts(body.Code))
        {
            var opcode = body.Code[start];
            // findpropstrict, findproperty, getglobalscope: the global NaN or isNaN, not Math's (Haxe reads a
            // Number local's starting NaN this way).
            var global = previous is 0x5D or 0x5E or 0x64;
            previous = opcode;
            if (global) continue;
            // getlex, getproperty, callproperty, callpropvoid, callproplex: all take a multiname first.
            if (opcode is 0x60 or 0x66 or 0x46 or 0x4F or 0x4C)
            {
                var position = start + 1;
                var name = NameOf(abc, ReadU30(body.Code, ref position));
                if (opcode == 0x60 && banned.ContainsKey(name))
                {
                    owner = name;
                    since = 0;
                }
                // Another class (Number.NaN, which Haxe's own setup of Math reads) is what the next names belong to.
                else if (opcode == 0x60 && char.IsUpper(name.FirstOrDefault())) owner = null;
                else if (owner is not null && opcode != 0x60)
                {
                    if (banned[owner].Contains(name)) return owner + "." + name;
                    // A call of the class's own (Math.round and the like) used it up.
                    if (opcode != 0x66 && char.IsLower(name.FirstOrDefault())) owner = null;
                }
            }
            if (owner is not null && ++since > 64) owner = null;
        }
        return null;
    }

    private static string NameOf(AbcFile abc, int multiname)
    {
        var entry = abc.Pool.Multinames[multiname];
        return entry.Name > 0 && entry.Name < abc.Pool.Strings.Count ? abc.Pool.Strings[entry.Name] : "";
    }

    private static int ReadU30(byte[] code, ref int position)
    {
        var result = 0;
        for (var shift = 0; shift < 35; shift += 7)
        {
            var b = code[position++];
            result |= (b & 0x7F) << shift;
            if ((b & 0x80) == 0) break;
        }
        return result;
    }

    private static void TestAudioLimits()
    {
        const string old = "810F0CC887B12E4305D630DDBFD40BD445483EFFA6681A4BC7DDE2DECDB49293";
        const string patched = "DD5F316EE088755312B1ECCA376C396B755394EDAB3212566B97DFFC654AD638";
        Assert(TweakAudioLimits.ExtendedFor(old) == "F0A8C552593FD1642937723F78756334FA1F4442A85C1D433102825C6164A84E" &&
               TweakAudioLimits.ExtendedFor(patched) == "B5E9D5D3B0FFD68ADCA5204C94EABB227B39C3A3381943A2A73BFFEBA1563548" &&
               TweakAudioLimits.ExtendedFor(new string('0', 64)) is null,
            "Audio Limits should verify each supported settings archive against its own output.");
        var root = Path.Combine(fixtureDirectory, "audio-limits");
        var game = Path.Combine(root, "EFGame");
        var packages = Directory.CreateDirectory(Path.Combine(game, "ReleasePC", "Packages")).FullName;
        var audio = Directory.CreateDirectory(Path.Combine(game, "ReleasePC", "WwiseAudioPackage")).FullName;
        var mixer = Path.Combine(audio, "EMSFH0FGFGLDYV9YV2V21H.pck");
        var table = Path.Combine(game, "data2.lpk");
        File.WriteAllBytes(mixer, [1, 2, 3]);
        File.WriteAllBytes(table, [4]);
        var library = new ArkiveModLibrary(Path.Combine(root, "mods"), Path.Combine(root, "library"));
        library.SetGamePackagesDirectoryAsync(packages).GetAwaiter().GetResult();
        foreach (var running in new[] { true, false })
        {
            var service = new TweakAudioLimits(library, root, new SyntheticModDeploymentProcessGuard(running ? ["LOSTARK"] : []));
            Assert(!service.Inspect(library.LoadAsync().GetAwaiter().GetResult()).Supported, "invalid bank recognised");
            foreach (var install in new[] { true, false })
            {
                try
                {
                    service.ApplyAsync(install).GetAwaiter().GetResult();
                }
                catch (InvalidOperationException) when (running) { continue; }
                catch (InvalidDataException) when (!running) { continue; }
                throw new Exception("Audio Limits failed to refuse an unsafe operation.");
            }
        }
        Assert(library.LoadAsync().GetAwaiter().GetResult().Mods.Count == 0, "a mod was registered");
        Assert(File.ReadAllBytes(mixer).SequenceEqual(new byte[] { 1, 2, 3 }) &&
               File.ReadAllBytes(table).SequenceEqual(new byte[] { 4 }), "changed unsupported game files");
    }

    private static void TestIntroMovies()
    {
        var root = Path.Combine(fixtureDirectory, "tweak-intro");
        var packages = Path.Combine(root, "client", "EFGame", "ReleasePC", "Packages");
        var movies = Path.Combine(root, "client", "EFGame", "Movies");
        Directory.CreateDirectory(packages);
        Directory.CreateDirectory(movies);
        var english = Path.Combine(movies, Arkive.Core.Tweaks.TweakIntroMovies.IntroMovie + ".English.ipk");
        var login = Path.Combine(movies, "LOGIN.English.ipk");
        File.WriteAllBytes(english, [1, 2, 3]);
        File.WriteAllBytes(login, [4]);
        var intro = new Arkive.Core.Tweaks.TweakIntroMovies(Path.Combine(root, "backups"));
        Assert(intro.Apply(packages, skip: true) == 1 && !File.Exists(english) && File.Exists(login) && intro.Skipping,
            "skipping the intro did not move only the intro movie aside");
        Assert(intro.Apply(packages, skip: true) == 0, "skipping twice moved files again");
        Assert(intro.Apply(packages, skip: false) == 1 && File.ReadAllBytes(english).SequenceEqual(new byte[] { 1, 2, 3 }) && !intro.Skipping,
            "bringing the intro back did not restore the exact file");
    }

    private static void TestAbcRoundTrip()
    {
        var abc = BuildGreeter().Write();
        Assert(AbcFile.Read(abc).Write().AsSpan().SequenceEqual(abc), "the code did not write back unchanged");
        var movie = BuildMovie(abc);
        var tags = GfxMovieTags.Read(movie);
        Assert(tags.Write().AsSpan().SequenceEqual(movie), "the movie's tags did not write back unchanged");
        Assert(tags.MainAbc.AbcData.SequenceEqual(abc), "the movie's code block was not found");
        tags.AppendAbc(GfxTag.NewDoAbc("arkive/tweaks", abc));
        var grown = GfxMovieTags.Read(tags.Write());
        Assert(grown.Tags.Count(tag => tag.Code == GfxTag.DoAbc) == 2 && grown.Tags[^1].Code == GfxTag.End &&
               grown.Tags.Last(tag => tag.Code == GfxTag.DoAbc).AbcName == "arkive/tweaks",
            "an added code block was not placed after the movie's own code");
    }

    private static void TestHookInjection()
    {
        var abc = BuildGreeter();
        var originalMethod = abc.Instances[0].Traits.Single().Index;
        var missing = AbcHookInjector.Inject(abc, [new AbcHook("demo.Greeter", "greet", "demo.Tweak.onGreet"), new AbcHook("demo.Greeter", "wave", "demo.Tweak.onWave")]);
        Assert(missing.SequenceEqual(["demo.Greeter.wave"]), "a method the class doesn't have was not reported: " + string.Join(", ", missing));

        var reread = AbcFile.Read(abc.Write());
        var traits = reread.Instances[0].Traits;
        var kept = traits.Single(trait => reread.Pool.NameOf(trait.Name) == "greet" + AbcHookInjector.RenamedSuffix);
        var wrapper = traits.Single(trait => reread.Pool.NameOf(trait.Name) == "greet");
        Assert(kept.Index == originalMethod, "the original body was not kept under its new name");
        Assert(reread.Pool.NamespaceNameOf(kept.Name) == "", "the kept method did not stay in the original's namespace");
        var method = reread.Methods[wrapper.Index];
        Assert(method.ParameterTypes.Count == 1 && reread.Pool.NameOf(method.ReturnType) == "String",
            "the wrapper does not have the original's signature");
        var body = reread.BodyOf(wrapper.Index) ?? throw new InvalidOperationException("wrapper has no body");
        Assert(body.Code[^1] == 0x48 && body.Exceptions.Count == 1, "the wrapper does not return the game's result");
        Assert(reread.Pool.Strings.Contains("onGreet") && reread.Pool.Strings.Contains("Tweak"),
            "the wrapper does not call the tweak's handler");
        var again = AbcHookInjector.Inject(reread, [new AbcHook("demo.Greeter", "greet", "demo.Tweak.onGreet")]);
        Assert(again.Count == 0 && reread.Instances[0].Traits.Count == 2, "hooking twice added a second wrapper");
    }

    private static void TestTwoHooksOneMethod()
    {
        var abc = BuildGreeter();
        var originalMethod = abc.Instances[0].Traits.Single().Index;
        AbcHook[] hooks = [new("demo.Greeter", "greet", "demo.One.onGreet"), new("demo.Greeter", "greet", "demo.Two.onGreet")];
        Assert(AbcHookInjector.Inject(abc, hooks).Count == 0, "a hook was reported missing");

        var reread = AbcFile.Read(abc.Write());
        var p = reread.Pool;
        var traits = reread.Instances[0].Traits;
        AbcTrait Named(string name) => traits.Single(trait => p.NameOf(trait.Name) == name);
        string Calls(AbcTrait trait) => string.Join(",", AbcInstructions.Starts(reread.BodyOf(trait.Index)!.Code)
            .Select(start => (Code: reread.BodyOf(trait.Index)!.Code, Start: start))
            .Where(item => item.Code[item.Start] is 0x46 or 0x4F or 0x60)
            .Select(item => { var at = item.Start + 1; var value = 0; var shift = 0; byte b; do { b = item.Code[at++]; value |= (b & 0x7F) << shift; shift += 7; } while ((b & 0x80) != 0); return p.QualifiedName(value); }));
        Assert(traits.Count == 3 && Named("greet" + AbcHookInjector.RenamedSuffix).Index == originalMethod,
            "the original is not kept under the first name");
        Assert(Calls(Named("greet")) == "greet" + AbcHookInjector.RenamedSuffix + "2,demo.Two,onGreet",
            "the outer wrapper does not call the inner one, then the second handler: " + Calls(Named("greet")));
        Assert(Calls(Named("greet" + AbcHookInjector.RenamedSuffix + "2")) == "greet" + AbcHookInjector.RenamedSuffix + ",demo.One,onGreet",
            "the inner wrapper does not call the original, then the first handler");
        AbcHookInjector.Inject(reread, hooks);
        Assert(reread.Instances[0].Traits.Count == 3, "hooking both again added wrappers");
    }

    /// <summary>The three wrapper shapes, read back instruction by instruction (Mari's shapes A/B and C/D).</summary>
    private static void TestExpose()
    {
        var abc = BuildGreeter();
        var pool = abc.Pool;
        var secret = pool.AddQName(pool.AddNamespace(AbcNamespace.PrivateNs, "demo:Greeter"), "secret");
        abc.Instances[0].Traits.Add(new AbcTrait { Name = secret, KindByte = AbcTrait.Method, Index = 2 });
        var hook = new AbcHook("demo.Greeter", "greet", "demo.Tweak.onGreet") { Expose = ["secret", "nothing"] };
        var missing = AbcHookInjector.Inject(abc, [hook]);
        Assert(missing.SequenceEqual(["demo.Greeter.nothing"]), "a method to expose that the class doesn't have was not reported: " + string.Join(", ", missing));

        var reread = AbcFile.Read(abc.Write());
        var named = reread.Instances[0].Traits.Where(trait => reread.Pool.NameOf(trait.Name) == "secret").ToArray();
        Assert(named.Length == 2 && named.All(trait => trait.Index == 2 && trait.Kind == AbcTrait.Method),
            "the exposed trait is missing or bound to another method");
        Assert(named.Count(trait => reread.Pool.NamespaceNameOf(trait.Name) == "" &&
                                    reread.Pool.Namespaces[reread.Pool.Multinames[trait.Name].Namespace].Kind == AbcNamespace.PackageNamespace) == 1,
            "the exposed trait is not public");
        var count = reread.Instances[0].Traits.Count;
        AbcHookInjector.Inject(reread, [hook]);
        Assert(reread.Instances[0].Traits.Count == count, "exposing twice added another trait");
    }

    private static void TestExposeField()
    {
        var abc = BuildGreeter();
        var pool = abc.Pool;
        var secret = pool.AddQName(pool.AddNamespace(AbcNamespace.PrivateNs, "demo:Greeter"), "count");
        var intType = pool.AddQName(pool.AddNamespace(AbcNamespace.PackageNamespace, ""), "int");
        abc.Instances[0].Traits.Add(new AbcTrait { Name = secret, KindByte = AbcTrait.Slot, Index = intType });
        var hook = new AbcHook("demo.Greeter", "greet", "demo.Tweak.onGreet") { Expose = ["count"] };
        Assert(AbcHookInjector.Inject(abc, [hook]).Count == 0, "the field to expose was not found");

        var reread = AbcFile.Read(abc.Write());
        var p = reread.Pool;
        var traits = reread.Instances[0].Traits;
        var field = traits.Single(trait => trait.Kind == AbcTrait.Slot);
        var accessors = traits.Where(trait => p.NameOf(trait.Name) == "count" && trait.Kind is AbcTrait.Getter or AbcTrait.Setter).ToArray();
        Assert(accessors.Length == 2 && accessors.All(trait => p.Namespaces[p.Multinames[trait.Name].Namespace].Kind == AbcNamespace.PackageNamespace),
            "the field did not get a public getter and setter");
        var getter = accessors.Single(trait => trait.Kind == AbcTrait.Getter);
        var setter = accessors.Single(trait => trait.Kind == AbcTrait.Setter);
        byte[] U30(int value) => new AbcCode().U30(value).ToArray();
        Assert(reread.BodyOf(getter.Index)!.Code.SequenceEqual(new byte[] { 0xD0, 0x30, 0xD0, 0x66 }.Concat(U30(field.Name)).Append((byte)0x48)) &&
               reread.Methods[getter.Index].ReturnType == field.Index,
            "the getter does not return the private field");
        Assert(reread.BodyOf(setter.Index)!.Code.SequenceEqual(new byte[] { 0xD0, 0x30, 0xD0, 0xD1, 0x61 }.Concat(U30(field.Name)).Append((byte)0x47)) &&
               reread.Methods[setter.Index].ParameterTypes.SequenceEqual([field.Index]),
            "the setter does not write the private field");
        Assert(reread.BodyOf(getter.Index)!.InitScopeDepth == reread.BodyOf(2)!.InitScopeDepth, "the accessors do not start at the class's scope depth");
        var count = traits.Count;
        AbcHookInjector.Inject(reread, [hook]);
        Assert(reread.Instances[0].Traits.Count == count, "exposing the field twice added more traits");
    }

    private static void TestHookKinds()
    {
        string Shape(AbcHookKind kind, string? gate = null, bool setup = false)
        {
            var abc = BuildGreeter();
            AbcHookInjector.Inject(abc, [new AbcHook("demo.Greeter", "greet", "demo.Tweak.onGreet", Kind: kind) { Gate = gate, Setup = setup }]);
            var reread = AbcFile.Read(abc.Write());
            var wrapper = reread.Instances[0].Traits.Single(trait => reread.Pool.NameOf(trait.Name) == "greet");
            var body = reread.BodyOf(wrapper.Index) ?? throw new InvalidOperationException("wrapper has no body");
            Assert(body.Exceptions.Count == 1 && body.LocalCount == 6, $"{kind}: the wrapper's guard or locals are wrong");
            foreach (var exception in body.Exceptions)
                Assert(exception.Target < body.Code.Length && AbcInstructions.Starts(body.Code).Contains(exception.Target),
                    $"{kind}: the guard does not land on an instruction");
            // Each call or property read as "op:name/count"; branches checked to land on instructions.
            var steps = new List<string>();
            var starts = AbcInstructions.Starts(body.Code).ToHashSet();
            foreach (var start in AbcInstructions.Starts(body.Code))
            {
                var op = body.Code[start];
                var at = start + 1;
                int U30()
                {
                    var value = 0;
                    for (var shift = 0; ; shift += 7)
                    {
                        var b = body.Code[at++];
                        value |= (b & 0x7F) << shift;
                        if ((b & 0x80) == 0) return value;
                    }
                }
                switch (op)
                {
                    case 0x46 or 0x4F:
                        var name = reread.Pool.NameOf(U30());
                        steps.Add((op == 0x46 ? "call:" : "callvoid:") + name + "/" + U30());
                        break;
                    case 0x66:
                        var multiname = U30();
                        steps.Add("get:" + (reread.Pool.Multinames[multiname].Kind == AbcMultiname.MultinameL ? "[i]" : reread.Pool.NameOf(multiname)));
                        break;
                    case 0x12:
                        var offset = body.Code[at] | (body.Code[at + 1] << 8) | ((sbyte)body.Code[at + 2] << 16);
                        Assert(starts.Contains(start + 4 + offset), $"{kind}: a branch does not land on an instruction");
                        steps.Add("iffalse");
                        break;
                    case 0x47 or 0x48:
                        steps.Add("return");
                        break;
                }
            }
            return string.Join(" ", steps);
        }

        var after = Shape(AbcHookKind.After);
        Assert(after == "call:greet$arkive/1 callvoid:onGreet/3 return", "after hook: " + after);
        var afterValue = Shape(AbcHookKind.AfterValue);
        Assert(afterValue == "call:greet$arkive/1 call:onGreet/3 iffalse get:value return", "after hook with value: " + afterValue);
        var before = Shape(AbcHookKind.Before);
        Assert(before == "call:onGreet/2 iffalse get:return iffalse get:value return get:[i] call:greet$arkive/1 return",
            "before hook: " + before);
        // A tweak switched off in game: Options.on(id) is asked first, and the handler is skipped when it says no.
        var gated = Shape(AbcHookKind.Before, "lobbycp");
        Assert(gated == "call:on/1 iffalse call:onGreet/2 iffalse get:return iffalse get:value return get:[i] call:greet$arkive/1 return",
            "gated before hook: " + gated);
        var gatedAfter = Shape(AbcHookKind.AfterValue, "lobbycp");
        Assert(gatedAfter == "call:greet$arkive/1 call:on/1 iffalse call:onGreet/3 iffalse get:value return", "gated after hook: " + gatedAfter);
        // A setup hook (configUI) of a tweak that is off hands its call to Options.defer, to replay when switched on.
        var setup = Shape(AbcHookKind.After, "lobbycp", setup: true);
        Assert(setup == "call:greet$arkive/1 call:on/1 iffalse callvoid:onGreet/3 get:onGreet callvoid:defer/5 return", "setup hook: " + setup);
    }

    /// <summary>package demo { public class Greeter { public function greet(name:String):String { return name; } } }</summary>
    internal static AbcFile BuildGreeter()
    {
        var abc = new AbcFile { MinorVersion = 16, MajorVersion = 46 };
        var pool = abc.Pool;
        var publicNs = pool.AddNamespace(AbcNamespace.PackageNamespace, "");
        var demo = pool.AddNamespace(AbcNamespace.PackageNamespace, "demo");
        var objectName = pool.AddQName(publicNs, "Object");
        var stringName = pool.AddQName(publicNs, "String");
        var greeter = pool.AddQName(demo, "Greeter");
        var greet = pool.AddQName(publicNs, "greet");
        for (var index = 0; index < 4; index++) abc.Methods.Add(new AbcMethod());
        abc.Methods[2].ParameterTypes.Add(stringName);
        abc.Methods[2].ReturnType = stringName;
        var instance = new AbcInstance { Name = greeter, SuperName = objectName, Flags = AbcInstance.Sealed, Initializer = 0 };
        instance.Traits.Add(new AbcTrait { Name = greet, KindByte = AbcTrait.Method, Index = 2 });
        abc.Instances.Add(instance);
        abc.Classes.Add(new AbcClass { Initializer = 1 });
        var script = new AbcScript { Initializer = 3 };
        script.Traits.Add(new AbcTrait { Name = greeter, KindByte = AbcTrait.Class, Index = 0 });
        abc.Scripts.Add(script);
        byte[] returnVoid = [0xD0, 0x30, 0x47];
        abc.Bodies.Add(new AbcMethodBody { Method = 0, MaxStack = 1, LocalCount = 1, InitScopeDepth = 4, MaxScopeDepth = 5, Code = [0xD0, 0x30, 0xD0, 0x49, 0x00, 0x47] });
        abc.Bodies.Add(new AbcMethodBody { Method = 1, MaxStack = 1, LocalCount = 1, InitScopeDepth = 3, MaxScopeDepth = 4, Code = returnVoid });
        abc.Bodies.Add(new AbcMethodBody { Method = 2, MaxStack = 1, LocalCount = 2, InitScopeDepth = 4, MaxScopeDepth = 5, Code = [0xD0, 0x30, 0xD1, 0x48] });
        abc.Bodies.Add(new AbcMethodBody { Method = 3, MaxStack = 2, LocalCount = 1, InitScopeDepth = 1, MaxScopeDepth = 3, Code = returnVoid });
        return abc;
    }

    /// <summary>A one-frame uncompressed movie holding the given code.</summary>
    internal static byte[] BuildMovie(byte[] abc)
    {
        var tags = new MemoryStream();
        var doAbc = GfxTag.NewDoAbc("", abc, lazy: true);
        tags.Write(BitConverter.GetBytes((ushort)((GfxTag.DoAbc << 6) | 0x3F)));
        tags.Write(BitConverter.GetBytes(doAbc.Body.Length));
        tags.Write(doAbc.Body);
        tags.Write([0x40, 0x00]); // ShowFrame
        tags.Write([0x00, 0x00]); // End
        byte[] header = [(byte)'G', (byte)'F', (byte)'X', 41, 0, 0, 0, 0, 0x08, 0x00, 0x00, 0x18, 0x01, 0x00];
        var movie = header.Concat(tags.ToArray()).ToArray();
        BitConverter.GetBytes(movie.Length).CopyTo(movie, 4);
        return movie;
    }
}
