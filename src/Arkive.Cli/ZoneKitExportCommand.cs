using Arkive.Core.Extraction;

/// <summary>
/// export-zone: everything a zone (or a whole gate: give each of its zones) uses, gathered into one folder: the map
/// scene with terrain and lighting, every texture once, characters with animations, effect data, cutscenes, sound
/// sets and videos. Resumable: run it again on the same folder to carry on after a stop or a failure.
/// </summary>
internal static class ZoneKitExportCommand
{
    public const string Name = "export-zone";
    public const string Usage =
        "export-zone <Packages-directory> --out DIR (--zone ID ... | --map LEVEL ...) [--character PACKAGE ...] [--family NAME ...] [--placed-families] " +
        "[--sound-set NAME ...] [--video NAME ...] [--textures dds|png|tga] [--no-cutscenes] [--no-characters] [--no-animations] [--no-effects] [--no-sounds] " +
        "[--sound-format wav|wem] [--language en|ko|es|none ...] [--exclude music,voice,effects] [--include-music] [--exclude-set PATTERN ...] " +
        "[--centimetres] [--min-free-gb N] [--plan] [--json]" +
        "   (music is left out unless --include-music; --plan lists what would be exported and writes nothing)";

    public static async Task<int> RunAsync(ExportArguments arguments, CancellationToken cancellationToken)
    {
        var includeMusic = arguments.Flag("--include-music");
        var excludeKinds = arguments.Texts("--exclude").ToList();
        var excludeSets = arguments.Texts("--exclude-set").ToList();
        if (!includeMusic)
        {
            if (!excludeKinds.Contains("music", StringComparer.OrdinalIgnoreCase)) excludeKinds.Add("music");
            if (!excludeSets.Contains("s_bgm_*", StringComparer.OrdinalIgnoreCase)) excludeSets.Add("s_bgm_*");
        }
        else excludeKinds.RemoveAll(kind => kind.Equals("music", StringComparison.OrdinalIgnoreCase));
        var languages = arguments.Texts("--language");
        var request = new ZoneKitRequest
        {
            Zones = arguments.Numbers("--zone"),
            Maps = arguments.Texts("--map"),
            Characters = arguments.Texts("--character"),
            Families = arguments.Texts("--family"),
            PlacedFamilies = arguments.Flag("--placed-families"),
            SoundSets = arguments.Texts("--sound-set"),
            Videos = arguments.Texts("--video"),
            TextureFormat = arguments.TextureFormat(),
            Cutscenes = !arguments.Flag("--no-cutscenes"),
            CharacterMeshes = !arguments.Flag("--no-characters"),
            Animations = !arguments.Flag("--no-animations"),
            Effects = !arguments.Flag("--no-effects"),
            Sounds = !arguments.Flag("--no-sounds"),
            SoundsAsWav = arguments.Choice("--sound-format", "wav", "wem") == "wav",
            Languages = languages.Count == 0 ? ["en"] : languages.Contains("none", StringComparer.OrdinalIgnoreCase) ? [] : languages,
            ExcludeSoundKinds = excludeKinds,
            ExcludeSoundSets = excludeSets,
            Centimetres = arguments.Flag("--centimetres"),
            MinimumFreeBytes = (long)((arguments.Number("--min-free-gb") ?? 2) * (1L << 30)),
        };
        if (request.Zones.Count == 0 && request.Maps.Count == 0) throw new ExportUsageException("Say which zone or map: --zone ID (one or more) or --map LEVEL.");

        if (arguments.Flag("--plan"))
        {
            var maps = ZoneSceneExportCommand.Maps(arguments, cancellationToken);
            var placed = maps.SelectMany(map => ZoneKitPlanner.PlacedSkeletalMeshes(arguments.Game, map, cancellationToken))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var families = request.PlacedFamilies
                ? request.Families.Concat(placed.Select(key => key[..Math.Max(0, key.IndexOf('.'))]).Select(ZoneKitPlanner.Family).OfType<string>()).ToArray()
                : request.Families;
            var plan = ZoneKitPlanner.Plan(arguments.Game, maps, placed, request.Characters, families, request.SoundSets, cancellationToken: cancellationToken);
            arguments.WriteJson(new
            {
                maps = maps.Select(map => new { map.Name, zones = map.ZoneIds, levels = map.Levels.Count }),
                placedCharacterMeshes = placed,
                characters = plan.Characters,
                effectPackages = plan.EffectPackages,
                skillFiles = plan.ActionFiles,
                soundSets = plan.SoundSets,
                soundSetsLeftOut = plan.SoundSets.Where(set => SoundSetExporter.MatchesAny(set, request.ExcludeSoundSets)).ToArray(),
                plan.Notes,
            });
            return 0;
        }

        var result = await ZoneKitExporter.ExportAsync(arguments.Game, arguments.OutputFolder(), request, arguments.Progress(), cancellationToken).ConfigureAwait(false);
        if (arguments.Json) arguments.WriteJson(result);
        else
        {
            Console.WriteLine($"Zone kit: {result.Files:N0} file(s), {result.Bytes / (1024d * 1024):N1} MB in {result.Folder} ({result.Seconds:N0} s)");
            foreach (var step in result.Steps)
                Console.WriteLine($"  {step.Status,-7} {step.Name}: {step.Files:N0} new file(s), {step.Seconds:N1} s" + (step.Detail is null ? string.Empty : $" - {step.Detail}"));
            if (result.Skipped > 0) Console.WriteLine($"  Left out: {result.Skipped:N0} (each with its reason in {ExportManifest.FileName})");
            if (result.Failures > 0) Console.Error.WriteLine($"{result.Failures:N0} step(s) failed; run the same command again to retry them.");
        }
        return result.Failures > 0 ? 1 : 0;
    }
}
