using System.Diagnostics;
using System.Text.Json.Nodes;
using Arkive.Core.Discovery;
using Arkive.Core.External;

namespace Arkive.Core.Extraction;

/// <summary>Which animation sets an export saves, and how.</summary>
public sealed record AnimationExportRequest
{
    /// <summary>Animation sets by package.object.</summary>
    public IReadOnlyList<string> Sets { get; init; } = [];

    /// <summary>Packages whose every animation set is saved.</summary>
    public IReadOnlyList<string> Packages { get; init; } = [];

    /// <summary>Also write the sequences as glTF animations on the skeleton of a mesh (one file per set).</summary>
    public bool Gltf { get; init; }

    /// <summary>With <see cref="Gltf"/>: one glTF file per sequence instead of one per set.</summary>
    public bool GltfPerSequence { get; init; }

    /// <summary>
    /// The skeletal mesh (package.object) whose skeleton the glTF files use. When not given, each set's own preview
    /// mesh is used, or the first skeletal mesh of the package the set's package is named after (x for x_ani).
    /// </summary>
    public string? Skeleton { get; init; }

    /// <summary>The folder in the export the sets go into, each as &lt;folder&gt;/&lt;package&gt;/&lt;set&gt;.*.</summary>
    public string Folder { get; init; } = "animations";
}

/// <summary>A game notify placed on a sequence: when it fires and what it is.</summary>
/// <param name="Notify">The notify object as package.object, when it has one.</param>
public sealed record AnimationNotify(float? Time, float? Duration, string? Notify, string? Class, string? Comment);

/// <summary>One sequence of an exported set: as the .psa holds it, with what the game's own properties add.</summary>
/// <param name="Seconds">(frames - 1) / rate, the time of the last key.</param>
/// <param name="GameLength">The length the game's sequence states, in seconds.</param>
public sealed record AnimationSequenceExport(
    string Name,
    int Frames,
    float Rate,
    double Seconds,
    int? GameFrames,
    float? GameLength,
    float? RateScale,
    IReadOnlyList<AnimationNotify> Notifies);

/// <summary>One set an export saved (or did not, with the reason).</summary>
/// <param name="Set">package.object.</param>
/// <param name="Psa">The .psa in the export folder (relative path), or null.</param>
/// <param name="Gltf">The glTF file(s) in the export folder (relative paths).</param>
/// <param name="Info">The JSON listing the sequences (relative path), or null.</param>
/// <param name="SkeletonOf">The mesh (package.object) whose skeleton the glTF uses.</param>
/// <param name="Reused">True when everything was already in the folder unchanged and nothing was written.</param>
/// <param name="NotWritten">Why the set, or its glTF, was not written; null when all was.</param>
public sealed record AnimationSetExport(
    string Set,
    string? Psa,
    IReadOnlyList<string> Gltf,
    string? Info,
    int Sequences,
    int Bones,
    long Frames,
    string? SkeletonOf,
    bool Reused,
    string? NotWritten);

/// <summary>What an animation export did.</summary>
/// <param name="Failures">Sets, packages or glTF files asked for that were not written (each with its reason in the manifest).</param>
public sealed record AnimationExportResult(IReadOnlyList<AnimationSetExport> Sets, int Failures, double Seconds)
{
    /// <summary>Which tool made which file, for a command's output.</summary>
    public const string Producers =
        ".psa: the external tool (UModel), exporting the set's compressed keys as raw ActorX keys; " +
        ".json: Arkive, from the .psa and the game's own sequence properties; " +
        ".gltf/.bin: Arkive, converting the .psa onto the skeleton of the external tool's .psk of the mesh.";
}

/// <summary>
/// Saves the game's animation sets. The keys are compressed in the game (ACL), which Arkive does not decode, so the
/// external tool exports each set as an ActorX .psa; Arkive adds a JSON list of the sequences (frames, rate, length,
/// notifies) and, when asked, glTF animations on the skeleton of a mesh. Files go under
/// <c>&lt;folder&gt;/&lt;package&gt;/&lt;set&gt;.psa|.json|.gltf</c>, are listed in the export's manifest, and a set already
/// there unchanged is not exported again.
/// </summary>
public static class AnimationExport
{
    private const int FormatVersion = 1;

