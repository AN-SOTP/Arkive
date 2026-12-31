using Arkive.Core.Extraction;
using Arkive.Core.External;
using Arkive.Core.Animations;
using Arkive.Core.Archives;
using Arkive.Core.Meshes;
using Arkive.Core.Mods;
using Arkive.Core.Skills;
using Arkive.Core.Viewer;

namespace Arkive.SmokeTests;

internal static class AnimationCatalogueSmokeTests
{
    public static IReadOnlyList<SmokeTestCase> Cases { get; } =
    [
        new("motion catalogue resolves callers, variants and stance alternatives conservatively", Resolve),
        new("motion catalogue checks tracks, time and event constraints before comparison", Constraints),
        new("full motion follows variant-local links, rates, repeated sections and cycles", Paths),
        new("looping clips carry root travel into the next section without stretching held poses", LoopTravel),
        new("GLB and FBX motion sample and map humanoid rigs and reject malformed data", FbxMotionChecks.Verify),
        new("GLB and FBX motion on local class rigs", () => FbxMotionChecks.Installed().GetAwaiter().GetResult(),
            () => Environment.GetEnvironmentVariable("ARKIVE_FBX_CLASSES") is null
                ? new(false, "Optional local rigs not configured.") : SmokeTestPrerequisiteResult.Available),
        new("motion catalogue imports an independent baked GLB and rejects changed rigs or timing", CustomMotionChecks.Verify),
        new("motion workshop verifies Female Warrior rig, swap and custom bow in a temporary library", () => Workshop().GetAwaiter().GetResult(),
            () => Environment.GetEnvironmentVariable("ARKIVE_WORKSHOP_REFERENCE") is null
                ? new(false, "Optional local package not configured.") : SmokeTestPrerequisiteResult.Available),
        new("authored motion package round trip", () => AuthoredMotionChecks.Verify().GetAwaiter().GetResult(),
            () => Environment.GetEnvironmentVariable("ARKIVE_MOTION_RIG") is null
                ? new(false, "Optional animation rig not configured.") : SmokeTestPrerequisiteResult.Available),
        new("offline motion package rebuild and readback", () => Offline().GetAwaiter().GetResult(),
            () => Environment.GetEnvironmentVariable("ARKIVE_MOTION_CLEAN") is null
                ? new(false, "Optional local package not configured.") : SmokeTestPrerequisiteResult.Available),
        new("motion catalogue compares local Female Warrior emotes", Installed,
            () => Environment.GetEnvironmentVariable("ARKIVE_ANIMATION_PACKAGES") is null
                ? new(false, "Optional local animation fixtures not configured.") : SmokeTestPrerequisiteResult.Available),
    ];

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }

    private static async Task Workshop()
    {
        var clean = Environment.GetEnvironmentVariable("ARKIVE_WORKSHOP_REFERENCE")!;
        using var package = ExportGame.Open(Path.GetDirectoryName(clean)!).OpenPackageFile(clean);
        var set = AnimationSetInfo.Read(package, AnimationSetInfo.SetsOf(package).Single(s => s.Name == "pc_wr_f_00_ani").ExportIndex)!;
        var source = new MotionSet(package.Alias, clean, set);
        MotionClip Clip(string name) => new(source, set.Sequences.Single(s => s.Name.Equals(name, StringComparison.OrdinalIgnoreCase)));
        var target = Clip("sc_surprise_1");
        var donor = Clip("sc_cheerup_1");
        var action = new MotionAction(AnimationCatalogue.Common, new(62027, "Surprised", []), new("Surprised", "/surprised", 4));
        var row = new MotionRow(action, target.Sequence.Name, [new(1, 1, 0, false, false)], [target], [action]);
        var root = SmokeTestEnvironment.fixtureDirectory;
        var library = new ArkiveModLibrary(Path.Combine(root, "mods"), Path.Combine(root, "state"));
        var template = AnimationWorkshop.Template(clean, row, default);
        var rig = AnimationSkeleton.FromPsk(Environment.GetEnvironmentVariable("ARKIVE_WORKSHOP_RIG")!);
        var neutral = BakedMotionReader.Read(template, rig, set.Translation, 116, 30);
        Require(neutral.Tracks.Count == 242, "Reference rig did not round trip.");
        var file = Path.Combine(root, "test.glb");
        await File.WriteAllBytesAsync(file, AuthoredMotionChecks.Bow(rig, 116, 30));
        var custom = await AnimationWorkshop.ImportAsync(clean, row, file, default);
        File.Delete(file); // Saving must use the validated curves, even after the file disappears.
        var swap = await AnimationWorkshop.PrepareAsync(clean, row, donor, null, "Test motion", default);
        var bow = await AnimationWorkshop.PrepareAsync(clean, row, null, custom, "Test motion", default);
        var first = await AnimationWorkshop.AddAsync(library, swap);
        var second = await AnimationWorkshop.AddAsync(library, bow);
        var mods = (await library.LoadAsync()).Mods;
        Require(mods.Count == 2 && mods.All(m => !m.Enabled && m.Origin == ArkiveModOrigin.Created) && first.FileName != second.FileName,
            "The original entry was overwritten or enabled.");
        Require((await ArkiveModFileService.ReadAsync(library.GetModFilePath(first))).Manifest.Assets.Single().Animation!.Donor == donor.Sequence.Name &&
            (await ArkiveModFileService.ReadAsync(library.GetModFilePath(second))).Manifest.Assets.Single().Animation!.Custom is { Frames: 116, Hz: 30, Tracks.Count: 5 },
            "Incorrect animation mod after library save.");
    }

    private static async Task Offline()
    {
        string path = Environment.GetEnvironmentVariable("ARKIVE_MOTION_CLEAN")!;
        string lab = Environment.GetEnvironmentVariable("ARKIVE_MOTION_LAB") ?? throw new InvalidOperationException();
        var asset = await SkeletalMeshStagedUpkService.DescribeMotionAsync(path, "pc_wr_f_00_ani", "sc_surprise_1", "sc_cheerup_1", default);
        var now = DateTimeOffset.UtcNow;
        var mod = new ArkiveModFileManifest(ArkiveModFileFormat.FormatId, ArkiveModFileFormat.AnimationFormatVersion,
            Guid.NewGuid().ToString("N"), "Female Warrior - Surprised to Encourage", "0.1.0", null,
            "Animation test: /surprised plays the motion from /encourage. Four interactions reuse this action. No timing or sound changes.",
            null, ["animation"], ArkiveModBundleService.WesternGlobalProfile, now, now, "Arkive animation workshop", [asset]);
        var read = await ArkiveModFileService.WriteAsync(Path.Combine(lab, mod.Name + ".arkive"), mod, [new(asset, [])]);
        var recipe = read.Manifest.Assets.Single();
        Require(recipe.Files.Count == 0 && recipe.Animation == asset.Animation, "Recipe changed during packaging.");
        var service = new SkeletalMeshStagedUpkService(protectionProvider: ChunkProtectionProviderFactory.CreateWesternGlobal());
        var staged = await service.BuildMotionAsync(path, asset.Target.SourcePackageSha256, recipe, Path.Combine(lab, "trial"), default);
        var game = ExportGame.Open(Path.GetDirectoryName(path)!);
        using var source = game.OpenPackageFile(path);
        using var output = game.OpenPackageFile(staged.OutputUpkPath);
        int target = asset.Target.NativeExportIndex!.Value;
        var original = source.Read(target);
        var changed = output.Read(target);
        LevelProperties.Read(original, source.Catalog.Names, out int prefix);
        Require(original.AsSpan(0, prefix).SequenceEqual(changed.AsSpan(0, prefix)), "Sequence identity changed.");
        var donor = source.Catalog.Exports.Select((_, i) => i + 1).Single(i =>
            source.ClassOf(i) == "animsequence" && Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(source.Read(i))) == recipe.Animation!.DonorSha256);
        var motion = source.Read(donor);
        LevelProperties.Read(motion, source.Catalog.Names, out int start);
        Require(changed.AsSpan(prefix).SequenceEqual(motion.AsSpan(start)), "Motion differs from donor.");
        Require(output.Catalog.Exports.Count == source.Catalog.Exports.Count, "Export count changed.");
        for (var i = 1; i <= source.Catalog.Exports.Count; i++)
            if (i != target && source.Catalog.Exports[i - 1].SerialSize > 0)
                Require(source.Read(i).AsSpan().SequenceEqual(output.Read(i)), $"Unrelated export {i} changed.");
        Console.WriteLine($"Verified {source.Catalog.Exports.Count} exports, {target} <- {donor}, {original.Length} -> {changed.Length} bytes.");
    }

    private static MotionClip Sample()
    {
        var a = new AnimationSequenceInfo("First", 3, 1, 1, []);
        var b = a with { Name = "Second" };
        return new(new("sample", "", new AnimationSetInfo("sample", 1, null, false, true, ["root"], [], [], [a, b])), a);
    }

    private static void Resolve()
    {
        var clip = Sample();
        var anim = new SkillActionNotify("Anim", 0, 1, null, "FIRST", null, []);
        var selector = anim with { Kind = "Stance_Anim", Asset = null, StanceCandidates = ["First", "Missing"] };
        var a = new MotionAction("Player", new(1, "Action", [new("A", 1, 1, [anim]), new("B", 1, 1, [selector])])
            { VariantStarts = [0, 1] }, new(""));
        var b = new MotionAction("Other", new(2, "Action", [new("A", 1, 1, [selector])]), new(""));
        var rows = AnimationCatalogue.Resolve([a, b], [clip]);
        Require(rows.Count == 4 && rows[0].Callers.Count == 2 && rows[0].Uses[1] == new MotionUse(2, 2, 0, true, false), "Lost stage or reuse.");
        Require(rows[0].CanCompare && rows[1].Status == "Unresolved" && rows[2].Status == "Stance" && rows[2].CanCompare, "Wrong confidence.");
        Require(AnimationCatalogue.Resolve([a], [clip, Sample()])[0].Status == "Ambiguous", "Duplicate names must not be guessed.");
    }

    private static void Paths()
    {
        var a = Sample();
        var b = a with { Sequence = a.Set.Info.Sequences[1] };
        SkillActionStage Stage(string clip, int next, float rate = 1) =>
            new("stage", 1, rate, [new SkillActionNotify("Anim", 0, 1, null, clip, null, [])]) { NextStage = next };
        var action = new MotionAction("Player", new(1, "Action",
            [Stage("First", 1, 2), Stage("Second", 2), Stage("Second", 1), Stage("Second", 1), Stage("First", 0)])
            { VariantStarts = [0, 3] }, new(""));
        var rows = AnimationCatalogue.Resolve([action], [a, b]);
        var paths = MotionPath.For(rows.First(r => r.Name == "First"), rows);
        Require(paths.Count == 2 && paths[0].Seconds == 2.5 && paths[0].Order == "First → Second → Second" &&
            paths[1].Parts.Select(p => p.Stage).SequenceEqual([4, 5]), "Wrong animation order, duration or variant.");
        Require(rows.All(AnimationWorkshop.CanAuthor), "Skill sequences were restricted to emotes.");

        var fx = new SkillActionNotify("PlayParticleEffect", .25f, .6f, null, "FX.Swing", "Weapon_R", []);
        var split = new SkillAction(3, "Split", [new("combo", 3, 2, [fx, fx with { Start = 1 },
            fx with { Start = 1.5f }, fx with { Disabled = true }, fx with { Kind = "PlayCameraParticleEffect" }])]);
        var playback = new MotionPath(1, [new(1, a, .25, 2, .5f), new(1, b, 1, 2, 1)]).Playback(split);
        var effects = playback.Stages.Select(s => s.Notifies.Where(n => n.IsParticle).ToList()).ToList();
        Require(effects[0].Count == 1 && effects[0][0].Start == 0 && effects[1].Select(n => n.Start).SequenceEqual([0f, .25f]) &&
            effects[1][1] == (fx with { Start = .25f, Duration = .3f }), "Dropped, repeated or mistimed a section effect.");
    }

    private static void LoopTravel()
    {
        var clip = Sample();
        var folder = SmokeTestEnvironment.fixtureDirectory;
        var cache = new ModelViewerAnimationSet("sample", folder, ["root"], [new("First", "", 3, 2, "walk.bin")]);
        using (var writer = new BinaryWriter(File.Create(Path.Combine(folder, "walk.bin"))))
        {
            writer.Write(3); writer.Write(1); writer.Write((byte)2);
            writer.Write(0); writer.Write((short)0); writer.Write(short.MaxValue);
            for (int x = 0; x <= 2; x++) { writer.Write((float)x); writer.Write(0f); writer.Write(0f); }
        }
        var path = new MotionPath(1, [new(1, clip, 1.25, 2) { Loop = true }, new(2, clip, 1.5, 1)]);
        using var preview = new ActionPreview(path, new Dictionary<MotionSet, ModelViewerAnimationSet>
            { [clip.Set] = cache }, "", default);
        var anim = preview.Offer.Set.Animations.Single();
        using var reader = new BinaryReader(File.OpenRead(Path.Combine(folder, anim.File)));
        Require(reader.ReadInt32() == 166 && reader.ReadInt32() == 1 && reader.ReadByte() == 2, "Bad looped output.");
        reader.ReadInt64();
        for (int i = 0; i < anim.Frames; i++)
        {
            double t = i / anim.Rate;
            double x = t < 1.25 ? t * 4 : 5 + Math.Min(2, (t - 1.25) * 2);
            Require(Math.Abs(reader.ReadSingle() - x) < .00001 && reader.ReadInt64() == 0,
                $"Lost ground motion at {t} seconds.");
        }
    }

    private static void Constraints()
    {
        var a = Sample();
        var b = a with { Sequence = a.Set.Info.Sequences[1] };
        Require(MotionPreview.Compatible(a, b), "Compatible clips were rejected.");
        Require(!MotionPreview.Compatible(a, b with { Set = Sample().Set }), "Mixed sets accepted.");
        Require(!MotionPreview.Compatible(a, b with { Sequence = b.Sequence with { Frames = 4 } }), "Frame mismatch.");
        Require(!MotionPreview.Compatible(a, b with { Sequence = b.Sequence with { RateScale = 2 } }), "Rate mismatch.");
        Require(!MotionPreview.Compatible(a, b with { Sequence = b.Sequence with { LengthSeconds = 2 } }), "Duration mismatch.");
        Require(MotionPreview.Compatible(a, b with { Sequence = b.Sequence with { Notifies = [new(0, 1, "Event", null, null)] } }), "Events should remain on the target, not restrict donor keys.");
    }

    private static void Installed()
    {
        string Env(string name) => Environment.GetEnvironmentVariable("ARKIVE_ANIMATION_" + name)
            ?? throw new InvalidDataException($"Specify ARKIVE_ANIMATION_{name}.");
        using var labels = new MotionLabels(Path.Combine(Env("TABLES"), "EFTable_CommonAction.db"),
            Path.Combine(Env("TABLES"), "EFTable_Skill.db"), Path.Combine(Env("TEXT"), "EFTable_Prop.db"),
            Path.Combine(Env("TEXT"), "EFTable_GameMsg.db"), default);
        var catalogue = AnimationCatalogue.Load(Env("PACKAGES"), "BERSERKER_FEMALE", labels);
        MotionRow Find(int id, string name) => catalogue.Rows.Single(r => r.Action.Data.Id == id &&
            r.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        var target = Find(62027, "SC_Surprise_1");
        var donor = Find(62014, "SC_CheerUp_1");
        foreach (var row in new[] { target, donor })
            Console.WriteLine($"{row.Action.Display} {row.Action.Label.Command} · {row.Status} · {row.SetName} · {row.Callers.Count} callers");
        Require(target.CanCompare && donor.CanCompare && target.Callers.Count == 1 && donor.Callers.Count >= 5, "Unexpected emote links.");
        Require(target.Action.Title == "Surprised" && donor.Action.Title == "Encourage", "English labels missing.");
        Require(AnimationWorkshop.CanAuthor(target) && AnimationWorkshop.CanAuthor(donor), "Shared sequences should be editable.");
        if (Environment.GetEnvironmentVariable("ARKIVE_MOTION_CLEAN") is { } clean &&
            Environment.GetEnvironmentVariable("ARKIVE_MOTION_LAB") is { } lab)
        {
            var result = Path.Combine(lab, "catalogue.arkive");
            AnimationWorkshop.SaveAsync(clean, target, donor.Clip, null, result, default).GetAwaiter().GetResult();
            var saved = ArkiveModFileService.ReadAsync(result).GetAwaiter().GetResult().Manifest;
            Require(saved.Assets.Single().Animation?.Sequence.Equals(target.Name, StringComparison.OrdinalIgnoreCase) == true,
                "Wrong target in saved animation.");
        }
        string cache = Env("CACHE");
        var set = JsonSerializer.Deserialize<ModelViewerAnimationSet>(File.ReadAllText(Path.Combine(cache, "animations.json")),
            JsonSerializerOptions.Web)! with { Directory = cache };
        var pair = MotionPreview.Create(set, "", target.Clip!, donor.Clip!);
        var game = ExportGame.Open(Env("PACKAGES"));
        var trial = Arkive.Core.Animations.MotionReplacementTrial.Verify(game, target.Clip!, donor.Clip!);
        var reverse = Arkive.Core.Animations.MotionReplacementTrial.Verify(game, donor.Clip!, target.Clip!);
        Require(trial.AfterSize > trial.BeforeSize && trial.AfterSize - trial.BeforeSize == reverse.BeforeSize - reverse.AfterSize,
            "Expected both growing and shrinking sequence exports.");
        Console.WriteLine($"Offline sequence probe: {trial}; reverse: {reverse}");
        Require(pair.Set.Animations.Count == 2 && pair.InitialFile == pair.Set.Animations[1].File &&
            pair.Set.Animations[0].Frames == 116 && set.Bones.Count == 242 && set.Animations.Count > 2, "Unexpected preview.");
        Console.WriteLine($"Verified {set.Bones.Count} tracks · {pair.Set.Animations[0].Frames} frames. " +
            string.Join(", ", catalogue.Rows.GroupBy(r => r.Status).Select(g => $"{g.Key}: {g.Count()}")));
        Require(catalogue.Rows.Any(r => r.Action.Data.Id == 45730 && r.Uses.Any(u => u.Variant == 10)),
            "Lost the later Brutal Impact variants.");
        var skill = Find(45730, "SK_BrutalImpact_04");
        var path = MotionPath.For(skill, catalogue.Rows).First(p => p.Variant == 1);
        Require(AnimationWorkshop.CanAuthor(skill) && path.Parts.Select(p => p.Stage).SequenceEqual([1, 2, 5, 6, 7]),
            "Lost the repeated charge stage or selected the wrong Brutal Impact entry.");
        if (Environment.GetEnvironmentVariable("ARKIVE_MOTION_RIG") is { } rigFile &&
            Environment.GetEnvironmentVariable("ARKIVE_MOTION_LAB") is { } temp)
        {
            var source = skill.Clip!.Set;
            int frames = skill.Clip.Sequence.Frames!.Value;
            var glb = Path.Combine(temp, "skill.glb");
            File.WriteAllBytes(glb, AuthoredMotionChecks.Bow(AnimationSkeleton.FromPsk(rigFile), frames, 30));
            var custom = AnimationWorkshop.ImportAsync(source.Path, skill, glb, default).GetAwaiter().GetResult();
            var mod = AnimationWorkshop.PrepareAsync(source.Path, skill, null, custom, "Skill test", default).GetAwaiter().GetResult();
            Require(mod.Assets.Single().Animation?.Custom?.Frames == frames, "Skill authoring lost frames.");
            if (UmodelLocator.FindExecutable() is { } exe)
            {
                var service = new ModelViewerAnimationService(new UmodelBridge(exe), Path.Combine(temp, "actions"));
                var clips = service.PrepareAsync(source.Path, source.Info.Name, skills: true).GetAwaiter().GetResult();
                string file;
                using (var preview = new ActionPreview(path, new Dictionary<MotionSet, ModelViewerAnimationSet> { [source] = clips }, "", default))
                {
                    var full = preview.Offer.Set.Animations.Single();
                    file = Path.Combine(clips.Directory, full.File);
                    using var reader = new BinaryReader(File.OpenRead(file));
                    Require(reader.ReadInt32() == full.Frames && reader.ReadInt32() == clips.Bones.Count &&
                        Math.Abs((full.Frames - 1) / full.Rate - path.Seconds) < .001, "Bad full action header or duration.");
                    Console.WriteLine($"Verified {path.Order} · {full.Frames} frames, {clips.Bones.Count} tracks.");
                }
                Require(!File.Exists(file), "Full preview left a file behind.");
            }
        }
        var bard = AnimationCatalogue.Load(Env("PACKAGES"), "BARD", labels);
        var wind = bard.Rows.Single(r => r.Action.Data.Id == 21070 &&
            r.Name.Equals("SK_WindOfMusic_Custom_7", StringComparison.OrdinalIgnoreCase));
        Require(wind.Clip != null && wind.Callers.Any(a => a.Data.Id == 21079), "Lost the Wind of Music chain.");
        var scrapper = AnimationCatalogue.Load(Env("PACKAGES"), "INFIGHTER", labels);
        Require(scrapper.Rows.Any(r => r.Action.Data.Id == 23910 &&
            r.Name.Equals("Idle_Normal_1", StringComparison.OrdinalIgnoreCase) && r.Status == "Ambiguous" && !r.CanCompare),
            "The ambiguous Perfect Block idle must not select the first set.");
        Console.WriteLine("Verified Slayer variants, Bard chain reuse and Scrapper idle ambiguity.");
    }
}
