using Arkive.Core.Audio;
using Arkive.Core.Extraction;
using Arkive.Core.LoginScreens;

namespace Arkive.SmokeTests;

/// <summary>Exports of sound sets and videos.</summary>
internal static class SoundExportSmokeTests
{
    private const uint RandomId = 200, SwitchId = 300, LayerId = 400, SegmentId = 500, TrackId = 600;
    private const uint EffectSourceA = 5001, EffectSourceB = 5002, SwitchSource = 5003, MusicSource = 5004;

    internal static IReadOnlyList<SmokeTestCase> Cases { get; } =
    [
        new("plans complete attack sound trees and respects play timing and missing branches", TestAttackSoundRules),
        new("describes a sound bank's random, switch, layer and music rules as a sound set's JSON", TestBankLogicJson),
        new("leaves out music clips and s_bgm_ sets, voice and languages as a sound export is told", TestSoundExcludeFilter),
        new("reads a .wem file's format, loop and labelled cue points", TestWemInfo),
        new("finds a scrambled video's key from the file alone and writes the plain Bink video", TestVideoKeyRoundTrip),
    ];

    private static void TestAttackSoundRules()
    {
        var bank = SoundBankLogic.Parse(Bank());
        var id = SoundCatalog.WwiseId("play_random");
        var rules = SoundCatalog.MakeRules(bank, id, [EffectSourceA, EffectSourceB]);
        Assert(rules != null && rules.Nodes.ContainsKey(700) && rules.Nodes[RandomId].Pick?.UsesWeights == true &&
            rules.Nodes[102].Properties?.VolumeDb == -3 && rules.Actions.Single().Timing == new SoundActionTiming(125, 50, 70),
            "a complete random event lost its properties or parent");
        Assert(SoundCatalog.MakeRules(bank, id, [EffectSourceA]) == null &&
            SoundCatalog.MakeRules(bank, id, [EffectSourceA, EffectSourceB, SwitchSource]) == null, "accepted incomplete sources");
        var layer = SoundCatalog.WwiseId("play_layer");
        Assert(SoundCatalog.MakeRules(bank, layer, [SwitchSource]) == null, "ignored a runtime blend");
        bank.Nodes[LayerId].Layers = [];
        Assert(SoundCatalog.MakeRules(bank, layer, [SwitchSource])?.Nodes[SwitchId].Switch?.DefaultSwitchId == 0xBBB,
            "plain layer lost its nested switch");
        bank.Nodes[LayerId].Children = [LayerId];
        Assert(SoundCatalog.MakeRules(bank, layer, [SwitchSource]) == null, "accepted a cycle");
        Assert(SoundActionTiming.Read(0x0403, new byte[8]) == null, "accepted truncated play settings");
    }

