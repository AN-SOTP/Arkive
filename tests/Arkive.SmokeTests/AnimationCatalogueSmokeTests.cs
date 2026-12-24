using Arkive.Core.Extraction;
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
        new("motion catalogue imports an independent baked GLB and rejects changed rigs or timing", CustomMotionChecks.Verify),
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
        Require(rows[0].CanCompare && rows[1].Status == "Unresolved" && rows[2].Status == "Stance" && !rows[2].CanCompare, "Wrong confidence.");
        Require(AnimationCatalogue.Resolve([a], [clip, Sample()])[0].Status == "Ambiguous", "Duplicate names must not be guessed.");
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
        Require(!MotionPreview.Compatible(a, b with { Sequence = b.Sequence with { Notifies = [new(0, 1, "Event", null, null)] } }), "Notify mismatch.");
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
        Require(AnimationWorkshop.CanAuthor(target) && !AnimationWorkshop.CanAuthor(donor), "Wrong emote authoring eligibility.");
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
