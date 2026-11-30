using Arkive.Core.Extraction;

/// <summary>
/// export-zone-scene: a map's layout as a glTF scene with a list of every placement, its terrain (mesh, heights and
/// layer weights) and its lights, fog and colour settings.
/// </summary>
internal static class ZoneSceneExportCommand
{
    public const string Name = "export-zone-scene";
    public const string Usage =
        "export-zone-scene <Packages-directory> --out DIR (--zone ID ... | --map LEVEL ...) [--no-cutscenes] [--no-textures] [--no-terrain] " +
        "[--no-cubemaps] [--all-textures dds|png|tga] [--centimetres] [--json]" +
        "   (a map's layout as glTF in metres with Y up, its terrain and its lighting; --map takes a persistent level such as lv_x_ps or lv_x)";

    public static async Task<int> RunAsync(ExportArguments arguments, CancellationToken cancellationToken)
    {
        var maps = Maps(arguments, cancellationToken);
        var manifest = new ExportManifest(arguments.OutputFolder());
        var options = new ZoneExportOptions
        {
            Cutscenes = !arguments.Flag("--no-cutscenes"),
            MaterialTextures = !arguments.Flag("--no-textures"),
            Terrain = !arguments.Flag("--no-terrain"),
            Cubemaps = !arguments.Flag("--no-cubemaps"),
            Centimetres = arguments.Flag("--centimetres"),
            AllTextures = arguments.Text("--all-textures") is null ? null : arguments.TextureFormat("--all-textures"),
        };
        var failures = 0;
        var notes = new List<string>();
        foreach (var map in maps)
        {
            var result = await ZoneExporter.ExportAsync(arguments.Game, map, manifest, options, arguments.Progress(), cancellationToken).ConfigureAwait(false);
            notes.Add(Describe(result));
            foreach (var problem in result.Problems.Take(10)) notes.Add($"  scene problem: {problem}");
            if (result.Problems.Count > 0) failures++;
        }
        return arguments.Finish("Map export", manifest, failures, notes);
    }

    /// <summary>The maps a command line names with --zone and --map.</summary>
    public static IReadOnlyList<ZoneLevelSet> Maps(ExportArguments arguments, CancellationToken cancellationToken)
    {
        var zones = arguments.Numbers("--zone");
        var levels = arguments.Texts("--map");
        if (zones.Length == 0 && levels.Count == 0) throw new ExportUsageException("Say which map: --zone ID (one or more) or --map LEVEL.");
        var maps = new List<ZoneLevelSet>();
        if (zones.Length > 0) maps.AddRange(ZoneLevels.ForZones(arguments.Game, zones, cancellationToken));
        foreach (var level in levels) maps.Add(ZoneLevels.ForMap(arguments.Game, level));
        return maps.DistinctBy(map => map.Name).ToArray();
    }

    public static string Describe(ZoneExportResult result)
    {
        var placed = string.Join(", ", result.Placed.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => $"{pair.Value:N0} {pair.Key}"));
        return $"{result.Name}: {result.Levels:N0} level(s), {result.Placements:N0} mesh placement(s) of {result.Meshes:N0} mesh(es)" +
               (result.UnreadMeshes > 0 ? $" ({result.UnreadMeshes:N0} more could not be read)" : string.Empty) +
               $", {result.Materials:N0} material(s), {result.Textures:N0} picture(s), {result.TerrainSquares:N0} terrain square(s), {result.Cubemaps:N0} cube map(s)" +
               (result.NamedTextures > 0 ? $", {result.NamedTextures:N0} material picture(s) in the chosen format" : string.Empty) + $"; also {placed}; {result.Seconds:N1} s";
    }
}