    private static void TestBankLogicJson()
    {
        var logic = SoundBankLogic.Parse(Bank());
        Assert(logic.Version == SoundBankLogic.SupportedVersion && logic.Nodes.Values.All(node => node.Read),
            "the synthetic bank was not read to the end of every node: " + string.Join(", ", logic.Nodes.Values.Where(node => !node.Read).Select(node => node.Id)));
        var events = new[] { "play_random", "play_layer", "play_music" }.Select(SoundCatalog.WwiseId).ToHashSet();
        var index = SoundLogicIndex.FromBanks([logic], events);

        var random = index.Describe(SoundCatalog.WwiseId("play_random"));
        var action = random["actions"]![0]!;
        Assert(action["type"]!.GetValue<string>() == "play" && action["targetId"]!.GetValue<uint>() == RandomId, "the play action is not described");
        var container = action["node"]!;
        Assert(container["type"]!.GetValue<string>() == "randomSequenceContainer" && container["mode"]!.GetValue<string>() == "random" &&
               container["usesWeights"]!.GetValue<bool>() && container["avoidRepeatCount"]!.GetValue<int>() == 1,
            "the random container's settings are wrong: " + container.ToJsonString());
        var weights = container["playlist"]!.AsArray().Select(entry => (entry!["nodeId"]!.GetValue<uint>(), entry["weight"]!.GetValue<int>())).ToArray();
        Assert(weights.SequenceEqual([(101u, 70000), (102u, 30000)]), "the random container's weights are wrong");
        var second = container["children"]!.AsArray().Single(child => child!["id"]!.GetValue<uint>() == 102)!;
        Assert(second["sourceId"]!.GetValue<uint>() == EffectSourceB && second["volumeDb"]!.GetValue<float>() == -3f &&
               second["pitchRandomCents"]!.AsArray().Select(value => value!.GetValue<float>()).SequenceEqual([-100f, 100f]),
            "a sound's clip, volume or pitch range is wrong: " + second.ToJsonString());
        Assert(action["parents"]![0]!["id"]!.GetValue<uint>() == 700, "the node above the container is not listed");

        var layer = index.Describe(SoundCatalog.WwiseId("play_layer"))["actions"]![0]!["node"]!;
        Assert(layer["type"]!.GetValue<string>() == "layerContainer" && layer["layers"]![0]!["gameParameterId"]!.GetValue<uint>() == 9 &&
               layer["layers"]![0]!["nodeIds"]![0]!.GetValue<uint>() == SwitchId, "the layer is wrong: " + layer.ToJsonString());
        var choice = layer["children"]![0]!;
        Assert(choice["type"]!.GetValue<string>() == "switchContainer" && choice["groupId"]!.GetValue<uint>() == 0xAAA &&
               choice["defaultSwitchId"]!.GetValue<uint>() == 0xBBB && choice["switches"]![0]!["nodeIds"]![0]!.GetValue<uint>() == 103,
            "the switch container is wrong: " + choice.ToJsonString());

        var segment = index.Describe(SoundCatalog.WwiseId("play_music"))["actions"]![0]!["node"]!;
        Assert(segment["type"]!.GetValue<string>() == "musicSegment" && segment["durationMs"]!.GetValue<double>() == 2000 &&
               segment["exitCueMs"]!.GetValue<double>() == 1800 && segment["meter"]!["tempo"]!.GetValue<float>() == 120,
            "the music segment's timing is wrong: " + segment.ToJsonString());
        var track = segment["children"]![0]!;
        Assert(track["type"]!.GetValue<string>() == "musicTrack" && track["clips"]![0]!["sourceId"]!.GetValue<uint>() == MusicSource &&
               track["clips"]![0]!["beginTrimMs"]!.GetValue<double>() == 50, "the music track's clip is wrong: " + track.ToJsonString());

        // The music system's clip counts as music even when the catalog did not time it; the others do not.
        var musicNodes = index.NodesUnder(SoundCatalog.WwiseId("play_music"));
        var effectNodes = index.NodesUnder(SoundCatalog.WwiseId("play_random"));
        Assert(SoundSetExporter.IsMusicClip(Clip(MusicSource, "sfx"), musicNodes), "a music track's clip is not music");
        Assert(!SoundSetExporter.IsMusicClip(Clip(EffectSourceA, "sfx"), effectNodes), "a sound effect counts as music");
        Assert(SoundSetExporter.IsMusicClip(Clip(EffectSourceA, "sfx") with { MusicDurationMs = 1000 }, effectNodes), "a clip the banks time as music is not music");
    }

    private static void TestSoundExcludeFilter()
    {
        Assert(SoundSetExporter.IsMusicSet("s_bgm_raid_finalact") && SoundSetExporter.IsMusicSet("S_BGM_x") && !SoundSetExporter.IsMusicSet("s_mob_bgm"),
            "music sets are not known by their name");
        Assert(SoundSetExporter.MatchesAny("s_amb_act_fire", ["s_amb_*"]) && !SoundSetExporter.MatchesAny("s_mob_g_x1", ["s_amb_*", "s_mob_g_x"]) &&
               SoundSetExporter.MatchesAny("s_mob_g_x1", ["s_mob_g_x?"]), "an exclude pattern matches the wrong sets");

        var voiced = Clip(1, "English(US)", "Korean", "Spanish(Spain)");
        var effect = Clip(2, "sfx");
        string[] Languages(SoundClip clip, SoundSetExportRequest request) =>
            SoundSetExporter.ChosenFiles(clip, request, music: false).Select(file => SoundSetExporter.LanguageCode(file.Language)).ToArray();
        Assert(Languages(voiced, new SoundSetExportRequest()).SequenceEqual(["en"]), "English is not the language written by default");
        Assert(Languages(voiced, new SoundSetExportRequest { Languages = ["ko", "Spanish"] }).SequenceEqual(["ko", "es"]), "chosen languages are not written");
        Assert(Languages(voiced, new SoundSetExportRequest { Languages = [] }).Length == 0, "language none still writes a voiced clip");
        Assert(Languages(voiced, new SoundSetExportRequest { AllLanguages = true }).Length == 3, "all languages are not written");
        Assert(Languages(voiced, new SoundSetExportRequest { ExcludeKinds = SoundKinds.Voice, AllLanguages = true }).Length == 0, "voice is not left out");
        Assert(Languages(effect, new SoundSetExportRequest { Languages = [] }).SequenceEqual(["sfx"]), "a clip without a language is left out");
        Assert(Languages(effect, new SoundSetExportRequest { ExcludeKinds = SoundKinds.Effects }).Length == 0, "effects are not left out");
        Assert(SoundSetExporter.ChosenFiles(effect, new SoundSetExportRequest { ExcludeKinds = SoundKinds.Effects }, music: true).Count == 1,
            "leaving out effects also left out music");

        // Music is left out through the same test the export uses: a clip a music track plays, under any set's name.
        var logic = SoundBankLogic.Parse(Bank());
        var index = SoundLogicIndex.FromBanks([logic], new[] { SoundCatalog.WwiseId("play_music") }.ToHashSet());
        Assert(SoundSetExporter.IsMusicClip(Clip(MusicSource, "sfx"), index.NodesUnder(SoundCatalog.WwiseId("play_music"))),
            "music under an ordinary set's event is not found");
    }

