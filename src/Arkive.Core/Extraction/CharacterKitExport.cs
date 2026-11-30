using System.Diagnostics;
using System.Text.Json.Nodes;
using Arkive.Core.Discovery;
using Arkive.Core.External;

namespace Arkive.Core.Extraction;

/// <summary>What a character kit export saves for one package (a monster's, a boss's or a weapon's).</summary>
public sealed record CharacterKitRequest
{
    /// <summary>The package, such as mn_x_00 or wp_mn_x_00. Its animation sets are saved too, and those of &lt;package&gt;_ani when the game has it.</summary>
    public required string Package { get; init; }

    public bool Animations { get; init; } = true;

    /// <summary>Also write the animations as glTF on the skeleton of the package's mesh.</summary>
    public bool AnimationGltf { get; init; } = true;

    /// <summary>The format of the pictures the meshes use; glTF programs read PNG.</summary>
    public ExportTextureFormat Textures { get; init; } = ExportTextureFormat.Png;
}

/// <summary>One skeletal mesh of a kit.</summary>
/// <param name="Gltf">The mesh's glTF files in the export folder (relative paths; the first is the full-detail one).</param>
/// <param name="Materials">Materials whose settings Arkive read (the tool writes only their names); -1 when the mesh was already there.</param>
/// <param name="Textures">Pictures the mesh uses, in the shared textures folder.</param>
public sealed record CharacterMeshExport(string Mesh, IReadOnlyList<string> Gltf, int Materials, int Textures, bool Reused, string? NotWritten);

/// <summary>What a character kit export did.</summary>
/// <param name="Folder">characters/&lt;package&gt; in the export folder.</param>
/// <param name="SkeletonChecks">For each animation glTF, whether its bones agree with the mesh glTF of the same skeleton.</param>
public sealed record CharacterKitResult(
    string Package,
    string Folder,
    IReadOnlyList<CharacterMeshExport> Meshes,
    AnimationExportResult? Animations,
    IReadOnlyList<string> SkeletonChecks,
    int Failures,
    double Seconds);

/// <summary>
/// Saves a character's package as one kit: each skeletal mesh as glTF (written by the external tool, as the app's
/// skeletal asset kit does) under <c>characters/&lt;package&gt;/meshes</c>, the pictures those meshes use in the
/// export's shared <c>textures/&lt;package&gt;/&lt;object&gt;</c> folder (written by Arkive's reader, the meshes pointing at
/// them), and the package's animation sets under <c>characters/&lt;package&gt;/animations</c> (see
/// <see cref="AnimationExport"/>). Shares its manifest and folder with whatever else the export holds.
/// </summary>
public static class CharacterKitExport
{
    private const int FormatVersion = 1;

    public static async Task<CharacterKitResult> ExportAsync(ExportGame game, ExportManifest manifest, CharacterKitRequest request,
        IProgress<ExportProgress>? progress, CancellationToken cancellationToken)
    {
        var watch = Stopwatch.StartNew();
        var package = request.Package.ToLowerInvariant();
        var folder = $"characters/{ExportManifest.SafeName(package)}";
        if (game.PackageFile(package) is not { } packagePath)
        {
            manifest.Skip(package, "The game has no package of that name.");
            return new CharacterKitResult(package, folder, [], null, [], 1, watch.Elapsed.TotalSeconds);
        }

        var failures = 0;
        var meshes = new List<CharacterMeshExport>();
        IReadOnlyList<(int ExportIndex, string Name)> found;
        using (var opened = game.OpenPackageFile(packagePath)) found = AnimationExport.SkeletalMeshesOf(opened);
        if (found.Count == 0) manifest.Skip(package + " (meshes)", "The package has no skeletal meshes.");
        var textures = new ExportTextures(manifest, game.Protection, game.Tool);
        for (var index = 0; index < found.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report(new ExportProgress("character meshes", index, found.Count, found[index].Name));
            var mesh = await ExportMeshAsync(game, manifest, textures, request, package, packagePath, folder, found[index], cancellationToken).ConfigureAwait(false);
            if (mesh.Gltf.Count == 0) failures++;
            meshes.Add(mesh);
            manifest.Save();
        }

        AnimationExportResult? animations = null;
        var checks = new List<string>();
        if (request.Animations)
        {
            var packages = new List<string> { package };
            if (!package.EndsWith("_ani", StringComparison.OrdinalIgnoreCase) && game.PackageFile(package + "_ani") is not null) packages.Add(package + "_ani");
            var withSets = packages.Where(name => AnimationExport.SetsOf(game, name).Count > 0).ToArray();
            if (withSets.Length == 0) manifest.Skip(package + " (animations)", "Neither the package nor a package named after it with _ani has animation sets.");
            else
            {
                animations = await AnimationExport.ExportAsync(game, manifest, new AnimationExportRequest
                {
                    Packages = withSets,
                    Gltf = request.AnimationGltf,
                    Folder = folder + "/animations",
                }, progress, cancellationToken).ConfigureAwait(false);
                failures += animations.Failures;
                checks.AddRange(CheckSkeletons(manifest, meshes, animations));
            }
        }
        manifest.Save();
        return new CharacterKitResult(package, folder, meshes, animations, checks, failures, watch.Elapsed.TotalSeconds);
    }

