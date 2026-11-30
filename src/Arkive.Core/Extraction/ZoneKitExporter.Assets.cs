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
            .Select(reference => reference.Target.Key).Distinct(StringComparer.OrdinalIgnoreCase)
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
    }
}
