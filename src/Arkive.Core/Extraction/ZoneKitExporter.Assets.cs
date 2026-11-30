namespace Arkive.Core.Extraction;

public static partial class ZoneKitExporter
{
    // The steps after the maps: characters, animations, effects, cutscenes, sounds and videos.
    private static async Task RunAssetStepsAsync(KitContext context, Func<string, Func<Task<string?>>, Task> step, CancellationToken cancellationToken)
    {
        var plan = context.Plan!;
        var game = context.Game;
        var manifest = context.Manifest;
        var request = context.Request;

        // A package named x_ani is saved with x when x is taken too.
        var characters = plan.Characters.Where(alias => !(alias.EndsWith("_ani", StringComparison.Ordinal) && plan.Characters.Contains(alias[..^4]))).ToArray();
        if (request.CharacterMeshes || request.Animations)
        {
            foreach (var package in characters)
            {
                await step($"Character {package}", async () =>
                {
                    var result = await CharacterKitExport.ExportAsync(game, manifest, new CharacterKitRequest
                    {
                        Package = package,
                        Animations = request.Animations,
                        AnimationGltf = request.Animations,
                    }, context.Progress, cancellationToken).ConfigureAwait(false);
                    if (!request.CharacterMeshes && result.Meshes.Count > 0) { }
                    var text = $"{result.Meshes.Count(mesh => mesh.Gltf.Count > 0):N0} meshes, {result.Animations?.Sets.Count ?? 0:N0} animation sets";
                    if (result.Failures > 0) throw new InvalidDataException($"{text}; {result.Failures:N0} parts were not written (see the left-out list).");
                    return text;
                }).ConfigureAwait(false);
            }
        }

        // Cast members set in the map whose package is not taken whole: just their meshes and the animation sets the map gives them.
        var taken = new HashSet<string>(characters, StringComparer.OrdinalIgnoreCase);
        var placedMeshes = context.Placed.Where(key => !taken.Contains(key[..Math.Max(0, key.IndexOf('.'))])).ToArray();
        if (request.CharacterMeshes && placedMeshes.Length > 0)
        {
            await step("Placed characters", async () =>
            {
                var meshes = await CharacterKitExport.ExportMeshesAsync(game, manifest, placedMeshes, context.Progress, cancellationToken).ConfigureAwait(false);
                var missing = meshes.Count(mesh => mesh.Gltf.Count == 0);
                var text = $"{meshes.Count - missing:N0} of {placedMeshes.Length:N0} meshes";
                if (missing > 0) throw new InvalidDataException($"{text}; {missing:N0} were not written (see the left-out list).");
                return text;
            }).ConfigureAwait(false);
        }
        var placedSets = context.MapResults.SelectMany(result => result.References).Where(reference => reference.Role == "animSet")
            .Select(reference => reference.Target.Key).Concat(context.Cast.AnimSets).Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(key => !taken.Contains(key[..Math.Max(0, key.IndexOf('.'))]) && !taken.Contains(key[..Math.Max(0, key.IndexOf('.'))] + "_ani"))
            .ToArray();
        if (request.Animations && placedSets.Length > 0)
        {
            await step("Placed characters' animations", async () =>
            {
                var result = await AnimationExport.ExportAsync(game, manifest, new AnimationExportRequest { Sets = placedSets, Gltf = true }, context.Progress,
                    cancellationToken).ConfigureAwait(false);
                var text = $"{result.Sets.Count(set => set.Psa is not null):N0} of {placedSets.Length:N0} animation sets";
                if (result.Failures > 0) throw new InvalidDataException($"{text}; {result.Failures:N0} were not written (see the left-out list).");
                return text;
            }).ConfigureAwait(false);
        }

        var skillSounds = new List<string>();
        if (request.Effects)
        {
            var placedSystems = context.MapResults.SelectMany(result => result.References).Where(reference => reference.Role == "template")
                .Select(reference => reference.Target.Key).Concat(context.Cast.ParticleSystems).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (placedSystems.Length > 0)
            {
                await step("Effects placed in the map and cutscenes", async () =>
                {
                    var result = await EffectExport.ExportPlacedAsync(game, manifest, context.Textures, placedSystems, request.TextureFormat, context.Progress,
                        cancellationToken).ConfigureAwait(false);
                    return Describe(result);
                }).ConfigureAwait(false);
            }
            if (plan.EffectPackages.Count > 0 || plan.ActionFiles.Count > 0)
            {
                await step("Character effects and skills", async () =>
                {
                    var result = await EffectExport.ExportAsync(game, manifest, context.Textures, new EffectExportRequest
                    {
                        Packages = plan.EffectPackages,
                        Actions = plan.ActionFiles,
                    }, request.TextureFormat, context.Progress, cancellationToken).ConfigureAwait(false);
                    skillSounds.AddRange(result.SoundEvents);
                    return Describe(result);
                }).ConfigureAwait(false);
            }
        }

        // The sound sets the skills play from, besides those the packages import.
        var soundSets = plan.SoundSets.Concat(skillSounds.Select(key => key[..Math.Max(0, key.IndexOf('.'))].ToLowerInvariant())
                .Where(set => set.Length > 0 && game.PackageFile(set) is not null))
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).ToArray();
        if (soundSets.Length > plan.SoundSets.Count) manifest.Fact("soundSetsFromSkills", string.Join(", ", soundSets.Except(plan.SoundSets, StringComparer.OrdinalIgnoreCase)));
        if (request.Sounds && soundSets.Length > 0)
        {
            await step("Sound sets", async () =>
            {
                var excluded = SoundKinds.None;
                foreach (var kind in request.ExcludeSoundKinds)
                    excluded |= kind.ToLowerInvariant() switch
                    {
                        "music" => SoundKinds.Music,
                        "voice" => SoundKinds.Voice,
                        "effects" or "effect" => SoundKinds.Effects,
                        _ => throw new ArgumentException($"There is no kind of sound called {kind}; use music, voice or effects."),
                    };
                var result = await SoundSetExporter.ExportAsync(game, manifest, new SoundSetExportRequest
                {
                    Sets = soundSets,
                    Format = request.SoundsAsWav ? SoundExportFormat.Wav : SoundExportFormat.Wem,
                    Languages = request.Languages,
                    ExcludeKinds = excluded,
                    ExcludeSets = request.ExcludeSoundSets,
                }, context.Progress, cancellationToken).ConfigureAwait(false);
                var text = $"{result.Sets - result.SetsLeftOut:N0} sets ({result.SetsLeftOut:N0} left out), {result.Clips:N0} clips ({result.ClipsLeftOut:N0} left out)";
                if (result.Failures > 0) throw new InvalidDataException($"{text}; {result.Failures:N0} clips failed (see the left-out list).");
                return text;
            }).ConfigureAwait(false);
        }

        if (request.Videos.Count > 0)
        {
            await step("Videos", async () =>
            {
                var result = await VideoExporter.ExportAsync(game.EfGameDirectory, manifest, request.Videos, context.Progress, cancellationToken).ConfigureAwait(false);
                var text = $"{result.Written + result.Kept:N0} videos ({result.NoKey:N0} without a key)";
                if (result.Failures > 0) throw new InvalidDataException($"{text}; {result.Failures:N0} failed (see the left-out list).");
                return text;
            }).ConfigureAwait(false);
        }
    }

    private static string Describe(EffectExportResult result)
    {
        var text = $"{result.Systems.Count:N0} effects, {result.Skills.Count:N0} skill tables, {result.Materials.Count:N0} materials, {result.Textures.Count:N0} textures, {result.Meshes.Count:N0} meshes";
        if (result.Problems.Count > 0) throw new InvalidDataException($"{text}; problems: {string.Join("; ", result.Problems.Take(5))}");
        return result.NotFound.Count > 0 ? $"{text}; {result.NotFound.Count:N0} not found (see the left-out list)" : text;
    }
}
