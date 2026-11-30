using System.Diagnostics;
using System.Text.Json.Nodes;

namespace Arkive.Core.Extraction;

/// <summary>What a zone kit gathers. Everything is on unless turned off; music is left out unless asked for.</summary>
public sealed record ZoneKitRequest
{
    /// <summary>Game zones by number; zones that share their levels make one map.</summary>
    public IReadOnlyList<long> Zones { get; init; } = [];

    /// <summary>Maps by their persistent level (lv_x_ps or lv_x).</summary>
    public IReadOnlyList<string> Maps { get; init; } = [];

    /// <summary>Character packages to take whole (a boss's body, weapons, animations), besides those the map sets.</summary>
    public IReadOnlyList<string> Characters { get; init; } = [];

    /// <summary>Character families (mn_xxxx_00 is family xxxx) whose every package is taken, with their effects and skills.</summary>
    public IReadOnlyList<string> Families { get; init; } = [];

    /// <summary>Also take the whole family of every character the map's levels set (mn_xxxx_*), not only the meshes placed.</summary>
    public bool PlacedFamilies { get; init; }

    /// <summary>Sound sets to take besides those the map's packages play from.</summary>
    public IReadOnlyList<string> SoundSets { get; init; } = [];

    /// <summary>Videos (EFGame\Movies names without .ipk) to take.</summary>
    public IReadOnlyList<string> Videos { get; init; } = [];

    /// <summary>The format of every texture (the scene itself always shows .png).</summary>
    public ExportTextureFormat TextureFormat { get; init; } = ExportTextureFormat.Dds;

    public bool Cutscenes { get; init; } = true;
    public bool CharacterMeshes { get; init; } = true;
    public bool Animations { get; init; } = true;
    public bool Effects { get; init; } = true;
    public bool Sounds { get; init; } = true;

    /// <summary>Sounds as decoded .wav (true) or the game's own .wem (false).</summary>
    public bool SoundsAsWav { get; init; } = true;

    /// <summary>Spoken-line languages to take (en, ko, es); empty takes only the sounds that have no language.</summary>
    public IReadOnlyList<string> Languages { get; init; } = ["en"];

    /// <summary>Kinds of sound to leave out (music by default).</summary>
    public IReadOnlyList<string> ExcludeSoundKinds { get; init; } = ["music"];

    /// <summary>Sound sets to leave out, by name or with * as a wildcard (s_bgm_* by default).</summary>
    public IReadOnlyList<string> ExcludeSoundSets { get; init; } = ["s_bgm_*"];

    /// <summary>The map scene in centimetres instead of metres.</summary>
    public bool Centimetres { get; init; }

    /// <summary>The export refuses to start, and stops between steps, when the drive has less free space than this.</summary>
    public long MinimumFreeBytes { get; init; } = 2L << 30;
}

/// <summary>One step of a zone kit and how it went.</summary>
public sealed record ZoneKitStep(string Name, string Status, int Files, double Seconds, string? Detail);

/// <summary>What a zone kit export did.</summary>
public sealed record ZoneKitResult(string Folder, IReadOnlyList<ZoneKitStep> Steps, int Files, long Bytes, int Skipped, int Failures, double Seconds,
    string Manifest, string Summary);

/// <summary>
/// Gathers everything a zone uses into one folder: the map (scene, terrain, lights, cube maps, every texture once),
/// the characters it sets and those asked for (meshes and animations), effects, cutscenes, sound sets and videos.
/// Every file is listed in <c>arkive-export.json</c> with the game object it came from, and everything left out with
/// the reason; <c>zone-kit.json</c> says what each step did. Run again on the same folder, it skips files that are
/// already there unchanged. It only reads the game's files and never writes outside its folder.
/// </summary>
public static partial class ZoneKitExporter
{
    public const string SummaryFile = "zone-kit.json";