    private static void TestWemInfo()
    {
        var fmt = new byte[0x42];
        BinaryPrimitives.WriteUInt16LittleEndian(fmt, 0xFFFF);
        BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(2), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(4), 48000);
        BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(14), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(0x18), 96000);
        var smpl = new byte[36 + 24];
        BinaryPrimitives.WriteUInt32LittleEndian(smpl.AsSpan(28), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(smpl.AsSpan(36 + 8), 1200);
        BinaryPrimitives.WriteUInt32LittleEndian(smpl.AsSpan(36 + 12), 95999);
        var cue = new byte[4 + 2 * 24];
        BinaryPrimitives.WriteUInt32LittleEndian(cue, 2);
        BinaryPrimitives.WriteUInt32LittleEndian(cue.AsSpan(4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(cue.AsSpan(4 + 20), 4800);
        BinaryPrimitives.WriteUInt32LittleEndian(cue.AsSpan(28), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(cue.AsSpan(28 + 20), 9600);
        byte[] label = [.. BitConverter.GetBytes(2u), .. "drop\0"u8];
        byte[] list = [.. "adtl"u8, .. Chunk("labl", label)];
        byte[] body = [.. "WAVE"u8, .. Chunk("fmt ", fmt), .. Chunk("cue ", cue), .. Chunk("LIST", list), .. Chunk("smpl", smpl), .. Chunk("data", new byte[100])];
        byte[] wem = [.. "RIFF"u8, .. BitConverter.GetBytes(body.Length), .. body];

        var info = SoundWemInfo.Read(wem);
        Assert(info.Format is { Codec: "Vorbis", Channels: 2, SampleRate: 48000, SampleCount: 96000 }, "the format is wrong");
        Assert(info.Loop == new SoundWemLoop(1200, 95999, 0), "the loop is wrong: " + info.Loop);
        Assert(info.Markers.Count == 2 && info.Markers[0] == new SoundWemMarker(1, 4800, null) && info.Markers[1] == new SoundWemMarker(2, 9600, "drop"),
            "the cue points are wrong: " + string.Join(", ", info.Markers));
        Assert(SoundWemInfo.Read("not audio"u8).Format is null, "a file that is not audio has a format");
        // A file cut short inside its audio keeps what came before.
        Assert(SoundWemInfo.Read(wem.AsSpan(0, wem.Length - 50)).Loop is { StartSample: 1200 }, "a cut file lost its loop");
    }

    private static void TestVideoKeyRoundTrip()
    {
        // A small Bink 2 video: header, frame index, frames of varied sizes (the 7th the largest).
        const int frames = 24;
        var sizes = Enumerable.Range(0, frames).Select(frame => 300 + frame * 37 % 200 + (frame == 6 ? 900 : 0)).ToArray();
        var indexStart = 48;
        var dataStart = indexStart + 4 * (frames + 1);
        var size = dataStart + sizes.Sum();
        var plain = new byte[size];
        "KB2j"u8.CopyTo(plain);
        BinaryPrimitives.WriteUInt32LittleEndian(plain.AsSpan(4), (uint)(size - 8));
        BinaryPrimitives.WriteUInt32LittleEndian(plain.AsSpan(8), frames);
        BinaryPrimitives.WriteUInt32LittleEndian(plain.AsSpan(12), (uint)sizes.Max());
        BinaryPrimitives.WriteUInt32LittleEndian(plain.AsSpan(16), frames);
        BinaryPrimitives.WriteUInt32LittleEndian(plain.AsSpan(20), 640);
        BinaryPrimitives.WriteUInt32LittleEndian(plain.AsSpan(24), 360);
        BinaryPrimitives.WriteUInt32LittleEndian(plain.AsSpan(28), 30);
        BinaryPrimitives.WriteUInt32LittleEndian(plain.AsSpan(32), 1);
        var offset = dataStart;
        for (var frame = 0; frame <= frames; frame++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(plain.AsSpan(indexStart + 4 * frame), (uint)(offset | (frame == 0 ? 1 : 0)));
            if (frame < frames) offset += sizes[frame];
        }
        new Random(7).NextBytes(plain.AsSpan(dataStart));

        // Scrambled the way the game's videos are: the shared key part XOR 16 bytes of the file's own.
        var own = Enumerable.Range(0, 16).Select(value => (byte)(value * 29 + 11)).ToArray();
        var key = new byte[LoginVideoCipher.KeyLength];
        for (var at = 0; at < key.Length; at++) key[at] = (byte)(LoginVideoCipher.ReferenceKey[at] ^ own[at % 16]);
        var scrambled = plain.ToArray();
        LoginVideoCipher.Apply(scrambled, key, 0);

        var efGame = Path.Combine(fixtureDirectory, "video-export", "EFGame");
        Directory.CreateDirectory(Path.Combine(efGame, "Movies"));
        var source = Path.Combine(efGame, "Movies", "test_movie.ipk");
        File.WriteAllBytes(source, scrambled);

        var found = VideoKeys.Find(source);
        Assert(found is not null && found.Key.AsSpan().SequenceEqual(key), "the general way did not find the video's key");
        Assert(found!.Format == "Bink 2" && found.Frames == frames && found.Width == 640 && found.Height == 360 && found.Scrambled,
            "the video's header is read wrong");
        Assert(VideoKeys.Check(source, new byte[LoginVideoCipher.KeyLength]) is null, "a scrambled video reads under no key");
        Assert(LoginVideoCipher.FindKey(source) is { } loginKey && loginKey.AsSpan().SequenceEqual(key), "the login videos' way did not find the key");

        var manifest = new ExportManifest(Path.Combine(fixtureDirectory, "video-export", "out"));
        var result = VideoExporter.ExportAsync(efGame, manifest, ["test_movie", "no_such_movie"]).GetAwaiter().GetResult();
        Assert(result.Written == 1 && result.Files.SequenceEqual(["videos/test_movie.bk2"]), "the video was not written: " + string.Join(", ", result.Files));
        Assert(File.ReadAllBytes(manifest.PathOf("videos/test_movie.bk2")).AsSpan().SequenceEqual(plain), "the written video is not the plain one");
        Assert(manifest.Skipped.Any(item => item.What == "videos/no_such_movie"), "a video that is not there is not written down");

        // A second run keeps the file; a video no key reads is left out with the reason.
        File.WriteAllBytes(Path.Combine(efGame, "Movies", "noise.ipk"), Enumerable.Range(0, 4096).Select(value => (byte)(value * 7)).ToArray());
        var again = VideoExporter.ExportAsync(efGame, new ExportManifest(manifest.Root), []).GetAwaiter().GetResult();
        Assert(again.Kept == 1 && again.Written == 0 && again.NoKey == 1, $"the second run wrote {again.Written}, kept {again.Kept}, found {again.NoKey} without a key");

        scrambled[^1] ^= 1;
        plain[^1] ^= 1;
        File.WriteAllBytes(source, scrambled);
        File.SetLastWriteTimeUtc(source, DateTime.UtcNow.AddMinutes(1));
        var changed = VideoExporter.ExportAsync(efGame, new ExportManifest(manifest.Root), ["test_movie"]).GetAwaiter().GetResult();
        Assert(changed.Written == 1 && File.ReadAllBytes(manifest.PathOf("videos/test_movie.bk2")).SequenceEqual(plain),
            "resume kept an old video after its input changed");
    }

    private static SoundClip Clip(uint source, params string[] languages) =>
        new(source, languages.Select(language => new SoundClipFile($"{source}.wem", null, language)).ToArray(), [], null);

    private static byte[] Chunk(string tag, byte[] body) =>
        [.. Encoding.ASCII.GetBytes(tag), .. BitConverter.GetBytes(body.Length), .. body, .. body.Length % 2 == 1 ? new byte[1] : []];

    /// <summary>
    /// A bank of the version Arkive reads: a random container (weights 70/30) of two sounds under an actor-mixer, a
    /// layer container over a switch container, and a music segment with one track, each started by an event.
    /// </summary>
    private static byte[] Bank()
    {
        var objects = new List<byte[]>
        {
            Object(7, 700, [.. NodeBase(0), .. Ids(RandomId)]),
            Object(2, 101, [.. Source(EffectSourceA), .. NodeBase(RandomId)]),
            Object(2, 102, [.. Source(EffectSourceB), .. NodeBase(RandomId, volume: -3f, pitchRange: (-100f, 100f))]),
            Object(5, RandomId,
            [
                .. NodeBase(700), .. U16(1), .. U16(0), .. U16(0), .. BitConverter.GetBytes(0f), .. new byte[8], .. U16(1),
                0, 0, 0, 0x01 | 0x10,
                .. Ids(101, 102), .. U16(2), .. U32(101), .. U32(70000), .. U32(102), .. U32(30000),
            ]),
            Object(2, 103, [.. Source(SwitchSource), .. NodeBase(SwitchId)]),
            Object(6, SwitchId, [.. NodeBase(LayerId), 0, .. U32(0xAAA), .. U32(0xBBB), 0, .. Ids(103), .. U32(1), .. U32(0xBBB), .. Ids(103), .. U32(0)]),
            Object(9, LayerId, [.. NodeBase(0), .. Ids(SwitchId), .. U32(1), .. U32(7), .. U16(0), .. U32(9), 0, .. U32(1), .. U32(SwitchId), .. U32(0), 0]),
            Object(11, TrackId,
            [
                0, .. U32(1), .. Source(MusicSource),
                .. U32(1), .. U32(0), .. U32(MusicSource), .. U32(0), .. F64(0), .. F64(50), .. F64(-20), .. F64(2000),
                .. U32(1), .. U32(0), .. NodeBase(SegmentId), 0, .. U32(0),
            ]),
            Object(10, SegmentId,
            [
                0, .. NodeBase(0), .. Ids(TrackId), .. F64(500), .. F64(0), .. BitConverter.GetBytes(120f), 4, 4, 0, .. U32(0),
                .. F64(2000), .. U32(2), .. U32(SoundMusicMarker.EntryCueId), .. F64(0), .. U32(0), .. U32(SoundMusicMarker.ExitCueId), .. F64(1800), .. U32(0),
            ]),
        };
        foreach (var (name, target, action) in new[] { ("play_random", RandomId, 901u), ("play_layer", LayerId, 902u), ("play_music", SegmentId, 903u) })
        {
            objects.Add(Object(3, action, [.. U16(0x0403), .. U32(target), 0, 3, 0x0f, 0x10, 0x11,
                .. U32(125), .. U32(50), .. BitConverter.GetBytes(70f), 0, 4, .. U32(1)]));
            objects.Add(Object(4, SoundCatalog.WwiseId(name), [1, .. U32(action)]));
        }
        byte[] hirc = [.. U32((uint)objects.Count), .. objects.SelectMany(item => item)];
        return [.. "BKHD"u8, .. U32(8), .. U32(SoundBankLogic.SupportedVersion), .. U32(1), .. "HIRC"u8, .. U32((uint)hirc.Length), .. hirc];
    }

    private static byte[] NodeBase(uint parent, float? volume = null, (float Min, float Max)? pitchRange = null)
    {
        byte[] properties = volume is { } value ? [1, 0x00, .. BitConverter.GetBytes(value)] : [0];
        byte[] ranges = pitchRange is { } range ? [1, 0x02, .. BitConverter.GetBytes(range.Min), .. BitConverter.GetBytes(range.Max)] : [0];
        // effects, bus, parent, priority flags; properties and ranges; positioning, sends, voice settings; states; curves.
        return [0, 0, 0, .. U32(0x1234), .. U32(parent), 0, .. properties, .. ranges, 0, 0, .. new byte[6], 0, 0, .. U16(0)];
    }

    private static byte[] Source(uint source) => [.. U32(0x00040001), 0, .. U32(source), .. U32(1000), 0];

    private static byte[] Ids(params uint[] ids) => [.. U32((uint)ids.Length), .. ids.SelectMany(U32)];

    private static byte[] Object(byte type, uint id, byte[] body) => [type, .. U32((uint)body.Length + 4), .. U32(id), .. body];

    private static byte[] U16(ushort value) => BitConverter.GetBytes(value);

    private static byte[] U32(uint value) => BitConverter.GetBytes(value);

    private static byte[] F64(double value) => BitConverter.GetBytes(value);
}
