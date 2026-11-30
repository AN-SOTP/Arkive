using Arkive.Core.Extraction;

/// <summary>
/// export-cutscenes: the cutscenes (Matinee sequences) of levels as JSON (groups, the actors they drive, every track
/// with its keys) and glTF (those actors and their movement, cameras as glTF cameras), with the meshes and
/// animations they use listed for the exports that save those.
/// </summary>
internal static class CutsceneExportCommand
{
    public const string Name = "export-cutscenes";
    public const string Usage =
        "export-cutscenes <Packages-directory> --out DIR (--zone ID ... | --map LEVEL ... | --level NAME ...) [--no-gltf] [--samples N] [--json]" +
        "   (each cutscene as JSON with every track and key, and its actors' movement as glTF in metres with Y up; --samples is readings a second, 30 by default)";

    public static async Task<int> RunAsync(ExportArguments arguments, CancellationToken cancellationToken)
    {
        var request = new CutsceneExportRequest
        {
            ZoneIds = arguments.Numbers("--zone"),
            Maps = arguments.Texts("--map"),
            Levels = arguments.Texts("--level"),
            Gltf = !arguments.Flag("--no-gltf"),
            SamplesPerSecond = arguments.Number("--samples") ?? 30,
        };
        if (request.ZoneIds.Count == 0 && request.Maps.Count == 0 && request.Levels.Count == 0)
            throw new ExportUsageException("Say which cutscenes: --zone ID, --map LEVEL or --level NAME (each one or more).");
        if (request.SamplesPerSecond is < 1 or > 240) throw new ExportUsageException("--samples must be from 1 to 240.");
        var manifest = new ExportManifest(arguments.OutputFolder());
        var result = await CutsceneExporter.ExportAsync(arguments.Game, manifest, request, arguments.Progress(), cancellationToken).ConfigureAwait(false);
        var notes = new List<string>
        {
            $"{result.LevelsLooked.Count:N0} level(s) looked through, {result.Levels.Count:N0} with cutscenes: {result.Matinees:N0} cutscene(s), {result.Groups:N0} group(s), " +
            $"{result.Tracks:N0} track(s) ({result.DecodedTracks:N0} read in full), {result.Cameras:N0} camera(s), {result.AnimatedActors:N0} moving actor(s); {result.Seconds:N1} s",
            $"They use {result.Cast.SkeletalMeshes.Count:N0} skeletal mesh(es), {result.Cast.StaticMeshes.Count:N0} static mesh(es), {result.Cast.AnimSets.Count:N0} animation set(s), " +
            $"{result.Cast.AnimSequences.Count:N0} animation(s) ({result.Cast.AnimSequences.Count(item => item.Object is null):N0} not found in their sets), " +
            $"{result.Cast.SoundEvents.Count:N0} sound event(s), {result.Cast.ParticleSystems.Count:N0} effect(s)",
        };
        foreach (var problem in result.Problems.Take(10)) notes.Add("problem: " + problem);
        if (arguments.Json)
        {
            manifest.Save();
            arguments.WriteJson(result);
            return result.Problems.Count > 0 ? 1 : 0;
        }
        return arguments.Finish("Cutscene export", manifest, result.Problems.Count, notes);
    }
}