    public static async Task<ZoneKitResult> ExportAsync(ExportGame game, string folder, ZoneKitRequest request, IProgress<ExportProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var watch = Stopwatch.StartNew();
        var root = Path.GetFullPath(folder);
        ExportManifest.RequireFreeSpace(root, request.MinimumFreeBytes);
        var manifest = new ExportManifest(root);
        var steps = new List<ZoneKitStep>();
        var context = new KitContext(game, manifest, request, progress);

        async Task Step(string name, Func<Task<string?>> run)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var started = watch.Elapsed.TotalSeconds;
            var before = manifest.Files.Count;
            try
            {
                ExportManifest.RequireFreeSpace(root, Math.Min(request.MinimumFreeBytes, 512L << 20));
                var detail = await run().ConfigureAwait(false);
                steps.Add(new ZoneKitStep(name, "done", manifest.Files.Count - before, Math.Round(watch.Elapsed.TotalSeconds - started, 1), detail));
            }
            catch (OperationCanceledException)
            {
                steps.Add(new ZoneKitStep(name, "stopped", manifest.Files.Count - before, Math.Round(watch.Elapsed.TotalSeconds - started, 1), null));
                Save(manifest, request, context, steps, watch);
                throw;
            }
            catch (Exception exception) when (IsStepFailure(exception))
            {
                steps.Add(new ZoneKitStep(name, "failed", manifest.Files.Count - before, Math.Round(watch.Elapsed.TotalSeconds - started, 1), exception.Message));
            }
            manifest.Save();
        }

        var maps = new List<ZoneLevelSet>();
        if (request.Zones.Count > 0) maps.AddRange(ZoneLevels.ForZones(game, request.Zones, cancellationToken));
        maps.AddRange(request.Maps.Select(level => ZoneLevels.ForMap(game, level)));
        maps = maps.DistinctBy(map => map.Name).ToList();
        if (maps.Count == 0) throw new ArgumentException("Say which zone or map to export.");
        manifest.Fact("kind", "zone kit");
        manifest.Fact("maps", string.Join(", ", maps.Select(map => map.Name)));

        foreach (var map in maps)
        {
            await Step($"Map {map.Name}", async () =>
            {
                var result = await ZoneExporter.ExportAsync(game, map, manifest, new ZoneExportOptions
                {
                    Cutscenes = request.Cutscenes,
                    AllTextures = request.TextureFormat,
                    Centimetres = request.Centimetres,
                }, progress, cancellationToken).ConfigureAwait(false);
                context.MapResults.Add(result);
                if (result.Problems.Count > 0) throw new InvalidDataException($"The scene of {map.Name} has problems: {string.Join("; ", result.Problems.Take(5))}");
                return ZoneExportDescription(result);
            }).ConfigureAwait(false);
        }

        if (request.Cutscenes)
        {
            await Step("Cutscenes", async () =>
            {
                var result = await CutsceneExporter.ExportAsync(game, manifest, new CutsceneExportRequest { ZoneIds = request.Zones, Maps = request.Maps },
                    progress, cancellationToken).ConfigureAwait(false);
                context.Cast = result.Cast;
                var text = $"{result.Matinees:N0} cutscenes, {result.Groups:N0} groups, {result.Tracks:N0} tracks, {result.Cameras:N0} cameras";
                if (result.Problems.Count > 0) throw new InvalidDataException($"{text}; problems: {string.Join("; ", result.Problems.Take(5))}");
                return text;
            }).ConfigureAwait(false);
        }

        var placed = context.MapResults.SelectMany(result => result.References).Where(reference => reference.Role == "skeletalMesh")
            .Select(reference => reference.Target.Key).Concat(context.Cast.SkeletalMeshes).Select(key => key.ToLowerInvariant())
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        // A cutscene's sound events live in their sound set's package.
        var soundSets = request.SoundSets.Concat(context.Cast.SoundEvents.Select(key => key[..Math.Max(0, key.IndexOf('.'))]).Where(set => set.Length > 0))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var families = request.PlacedFamilies
            ? request.Families.Concat(placed.Select(key => key[..Math.Max(0, key.IndexOf('.'))]).Select(ZoneKitPlanner.Family).OfType<string>()).ToArray()
            : request.Families;
        context.Placed = placed;
        context.Plan = ZoneKitPlanner.Plan(game, maps, placed, request.Characters, families, soundSets, cancellationToken: cancellationToken);

        await RunAssetStepsAsync(context, Step, cancellationToken).ConfigureAwait(false);