    /// <exception cref="ArgumentException">A set is not written as package.object.</exception>
    public static async Task<AnimationExportResult> ExportAsync(ExportGame game, ExportManifest manifest, AnimationExportRequest request,
        IProgress<ExportProgress>? progress, CancellationToken cancellationToken)
    {
        var watch = Stopwatch.StartNew();
        var targets = Targets(game, manifest, request, out var failures);
        var results = new List<AnimationSetExport>();
        var skeletons = new Dictionary<string, AnimationSkeleton?>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < targets.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (package, exportIndex, set) = targets[index];
            var name = $"{package}.{set}";
            progress?.Report(new ExportProgress("animation sets", index, targets.Count, name));
            AnimationSetExport result;
            try
            {
                result = await ExportSetAsync(game, manifest, request, package, exportIndex, skeletons, progress, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is UmodelBridgeException or IOException or InvalidDataException or UnauthorizedAccessException)
            {
                manifest.Skip(name, exception.Message);
                result = new AnimationSetExport(name, null, [], null, 0, 0, 0, null, false, exception.Message);
            }
            if (result.NotWritten is not null) failures++;
            results.Add(result);
            manifest.Save();
        }
        progress?.Report(new ExportProgress("animation sets", targets.Count, targets.Count, "done"));
        return new AnimationExportResult(results, failures, watch.Elapsed.TotalSeconds);
    }

    /// <summary>The animation sets of a package, by export number and name.</summary>
    public static IReadOnlyList<(int ExportIndex, string Name)> SetsOf(ExportGame game, string package)
    {
        using var opened = game.OpenPackage(package);
        return opened is null ? [] : AnimationSetInfo.SetsOf(opened);
    }

