using System.Numerics;
using System.Text.Json.Nodes;
using Arkive.Core.Archives;
using Arkive.Core.Packages;

namespace Arkive.Core.Extraction;

/// <summary>What an effect export is asked to save.</summary>
public sealed record EffectExportRequest
{
    /// <summary>Packages whose every particle system (and weapon trail notify) is saved (fx_mn_cncs_00, mn_cncs_00_animnotify_trails).</summary>
    public IReadOnlyList<string> Packages { get; init; } = [];

    /// <summary>Particle systems by name: package.object (every system of that name) or package.group.object.</summary>
    public IReadOnlyList<string> Systems { get; init; } = [];

    /// <summary>Skill action files by name (MN_CNCS_00), read from data3.lpk into a table of when each effect plays.</summary>
    public IReadOnlyList<string> Actions { get; init; } = [];

    /// <summary>Also saves every particle system the action files (and their projectiles) play.</summary>
    public bool SystemsOfActions { get; init; } = true;

    /// <summary>Follows the skills of the action files to the projectiles they fire (data2.lpk and data1.lpk).</summary>
    public bool Projectiles { get; init; } = true;

    /// <summary>Saves the textures the systems and their materials use.</summary>
    public bool Textures { get; init; } = true;

    /// <summary>Saves the static meshes mesh emitters draw, as glTF.</summary>
    public bool Meshes { get; init; } = true;

    /// <summary>The request as text, so a finished export is only reused for the same choices.</summary>
    internal string Choices => $"textures={Textures};meshes={Meshes}";
}

/// <summary>One particle system an export saved (or found already saved).</summary>
/// <param name="Name">package.object, as skills and maps name it.</param>
/// <param name="File">The system's JSON file in the export folder.</param>
/// <param name="Reused">True when the file was already in the export folder, unchanged, and was not written again.</param>
public sealed record EffectExportedSystem(string Name, string Outer, string File, int Emitters, int LodLevels, int Modules, int Distributions,
    long Properties, long RawProperties, int UnreadObjects, bool Reused);

/// <summary>One skill action file an export saved as a table.</summary>
/// <param name="SoundEvents">The sound events (AkEvent package.object) its skills and their projectiles play, sorted.</param>
public sealed record EffectExportedSkills(string Action, string File, int Skills, int Systems, int Projectiles, IReadOnlyList<string> SoundEvents, bool Reused);

/// <summary>What an effect export wrote, what it reused and what it could not find.</summary>
/// <param name="Materials">Material files written or reused (materials/package/object.json).</param>
/// <param name="Textures">Texture files written or reused (textures/package/object.ext).</param>
/// <param name="Meshes">Mesh files written or reused (meshes/package/object.gltf).</param>
/// <param name="NotFound">Names asked for that the game does not have.</param>
/// <param name="Problems">Systems or files that could not be written, with the reason.</param>
public sealed record EffectExportResult(
    IReadOnlyList<EffectExportedSystem> Systems,
    IReadOnlyList<EffectExportedSkills> Skills,
    IReadOnlyList<string> Materials,
    IReadOnlyList<string> Textures,
    IReadOnlyList<string> Meshes,
    IReadOnlyList<string> NotFound,
    IReadOnlyList<string> Problems,
    double Seconds)
{
    /// <summary>Every sound event the action files play, once each: for finding a skill's or a boss's sound sets.</summary>
    public IReadOnlyList<string> SoundEvents => Skills.SelectMany(skills => skills.SoundEvents).Distinct(StringComparer.OrdinalIgnoreCase)
        .Order(StringComparer.OrdinalIgnoreCase).ToArray();
}

/// <summary>
/// Saves particle effects as a data dump: one JSON file per particle system with every emitter, detail level, module,
/// property and distribution (<see cref="EffectDump"/>), each material it uses as a JSON file of its settings and its
/// parents, each texture once through <see cref="ExportTextures"/>, each static mesh a mesh emitter draws as glTF, and
/// skill action files as tables of when each effect plays. It is for rebuilding an effect by hand in another tool,
/// not a playable effect. Everything goes under the manifest's folder:
/// <c>effects/&lt;package&gt;/&lt;system&gt;.json</c>, <c>effects/skills/&lt;action&gt;.json</c>,
/// <c>materials/&lt;package&gt;/&lt;material&gt;.json</c>, <c>meshes/&lt;package&gt;/&lt;mesh&gt;.gltf</c> and
/// <c>textures/&lt;package&gt;/&lt;texture&gt;.&lt;ext&gt;</c>, so a combined export (a zone kit) shares one folder,
/// one manifest and one texture writer. A system already saved from the same package file with the same choices is
/// not written again.
/// </summary>
public static class EffectExport
{
    public const int FormatVersion = 1;
    public const string ReadmeFile = "effects/README.txt";