        return Save(manifest, request, context, steps, watch);
    }

    /// <summary>What a map step did, in a line.</summary>
    public static string ZoneExportDescription(ZoneExportResult result) =>
        $"{result.Placements:N0} mesh placements of {result.Meshes:N0} meshes, {result.Materials:N0} materials, {result.Textures:N0} scene pictures, " +
        $"{result.NamedTextures:N0} material pictures, {result.TerrainSquares:N0} terrain squares, {result.Cubemaps:N0} cube maps";

    private static bool IsStepFailure(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException or InvalidOperationException or
            ArgumentException or System.Text.Json.JsonException or System.ComponentModel.Win32Exception or IndexOutOfRangeException;

    private static ZoneKitResult Save(ExportManifest manifest, ZoneKitRequest request, KitContext context, IReadOnlyList<ZoneKitStep> steps, Stopwatch watch)
    {
        var plan = context.Plan;
        var summary = new JsonObject
        {
            ["what"] = "A zone kit: everything one game zone uses, gathered by Arkive from the game's files. Every file is listed with the game object it came from in " +
                       ExportManifest.FileName + ", with everything left out and why.",
            ["madeAt"] = DateTimeOffset.UtcNow,
            ["request"] = System.Text.Json.JsonSerializer.SerializeToNode(request, ExportJson.Indented),
            ["maps"] = new JsonArray(context.MapResults.Select(result => (JsonNode)new JsonObject
            {
                ["name"] = result.Name,
                ["scene"] = result.SceneFile,
                ["summary"] = result.Folder + "/zone.json",
            }).ToArray()),
            ["plan"] = plan is null ? null : new JsonObject
            {
                ["characters"] = Strings(plan.Characters),
                ["effectPackages"] = Strings(plan.EffectPackages),
                ["skillFiles"] = Strings(plan.ActionFiles),
                ["soundSets"] = Strings(plan.SoundSets),
                ["notes"] = Strings(plan.Notes),
            },
            ["steps"] = System.Text.Json.JsonSerializer.SerializeToNode(steps, ExportJson.Indented),
            ["folders"] = new JsonObject
            {
                ["zones"] = "each map: its glTF scene, placements, objects, lighting and terrain",
                ["textures"] = "every texture once, by package and name",
                ["characters"] = "skeletal meshes (bodies, weapons) as glTF",
                ["animations"] = "animation sets as .psa (and glTF where asked)",
                ["effects"] = "particle effect data dumps and skill tables, for rebuilding effects by hand",
                ["cutscenes"] = "cutscene tracks as JSON and camera/actor movement as glTF",
                ["sounds"] = "sound sets: clips and their playing rules",
                ["videos"] = "videos as unscrambled Bink 2 (.bk2)",
            },
        };
        ExportJson.Write(manifest.PathOf(SummaryFile), summary);
        manifest.Add(SummaryFile, "summary", null);
        manifest.Save();
        var files = manifest.Files;
        return new ZoneKitResult(manifest.Root, steps, files.Count, files.Sum(file => file.Bytes), manifest.Skipped.Count,
            steps.Count(step => step.Status == "failed"), Math.Round(watch.Elapsed.TotalSeconds, 1), Path.Combine(manifest.Root, ExportManifest.FileName),
            Path.Combine(manifest.Root, SummaryFile));

        static JsonArray Strings(IEnumerable<string> values) => new(values.Select(value => (JsonNode)value).ToArray());
    }

    /// <summary>What the steps of one kit export share.</summary>
    private sealed class KitContext(ExportGame game, ExportManifest manifest, ZoneKitRequest request, IProgress<ExportProgress>? progress)
    {
        public ExportGame Game { get; } = game;
        public ExportManifest Manifest { get; } = manifest;
        public ZoneKitRequest Request { get; } = request;
        public IProgress<ExportProgress>? Progress { get; } = progress;
        public ExportTextures Textures { get; } = new(manifest, game.Protection, game.Tool);
        public List<ZoneExportResult> MapResults { get; } = [];
        public ZoneKitPlan? Plan { get; set; }
        public IReadOnlyList<string> Placed { get; set; } = [];
        public CutsceneCast Cast { get; set; } = CutsceneCast.Empty;
    }
}
