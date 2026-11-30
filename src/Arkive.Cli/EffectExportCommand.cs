using Arkive.Core.Extraction;

/// <summary>
/// export-effects: particle systems as a data dump (one JSON file per system with every emitter, detail level, module,
/// property and distribution), the materials, textures and meshes they use, and skill action files as tables of when
/// each effect plays. For rebuilding effects by hand in another tool; not a playable effect.
/// </summary>
internal static class EffectExportCommand
{
    public const string Name = "export-effects";
    public const string Usage =
        "export-effects <Packages-directory> --out DIR (--package NAME ... | --system PACKAGE.OBJECT ... | --skills ACTION ...) " +
        "[--textures dds|png|tga] [--no-textures] [--no-meshes] [--no-projectiles] [--skills-only] [--json]" +
        "   (particle systems as JSON data for rebuilding by hand; --skills reads XmlData/Action/ACTION.loa and saves the systems it plays unless --skills-only)";

    public static async Task<int> RunAsync(ExportArguments arguments, CancellationToken cancellationToken)
    {
        var request = new EffectExportRequest
        {
            Packages = arguments.Texts("--package"),
            Systems = arguments.Texts("--system"),
            Actions = arguments.Texts("--skills"),
            SystemsOfActions = !arguments.Flag("--skills-only"),
            Projectiles = !arguments.Flag("--no-projectiles"),
            Textures = !arguments.Flag("--no-textures"),
            Meshes = !arguments.Flag("--no-meshes"),
        };
        if (request.Packages.Count == 0 && request.Systems.Count == 0 && request.Actions.Count == 0)
            throw new ExportUsageException("Say what to export: --package NAME, --system PACKAGE.OBJECT or --skills ACTION (each may be given several times).");
        var format = arguments.TextureFormat();
        var manifest = new ExportManifest(arguments.OutputFolder());
        var game = arguments.Game;
        var textures = new ExportTextures(manifest, game.Protection, game.Tool);
        var result = await EffectExport.ExportAsync(game, manifest, textures, request, format, arguments.Progress(), cancellationToken).ConfigureAwait(false);
        return arguments.Finish("Effect export", manifest, result.Problems.Count, Describe(result));
    }

    public static IReadOnlyList<string> Describe(EffectExportResult result)
    {
        var notes = new List<string>
        {
            $"{result.Systems.Count:N0} effect file(s), particle systems and trail notifies ({result.Systems.Count(system => system.Reused):N0} already saved): " +
            $"{result.Systems.Sum(system => system.Emitters):N0} emitter(s), {result.Systems.Sum(system => system.LodLevels):N0} detail level(s), " +
            $"{result.Systems.Sum(system => system.Modules):N0} module(s), {result.Systems.Sum(system => system.Distributions):N0} distribution(s); " +
            $"{result.Systems.Sum(system => system.RawProperties):N0} of {result.Systems.Sum(system => system.Properties + system.RawProperties):N0} properties kept as raw bytes",
            $"{result.Materials.Count:N0} material(s), {result.Textures.Count:N0} texture(s), {result.Meshes.Count:N0} mesh(es); {result.Seconds:N1} s",
            "A data dump for rebuilding effects by hand, not a playable effect: see effects/README.txt.",
        };
        foreach (var skills in result.Skills)
            notes.Add($"skills {skills.Action}: {skills.Skills:N0} skill(s) playing {skills.Systems:N0} system(s), {skills.Projectiles:N0} projectile(s), {skills.SoundEvents.Count:N0} sound event(s) -> {skills.File}");
        if (result.NotFound.Count > 0) notes.Add($"Not in the game: {string.Join(", ", result.NotFound.Take(12))}{(result.NotFound.Count > 12 ? ", …" : string.Empty)}");
        foreach (var problem in result.Problems.Take(10)) notes.Add("problem: " + problem);
        return notes;
    }
}