    /// <summary>The same words every effect file carries in its <c>note</c>.</summary>
    public const string What = EffectDump.Note;

    /// <summary>Where a particle system's file goes in the export folder.</summary>
    public static string SystemPath(string package, string outer, string system) =>
        $"effects/{ExportManifest.SafeName(package.ToLowerInvariant())}/{ExportManifest.SafeName((outer.Length > 0 ? outer + "." + system : system).ToLowerInvariant())}.json";

    /// <summary>Where a skill action file's table goes in the export folder.</summary>
    public static string SkillsPath(string action) => $"effects/skills/{ExportManifest.SafeName(action.ToLowerInvariant())}.json";

    public static string MaterialPath(string package, string material) =>
        $"materials/{ExportManifest.SafeName(package.ToLowerInvariant())}/{ExportManifest.SafeName(material.ToLowerInvariant())}.json";

    public static string MeshPath(string package, string mesh) =>
        $"meshes/{ExportManifest.SafeName(package.ToLowerInvariant())}/{ExportManifest.SafeName(mesh.ToLowerInvariant())}.gltf";

    /// <summary>
    /// Saves the particle systems a map places, named package.object as a map's emitters name their templates. For a
    /// zone kit: the systems land beside the map's own files in the same folder and manifest.
    /// </summary>
    public static Task<EffectExportResult> ExportPlacedAsync(ExportGame game, ExportManifest manifest, ExportTextures textures, IEnumerable<string> systems,
        ExportTextureFormat format = ExportTextureFormat.Dds, IProgress<ExportProgress>? progress = null, CancellationToken cancellationToken = default) =>
        ExportAsync(game, manifest, textures,
            new EffectExportRequest { Systems = systems.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray() },
            format, progress, cancellationToken);

    /// <summary>Saves what <paramref name="request"/> asks for. The manifest is saved when it ends, also when it is stopped.</summary>
    public static async Task<EffectExportResult> ExportAsync(ExportGame game, ExportManifest manifest, ExportTextures textures, EffectExportRequest request,
        ExportTextureFormat format = ExportTextureFormat.Dds, IProgress<ExportProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(game);
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(textures);
        ArgumentNullException.ThrowIfNull(request);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var run = new Run(game, manifest, textures, request, format, progress, cancellationToken);
        try
        {
            WriteReadme(manifest);
            var named = new List<string>(request.Systems);
            if (request.Actions.Count > 0) named.AddRange(run.Skills());
            return await run.SystemsAsync(named).ConfigureAwait(false) with { Seconds = Math.Round(watch.Elapsed.TotalSeconds, 1) };
        }
        finally
        {
            run.Dispose();
            manifest.Save();
        }
    }