    /// <summary>
    /// Saves single skeletal meshes (package.object keys) the way a kit saves its meshes, under
    /// <c>characters/&lt;package&gt;/meshes</c>: for a cast member set in a map whose package holds many other bodies.
    /// </summary>
    public static async Task<IReadOnlyList<CharacterMeshExport>> ExportMeshesAsync(ExportGame game, ExportManifest manifest, IEnumerable<string> keys,
        IProgress<ExportProgress>? progress, CancellationToken cancellationToken)
    {
        var results = new List<CharacterMeshExport>();
        var textures = new ExportTextures(manifest, game.Protection, game.Tool);
        var wanted = keys.Select(key => key.ToLowerInvariant()).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var done = 0;
        foreach (var group in wanted.GroupBy(key => key[..Math.Max(0, key.IndexOf('.'))], StringComparer.Ordinal))
        {
            var package = group.Key;
            var folder = $"characters/{ExportManifest.SafeName(package)}";
            if (game.PackageFile(package) is not { } packagePath)
            {
                foreach (var key in group) manifest.Skip(key, "The game has no package of that name.");
                done += group.Count();
                continue;
            }
            IReadOnlyList<(int ExportIndex, string Name)> found;
            using (var opened = game.OpenPackageFile(packagePath)) found = AnimationExport.SkeletalMeshesOf(opened);
            foreach (var key in group)
            {
                cancellationToken.ThrowIfCancellationRequested();
                progress?.Report(new ExportProgress("placed characters", ++done, wanted.Length, key));
                var name = key[(key.IndexOf('.') + 1)..];
                var mesh = found.FirstOrDefault(item => item.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                if (mesh.ExportIndex == 0)
                {
                    manifest.Skip(key, "The package has no skeletal mesh of that name.");
                    continue;
                }
                results.Add(await ExportMeshAsync(game, manifest, textures, new CharacterKitRequest { Package = package }, package, packagePath, folder, mesh,
                    cancellationToken).ConfigureAwait(false));
            }
            manifest.Save();
        }
        return results;
    }

    private static async Task<CharacterMeshExport> ExportMeshAsync(ExportGame game, ExportManifest manifest, ExportTextures textures,
        CharacterKitRequest request, string package, string packagePath, string folder, (int ExportIndex, string Name) mesh, CancellationToken cancellationToken)
    {
        var key = $"{package}.{mesh.Name}";
        var file = new FileInfo(packagePath);
        var inputs = $"v{FormatVersion}|{file.Length}|{file.LastWriteTimeUtc.Ticks}|{request.Textures}";
        var unit = "character-mesh:" + key.ToLowerInvariant();
        if (manifest.UnitDone(unit, inputs))
        {
            var files = manifest.UnitFiles(unit);
            return new CharacterMeshExport(key, files.Where(path => path.EndsWith(".gltf", StringComparison.OrdinalIgnoreCase)).ToArray(),
                -1, files.Count(path => path.StartsWith("textures/", StringComparison.OrdinalIgnoreCase)), true, null);
        }
        if (game.Tool is null)
        {
            const string reason = "The external tool (UModel) is not installed beside Arkive; skeletal meshes are exported with it.";
            manifest.Skip(key, reason);
            return new CharacterMeshExport(key, [], 0, 0, false, reason);
        }

        var work = manifest.PathOf($"{folder}/.work-{Guid.NewGuid():N}");
        try
        {
            UmodelExportResult exported;
            using (var opened = game.OpenPackageFile(packagePath))
            {
                var export = opened.Catalog.Exports[mesh.ExportIndex - 1];
                var asset = new UmodelAssetEntry(mesh.ExportIndex, export.SerialOffset, export.SerialSize, opened.ClassOf(mesh.ExportIndex), mesh.Name);
                exported = await game.Tool.ExportInPackageRootAsync(packagePath, asset, work, game.PackagesDirectory, allowPackageWideFallback: false, cancellationToken)
                    .ConfigureAwait(false);
            }
            var gltfs = exported.OutputFiles.Where(path => path.EndsWith(".gltf", StringComparison.OrdinalIgnoreCase))
                .OrderBy(path => Path.GetFileNameWithoutExtension(path).Equals(mesh.Name, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .ThenBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray();
            if (gltfs.Length == 0)
            {
                var reason = "The external tool wrote no glTF for the mesh." + (exported.Diagnostics.LastOrDefault() is { } last ? " " + last : string.Empty);
                manifest.Skip(key, reason);
                return new CharacterMeshExport(key, [], 0, 0, false, reason);
            }

            var written = new List<string>();
            var pictures = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var materialsRead = 0;
            var meshFolder = $"{folder}/meshes";
            var materialKeys = MaterialsNamedIn(game, packagePath);
            var materialCache = new Dictionary<string, ZoneMaterial?>(StringComparer.OrdinalIgnoreCase);
            foreach (var source in gltfs)
            {
                var relative = $"{meshFolder}/{ExportManifest.SafeName(Path.GetFileName(source))}";
                var target = manifest.PathOf(relative);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                var document = JsonNode.Parse(await File.ReadAllTextAsync(source, cancellationToken).ConfigureAwait(false))!.AsObject();

                // Buffers move beside the mesh under their own names.
                foreach (var buffer in document["buffers"] as JsonArray ?? [])
                {
                    if (buffer?["uri"]?.GetValue<string>() is not { } uri || uri.StartsWith("data:", StringComparison.Ordinal)) continue;
                    var from = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(source)!, Uri.UnescapeDataString(uri)));
                    var name = ExportManifest.SafeName(Path.GetFileName(from));
                    var to = $"{meshFolder}/{name}";
                    File.Move(from, manifest.PathOf(to), overwrite: true);
                    manifest.Add(to, "mesh-gltf-buffer", key);
                    written.Add(to);
                    buffer["uri"] = Uri.EscapeDataString(name);
                }

                // The tool names each material but gives it no pictures; Arkive reads the material and writes its
                // colour, normal and glow pictures into the shared textures folder.
                var images = new JsonArray();
                var gltfTextures = new JsonArray();
                var imageIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                async Task<JsonObject?> Picture(ExportReference? texture)
                {
                    if (texture is null) return null;
                    var at = await textures.WriteAsync(game, texture, request.Textures, cancellationToken).ConfigureAwait(false);
                    if (at is null) return null;
                    pictures.Add(at);
                    written.Add(at);
                    if (!imageIndex.TryGetValue(at, out var index))
                    {
                        var image = new JsonObject { ["uri"] = RelativeUri(meshFolder, at), ["name"] = texture.Key };
                        if (request.Textures == ExportTextureFormat.Png) image["mimeType"] = "image/png";
                        images.Add(image);
                        gltfTextures.Add(new JsonObject { ["source"] = images.Count - 1 });
                        imageIndex[at] = index = gltfTextures.Count - 1;
                    }
                    return new JsonObject { ["index"] = index };
                }
                foreach (var node in document["materials"] as JsonArray ?? [])
                {
                    if (node is not JsonObject material || material["name"]?.GetValue<string>() is not { } name) continue;
                    var extras = new JsonObject();
                    material["extras"] = extras;
                    if (!materialKeys.TryGetValue(name, out var materialKey))
                    {
                        extras["note"] = "The package does not name a material of this name, so its pictures were not found.";
                        continue;
                    }
                    extras["source"] = materialKey;
                    if (!materialCache.TryGetValue(materialKey, out var info)) materialCache[materialKey] = info = ZoneAssets.ReadMaterial(game, materialKey);
                    if (info is null)
                    {
                        extras["note"] = "The material's settings were not read; the tool's placeholder colour is kept.";
                        continue;
                    }
                    materialsRead++;
                    var pbr = material["pbrMetallicRoughness"] as JsonObject ?? new JsonObject();
                    material["pbrMetallicRoughness"] = pbr;
                    var tint = info.Tint;
                    pbr["baseColorFactor"] = GltfBuilder.Numbers(Math.Clamp(tint.X, 0, 1), Math.Clamp(tint.Y, 0, 1), Math.Clamp(tint.Z, 0, 1), 1);
                    pbr["metallicFactor"] = 0;
                    pbr["roughnessFactor"] = 0.85;
                    if (await Picture(info.BaseColour).ConfigureAwait(false) is { } colour) pbr["baseColorTexture"] = colour;
                    if (await Picture(info.Normal).ConfigureAwait(false) is { } normal) material["normalTexture"] = normal;
                    if (await Picture(info.Emissive).ConfigureAwait(false) is { } glow)
                    {
                        material["emissiveTexture"] = glow;
                        material["emissiveFactor"] = GltfBuilder.Numbers(1, 1, 1);
                    }
                    if (info.CutOut)
                    {
                        material["alphaMode"] = "MASK";
                        material["alphaCutoff"] = 0.5;
                    }
                    extras["parents"] = new JsonArray(info.Chain.Select(item => (JsonNode)item).ToArray());
                    extras["textures"] = new JsonObject(info.Textures.Select(pair => KeyValuePair.Create(pair.Key, (JsonNode?)pair.Value.Key)));
                    extras["note"] = "Colour, normal and glow pictures are told from the others by their parameter names; every texture the material sets is listed here.";
                }
                if (images.Count > 0)
                {
                    document["images"] = images;
                    document["textures"] = gltfTextures;
                }
                document["asset"] ??= new JsonObject();
                if (document["asset"]!["extras"] is not JsonObject assetExtras) document["asset"]!["extras"] = assetExtras = [];
                assetExtras["arkive"] = $"Mesh written by the external tool (UModel) from {key}. Arkive read its materials and pointed them at pictures in the export's shared textures folder.";
                ExportJson.Write(target, document);
                foreach (var problem in GltfCheck.File(target, imagesMustExist: true)) manifest.Skip($"{key} ({Path.GetFileName(target)})", problem);
                manifest.Add(relative, "mesh-gltf", key);
                written.Insert(0, relative);
            }
            manifest.FinishUnit(unit, inputs, written.Distinct(StringComparer.OrdinalIgnoreCase));
            return new CharacterMeshExport(key, written.Where(path => path.EndsWith(".gltf", StringComparison.OrdinalIgnoreCase)).Distinct().ToArray(),
                materialsRead, pictures.Count, false, null);
        }
        catch (Exception exception) when (exception is UmodelBridgeException or IOException or InvalidDataException or UnauthorizedAccessException or
                                              System.Text.Json.JsonException)
        {
            manifest.Skip(key, exception.Message);
            return new CharacterMeshExport(key, [], 0, 0, false, exception.Message);
        }
        finally
        {
            try { if (Directory.Exists(work)) Directory.Delete(work, recursive: true); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
    }

    // The materials a package holds or points at, by name, as package.object.
    private static Dictionary<string, string> MaterialsNamedIn(ExportGame game, string packagePath)
    {
        var found = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using var package = game.OpenPackageFile(packagePath);
        for (var index = 1; index <= package.Catalog.Exports.Count; index++)
            if (package.ClassOf(index).Contains("material", StringComparison.Ordinal) && package.Reference(index) is { } local)
                found.TryAdd(local.Object, local.Key);
        for (var index = 1; index <= package.Catalog.Imports.Count; index++)
            if (package.Reference(-index) is { } import && import.Class.Contains("material", StringComparison.Ordinal))
                found.TryAdd(import.Object, import.Key);
        return found;
    }

    private static string RelativeUri(string fromFolder, string relativeFile) =>
        string.Join('/', Path.GetRelativePath(fromFolder, relativeFile).Replace('\\', '/').Split('/').Select(Uri.EscapeDataString));

    // Compares each animation glTF's bones with the mesh glTF of the mesh whose skeleton it uses.
    private static List<string> CheckSkeletons(ExportManifest manifest, IReadOnlyList<CharacterMeshExport> meshes, AnimationExportResult animations)
    {
        var checks = new List<string>();
        foreach (var set in animations.Sets)
        {
            if (set.Gltf.Count == 0 || set.SkeletonOf is null) continue;
            var mesh = meshes.FirstOrDefault(item => item.Mesh.Equals(set.SkeletonOf, StringComparison.OrdinalIgnoreCase) && item.Gltf.Count > 0);
            if (mesh is null)
            {
                checks.Add($"{set.Set}: uses the skeleton of {set.SkeletonOf}, which is not a mesh of this kit; not compared.");
                continue;
            }
            try
            {
                var agreement = AnimationSkeletonAgreement.Compare(manifest.PathOf(mesh.Gltf[0]), manifest.PathOf(set.Gltf[0]));
                checks.Add(agreement.Agrees
                    ? $"{set.Set}: all {agreement.Bones} bones agree with {mesh.Gltf[0]} (largest rest difference {agreement.LargestPositionDifference:G3} m, {agreement.LargestRotationDifference:G3})"
                    : $"{set.Set}: {agreement.Matched}/{agreement.Bones} bones found in {mesh.Gltf[0]}, {agreement.SameParent} with the same parent; " +
                      string.Join("; ", agreement.Differing));
            }
            catch (InvalidDataException exception)
            {
                checks.Add($"{set.Set}: not compared: {exception.Message}");
            }
        }
        return checks;
    }
}
