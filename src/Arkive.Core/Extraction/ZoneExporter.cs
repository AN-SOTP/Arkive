using System.Collections.Concurrent;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Arkive.Core.Assets;
using Arkive.Core.Discovery;
using Arkive.Core.Textures;

namespace Arkive.Core.Extraction;

/// <summary>What a map export writes.</summary>
public sealed record ZoneExportOptions
{
    /// <summary>The cutscene sets' pieces too (levels named scene). They are marked as such in the scene.</summary>
    public bool Cutscenes { get; init; } = true;

    /// <summary>The pictures the scene's materials show (colour, normal and glow), as .png beside the scene.</summary>
    public bool MaterialTextures { get; init; } = true;

    /// <summary>The terrain's height and layer pictures, and its mesh in the scene.</summary>
    public bool Terrain { get; init; } = true;

    /// <summary>
    /// Every picture the scene's materials name (not only colour, normal and glow), in this format; null leaves them
    /// out. The scene itself always shows .png pictures, which every 3D program reads.
    /// </summary>
    public ExportTextureFormat? AllTextures { get; init; }

    /// <summary>The environment cube maps the map's volumes and settings use, as six .png faces each (needs the external tool).</summary>
    public bool Cubemaps { get; init; } = true;

    /// <summary>
    /// The scene in the game's own units (centimetres) instead of metres: one root node scales the whole map by 100.
    /// Y stays up, as glTF asks.
    /// </summary>
    public bool Centimetres { get; init; }
}

/// <summary>What a map export wrote, and what else the map uses that another export can save.</summary>
public sealed record ZoneExportResult(string Name, string Folder, string SceneFile, int Levels, int UnreadLevels, int Placements, int Meshes,
    int UnreadMeshes, int Materials, int Textures, int TerrainSquares, IReadOnlyDictionary<string, int> Placed, IReadOnlyList<string> Files,
    IReadOnlyList<string> Problems, IReadOnlyList<string> MeshKeys, IReadOnlyList<ExportReference> MaterialTextures,
    IReadOnlyList<ZoneObjectReference> References, double Seconds, int Cubemaps = 0, int NamedTextures = 0);

/// <summary>
/// Saves a map: where every mesh stands as a glTF scene (each mesh stored once and placed many times, with its
/// materials' pictures), a plain list of every placement, the terrain (mesh, heights, layer weights), and the lights,
/// fog and colour settings.
/// </summary>
/// <remarks>
/// The scene is in metres with Y up, as glTF asks. The game works in centimetres with Z up: a game position
/// (x, y, z) is (x, z, y) / 100 in the scene, and a placement M becomes S·M·S with S swapping Y and Z. Every node
/// keeps the game's own 4x4 placement in its extras, and the placement list has both.
/// </remarks>
public static class ZoneExporter
{
    public const int FormatVersion = 2;
    private static readonly JsonSerializerOptions Indented = ExportJson.Indented;

    public static async Task<ZoneExportResult> ExportAsync(ExportGame game, ZoneLevelSet map, ExportManifest manifest, ZoneExportOptions? options = null,
        IProgress<ExportProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        options ??= new ZoneExportOptions();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var name = ExportManifest.SafeName(map.Name);
        var folder = $"zones/{name}";
        var summaryFile = $"{folder}/zone.json";
        var levels = map.Levels.Where(level => game.PackageFile(level) is not null && (options.Cutscenes || !map.IsCutscene(level))).ToArray();
        if (levels.Length == 0) throw new ArgumentException($"The game has none of the level packages of {map.Name}.");
        var inputs = $"v{FormatVersion}|{options}|" + string.Join(';', levels.Select(level =>
        {
            var file = new FileInfo(game.PackageFile(level)!);
            return $"{level}:{file.Length}:{file.LastWriteTimeUtc.Ticks}";
        }));
        var unit = "zone:" + name;
        if (manifest.UnitDone(unit, inputs) && manifest.Has(summaryFile) &&
            JsonSerializer.Deserialize<ZoneExportResult>(File.ReadAllText(manifest.PathOf(summaryFile)), Indented) is { } saved)
        {
            progress?.Report(new ExportProgress("Map", 1, 1, $"{map.Name} is already exported"));
            return saved;
        }

        // ---- What the levels place ----
        var contents = new ConcurrentBag<ZoneLevelContent>();
        var done = 0;
        var unreadLevels = 0;
        await Parallel.ForEachAsync(levels, Options(cancellationToken), (level, token) =>
        {
            try
            {
                using var package = game.OpenPackage(level);
                if (package is not null) contents.Add(ZoneLevelReader.Read(package, map.IsCutscene(level), token));
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or NotSupportedException or UnauthorizedAccessException)
            {
                Interlocked.Increment(ref unreadLevels);
                manifest.Skip(level, $"The level could not be read: {exception.Message}");
            }
            progress?.Report(new ExportProgress("Levels", Interlocked.Increment(ref done), levels.Length, level));
            return ValueTask.CompletedTask;
        }).ConfigureAwait(false);
        var ordered = contents.OrderBy(content => content.Level, StringComparer.Ordinal).ToArray();
        var placements = ordered.SelectMany(content => content.Placements).ToArray();
        var objects = ordered.SelectMany(content => content.Objects).ToArray();

        // ---- Meshes, each read once ----
        var meshKeys = placements.Select(placement => placement.Mesh).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).ToArray();
        var meshes = new ConcurrentDictionary<string, ZoneMesh>(StringComparer.OrdinalIgnoreCase);
        var unreadMeshes = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        done = 0;
        await Parallel.ForEachAsync(meshKeys.GroupBy(key => key[..key.IndexOf('.')], StringComparer.OrdinalIgnoreCase), Options(cancellationToken), (group, token) =>
        {
            foreach (var (key, mesh) in ZoneAssets.ReadMeshes(game, group.Key, group, unreadMeshes, token)) meshes[key] = mesh;
            progress?.Report(new ExportProgress("Meshes", Interlocked.Add(ref done, group.Count()), meshKeys.Length, group.Key));
            return ValueTask.CompletedTask;
        }).ConfigureAwait(false);
        foreach (var (key, reason) in unreadMeshes) manifest.Skip(key, reason);