    // The sets asked for; one that is not in the game is written down as left out and counted in missing.
    private static List<(string Package, int ExportIndex, string Name)> Targets(ExportGame game, ExportManifest manifest, AnimationExportRequest request,
        out int missing)
    {
        var targets = new List<(string, int, string)>();
        missing = 0;
        foreach (var set in request.Sets)
        {
            var dot = set.IndexOf('.');
            if (dot <= 0 || dot == set.Length - 1) throw new ArgumentException($"An animation set is named as package.object, not '{set}'.");
            var package = set[..dot].ToLowerInvariant();
            var name = set[(dot + 1)..];
            using var opened = game.OpenPackage(package);
            if (opened is null)
            {
                manifest.Skip(set, NoPackage(game, package));
                missing++;
                continue;
            }
            var found = AnimationSetInfo.SetsOf(opened).FirstOrDefault(item => item.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (found.ExportIndex == 0)
            {
                manifest.Skip(set, "The package has no animation set of that name.");
                missing++;
            }
            else targets.Add((package, found.ExportIndex, found.Name));
        }
        foreach (var name in request.Packages)
        {
            var package = name.ToLowerInvariant();
            using var opened = game.OpenPackage(package);
            if (opened is null)
            {
                manifest.Skip(package, NoPackage(game, package));
                missing++;
                continue;
            }
            var sets = AnimationSetInfo.SetsOf(opened);
            if (sets.Count == 0)
            {
                manifest.Skip(package, "The package has no animation sets.");
                missing++;
            }
            targets.AddRange(sets.Select(item => (package, item.ExportIndex, item.Name)));
        }
        return targets.Distinct().ToList();
    }

    private static string NoPackage(ExportGame game, string package)
    {
        var near = game.PackageFiles.Keys.Where(name => name.Contains(package, StringComparison.OrdinalIgnoreCase) || (name.Length > 4 && package.Contains(name, StringComparison.OrdinalIgnoreCase)))
            .Order(StringComparer.OrdinalIgnoreCase).Take(8).ToArray();
        return "The game has no package of that name." + (near.Length > 0 ? $" Packages with a like name: {string.Join(", ", near)}." : string.Empty);
    }

    private static async Task<AnimationSetExport> ExportSetAsync(ExportGame game, ExportManifest manifest, AnimationExportRequest request,
        string package, int exportIndex, Dictionary<string, AnimationSkeleton?> skeletons, IProgress<ExportProgress>? progress,
        CancellationToken cancellationToken)
    {
        AnimationSetInfo? info;
        string setName;
        var packagePath = game.PackageFile(package)!;
        using (var opened = game.OpenPackageFile(packagePath))
        {
            setName = opened.NameOf(exportIndex);
            info = AnimationSetInfo.Read(opened, exportIndex);
        }
        var key = $"{package}.{setName}";
        var stem = $"{request.Folder.TrimEnd('/')}/{ExportManifest.SafeName(package)}/{ExportManifest.SafeName(setName)}";
        var psaRelative = stem + ".psa";
        var infoRelative = stem + ".json";
        var file = new FileInfo(packagePath);
        var skeletonMesh = request.Gltf ? request.Skeleton ?? DefaultSkeleton(game, package, info) : null;
        var stamp = $"{file.Name}|{file.Length}|{file.LastWriteTimeUtc.Ticks}";
        var inputs = $"v{FormatVersion}|{stamp}|gltf={request.Gltf}|perSequence={request.GltfPerSequence}|skeleton={skeletonMesh}";
        var unit = "animation:" + stem.ToLowerInvariant();
        if (manifest.UnitDone(unit, inputs))
        {
            var files = manifest.UnitFiles(unit);
            return Summary(manifest, key, files, skeletonMesh, reused: true, notWritten: null);
        }

        var reuse = manifest.Fact("input:" + psaRelative) == stamp && manifest.Has(psaRelative);
        if (game.Tool is null && !reuse)
            throw new IOException("The external tool (UModel) is not installed beside Arkive, and only it can read the game's compressed animation keys.");

        var written = new List<string>();
        var work = manifest.PathOf($"{request.Folder.TrimEnd('/')}/.work-{Guid.NewGuid():N}");
        try
        {
            // A .psa already in the folder unchanged (from a run without glTF, say) is used again.
            if (!reuse)
            {
                progress?.Report(new ExportProgress("animation sets", 0, 0, $"{key}: the external tool is exporting the keys"));
                var exported = await game.Tool!.ExportAnimSetAsync(packagePath, setName, work, cancellationToken).ConfigureAwait(false);
                var target = manifest.PathOf(psaRelative);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Move(exported, target, overwrite: true);
                // Check it reads before it is listed.
                using (PsaFile.Open(target)) { }
                manifest.Add(psaRelative, "animation-psa", key);
                manifest.Fact("input:" + psaRelative, stamp);
            }
            written.Add(psaRelative);

            using var psa = PsaFile.Open(manifest.PathOf(psaRelative));
            var sequences = Sequences(psa, info);
            string? notWritten = null;
            var document = new JsonObject
            {
                ["set"] = key,
                ["producedBy"] = new JsonObject
                {
                    ["psa"] = "the external tool (UModel): the game's compressed keys as raw ActorX keys, one per bone per frame",
                    ["json"] = "Arkive: the .psa's sequences with the game's own sequence properties (rate scale, notifies)",
                    ["gltf"] = request.Gltf ? "Arkive: the .psa converted onto the skeleton of the external tool's .psk of the mesh named in skeletonOf" : null,
                },
                ["bones"] = new JsonArray(psa.Bones.Select(bone => (JsonNode)bone.Name).ToArray()),
                ["previewMesh"] = info?.PreviewMesh,
                ["rotationOnly"] = info?.RotationOnly,
                ["useTranslationBones"] = info is null ? null : new JsonArray(info.UseTranslationBones.Select(name => (JsonNode)name).ToArray()),
                ["forceMeshTranslationBones"] = info is null ? null : new JsonArray(info.ForceMeshTranslationBones.Select(name => (JsonNode)name).ToArray()),
                ["psaUnits"] = "ActorX as the external tool writes it: centimetres, positions and rotations of each bone relative to its parent, " +
                               "the game's y negated and every bone but the first conjugated",
                ["sequences"] = new JsonArray(sequences.Select(sequence => (JsonNode)System.Text.Json.JsonSerializer.SerializeToNode(sequence, ExportJson.Indented)!).ToArray()),
            };
            if (info is not null && info.Sequences.Count != psa.Sequences.Count)
                document["note"] = $"The game's set lists {info.Sequences.Count} sequence(s); the external tool exported {psa.Sequences.Count}.";

            if (request.Gltf)
            {
                var skeleton = skeletonMesh is null ? null : await SkeletonAsync(game, skeletonMesh, work, skeletons, cancellationToken).ConfigureAwait(false);
                if (skeleton is null)
                {
                    notWritten = skeletonMesh is null
                        ? "No glTF: the set names no mesh and no skeletal mesh was found beside it; give one with the skeleton option."
                        : $"No glTF: the skeleton of {skeletonMesh} could not be read.";
                    manifest.Skip(key + " (glTF)", notWritten);
                }
                else
                {
                    var gltf = WriteGltf(manifest, request, stem, psa, skeleton, info, key, cancellationToken, out var report);
                    written.AddRange(gltf);
                    document["skeletonOf"] = skeletonMesh;
                    document["gltf"] = report;
                    if (gltf.Count == 0)
                    {
                        notWritten = "No glTF: no sequence could be written.";
                        manifest.Skip(key + " (glTF)", notWritten);
                    }
                }
            }

            var infoPath = manifest.PathOf(infoRelative);
            ExportJson.Write(infoPath, document);
            manifest.Add(infoRelative, "animation-info", key);
            written.Add(infoRelative);
            if (notWritten is null) manifest.FinishUnit(unit, inputs, written);
            return Summary(manifest, key, written, skeletonMesh, reused: false, notWritten);
        }
        finally
        {
            try { if (Directory.Exists(work)) Directory.Delete(work, recursive: true); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
    }

    private static AnimationSetExport Summary(ExportManifest manifest, string key, IReadOnlyList<string> files, string? skeleton, bool reused, string? notWritten)
    {
        var psa = files.FirstOrDefault(file => file.EndsWith(".psa", StringComparison.OrdinalIgnoreCase));
        int sequences = 0, bones = 0;
        long frames = 0;
        if (psa is not null)
        {
            using var read = PsaFile.Open(manifest.PathOf(psa));
            sequences = read.Sequences.Count;
            bones = read.Bones.Count;
            frames = read.Sequences.Sum(sequence => (long)sequence.FrameCount);
        }
        return new AnimationSetExport(key, psa, files.Where(file => file.EndsWith(".gltf", StringComparison.OrdinalIgnoreCase)).ToArray(),
            files.FirstOrDefault(file => file.EndsWith(".json", StringComparison.OrdinalIgnoreCase)), sequences, bones, frames, skeleton, reused, notWritten);
    }

    private static List<string> WriteGltf(ExportManifest manifest, AnimationExportRequest request, string stem, PsaFile psa, AnimationSkeleton skeleton,
        AnimationSetInfo? info, string key, CancellationToken cancellationToken, out JsonObject report)
    {
        var settings = new AnimationGltfSettings { Source = key, Translation = info?.Translation ?? AnimationTranslationRule.AsStored };
        AnimationGltfResult result;
        if (request.GltfPerSequence)
        {
            var folder = manifest.PathOf(stem);
            Directory.CreateDirectory(folder);
            result = AnimationGltfWriter.WriteClips(psa, skeleton, folder, settings, cancellationToken: cancellationToken);
        }
        else
        {
            var path = manifest.PathOf(stem + ".gltf");
            result = AnimationGltfWriter.WriteSet(psa, skeleton, path, settings, cancellationToken: cancellationToken);
        }
        var written = new List<string>();
        var problems = new List<string>();
        foreach (var path in result.GltfPaths)
        {
            var found = GltfCheck.File(path, imagesMustExist: false);
            var relative = manifest.Relative(path);
            if (found.Count > 0)
            {
                // A file that does not hang together is not kept.
                problems.AddRange(found.Select(problem => $"{relative}: {problem}"));
                File.Delete(path);
                File.Delete(GltfBuilder.BufferPath(path));
                continue;
            }
            manifest.Add(relative, "animation-gltf", key);
            manifest.Add(manifest.Relative(GltfBuilder.BufferPath(path)), "animation-gltf-buffer", key);
            written.Add(relative);
            written.Add(manifest.Relative(GltfBuilder.BufferPath(path)));
        }
        foreach (var clip in result.Clips.Where(clip => clip.NotWritten is not null))
            manifest.Skip($"{key}.{clip.Sequence} (glTF)", clip.NotWritten!);
        foreach (var problem in problems) manifest.Skip(key + " (glTF)", problem);
        report = new JsonObject
        {
            ["files"] = new JsonArray(written.Where(path => path.EndsWith(".gltf", StringComparison.OrdinalIgnoreCase)).Select(path => (JsonNode)path).ToArray()),
            ["clips"] = result.Clips.Count(clip => clip.NotWritten is null),
            ["clipsNotWritten"] = new JsonArray(result.Clips.Where(clip => clip.NotWritten is not null)
                .Select(clip => (JsonNode)$"{clip.Sequence}: {clip.NotWritten}").ToArray()),
            ["tracksWithoutBone"] = new JsonArray(result.TracksWithoutBone.Select(name => (JsonNode)name).ToArray()),
            ["bonesWithoutTrack"] = result.BonesWithoutTrack.Count,
            ["conventions"] = AnimationGltfWriter.Conventions(),
        };
        if (problems.Count > 0) report["problems"] = new JsonArray(problems.Select(problem => (JsonNode)problem).ToArray());
        return written;
    }

    // Each sequence of the .psa, with the game's own properties of the sequence of that name when Arkive read them.
    private static List<AnimationSequenceExport> Sequences(PsaFile psa, AnimationSetInfo? info)
    {
        var own = info?.Sequences.GroupBy(sequence => sequence.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
        return psa.Sequences.Select(sequence =>
        {
            var stated = own?.GetValueOrDefault(sequence.Name);
            var seconds = sequence.FrameCount > 1 && sequence.Rate > 0 ? (sequence.FrameCount - 1) / (double)sequence.Rate : 0;
            return new AnimationSequenceExport(sequence.Name, sequence.FrameCount, sequence.Rate, seconds, stated?.Frames, stated?.LengthSeconds,
                stated?.RateScale, stated?.Notifies ?? []);
        }).ToList();
    }

    // The mesh whose skeleton a set plays on: the one it names, or the first skeletal mesh of the package it is named after.
    private static string? DefaultSkeleton(ExportGame game, string package, AnimationSetInfo? info)
    {
        if (info?.PreviewMesh is { Length: > 0 } preview)
        {
            var parts = preview.Split('.');
            if (parts.Length >= 2 && FindMesh(game, parts[0], parts[^1]) is not null) return $"{parts[0].ToLowerInvariant()}.{parts[^1]}";
        }
        foreach (var candidate in new[] { package.EndsWith("_ani", StringComparison.OrdinalIgnoreCase) ? package[..^4] : null, package })
        {
            if (candidate is null) continue;
            using var opened = game.OpenPackage(candidate);
            if (opened is null) continue;
            var meshes = SkeletalMeshesOf(opened);
            if (meshes.Count == 0) continue;
            var best = meshes.FirstOrDefault(mesh => mesh.Name.Equals(candidate, StringComparison.OrdinalIgnoreCase));
            return $"{candidate}.{(best.Name ?? meshes[0].Name)}";
        }
        return null;
    }

    /// <summary>The skeletal meshes of a package, by export number and name.</summary>
    public static IReadOnlyList<(int ExportIndex, string Name)> SkeletalMeshesOf(ExportPackage package)
    {
        var meshes = new List<(int, string)>();
        for (var index = 1; index <= package.Catalog.Exports.Count; index++)
            if (package.ClassOf(index) is "skeletalmesh" or "skeletalmesh3") meshes.Add((index, package.NameOf(index)));
        return meshes;
    }

    private static (string Path, string Name)? FindMesh(ExportGame game, string package, string name)
    {
        using var opened = game.OpenPackage(package);
        if (opened is null) return null;
        var found = SkeletalMeshesOf(opened).FirstOrDefault(mesh => mesh.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        return found.Name is null ? null : (opened.Path, found.Name);
    }

    private static async Task<AnimationSkeleton?> SkeletonAsync(ExportGame game, string mesh, string work, Dictionary<string, AnimationSkeleton?> cache,
        CancellationToken cancellationToken)
    {
        if (cache.TryGetValue(mesh, out var known)) return known;
        AnimationSkeleton? skeleton = null;
        var dot = mesh.IndexOf('.');
        if (game.Tool is not null && dot > 0 && FindMesh(game, mesh[..dot], mesh[(dot + 1)..]) is { } found)
        {
            try
            {
                var psk = await game.Tool.ExportSkeletonAsync(found.Path, found.Name, Path.Combine(work, "skeleton"), cancellationToken).ConfigureAwait(false);
                skeleton = AnimationSkeleton.FromPsk(psk, mesh);
            }
            catch (Exception exception) when (exception is UmodelBridgeException or IOException or InvalidDataException)
            {
                skeleton = null;
            }
        }
        cache[mesh] = skeleton;
        return skeleton;
    }
}