    private static void WriteReadme(ExportManifest manifest)
    {
        if (manifest.Has(ReadmeFile)) return;
        var path = manifest.PathOf(ReadmeFile);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, string.Join(Environment.NewLine, Readme) + Environment.NewLine, new System.Text.UTF8Encoding(false));
        manifest.Add(ReadmeFile, "readme", null);
    }

    private static readonly string[] Readme =
    [
        "Particle effects exported by Arkive",
        "",
        "This is a data dump for rebuilding effects by hand in another tool. It is not a playable effect and not a",
        "conversion to another engine's format: the files hold the game's own settings as the game stores them.",
        "",
        "effects/<package>/<system>.json   one particle system: its settings, every emitter, every detail level with its",
        "                                  modules in order, every property of every module, every distribution with its",
        "                                  curve or range and the lookup table the game samples, and what it uses from",
        "                                  outside (materials, textures, meshes) with the file each was saved to.",
        "                                  Each file's 'conventions' explain units, axes and how values are written.",
        "effects/skills/<action>.json      a skill action file: each skill's stages, the moment each effect starts, the",
        "                                  socket or bone it is placed at, its offset, rotation and scale, the values the",
        "                                  skill hands to it (Color, Size...), and the projectiles a skill fires.",
        "materials/<package>/<name>.json   a material with its parents up to the base material and its parameters.",
        "                                  A cooked base material keeps only its parameter nodes; its node graph is not",
        "                                  in the game's files.",
        "meshes/<package>/<name>.gltf      a static mesh a mesh emitter draws, in metres with Y up (glTF's convention;",
        "                                  the effect files themselves stay in the game's centimetres with Z up).",
        "textures/<package>/<name>.*       every texture once, shared with any other export into this folder.",
        "arkive-export.json                every file written, with its size and SHA-256, and everything left out, with why.",
    ];

    private sealed class Run(ExportGame game, ExportManifest manifest, ExportTextures textures, EffectExportRequest request,
        ExportTextureFormat format, IProgress<ExportProgress>? progress, CancellationToken cancellationToken) : IDisposable
    {
        private readonly EffectDump _dump = new(game);
        private readonly List<string> _notFound = [];
        private readonly List<string> _problems = [];
        private readonly SortedSet<string> _materials = new(StringComparer.OrdinalIgnoreCase);
        private readonly SortedSet<string> _textures = new(StringComparer.OrdinalIgnoreCase);
        private readonly SortedSet<string> _meshes = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string?> _meshWritten = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _materialWritten = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<EffectExportedSkills> _skills = [];
        private readonly HashSet<(string, int)> _objects = [];

        public void Dispose() => _dump.Dispose();

        // ---- Skill action files ----

        public IReadOnlyList<string> Skills()
        {
            var played = new List<string>();
            if (EffectSkillTable.FindArchive(game) is not { } archive)
            {
                foreach (var action in request.Actions) Problem(SkillsPath(action), "The game folder has no data3.lpk, where skill action files are.");
                return played;
            }
            var inputs = $"v{FormatVersion}|projectiles={request.Projectiles}|{Stamp(archive)}" +
                         (request.Projectiles ? $"|{Stamp(Path.Combine(game.EfGameDirectory, "data1.lpk"))}|{Stamp(Path.Combine(game.EfGameDirectory, "data2.lpk"))}" : string.Empty);
            var wanted = new List<string>();
            foreach (var action in request.Actions.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var name = Path.GetFileNameWithoutExtension(action.Replace('\\', '/').Split('/')[^1]);
                var file = SkillsPath(name);
                if (manifest.UnitDone("effect-skills:" + name.ToLowerInvariant(), inputs) && Saved(file) is { } saved)
                {
                    var systems = saved["systems"]?.AsArray().Select(node => node!.GetValue<string>()).ToArray() ?? [];
                    played.AddRange(systems);
                    _skills.Add(new EffectExportedSkills(name, file, saved["skills"]?.AsArray().Count ?? 0, systems.Length,
                        saved["skills"]?.AsArray().Sum(skill => skill?["projectiles"]?.AsArray().Count ?? 0) ?? 0,
                        saved["soundEvents"]?.AsArray().Select(node => node!.GetValue<string>()).ToArray() ?? [], true));
                }
                else wanted.Add(name);
            }
            if (wanted.Count == 0) return request.SystemsOfActions ? played : [];

            progress?.Report(new ExportProgress("Skills", 0, wanted.Count, "Reading the skill action files"));
            EffectProjectiles? projectiles = null;
            if (request.Projectiles)
            {
                projectiles = EffectProjectiles.Open(game, manifest.PathOf(".arkive-work"), out var problem, cancellationToken);
                if (problem is not null) manifest.Skip("projectiles", problem);
            }
            using (projectiles)
            {
                var done = 0;
                foreach (var (name, document, problem) in EffectSkillTable.Read(archive, wanted, projectiles is null ? null : projectiles.ForSkill, cancellationToken))
                {
                    var file = SkillsPath(name);
                    progress?.Report(new ExportProgress("Skills", ++done, wanted.Count, name));
                    if (document is null)
                    {
                        _notFound.Add(name);
                        manifest.Skip(file, problem ?? "The action file could not be read.");
                        continue;
                    }
                    document.Save(manifest.PathOf(file));
                    manifest.Add(file, "effect-skills", name);
                    manifest.FinishUnit("effect-skills:" + name.ToLowerInvariant(), inputs, [file]);
                    played.AddRange(document.Systems);
                    _skills.Add(new EffectExportedSkills(name, file, document.Json["skills"]?.AsArray().Count ?? 0, document.Systems.Count, document.Projectiles, document.SoundEvents, false));
                }
            }
            manifest.Save();
            return request.SystemsOfActions ? played : [];
        }

        // ---- Particle systems ----

        public async Task<EffectExportResult> SystemsAsync(IReadOnlyList<string> named)
        {
            var systems = new List<EffectSystem>();
            foreach (var package in request.Packages.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (_dump.Systems(package) is { } found)
                {
                    systems.AddRange(found);
                    foreach (var item in _dump.EffectObjects(package) ?? [])
                    {
                        systems.Add(item);
                        _objects.Add((item.Package, item.ExportIndex));
                    }
                }
                else NotFound(package, "The game has no package of that name.");
            }
            foreach (var name in named.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                IReadOnlyList<EffectSystem>? found;
                try
                {
                    found = _dump.Find(name);
                }
                catch (ArgumentException exception)
                {
                    NotFound(name, exception.Message);
                    continue;
                }
                if (found is null) NotFound(name, "The game has no package of that name.");
                else if (found.Count == 0) NotFound(name, "The package has no particle system of that name.");
                else systems.AddRange(found);
            }
            var ordered = systems.DistinctBy(system => (system.Package, system.ExportIndex))
                .OrderBy(system => system.Package, StringComparer.Ordinal).ThenBy(system => system.ExportIndex).ToArray();

            var exported = new List<EffectExportedSystem>();
            var lastPackage = string.Empty;
            for (var index = 0; index < ordered.Length; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var system = ordered[index];
                progress?.Report(new ExportProgress("Effects", index, ordered.Length, system.Name));
                if (system.Package != lastPackage && lastPackage.Length > 0) manifest.Save();
                lastPackage = system.Package;
                if (await SystemAsync(system).ConfigureAwait(false) is { } written) exported.Add(written);
            }
            progress?.Report(new ExportProgress("Effects", ordered.Length, ordered.Length, "done"));
            return new EffectExportResult(exported, _skills, _materials.ToArray(), _textures.ToArray(), _meshes.ToArray(), _notFound, _problems, 0);
        }

        private async Task<EffectExportedSystem?> SystemAsync(EffectSystem system)
        {
            var file = SystemPath(system.Package, system.Outer, system.Object);
            var unit = "effect:" + file;
            var inputs = $"v{FormatVersion}|{format}|{request.Choices}|{Stamp(game.PackageFile(system.Package))}";
            if (manifest.UnitDone(unit, inputs) && Saved(file) is { } saved)
            {
                foreach (var used in manifest.UnitFiles(unit)) Note(used);
                return Summary(system, file, saved["completeness"] as JsonObject, reused: true);
            }

            EffectDocument document;
            try
            {
                document = _objects.Contains((system.Package, system.ExportIndex)) ? _dump.ReadObject(system) : _dump.Read(system);
            }
            catch (Exception exception) when (exception is InvalidDataException or IOException or PackageFormatException or PackageAccessException or
                                                  ArgumentException or IndexOutOfRangeException or InvalidOperationException)
            {
                Problem(system.Name, $"The particle system could not be read: {exception.Message}");
                return null;
            }

            var files = new List<string> { file };
            // Textures first: the material files carry the texture files' paths.
            if (request.Textures)
            {
                var pending = document.Assets.Where(asset => asset.Kind == "texture")
                    .Select(async asset => (asset, await textures.WriteAsync(game, asset.Reference, format, cancellationToken).ConfigureAwait(false))).ToArray();
                foreach (var (asset, written) in await Task.WhenAll(pending).ConfigureAwait(false))
                {
                    if (written is null)
                    {
                        Mark(asset, "notExported", "The texture could not be read; the reason is in arkive-export.json.");
                        continue;
                    }
                    Mark(asset, "file", written);
                    _textures.Add(written);
                    files.Add(written);
                }
            }
            foreach (var asset in document.Assets.Where(asset => asset.Kind == "material"))
            {
                var written = Material(asset);
                files.Add(written);
                _materials.Add(written);
                // The system's file names the material file; the chain itself is in that file.
                foreach (var node in asset.Nodes) node["file"] = written;
                asset.Nodes[0].Remove("chain");
            }
            foreach (var asset in document.Assets.Where(asset => asset.Kind == "mesh"))
            {
                if (!request.Meshes) continue;
                if (Mesh(asset) is { } written)
                {
                    Mark(asset, "file", written);
                    files.Add(written);
                    files.Add(Path.ChangeExtension(written, ".bin").Replace('\\', '/'));
                    _meshes.Add(written);
                }
            }

            document.Json["export"] = new JsonObject
            {
                ["file"] = file,
                ["textureFormat"] = format.ToString().ToLowerInvariant(),
                ["texturesSaved"] = request.Textures,
                ["meshesSaved"] = request.Meshes,
                ["readme"] = ReadmeFile,
            };
            document.Save(manifest.PathOf(file));
            manifest.Add(file, "effect", system.Name);
            manifest.FinishUnit(unit, inputs, files.Distinct(StringComparer.OrdinalIgnoreCase).Where(manifest.Has));
            return Summary(system, file, document.Json["completeness"] as JsonObject, reused: false);
        }

        // A material's file: its settings and its parents, written once per export.
        private string Material(EffectAsset asset)
        {
            var file = MaterialPath(asset.Reference.Package, asset.Reference.Object);
            if (!_materialWritten.Add(file) || manifest.Has(file)) return file;
            var material = (JsonObject)asset.Nodes[0].DeepClone();
            material.Remove("emitters");
            material.Remove("file");
            var json = new JsonObject
            {
                ["format"] = "arkive-effect-material",
                ["version"] = FormatVersion,
                ["what"] = "A material an effect uses: its own settings and its parents up to the base material (chain), each with every property as the game stores it, the blend mode the chain stores and the textures it names.",
                ["source"] = asset.Reference.Key,
                ["note"] = What,
                ["material"] = material,
            };
            EffectJson.Write(manifest.PathOf(file), json);
            manifest.Add(file, "material", asset.Reference.Key);
            return file;
        }

        // A static mesh as glTF; a skeletal mesh is named but left to Arkive's mesh export.
        private string? Mesh(EffectAsset asset)
        {
            var key = asset.Reference.Key;
            if (_meshWritten.TryGetValue(key, out var known))
            {
                if (known is null) Mark(asset, "notExported", "The mesh could not be read; the reason is in arkive-export.json.");
                return known;
            }
            if (!asset.Reference.Class.Equals("staticmesh", StringComparison.OrdinalIgnoreCase))
            {
                Mark(asset, "notExported", "Only static meshes are saved with effects; export a skeletal mesh with Arkive's mesh export.");
                manifest.Skip(key, "A skeletal mesh an effect draws is not saved with effects.");
                return _meshWritten[key] = null;
            }
            var file = MeshPath(asset.Reference.Package, asset.Reference.Object);
            if (manifest.Has(file) && manifest.Has(Path.ChangeExtension(file, ".bin")))
                return _meshWritten[key] = file;
            var unread = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var meshes = ZoneAssets.ReadMeshes(game, asset.Reference.Package, [key], unread, cancellationToken);
            if (!meshes.TryGetValue(key, out var mesh))
            {
                manifest.Skip(key, unread.GetValueOrDefault(key) ?? "The mesh could not be read.");
                Mark(asset, "notExported", "The mesh could not be read; the reason is in arkive-export.json.");
                return _meshWritten[key] = null;
            }
            var path = manifest.PathOf(file);
            using (var gltf = GltfBuilder.ToFile(path))
            {
                WriteMesh(gltf, mesh);
                gltf.Save();
            }
            if (GltfCheck.File(path, imagesMustExist: false) is { Count: > 0 } problems)
            {
                Problem(file, "The mesh's glTF did not pass Arkive's check: " + string.Join("; ", problems.Take(3)));
                return _meshWritten[key] = null;
            }
            manifest.Add(file, "mesh", key);
            manifest.Add(Path.ChangeExtension(file, ".bin"), "mesh", key);
            return _meshWritten[key] = file;
        }

        private static void Mark(EffectAsset asset, string key, string value)
        {
            foreach (var node in asset.Nodes) node[key] = value;
        }

        private void Note(string file)
        {
            if (file.StartsWith("textures/", StringComparison.OrdinalIgnoreCase)) _textures.Add(file);
            else if (file.StartsWith("materials/", StringComparison.OrdinalIgnoreCase)) _materials.Add(file);
            else if (file.StartsWith("meshes/", StringComparison.OrdinalIgnoreCase) && file.EndsWith(".gltf", StringComparison.OrdinalIgnoreCase)) _meshes.Add(file);
        }

        private void NotFound(string name, string reason)
        {
            _notFound.Add(name);
            manifest.Skip(name, reason);
        }

        private void Problem(string what, string reason)
        {
            _problems.Add($"{what}: {reason}");
            manifest.Skip(what, reason);
        }

        private JsonObject? Saved(string file)
        {
            try
            {
                return manifest.Has(file) ? JsonNode.Parse(File.ReadAllText(manifest.PathOf(file))) as JsonObject : null;
            }
            catch (Exception exception) when (exception is IOException or System.Text.Json.JsonException)
            {
                return null;
            }
        }

        private static EffectExportedSystem Summary(EffectSystem system, string file, JsonObject? completeness, bool reused)
        {
            int Count(string name) => completeness?[name] is JsonValue value && value.TryGetValue<int>(out var number) ? number : 0;
            long Long(string name) => completeness?[name] is JsonValue value && value.TryGetValue<long>(out var number) ? number : 0;
            return new EffectExportedSystem(system.Name, system.Outer, file, Count("emitters"), Count("lodLevels"), Count("modules"), Count("distributions"),
                Long("properties"), Long("rawProperties"), Count("unreadObjects"), reused);
        }

        private static string Stamp(string? path)
        {
            if (path is null) return "none";
            var info = new FileInfo(path);
            return info.Exists ? $"{info.Name}:{info.Length}:{info.LastWriteTimeUtc.Ticks}" : "none";
        }
    }

    /// <summary>A static mesh as one glTF mesh with a primitive per section, each section's material named in its extras.</summary>
    internal static void WriteMesh(GltfBuilder gltf, ZoneMesh mesh)
    {
        gltf.Generator = "Arkive effect export";
        gltf.AssetExtras["what"] = "A static mesh a particle effect's mesh emitter draws, at its most detailed level.";
        gltf.AssetExtras["source"] = mesh.Key;
        gltf.AssetExtras["units"] = "metres, +Y up (the game's centimetres with Z up: a game position (x, y, z) is (x, z, y) / 100 here)";
        gltf.AssetExtras["levelsOfDetail"] = mesh.LevelsOfDetail;
        var positions = new float[mesh.Positions.Length * 3];
        var normals = new float[mesh.Normals.Length * 3];
        var uvs = new float[mesh.Uvs.Length * 2];
        for (var index = 0; index < mesh.Positions.Length; index++)
        {
            positions[index * 3] = mesh.Positions[index].X;
            positions[index * 3 + 1] = mesh.Positions[index].Y;
            positions[index * 3 + 2] = mesh.Positions[index].Z;
        }
        for (var index = 0; index < mesh.Normals.Length; index++)
        {
            var unit = mesh.Normals[index].LengthSquared() > 1e-12f ? Vector3.Normalize(mesh.Normals[index]) : Vector3.UnitY;
            normals[index * 3] = unit.X;
            normals[index * 3 + 1] = unit.Y;
            normals[index * 3 + 2] = unit.Z;
        }
        for (var index = 0; index < mesh.Uvs.Length; index++)
        {
            uvs[index * 2] = mesh.Uvs[index].X;
            uvs[index * 2 + 1] = mesh.Uvs[index].Y;
        }
        var position = gltf.AddFloats(positions, "VEC3", bounds: true, target: GltfBuilder.ArrayBuffer);
        int? normal = normals.Length == positions.Length ? gltf.AddFloats(normals, "VEC3", target: GltfBuilder.ArrayBuffer) : null;
        int? uv = uvs.Length * 3 == positions.Length * 2 ? gltf.AddFloats(uvs, "VEC2", target: GltfBuilder.ArrayBuffer) : null;
        var primitives = new JsonArray();
        var materials = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var section in mesh.Sections)
        {
            if (section.IndexCount <= 0 || section.FirstIndex < 0 || section.FirstIndex + section.IndexCount > mesh.Indices.Length) continue;
            var attributes = new JsonObject { ["POSITION"] = position };
            if (normal is { } normalAccessor) attributes["NORMAL"] = normalAccessor;
            if (uv is { } uvAccessor) attributes["TEXCOORD_0"] = uvAccessor;
            var primitive = new JsonObject { ["attributes"] = attributes, ["indices"] = gltf.AddIndices(mesh.Indices.AsSpan(section.FirstIndex, section.IndexCount)) };
            var name = section.Material ?? "none";
            if (!materials.TryGetValue(name, out var material))
                materials[name] = material = gltf.AddMaterial(new JsonObject { ["name"] = name, ["extras"] = new JsonObject { ["gameMaterial"] = section.Material } });
            primitive["material"] = material;
            primitives.Add(primitive);
        }
        var meshIndex = gltf.AddMesh(new JsonObject { ["name"] = mesh.Key, ["primitives"] = primitives });
        gltf.AddScene(mesh.Key, [gltf.AddNode(new JsonObject { ["name"] = mesh.Key, ["mesh"] = meshIndex })]);
    }
}