        // ---- Terrain ----
        var textures = new ExportTextures(manifest, game.Protection, game.Tool);
        var terrain = options.Terrain
            ? await ReadTerrainAsync(game, ordered, textures, manifest, progress, cancellationToken).ConfigureAwait(false)
            : [];

        // ---- Materials and the pictures they show ----
        var materialKeys = placements.Where(placement => meshes.ContainsKey(placement.Mesh))
            .SelectMany(placement => Slots(placement, meshes[placement.Mesh]))
            .Concat(terrain.Select(tile => tile.Source.Material))
            .OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).ToArray();
        var materials = new ConcurrentDictionary<string, ZoneMaterial?>(StringComparer.OrdinalIgnoreCase);
        done = 0;
        await Parallel.ForEachAsync(materialKeys, Options(cancellationToken), (key, token) =>
        {
            try
            {
                materials[key] = ZoneAssets.ReadMaterial(game, key);
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or NotSupportedException or ArgumentException or
                                                  IndexOutOfRangeException)
            {
                materials[key] = null;
                manifest.Skip(key, $"The material could not be read: {exception.Message}");
            }
            progress?.Report(new ExportProgress("Materials", Interlocked.Increment(ref done), materialKeys.Length, key));
            return ValueTask.CompletedTask;
        }).ConfigureAwait(false);

        var pictures = new ConcurrentDictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var named = materials.Values.OfType<ZoneMaterial>().SelectMany(material => material.Textures.Values).DistinctBy(texture => texture.Key).ToArray();
        if (options.MaterialTextures)
        {
            var shown = materials.Values.OfType<ZoneMaterial>()
                .SelectMany(material => new[] { material.BaseColour, material.Normal, material.Emissive })
                .Concat(terrain.Select(tile => tile.Source.Material).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase)
                    .Select(key => materials.GetValueOrDefault(key)).OfType<ZoneMaterial>()
                    .SelectMany(material => material.Textures.Where(pair => pair.Key.EndsWith("_diffuse", StringComparison.OrdinalIgnoreCase)).Select(pair => (ExportReference?)pair.Value)))
                .OfType<ExportReference>().DistinctBy(texture => texture.Key).ToArray();
            done = 0;
            await Parallel.ForEachAsync(shown, Options(cancellationToken), async (texture, token) =>
            {
                pictures[texture.Key] = await textures.WriteAsync(game, texture, ExportTextureFormat.Png, token).ConfigureAwait(false);
                progress?.Report(new ExportProgress("Pictures", Interlocked.Increment(ref done), shown.Length, texture.Key));
            }).ConfigureAwait(false);
        }

        // ---- Lighting: colour tables as pictures ----
        var tables = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var table in objects.SelectMany(item => item.References).Where(reference => reference.Role == "lut").Select(reference => reference.Target)
                     .DistinctBy(target => target.Key))
            tables[table.Key] = await textures.WriteAsync(game, table, ExportTextureFormat.Png, cancellationToken).ConfigureAwait(false);
        var cubemaps = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        if (options.Cubemaps)
        {
            var wanted = objects.SelectMany(item => item.References).Where(reference => reference.Role == "cubemap").Select(reference => reference.Target)
                .DistinctBy(target => target.Key).ToArray();
            done = 0;
            foreach (var cube in wanted)
            {
                progress?.Report(new ExportProgress("Cube maps", ++done, wanted.Length, cube.Key));
                cubemaps[cube.Key] = await ZoneCubemaps.WriteAsync(game, manifest, cube, cancellationToken).ConfigureAwait(false);
            }
        }

        // ---- Every picture the materials name, in the format asked for ----
        var namedWritten = 0;
        if (options.AllTextures is { } format)
        {
            done = 0;
            await Parallel.ForEachAsync(named, Options(cancellationToken), async (texture, token) =>
            {
                if (await textures.WriteAsync(game, texture, format, token).ConfigureAwait(false) is not null) Interlocked.Increment(ref namedWritten);
                progress?.Report(new ExportProgress("Material pictures", Interlocked.Increment(ref done), named.Length, texture.Key));
            }).ConfigureAwait(false);
        }

        // ---- The scene ----
        progress?.Report(new ExportProgress("Scene", 0, 0, "Writing the scene"));
        var files = new List<string>();
        var sceneFile = $"{folder}/{name}.gltf";
        var conventions = new JsonObject
        {
            ["units"] = options.Centimetres ? "centimetres (the scene's one root node scales metres by 100)" : "metres",
            ["up"] = "+Y",
            ["handedness"] = "right-handed (glTF)",
            ["fromGame"] = "The game works in centimetres with Z up. A game position (x, y, z) is (x, z, y) / 100 here; a game placement M (rows: the placed X, Y and Z axes, then the position) is S·M·S here with S swapping Y and Z and the position divided by 100. Each node's extras.unrealMatrix is M as the game has it.",
        };
        var written = WriteScene(manifest.PathOf(sceneFile), map, ordered, meshes, materials, pictures, terrain, conventions, options.Centimetres);
        files.Add(sceneFile);
        if (written.HasBuffer) files.Add(Path.ChangeExtension(sceneFile, ".bin"));
        var problems = GltfCheck.File(manifest.PathOf(sceneFile), imagesMustExist: true).ToList();

        var placementFile = $"{folder}/placements.json";
        WritePlacements(manifest.PathOf(placementFile), map, placements, meshes, conventions);
        files.Add(placementFile);

        var lightingFile = $"{folder}/lighting.json";
        File.WriteAllText(manifest.PathOf(lightingFile), Lighting(map, objects, tables, cubemaps, conventions).ToJsonString(Indented), new UTF8Encoding(false));
        files.Add(lightingFile);

        var objectsFile = $"{folder}/objects.json";
        File.WriteAllText(manifest.PathOf(objectsFile), Objects(map, objects, conventions).ToJsonString(Indented), new UTF8Encoding(false));
        files.Add(objectsFile);

        if (terrain.Count > 0) files.AddRange(WriteTerrain(manifest, folder, map, terrain, materials, pictures, conventions));

        var result = new ZoneExportResult(map.Name, folder, sceneFile, levels.Length, unreadLevels, placements.Length, meshes.Count, unreadMeshes.Count,
            materials.Count(pair => pair.Value is not null), pictures.Count(pair => pair.Value is not null) + tables.Count(pair => pair.Value is not null),
            terrain.Count, objects.GroupBy(item => item.Kind).ToDictionary(group => group.Key, group => group.Count()), files, problems, meshKeys, named,
            objects.SelectMany(item => item.References).DistinctBy(reference => (reference.Role, reference.Target.Key)).ToArray(),
            Math.Round(watch.Elapsed.TotalSeconds, 1), cubemaps.Count(pair => pair.Value is not null), namedWritten);
        File.WriteAllText(manifest.PathOf(summaryFile), JsonSerializer.Serialize(result, Indented), new UTF8Encoding(false));
        files.Add(summaryFile);
        foreach (var file in files) manifest.Add(file, file.EndsWith(".gltf", StringComparison.Ordinal) || file.EndsWith(".bin", StringComparison.Ordinal) ? "scene" : "map", map.Name);
        if (problems.Count == 0) manifest.FinishUnit(unit, inputs, files);
        manifest.Save();
        return result;
    }

    private static ParallelOptions Options(CancellationToken cancellationToken) =>
        new() { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 1, 6), CancellationToken = cancellationToken };

    /// <summary>The material each section of a placed mesh is drawn with: the placement's own choice, else the mesh's.</summary>
    public static IReadOnlyList<string?> Slots(ZonePlacement placement, ZoneMesh mesh) =>
        mesh.Sections.Select((section, slot) => slot < placement.Materials.Count && placement.Materials[slot] is { } chosen ? chosen : section.Material).ToArray();

    // ---- Terrain reading ----

    private static async Task<IReadOnlyList<ZoneTerrainTile>> ReadTerrainAsync(ExportGame game, IReadOnlyList<ZoneLevelContent> contents, ExportTextures textures,
        ExportManifest manifest, IProgress<ExportProgress>? progress, CancellationToken cancellationToken)
    {
        var tiles = new List<ZoneTerrainTile>();
        var total = contents.Sum(content => content.Tiles.Count);
        var done = 0;
        foreach (var content in contents.Where(content => content.Tiles.Count > 0))
        {
            var path = game.PackageFile(content.Level)!;
            var catalog = game.Catalog(path);
            // Squares share their pictures, so each is decoded once. Height pictures are read opaque, as Arkive's 3D
            // map reads them; weight pictures keep a layer in each channel, alpha included, so they are read as they are.
            var decoded = new Dictionary<(int Export, bool Opaque), RgbaImage?>();
            async Task<RgbaImage?> PictureAsync(int export, bool opaque)
            {
                if (decoded.TryGetValue((export, opaque), out var known)) return known;
                if (export <= 0 || export > catalog.Exports.Count) return decoded[(export, opaque)] = null;
                var item = catalog.Exports[export - 1];
                var entry = new AssetCatalogEntry(export, item.ObjectName.Resolve(catalog.Names), item.ObjectName.Resolve(catalog.Names), "Texture2D",
                    AssetKind.Texture, item.SerialSize, item.SerialOffset);
                return decoded[(export, opaque)] = await textures.DecodeAsync(path, content.Level, entry, opaque, cancellationToken).ConfigureAwait(false);
            }
            foreach (var tile in content.Tiles)
            {
                cancellationToken.ThrowIfCancellationRequested();
                progress?.Report(new ExportProgress("Terrain", ++done, total, $"{content.Level}.{tile.Component}"));
                if (await PictureAsync(tile.HeightmapExport, opaque: true).ConfigureAwait(false) is not { } heightmap)
                {
                    manifest.Skip($"{content.Level}.{tile.Component}", "The terrain square's height picture could not be read.");
                    continue;
                }
                var layers = new List<(string, byte[])>();
                foreach (var (layer, texture, channel) in tile.Allocations)
                {
                    if (texture < tile.WeightmapExports.Count && await PictureAsync(tile.WeightmapExports[texture], opaque: false).ConfigureAwait(false) is { } weights)
                        layers.Add((layer, ZoneTerrain.Weights(tile, weights, channel)));
                    else manifest.Skip($"{content.Level}.{tile.Component}:{layer}", "The ground layer's weight picture could not be read.");
                }
                tiles.Add(new ZoneTerrainTile(tile, ZoneTerrain.Heights(tile, heightmap), layers));
            }
        }
        return tiles;
    }

    // ---- The glTF scene ----

    private sealed record MeshBuffers(int Position, int Normal, int Uv, int? LightmapUv, int?[] Sections);

    private static (bool HasBuffer, int Nodes) WriteScene(string path, ZoneLevelSet map, IReadOnlyList<ZoneLevelContent> contents,
        IReadOnlyDictionary<string, ZoneMesh> meshes, IReadOnlyDictionary<string, ZoneMaterial?> materials, IReadOnlyDictionary<string, string?> pictures,
        IReadOnlyList<ZoneTerrainTile> terrain, JsonObject conventions, bool centimetres)
    {
        using var gltf = GltfBuilder.ToFile(path);
        gltf.Generator = "Arkive map export";
        gltf.AssetExtras["what"] = "A game map: every mesh its levels place, lights, the terrain, and where effects, skeletal meshes, decals and sounds stand.";
        gltf.AssetExtras["map"] = map.Name;
        gltf.AssetExtras["conventions"] = conventions.DeepClone();
        gltf.AssetExtras["layers"] = "extras.layer of a piece: solid, sky (skies and painted backdrops), effect (glows, water, fog sheets), cutscene (a cinematic set).";
        gltf.AssetExtras["lights"] = "A light's intensity is the game's own brightness, which has no unit; scale it to taste. Its range is the game's radius in metres.";

        var materialIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        int MaterialOf(string? key)
        {
            key ??= "(no material)";
            if (materialIndex.TryGetValue(key, out var known)) return known;
            var pbr = new JsonObject { ["metallicFactor"] = 0, ["roughnessFactor"] = 0.85 };
            var material = new JsonObject { ["name"] = key, ["pbrMetallicRoughness"] = pbr };
            var extras = new JsonObject { ["source"] = key };
            if (materials.GetValueOrDefault(key) is { } info)
            {
                var tint = info.Tint;
                pbr["baseColorFactor"] = GltfBuilder.Numbers(Math.Clamp(tint.X, 0, 1), Math.Clamp(tint.Y, 0, 1), Math.Clamp(tint.Z, 0, 1), 1);
                if (Picture(info.BaseColour) is { } colour) pbr["baseColorTexture"] = new JsonObject { ["index"] = gltf.AddTexture(colour) };
                if (Picture(info.Normal) is { } normal) material["normalTexture"] = new JsonObject { ["index"] = gltf.AddTexture(normal) };
                if (Picture(info.Emissive) is { } glow)
                {
                    material["emissiveTexture"] = new JsonObject { ["index"] = gltf.AddTexture(glow) };
                    material["emissiveFactor"] = GltfBuilder.Numbers(1, 1, 1);
                }
                if (info.Blended) material["alphaMode"] = "BLEND";
                else if (info.CutOut)
                {
                    material["alphaMode"] = "MASK";
                    material["alphaCutoff"] = 0.5;
                }
                extras["parents"] = new JsonArray(info.Chain.Select(item => (JsonNode)item).ToArray());
                extras["tint"] = GltfBuilder.Numbers(tint.X, tint.Y, tint.Z);
                extras["textures"] = new JsonObject(info.Textures.Select(pair => KeyValuePair.Create(pair.Key, (JsonNode?)pair.Value.Key)));
                extras["vectors"] = new JsonObject(info.Vectors.Select(pair => KeyValuePair.Create(pair.Key, (JsonNode?)GltfBuilder.Numbers(pair.Value.X, pair.Value.Y, pair.Value.Z, pair.Value.W))));
                extras["scalars"] = new JsonObject(info.Scalars.Select(pair => KeyValuePair.Create(pair.Key, (JsonNode?)pair.Value)));
                extras["note"] = "Colour, normal and glow pictures are told from the others by their parameter names; every parameter the material sets is listed here.";
            }
            else
            {
                extras["note"] = "The material's settings were not read; it is shown plain.";
            }
            material["extras"] = extras;
            return materialIndex[key] = gltf.AddMaterial(material);

            string? Picture(ExportReference? texture) =>
                texture is not null && pictures.GetValueOrDefault(texture.Key) is { } relative ? "../../" + relative : null;
        }

        var buffers = new Dictionary<string, MeshBuffers>(StringComparer.OrdinalIgnoreCase);
        var variants = new Dictionary<string, int>(StringComparer.Ordinal);
        int? MeshOf(ZonePlacement placement)
        {
            if (!meshes.TryGetValue(placement.Mesh, out var mesh)) return null;
            var slots = Slots(placement, mesh);
            var variant = placement.Mesh + "\n" + string.Join('|', slots);
            if (variants.TryGetValue(variant, out var known)) return known;
            if (!buffers.TryGetValue(placement.Mesh, out var buffer))
            {
                var sections = new int?[mesh.Sections.Count];
                for (var index = 0; index < sections.Length; index++)
                {
                    var section = mesh.Sections[index];
                    if (section.IndexCount > 0 && section.FirstIndex >= 0 && section.FirstIndex + section.IndexCount <= mesh.Indices.Length)
                        sections[index] = gltf.AddIndices(mesh.Indices.AsSpan(section.FirstIndex, section.IndexCount));
                }
                buffers[placement.Mesh] = buffer = new MeshBuffers(
                    gltf.AddFloats(Floats(mesh.Positions), "VEC3", bounds: true, target: GltfBuilder.ArrayBuffer),
                    gltf.AddFloats(Floats(mesh.Normals.Select(Unit).ToArray()), "VEC3", target: GltfBuilder.ArrayBuffer),
                    gltf.AddFloats(Floats(mesh.Uvs), "VEC2", target: GltfBuilder.ArrayBuffer),
                    mesh.LightmapUvs is null ? null : gltf.AddFloats(Floats(mesh.LightmapUvs), "VEC2", target: GltfBuilder.ArrayBuffer),
                    sections);
            }
            var primitives = new JsonArray();
            for (var index = 0; index < mesh.Sections.Count; index++)
            {
                if (buffer.Sections[index] is not { } indices) continue;
                var attributes = new JsonObject { ["POSITION"] = buffer.Position, ["NORMAL"] = buffer.Normal, ["TEXCOORD_0"] = buffer.Uv };
                if (buffer.LightmapUv is { } second) attributes["TEXCOORD_1"] = second;
                primitives.Add(new JsonObject { ["attributes"] = attributes, ["indices"] = indices, ["material"] = MaterialOf(slots[index]) });
            }
            if (primitives.Count == 0) return null;
            return variants[variant] = gltf.AddMesh(new JsonObject
            {
                ["name"] = placement.Mesh,
                ["primitives"] = primitives,
                ["extras"] = new JsonObject { ["source"] = placement.Mesh, ["levelsOfDetailInGame"] = mesh.LevelsOfDetail, ["exported"] = "the most detailed" },
            });
        }

        var roots = new List<int>();
        foreach (var content in contents)
        {
            var children = new List<int>();
            foreach (var placement in content.Placements)
            {
                var node = new JsonObject
                {
                    ["name"] = placement.Mesh[(placement.Mesh.IndexOf('.') + 1)..],
                    ["matrix"] = GltfBuilder.Matrix(ZoneMapSceneBuilder.ToViewer(placement.Unreal)),
                };
                var extras = new JsonObject
                {
                    ["source"] = placement.Mesh,
                    ["layer"] = ZoneAssets.Layer(placement.Mesh, meshes.TryGetValue(placement.Mesh, out var placed) ? Slots(placement, placed) : placement.Materials, placement.Cutscene),
                    ["actor"] = placement.Actor,
                    ["component"] = placement.Component,
                    ["unrealMatrix"] = GltfBuilder.Matrix(placement.Unreal),
                };
                if (placement.Instance >= 0) extras["instance"] = placement.Instance;
                if (MeshOf(placement) is { } mesh) node["mesh"] = mesh;
                else extras["meshNotExported"] = true;
                node["extras"] = extras;
                children.Add(gltf.AddNode(node));
            }
            foreach (var item in content.Objects.Where(item => item.Unreal is not null && item.Kind is "light" or "emitter" or "skeletalMesh" or "decal" or "sound"))
            {
                var unreal = item.Unreal!.Value;
                var node = new JsonObject { ["name"] = $"{item.Kind}: {item.Actor ?? item.Name}" };
                var extras = new JsonObject
                {
                    ["kind"] = item.Kind,
                    ["class"] = item.Class,
                    ["actor"] = item.Actor,
                    ["actorClass"] = item.ActorClass,
                    ["unrealMatrix"] = GltfBuilder.Matrix(unreal),
                };
                foreach (var group in item.References.GroupBy(reference => reference.Role))
                    extras[group.Key] = group.Count() == 1 ? group.First().Target.Key : new JsonArray(group.Select(reference => (JsonNode)reference.Target.Key).ToArray());
                if (item.Hidden) extras["hidden"] = true;
                if (item.Kind == "light" && LightOf(item) is { } light)
                {
                    // A glTF light shines along its node's -Z; the game's shines along its actor's X.
                    node["matrix"] = GltfBuilder.Matrix(Matrix4x4.CreateRotationY(-MathF.PI / 2) * Rigid(ZoneMapSceneBuilder.ToViewer(unreal)));
                    node["extensions"] = gltf.AddLight(light);
                }
                else
                {
                    node["matrix"] = GltfBuilder.Matrix(ZoneMapSceneBuilder.ToViewer(unreal));
                }
                node["extras"] = extras;
                children.Add(gltf.AddNode(node));
            }
            if (children.Count == 0) continue;
            roots.Add(gltf.AddNode(new JsonObject
            {
                ["name"] = content.Level,
                ["children"] = new JsonArray(children.Select(child => (JsonNode)child).ToArray()),
                ["extras"] = new JsonObject { ["level"] = content.Level, ["cutscene"] = content.Cutscene },
            }));
        }

        if (terrain.Count > 0)
        {
            var grids = terrain.GroupBy(tile => (tile.Source.Level, tile.Source.Actor)).ToDictionary(group => group.Key, group => ZoneTerrain.Merge(group.ToArray()));
            var squares = new List<int>();
            foreach (var tile in terrain)
            {
                var grid = grids[(tile.Source.Level, tile.Source.Actor)];
                var positions = ZoneTerrain.Positions(tile);
                var indices = ZoneTerrain.Indices(tile.Source.Quads);
                var size = tile.Size;
                var uvs = new float[size * size * 2];
                for (var y = 0; y < size; y++)
                    for (var x = 0; x < size; x++)
                    {
                        // Across the whole landscape, so its height and weight pictures lie on the mesh as they are.
                        uvs[(y * size + x) * 2] = (tile.Source.SectionBaseX - grid.OriginX + x) / (float)Math.Max(1, grid.Width - 1);
                        uvs[(y * size + x) * 2 + 1] = (tile.Source.SectionBaseY - grid.OriginY + y) / (float)Math.Max(1, grid.Height - 1);
                    }
                var mesh = gltf.AddMesh(new JsonObject
                {
                    ["name"] = $"terrain {tile.Source.Component}",
                    ["primitives"] = new JsonArray(new JsonObject
                    {
                        ["attributes"] = new JsonObject
                        {
                            ["POSITION"] = gltf.AddFloats(Floats(positions), "VEC3", bounds: true, target: GltfBuilder.ArrayBuffer),
                            ["NORMAL"] = gltf.AddFloats(Floats(ZoneTerrain.Normals(positions, indices)), "VEC3", target: GltfBuilder.ArrayBuffer),
                            ["TEXCOORD_0"] = gltf.AddFloats(uvs, "VEC2", target: GltfBuilder.ArrayBuffer),
                        },
                        ["indices"] = gltf.AddIndices(indices),
                        ["material"] = MaterialOf(tile.Source.Material),
                    }),
                });
                squares.Add(gltf.AddNode(new JsonObject
                {
                    ["name"] = $"terrain {tile.Source.Component}",
                    ["mesh"] = mesh,
                    ["extras"] = new JsonObject
                    {
                        ["kind"] = "terrain",
                        ["level"] = tile.Source.Level,
                        ["component"] = tile.Source.Component,
                        ["sectionBase"] = new JsonArray(tile.Source.SectionBaseX, tile.Source.SectionBaseY),
                        ["quads"] = tile.Source.Quads,
                        ["layers"] = new JsonArray(tile.Layers.Select(layer => (JsonNode)layer.Layer).ToArray()),
                        ["note"] = "Positions are already in the scene's space; the node has no transform.",
                    },
                }));
            }
            roots.Add(gltf.AddNode(new JsonObject { ["name"] = "terrain", ["children"] = new JsonArray(squares.Select(child => (JsonNode)child).ToArray()) }));
        }

        if (centimetres)
        {
            var top = gltf.AddNode(new JsonObject
            {
                ["name"] = map.Name,
                ["scale"] = GltfBuilder.Numbers(100, 100, 100),
                ["children"] = new JsonArray(roots.Select(child => (JsonNode)child).ToArray()),
                ["extras"] = new JsonObject { ["note"] = "Scales the map from metres to the game's centimetres." },
            });
            roots = [top];
        }
        gltf.AddScene(map.Name, roots);
        var hasBuffer = gltf.BufferLength > 0;
        var nodes = gltf.NodeCount;
        gltf.Save();
        return (hasBuffer, nodes);
    }

    private static float[] Floats(Vector3[] values)
    {
        var result = new float[values.Length * 3];
        for (var index = 0; index < values.Length; index++)
        {
            result[index * 3] = values[index].X;
            result[index * 3 + 1] = values[index].Y;
            result[index * 3 + 2] = values[index].Z;
        }
        return result;
    }

    private static float[] Floats(Vector2[] values)
    {
        var result = new float[values.Length * 2];
        for (var index = 0; index < values.Length; index++)
        {
            result[index * 2] = values[index].X;
            result[index * 2 + 1] = values[index].Y;
        }
        return result;
    }

    private static Vector3 Unit(Vector3 value) => value.LengthSquared() > 1e-20f ? Vector3.Normalize(value) : Vector3.UnitY;

    // A placement with its scale taken out: where it is and which way it faces.
    private static Matrix4x4 Rigid(Matrix4x4 matrix)
    {
        var x = Unit(new Vector3(matrix.M11, matrix.M12, matrix.M13));
        var y = Unit(new Vector3(matrix.M21, matrix.M22, matrix.M23));
        var z = Vector3.Cross(x, y);
        if (z.LengthSquared() < 1e-12f) return Matrix4x4.CreateTranslation(matrix.Translation);
        z = Vector3.Normalize(z);
        y = Vector3.Cross(z, x);
        return new Matrix4x4(x.X, x.Y, x.Z, 0, y.X, y.Y, y.Z, 0, z.X, z.Y, z.Z, 0, matrix.M41, matrix.M42, matrix.M43, 1);
    }

    // ---- Lights ----

    /// <summary>
    /// A light's numbers with the engine's defaults filled in where the level does not set them (a level stores only
    /// what differs from the default), and the list of what was filled in.
    /// </summary>
    public static JsonObject ResolveLight(string lightClass, JsonObject properties)
    {
        var defaulted = new JsonArray();
        float Number(string name, float fallback)
        {
            if (properties[name] is JsonValue value)
            {
                if (value.TryGetValue<float>(out var number)) return number;
                if (value.TryGetValue<int>(out var whole)) return whole;
            }
            defaulted.Add(name);
            return fallback;
        }
        var colour = new float[] { 1, 1, 1 };
        if (properties["lightcolor"] is JsonObject stored && stored["r"] is JsonValue red && red.TryGetValue<int>(out var r) &&
            stored["g"] is JsonValue green && green.TryGetValue<int>(out var g) && stored["b"] is JsonValue blue && blue.TryGetValue<int>(out var b))
            colour = [r / 255f, g / 255f, b / 255f];
        else defaulted.Add("lightcolor");
        var type = lightClass.Contains("spot", StringComparison.Ordinal) ? "spot"
            : lightClass.Contains("point", StringComparison.Ordinal) ? "point"
            : lightClass.Contains("sky", StringComparison.Ordinal) ? "sky"
            : lightClass.Contains("directional", StringComparison.Ordinal) ? "directional"
            : "other";
        var resolved = new JsonObject
        {
            ["type"] = type,
            ["colour"] = GltfBuilder.Numbers(colour),
            ["brightness"] = Number("brightness", 1),
        };
        if (type is "point" or "spot")
        {
            resolved["radiusUnreal"] = Number("radius", 1024);
            resolved["falloffExponent"] = Number("falloffexponent", 2);
        }
        if (type == "spot")
        {
            resolved["innerConeDegrees"] = Number("innerconeangle", 0);
            resolved["outerConeDegrees"] = Number("outerconeangle", 44);
        }
        resolved["enabled"] = properties["benabled"] is not JsonValue enabled || !enabled.TryGetValue<bool>(out var on) || on;
        resolved["castShadows"] = properties["castshadows"] is not JsonValue shadows || !shadows.TryGetValue<bool>(out var cast) || cast;
        resolved["filledInFromEngineDefaults"] = defaulted;
        return resolved;
    }

    private static JsonObject? LightOf(ZoneObject item)
    {
        var resolved = ResolveLight(item.Class, item.Properties);
        var type = resolved["type"]!.GetValue<string>();
        if (type is not ("point" or "spot" or "directional")) return null;
        var light = new JsonObject
        {
            ["name"] = item.Actor ?? item.Name,
            ["type"] = type,
            ["color"] = resolved["colour"]!.DeepClone(),
            ["intensity"] = Math.Max(0, resolved["brightness"]!.GetValue<float>()),
        };
        if (type != "directional") light["range"] = Math.Max(0.001f, resolved["radiusUnreal"]!.GetValue<float>() * 0.01f);
        if (type == "spot")
        {
            var outer = Math.Clamp(resolved["outerConeDegrees"]!.GetValue<float>(), 0.1f, 89.9f) * MathF.PI / 180;
            var inner = Math.Clamp(resolved["innerConeDegrees"]!.GetValue<float>() * MathF.PI / 180, 0, outer - 0.001f);
            light["spot"] = new JsonObject { ["innerConeAngle"] = inner, ["outerConeAngle"] = outer };
        }
        return light;
    }

    private static JsonObject Lighting(ZoneLevelSet map, IReadOnlyList<ZoneObject> objects, IReadOnlyDictionary<string, string?> tables,
        IReadOnlyDictionary<string, string?> cubemaps, JsonObject conventions)
    {
        JsonObject Entry(ZoneObject item)
        {
            var entry = new JsonObject
            {
                ["level"] = item.Level,
                ["name"] = item.Name,
                ["class"] = item.Class,
            };
            if (item.Actor is not null) entry["actor"] = item.Actor;
            if (item.ActorClass is not null) entry["actorClass"] = item.ActorClass;
            if (item.Cutscene) entry["cutsceneLevel"] = true;
            if (item.Hidden) entry["hidden"] = true;
            if (item.Unreal is { } unreal)
            {
                entry["position"] = GltfBuilder.Numbers(unreal.M41 * 0.01f, unreal.M43 * 0.01f, unreal.M42 * 0.01f);
                var facing = Unit(new Vector3(unreal.M11, unreal.M12, unreal.M13));
                entry["facing"] = GltfBuilder.Numbers(facing.X, facing.Z, facing.Y);
                entry["unrealMatrix"] = GltfBuilder.Matrix(unreal);
            }
            if (item.Box is { } box)
            {
                entry["boxUnreal"] = new JsonObject
                {
                    ["min"] = GltfBuilder.Numbers(box.Minimum.X, box.Minimum.Y, box.Minimum.Z),
                    ["max"] = GltfBuilder.Numbers(box.Maximum.X, box.Maximum.Y, box.Maximum.Z),
                };
            }
            foreach (var reference in item.References)
            {
                entry[reference.Role] = reference.Target.Key;
                if (reference.Role == "lut")
                    entry["lutFile"] = tables.GetValueOrDefault(reference.Target.Key) is { } file ? "../../" + file : null;
                if (reference.Role == "cubemap")
                    entry["cubemapFolder"] = cubemaps.GetValueOrDefault(reference.Target.Key) is { } faces ? "../../" + faces : null;
            }
            if (item.Kind == "light") entry["resolved"] = ResolveLight(item.Class, item.Properties);
            entry["properties"] = item.Properties.DeepClone();
            if (item.ActorProperties is not null) entry[item.Kind == "environment" ? "volumeProperties" : "actorProperties"] = item.ActorProperties.DeepClone();
            return entry;
        }
        JsonArray Of(string kind) => new(objects.Where(item => item.Kind == kind).Select(item => (JsonNode)Entry(item)).ToArray());
        return new JsonObject
        {
            ["what"] = "The lights, fog, environment volumes, post-process volumes and world settings of a game map, as its levels store them.",
            ["map"] = map.Name,
            ["conventions"] = conventions.DeepClone(),
            ["notes"] = new JsonArray(
                "position and facing are in the scene's space (metres, Y up); unrealMatrix and boxUnreal are the game's own (centimetres, Z up).",
                "properties are exactly what the level stores. A level stores only what differs from the class's defaults, so a property that is not listed has its default.",
                "A light's resolved block fills in the engine's stock defaults for the few numbers a renderer needs and lists which it filled in; the game's own light classes may use other defaults.",
                "Rotations are in the game's units: 65,536 to a full turn. Colours stored as bytes are 0 to 255.",
                "A colour table (lut) is a 256x16 picture: 16 slices of 16x16, written as .png where it could be read.",
                "A cube map's folder holds its six faces as .png and a cubemap.json saying which face is which."),
            ["counts"] = new JsonObject(objects.GroupBy(item => item.Kind).OrderBy(group => group.Key, StringComparer.Ordinal)
                .Select(group => KeyValuePair.Create(group.Key, (JsonNode?)group.Count()))),
            ["lights"] = Of("light"),
            ["fog"] = Of("fog"),
            ["environmentVolumes"] = Of("environment"),
            ["postProcessVolumes"] = Of("postProcess"),
            ["world"] = Of("world"),
        };
    }

    // ---- Effects, skeletal meshes, decals and sounds ----

    private static JsonObject Objects(ZoneLevelSet map, IReadOnlyList<ZoneObject> objects, JsonObject conventions)
    {
        JsonObject Entry(ZoneObject item)
        {
            var entry = new JsonObject { ["kind"] = item.Kind, ["level"] = item.Level, ["name"] = item.Name, ["class"] = item.Class };
            if (item.Actor is not null) entry["actor"] = item.Actor;
            if (item.ActorClass is not null) entry["actorClass"] = item.ActorClass;
            if (item.Cutscene) entry["cutsceneLevel"] = true;
            if (item.Hidden) entry["hidden"] = true;
            foreach (var group in item.References.GroupBy(reference => reference.Role))
                entry[group.Key] = group.Count() == 1 ? group.First().Target.Key : new JsonArray(group.Select(reference => (JsonNode)reference.Target.Key).ToArray());
            if (item.Unreal is { } unreal)
            {
                entry["matrix"] = GltfBuilder.Matrix(ZoneMapSceneBuilder.ToViewer(unreal));
                entry["unrealMatrix"] = GltfBuilder.Matrix(unreal);
            }
            entry["properties"] = item.Properties.DeepClone();
            if (item.ActorProperties is not null) entry["actorProperties"] = item.ActorProperties.DeepClone();
            return entry;
        }
        string[] kinds = ["emitter", "skeletalMesh", "decal", "sound"];
        var listed = objects.Where(item => kinds.Contains(item.Kind)).ToArray();
        return new JsonObject
        {
            ["what"] = "Where a game map places particle effects, skeletal meshes (animated props and characters set in the map), decals and sounds, and what each one uses.",
            ["map"] = map.Name,
            ["conventions"] = conventions.DeepClone(),
            ["matrices"] = "matrix is the placement in the scene's space (metres, Y up), unrealMatrix the game's own; both are 16 numbers, column by column as glTF writes them.",
            ["counts"] = new JsonObject(listed.GroupBy(item => item.Kind).OrderBy(group => group.Key, StringComparer.Ordinal)
                .Select(group => KeyValuePair.Create(group.Key, (JsonNode?)group.Count()))),
            ["uses"] = new JsonObject(listed.SelectMany(item => item.References).GroupBy(reference => reference.Role).OrderBy(group => group.Key, StringComparer.Ordinal)
                .Select(group => KeyValuePair.Create(group.Key, (JsonNode?)new JsonArray(group.Select(reference => reference.Target.Key)
                    .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).Select(key => (JsonNode)key).ToArray())))),
            ["objects"] = new JsonArray(listed.Select(item => (JsonNode)Entry(item)).ToArray()),
        };
    }

    // ---- The placement list ----

    private static void WritePlacements(string path, ZoneLevelSet map, IReadOnlyList<ZonePlacement> placements, IReadOnlyDictionary<string, ZoneMesh> meshes,
        JsonObject conventions)
    {
        using var stream = File.Create(path);
        using var writer = new Utf8JsonWriter(stream, ExportJson.Writer);
        writer.WriteStartObject();
        writer.WriteString("what", "Every mesh placement of a game map: which mesh, with which materials, in which level, and where.");
        writer.WriteString("map", map.Name);
        writer.WritePropertyName("zones");
        writer.WriteStartArray();
        foreach (var id in map.ZoneIds) writer.WriteNumberValue(id);
        writer.WriteEndArray();
        writer.WritePropertyName("conventions");
        conventions.WriteTo(writer);
        writer.WriteString("matrices", "matrix is the placement in the scene's space, unrealMatrix the game's own; both are 16 numbers, column by column as glTF writes them (the last four are the position).");
        writer.WriteNumber("count", placements.Count);
        writer.WritePropertyName("placements");
        writer.WriteStartArray();
        foreach (var placement in placements)
        {
            writer.WriteStartObject();
            writer.WriteString("mesh", placement.Mesh);
            writer.WriteString("level", placement.Level);
            writer.WriteString("layer", ZoneAssets.Layer(placement.Mesh, meshes.TryGetValue(placement.Mesh, out var mesh) ? Slots(placement, mesh) : placement.Materials, placement.Cutscene));
            writer.WriteString("actor", placement.Actor);
            writer.WriteString("actorClass", placement.ActorClass);
            writer.WriteString("component", placement.Component);
            writer.WriteString("componentClass", placement.ComponentClass);
            if (placement.Instance >= 0) writer.WriteNumber("instance", placement.Instance);
            writer.WriteBoolean("meshExported", mesh is not null);
            writer.WritePropertyName("materials");
            writer.WriteStartArray();
            foreach (var material in mesh is not null ? Slots(placement, mesh) : placement.Materials)
            {
                if (material is null) writer.WriteNullValue();
                else writer.WriteStringValue(material);
            }
            writer.WriteEndArray();
            Matrix(writer, "matrix", ZoneMapSceneBuilder.ToViewer(placement.Unreal));
            Matrix(writer, "unrealMatrix", placement.Unreal);
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
        writer.WriteEndObject();

        static void Matrix(Utf8JsonWriter writer, string name, Matrix4x4 matrix)
        {
            writer.WritePropertyName(name);
            writer.WriteStartArray();
            foreach (var value in GltfBuilder.Matrix(matrix)) writer.WriteNumberValue(value!.GetValue<float>());
            writer.WriteEndArray();
        }
    }

    // ---- Terrain files ----

    private static IReadOnlyList<string> WriteTerrain(ExportManifest manifest, string folder, ZoneLevelSet map, IReadOnlyList<ZoneTerrainTile> terrain,
        IReadOnlyDictionary<string, ZoneMaterial?> materials, IReadOnlyDictionary<string, string?> pictures, JsonObject conventions)
    {
        var files = new List<string>();
        foreach (var group in terrain.GroupBy(tile => (tile.Source.Level, tile.Source.Actor)))
        {
            var tiles = group.ToArray();
            var grid = ZoneTerrain.Merge(tiles);
            var directory = $"{folder}/terrain/{ExportManifest.SafeName(group.Key.Level)}_{ExportManifest.SafeName(group.Key.Actor)}";
            Directory.CreateDirectory(manifest.PathOf(directory));
            string Write(string file, byte[] bytes)
            {
                File.WriteAllBytes(manifest.PathOf($"{directory}/{file}"), bytes);
                files.Add($"{directory}/{file}");
                return file;
            }
            var actor = tiles[0].Source.Unreal;
            var layers = new JsonArray();
            foreach (var (layer, weights) in grid.Layers)
            {
                var entry = new JsonObject { ["name"] = layer, ["weights"] = Write($"weight_{ExportManifest.SafeName(layer)}.png", GrayPng.Encode8(grid.Width, grid.Height, weights)) };
                // The landscape material names each layer's pictures and numbers by the layer's name.
                var settings = new JsonObject();
                foreach (var key in tiles.Select(tile => tile.Source.Material).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    if (materials.GetValueOrDefault(key) is not { } material) continue;
                    foreach (var (parameter, texture) in material.Textures.Where(pair => pair.Key.StartsWith(layer + "_", StringComparison.OrdinalIgnoreCase)))
                    {
                        settings[parameter.ToLowerInvariant()] = texture.Key;
                        if (pictures.GetValueOrDefault(texture.Key) is { } picture) settings[parameter.ToLowerInvariant() + "File"] = "../../../../" + picture;
                    }
                    foreach (var (parameter, vector) in material.Vectors.Where(pair => pair.Key.StartsWith(layer + "_", StringComparison.OrdinalIgnoreCase)))
                        settings[parameter.ToLowerInvariant()] = GltfBuilder.Numbers(vector.X, vector.Y, vector.Z, vector.W);
                    foreach (var (parameter, scalar) in material.Scalars.Where(pair => pair.Key.StartsWith(layer + "_", StringComparison.OrdinalIgnoreCase)))
                        settings[parameter.ToLowerInvariant()] = scalar;
                }
                entry["material"] = settings;
                layers.Add(entry);
            }
            var document = new JsonObject
            {
                ["what"] = "A game map's terrain: its heights and its ground layers' weights, one value for each corner of the landscape's quads.",
                ["map"] = map.Name,
                ["level"] = group.Key.Level,
                ["landscape"] = group.Key.Actor,
                ["conventions"] = conventions.DeepClone(),
                ["width"] = grid.Width,
                ["height"] = grid.Height,
                ["origin"] = new JsonArray(grid.OriginX, grid.OriginY),
                ["heights"] = Write("height.png", GrayPng.Encode16(grid.Width, grid.Height, grid.Heights)),
                ["coverage"] = Write("coverage.png", GrayPng.Encode8(grid.Width, grid.Height, grid.Coverage)),
                ["heightZero"] = ZoneTerrain.ZeroHeight,
                ["heightStepsPerUnit"] = ZoneTerrain.StepsPerUnit,
                ["landscapeMatrixUnreal"] = GltfBuilder.Matrix(actor),
                ["howToPlace"] = "The corner at picture pixel (px, py) is the landscape point (origin.x + px, origin.y + py, (value - heightZero) / heightStepsPerUnit); landscapeMatrixUnreal places that point in the game's world (centimetres, Z up), and the conventions turn it into the scene's space. The picture's top row is the lowest landscape Y.",
                ["materials"] = new JsonArray(tiles.Select(tile => tile.Source.Material).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).Select(key => (JsonNode)key).ToArray()),
                ["layers"] = layers,
                ["squares"] = new JsonArray(tiles.Select(tile => (JsonNode)new JsonObject
                {
                    ["component"] = tile.Source.Component,
                    ["sectionBase"] = new JsonArray(tile.Source.SectionBaseX, tile.Source.SectionBaseY),
                    ["quads"] = tile.Source.Quads,
                    ["material"] = tile.Source.Material,
                    ["layers"] = new JsonArray(tile.Layers.Select(layer => (JsonNode)layer.Layer).ToArray()),
                }).ToArray()),
                ["notes"] = new JsonArray(
                    "height.png is 16-bit greyscale holding the game's own height values, nothing rescaled.",
                    "coverage.png is 255 where a terrain square covers the cell and 0 where the landscape has a hole.",
                    "Each weight picture is 8-bit: 255 is the whole of that layer at that corner."),
            };
            File.WriteAllText(manifest.PathOf($"{directory}/terrain.json"), document.ToJsonString(Indented), new UTF8Encoding(false));
            files.Add($"{directory}/terrain.json");
        }
        return files;
    }
}
