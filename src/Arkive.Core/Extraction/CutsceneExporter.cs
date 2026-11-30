using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Arkive.Core.Discovery;

namespace Arkive.Core.Extraction;

/// <summary>Which cutscenes to save: the levels of game zones, of maps named by their persistent level, or level packages by name.</summary>
public sealed record CutsceneExportRequest
{
    public IReadOnlyList<long> ZoneIds { get; init; } = [];

    /// <summary>Maps by their persistent level (lv_x_ps) or the part of the name all their levels share (lv_x).</summary>
    public IReadOnlyList<string> Maps { get; init; } = [];

    /// <summary>Level packages by name (lv_x_scene01a).</summary>
    public IReadOnlyList<string> Levels { get; init; } = [];

    /// <summary>Also write each cutscene's actors and their movement as glTF.</summary>
    public bool Gltf { get; init; } = true;

    /// <summary>How many times a second movement is read off for the glTF animation (besides every key).</summary>
    public int SamplesPerSecond { get; init; } = 30;
}

/// <summary>
/// An animation a cutscene plays: the set it was found in, its name, and the sequence (package.object). When no set of
/// its group has a sequence of that name, the set and the sequence object are null and <see cref="LookedIn"/> names
/// the sets that were looked through.
/// </summary>
public sealed record CutsceneAnimation(string? AnimSet, string Sequence, string? Object)
{
    public IReadOnlyList<string> LookedIn { get; init; } = [];
}

/// <summary>A game object a cutscene refers to that is not one of the lists of <see cref="CutsceneCast"/>: its package.object and class.</summary>
public sealed record CutsceneReference(string Object, string Class);

/// <summary>
/// What a cutscene uses that other exports save: the meshes of the actors it drives, the animation sets and the
/// sequences its animation tracks play, and the sound events and effects it starts. Each is package.object.
/// </summary>
public sealed record CutsceneCast(
    IReadOnlyList<string> SkeletalMeshes,
    IReadOnlyList<string> StaticMeshes,
    IReadOnlyList<string> AnimSets,
    IReadOnlyList<CutsceneAnimation> AnimSequences,
    IReadOnlyList<string> AnimTrees,
    IReadOnlyList<string> ParticleSystems,
    IReadOnlyList<string> SoundEvents,
    IReadOnlyList<string> Materials,
    IReadOnlyList<CutsceneReference> Other)
{
    public static CutsceneCast Empty { get; } = new([], [], [], [], [], [], [], [], []);

    /// <summary>Everything of several casts, each once, in order.</summary>
    public static CutsceneCast Merge(IEnumerable<CutsceneCast> casts)
    {
        var all = casts.ToArray();
        static IReadOnlyList<string> Join(IEnumerable<string> items) => items.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).ToArray();
        return new CutsceneCast(
            Join(all.SelectMany(cast => cast.SkeletalMeshes)),
            Join(all.SelectMany(cast => cast.StaticMeshes)),
            Join(all.SelectMany(cast => cast.AnimSets)),
            all.SelectMany(cast => cast.AnimSequences).DistinctBy(item => (item.AnimSet?.ToLowerInvariant(), item.Sequence.ToLowerInvariant()))
                .OrderBy(item => item.AnimSet ?? string.Empty, StringComparer.Ordinal).ThenBy(item => item.Sequence, StringComparer.Ordinal).ToArray(),
            Join(all.SelectMany(cast => cast.AnimTrees)),
            Join(all.SelectMany(cast => cast.ParticleSystems)),
            Join(all.SelectMany(cast => cast.SoundEvents)),
            Join(all.SelectMany(cast => cast.Materials)),
            all.SelectMany(cast => cast.Other).DistinctBy(item => item.Object.ToLowerInvariant()).OrderBy(item => item.Object, StringComparer.Ordinal).ToArray());
    }
}

/// <summary>One cutscene that was saved: where its files are and how much of it was read.</summary>
/// <param name="DecodedTracks">Tracks of a known class whose every value was read.</param>
/// <param name="AnimatedActors">Actors whose movement over the scene is in the glTF.</param>
/// <param name="Gltf">The glTF file, or null when the scene drives no actor placed in its level (or glTF was not asked for).</param>
public sealed record CutsceneFile(string Level, string Name, string Class, float Length, int Groups, int Tracks, int DecodedTracks, int Actors, int Cameras,
    int AnimatedActors, string Json, string? Gltf, CutsceneCast Cast, IReadOnlyList<string> NotRead);

/// <summary>The cutscenes of one level package as saved, and what was left out of the level as a whole.</summary>
public sealed record CutsceneLevelResult(string Level, IReadOnlyList<CutsceneFile> Cutscenes, IReadOnlyList<string> NotRead, IReadOnlyList<string> Files,
    IReadOnlyList<string> Problems);

/// <summary>What a cutscene export wrote, and what the cutscenes use that other exports can save.</summary>
/// <param name="LevelsLooked">Every level package looked through.</param>
/// <param name="Levels">The levels that hold at least one cutscene.</param>
/// <param name="Problems">Files that failed their check after they were written, and levels that could not be read.</param>
public sealed record CutsceneExportResult(IReadOnlyList<string> LevelsLooked, IReadOnlyList<CutsceneLevelResult> Levels, CutsceneCast Cast, int Matinees,
    int Groups, int Tracks, int DecodedTracks, int Cameras, int AnimatedActors, IReadOnlyList<string> Files, IReadOnlyList<string> Problems, double Seconds);

/// <summary>
/// Saves the cutscenes (Matinee sequences) of levels: for each, a JSON file with its groups, the actors they drive and
/// every track with its keys, and a glTF file with those actors (cameras as glTF cameras) and their movement over the
/// scene. Files go under <c>cutscenes/&lt;level&gt;/</c> of the export folder. A level already saved from the same
/// package file is not written again. The meshes and animations the cutscenes use are listed, not saved: the
/// result's <see cref="CutsceneExportResult.Cast"/> is for the exports that save those.
/// </summary>
public static class CutsceneExporter
{
    public const int FormatVersion = 1;

    private static readonly JsonSerializerOptions Json = new(ExportJson.Indented) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    public static async Task<CutsceneExportResult> ExportAsync(ExportGame game, ExportManifest manifest, CutsceneExportRequest request,
        IProgress<ExportProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        if (request.SamplesPerSecond is < 1 or > 240) throw new ArgumentException("A scene is read off 1 to 240 times a second.", nameof(request));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var levels = Levels(game, request, cancellationToken);
        var animSets = new ConcurrentDictionary<string, Lazy<AnimSetIndex?>>(StringComparer.OrdinalIgnoreCase);
        var results = new ConcurrentBag<CutsceneLevelResult>();
        var problems = new ConcurrentBag<string>();
        var done = 0;
        await Parallel.ForEachAsync(levels, new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 1, 6), CancellationToken = cancellationToken },
            (level, token) =>
            {
                try
                {
                    if (ExportLevel(game, manifest, request, level, animSets, token) is { } result)
                    {
                        results.Add(result);
                        foreach (var problem in result.Problems) problems.Add($"{level}: {problem}");
                    }
                }
                catch (Exception exception) when (exception is IOException or InvalidDataException or NotSupportedException or UnauthorizedAccessException or
                                                      Packages.PackageFormatException or ArgumentException or IndexOutOfRangeException)
                {
                    problems.Add($"{level}: the level could not be read: {exception.Message}");
                    manifest.Skip(level, $"The level could not be read: {exception.Message}");
                }
                progress?.Report(new ExportProgress("Cutscenes", Interlocked.Increment(ref done), levels.Count, level));
                return ValueTask.CompletedTask;
            }).ConfigureAwait(false);
        manifest.Save();

        var ordered = results.OrderBy(result => result.Level, StringComparer.Ordinal).ToArray();
        var cutscenes = ordered.SelectMany(result => result.Cutscenes).ToArray();
        return new CutsceneExportResult(levels, ordered, CutsceneCast.Merge(cutscenes.Select(cutscene => cutscene.Cast)), cutscenes.Length,
            cutscenes.Sum(cutscene => cutscene.Groups), cutscenes.Sum(cutscene => cutscene.Tracks), cutscenes.Sum(cutscene => cutscene.DecodedTracks),
            cutscenes.Sum(cutscene => cutscene.Cameras), cutscenes.Sum(cutscene => cutscene.AnimatedActors),
            ordered.SelectMany(result => result.Files).ToArray(), problems.Order(StringComparer.Ordinal).ToArray(), Math.Round(watch.Elapsed.TotalSeconds, 1));
    }

    /// <summary>The level packages a request names, each once, in order.</summary>
    /// <exception cref="ArgumentException">A zone, map or level the game does not have, or a request that names none.</exception>
    public static IReadOnlyList<string> Levels(ExportGame game, CutsceneExportRequest request, CancellationToken cancellationToken = default)
    {
        var levels = new List<string>();
        if (request.ZoneIds.Count > 0) levels.AddRange(ZoneLevels.ForZones(game, request.ZoneIds, cancellationToken).SelectMany(map => map.Levels));
        foreach (var map in request.Maps) levels.AddRange(ZoneLevels.ForMap(game, map).Levels);
        foreach (var level in request.Levels)
            levels.Add(game.PackageFile(level) is not null ? level : throw new ArgumentException($"The game has no level package named {level}."));
        if (levels.Count == 0 && request.ZoneIds.Count == 0 && request.Maps.Count == 0)
            throw new ArgumentException("Say which cutscenes: one or more zones, maps or level packages.");
        return levels.Select(level => level.ToLowerInvariant()).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
    }

    private static CutsceneLevelResult? ExportLevel(ExportGame game, ExportManifest manifest, CutsceneExportRequest request, string level,
        ConcurrentDictionary<string, Lazy<AnimSetIndex?>> animSets, CancellationToken cancellationToken)
    {
        if (game.PackageFile(level) is not { } path) return null;
        var file = new FileInfo(path);
        var folder = $"cutscenes/{ExportManifest.SafeName(level)}";
        var summaryFile = $"{folder}/level.json";
        var inputs = $"v{FormatVersion}|gltf={request.Gltf}|{request.SamplesPerSecond}|{level}:{file.Length}:{file.LastWriteTimeUtc.Ticks}";
        var unit = "cutscenes:" + level;
        if (manifest.UnitDone(unit, inputs))
        {
            // A level with no cutscene wrote nothing; one with cutscenes wrote its summary.
            if (!manifest.UnitFiles(unit).Contains(summaryFile, StringComparer.OrdinalIgnoreCase)) return null;
            if (manifest.Has(summaryFile) && JsonSerializer.Deserialize<CutsceneLevelResult>(File.ReadAllText(manifest.PathOf(summaryFile)), Json) is { } saved)
            {
                // The list keeps files from run to run, not what was left out: that is written down again.
                RecordSkips(manifest, saved);
                return saved;
            }
        }

        using var package = game.OpenPackage(level);
        if (package is null) return null;
        // Most levels hold no cutscene: their list of objects says so without reading any.
        var hasMatinee = false;
        for (var index = 1; index <= package.Catalog.Exports.Count && !hasMatinee; index++) hasMatinee = MatineeReader.IsMatineeClass(package.ClassOf(index));
        if (!hasMatinee)
        {
            manifest.FinishUnit(unit, inputs, []);
            return null;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var read = MatineeReader.Read(package);
        Directory.CreateDirectory(manifest.PathOf(folder));
        var files = new List<string>();
        var problems = new List<string>();
        var cutscenes = new List<CutsceneFile>();
        foreach (var matinee in read.Matinees)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = ExportManifest.SafeName(matinee.Name);
            var cast = Cast(game, matinee, animSets);
            string? gltfFile = null;
            CutsceneGltfResult? gltf = null;
            if (request.Gltf)
            {
                var gltfPath = $"{folder}/{name}.gltf";
                gltf = CutsceneGltf.Write(matinee, manifest.PathOf(gltfPath), request.SamplesPerSecond);
                if (gltf is not null)
                {
                    gltfFile = gltfPath;
                    files.Add(gltfPath);
                    if (File.Exists(GltfBuilder.BufferPath(manifest.PathOf(gltfPath)))) files.Add(Path.ChangeExtension(gltfPath, ".bin"));
                    foreach (var problem in GltfCheck.File(manifest.PathOf(gltfPath), imagesMustExist: false)) problems.Add($"{gltfPath}: {problem}");
                }
            }

            var notRead = NotRead(matinee, gltf);
            var jsonFile = $"{folder}/{name}.json";
            ExportJson.Write(manifest.PathOf(jsonFile), ToJson(matinee, cast, request.Gltf ? gltf : null, gltfFile is null ? null : Path.GetFileName(gltfFile), request.Gltf, request.SamplesPerSecond));
            files.Add(jsonFile);

            var tracks = matinee.AllTracks().ToArray();
            cutscenes.Add(new CutsceneFile(level, matinee.Name, matinee.Class, matinee.Length, matinee.Groups.Count, tracks.Length, tracks.Count(track => track.Decoded),
                matinee.Groups.Sum(group => group.Actors.Count), gltf?.Cameras ?? 0, gltf?.Animated ?? 0, jsonFile, gltfFile, cast, notRead));
        }

        var result = new CutsceneLevelResult(level, cutscenes, read.NotRead, files.Append(summaryFile).ToArray(), problems);
        RecordSkips(manifest, result);
        File.WriteAllText(manifest.PathOf(summaryFile), JsonSerializer.Serialize(result, Json), new UTF8Encoding(false));
        files.Add(summaryFile);
        foreach (var written in files)
            manifest.Add(written, written.EndsWith(".json", StringComparison.Ordinal) ? "cutscene" : "cutscene-scene", package.Alias);
        if (problems.Count == 0) manifest.FinishUnit(unit, inputs, files);
        return result;
    }

    private static void RecordSkips(ExportManifest manifest, CutsceneLevelResult level)
    {
        for (var index = 0; index < level.NotRead.Count; index++) manifest.Skip($"{level.Level}#{index + 1}", level.NotRead[index]);
        foreach (var cutscene in level.Cutscenes)
            for (var index = 0; index < cutscene.NotRead.Count; index++) manifest.Skip($"{cutscene.Level}.{cutscene.Name}#{index + 1}", cutscene.NotRead[index]);
    }

    /// <summary>
    /// What of a cutscene was not read or not written, each in plain words: the scene's own notes, each track's, each
    /// group without its actor, and each actor whose movement the glTF leaves out.
    /// </summary>
    public static IReadOnlyList<string> NotRead(Matinee matinee, CutsceneGltfResult? gltf)
    {
        var notes = new List<string>(matinee.NotRead);
        foreach (var group in matinee.Groups)
        {
            if (group.Unbound is { } unbound) notes.Add($"group {group.Name} drives no actor of the level: {unbound}");
            foreach (var track in group.Tracks.SelectMany(track => (track.SubTracks ?? []).Prepend(track)))
            {
                if (track.Kind == "raw") notes.Add($"group {group.Name}, track {track.Name} ({track.Class}): no reading for this class; its properties are written as stored");
                foreach (var note in track.NotRead) notes.Add($"group {group.Name}, track {track.Name} ({track.Class}): {note}");
            }
        }
        if (gltf is not null) notes.AddRange(gltf.NotFollowed.Select(note => "glTF: " + note));
        return notes;
    }

    /// <summary>
    /// A cutscene's JSON file: how to read it, the scene as read (groups, actors, tracks and keys), what it uses, the
    /// glTF written beside it (<paramref name="gltfFile"/>, a name in the same folder) and what was not read.
    /// </summary>
    public static JsonObject ToJson(Matinee matinee, CutsceneCast? cast = null, CutsceneGltfResult? gltf = null, string? gltfFile = null, bool gltfAsked = true,
        int samplesPerSecond = 30)
    {
        var notRead = NotRead(matinee, gltf);
        var document = new JsonObject
        {
            ["format"] = "arkive-cutscene",
            ["version"] = FormatVersion,
            ["source"] = matinee.Source,
            ["conventions"] = new JsonObject
            {
                ["units"] = "As the game stores them: times in seconds, positions in centimetres with Z up, rotation keys of a movement track in degrees as [roll about X, pitch about Y, yaw about Z], actor rotations in rotator units (65536 a full turn) as pitch, yaw, roll.",
                ["defaults"] = "A track or key stores only what differs from its class's defaults; a value that is not written has the engine's default (a 5 second scene, keys at time 0, linear keys, movement in the level's own frame).",
                ["curves"] = "Each curve point has its time, value, arrive and leave tangents and interpolation mode (CIM_…). method is how the engine uses tangents (IMT_…).",
                ["references"] = "Objects are package.object.",
                ["tracks"] = "kind says how a track was read. A track with generic true is of a class with no reading of its own here (most are the game's own, named EF…): its curve or list of timed entries was found by its shape and every value is as stored, but what the game does with it is known only from its names. A track of kind raw has its properties as stored and nothing more.",
                ["actors"] = "A group's actors are found through the sequence's variable link named after the group. A group without one is driven by an actor the game supplies when the scene plays (a player, a monster), which the level does not name.",
                ["gltf"] = "The glTF beside this file is in metres with Y up as Arkive's map export: a game position (x, y, z) is (x, z, y) / 100 and a game transform M is S·M·S with S swapping Y and Z.",
            },
            ["matinee"] = JsonSerializer.SerializeToNode(matinee, Json),
            ["cast"] = JsonSerializer.SerializeToNode(cast ?? CutsceneCast.Empty, Json),
        };
        if (gltfFile is not null && gltf is not null)
            document["gltf"] = new JsonObject
            {
                ["file"] = gltfFile,
                ["nodes"] = gltf.Nodes,
                ["animatedActors"] = gltf.Animated,
                ["cameras"] = gltf.Cameras,
                ["samplesPerSecond"] = samplesPerSecond,
            };
        else if (gltfAsked) document["gltf"] = JsonValue.Create("not written: no group of the scene drives an actor placed in this level package");
        document["notRead"] = new JsonArray(notRead.Select(note => (JsonNode)note).ToArray());
        return document;
    }

    /// <summary>
    /// The meshes, animation sets, sequences, sound events and effects a cutscene uses. An animation track's keys
    /// name their sequence; it is looked for in its group's animation sets and in those of the actors the group drives.
    /// </summary>
    private static CutsceneCast Cast(ExportGame game, Matinee matinee, ConcurrentDictionary<string, Lazy<AnimSetIndex?>> animSets)
    {
        var skeletal = new List<string>();
        var meshes = new List<string>();
        var sets = new List<string>();
        var trees = new List<string>();
        var particles = new List<string>();
        var materials = new List<string>();
        var sounds = new List<string>(matinee.SoundEvents);
        var other = new List<CutsceneReference>();
        var sequences = new List<CutsceneAnimation>();
        foreach (var group in matinee.Groups)
        {
            var groupSets = group.AnimSets.Concat(group.Actors.SelectMany(actor => actor.Components).SelectMany(component => component.AnimSets))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            sets.AddRange(groupSets);
            foreach (var component in group.Actors.SelectMany(actor => actor.Components))
            {
                if (component.SkeletalMesh is { } skeletalMesh) skeletal.Add(skeletalMesh);
                if (component.StaticMesh is { } staticMesh) meshes.Add(staticMesh);
                if (component.AnimTree is { } tree) trees.Add(tree);
                if (component.ParticleSystem is { } particle) particles.Add(particle);
                materials.AddRange(component.Materials.OfType<string>());
            }
            foreach (var track in group.Tracks.SelectMany(track => (track.SubTracks ?? []).Prepend(track)))
            {
                foreach (var reference in track.References)
                {
                    if (reference.Class == "akevent") sounds.Add(reference.Object);
                    else if (reference.Class == "particlesystem") particles.Add(reference.Object);
                    else if (reference.Class == "animset") sets.Add(reference.Object);
                    else if (reference.Class is "skeletalmesh") skeletal.Add(reference.Object);
                    else if (reference.Class is "staticmesh") meshes.Add(reference.Object);
                    else if (reference.Class.Contains("material", StringComparison.Ordinal)) materials.Add(reference.Object);
                    else other.Add(new CutsceneReference(reference.Object, reference.Class));
                }
                if (track.Kind != "animControl") continue;
                foreach (var key in track.Keys ?? [])
                {
                    if (key["animSeqName"]?.GetValueKind() != JsonValueKind.String || key["animSeqName"]!.GetValue<string>() is not { Length: > 0 } sequence ||
                        sequence.Equals("none", StringComparison.OrdinalIgnoreCase)) continue;
                    CutsceneAnimation? found = null;
                    foreach (var set in groupSets)
                    {
                        if (SequencesOf(game, set, animSets)?.Find(sequence) is { } objectKey)
                        {
                            found = new CutsceneAnimation(set, sequence, objectKey);
                            break;
                        }
                    }
                    sequences.Add(found ?? new CutsceneAnimation(null, sequence, null) { LookedIn = groupSets });
                }
            }
        }
        return CutsceneCast.Merge([new CutsceneCast(skeletal, meshes, sets, sequences, trees, particles, sounds, materials, other)]);
    }

    /// <summary>The sequences of an animation set by their names (package.object of each), or null when the set cannot be found or read.</summary>
    private static AnimSetIndex? SequencesOf(ExportGame game, string animSet, ConcurrentDictionary<string, Lazy<AnimSetIndex?>> cache) =>
        cache.GetOrAdd(animSet, key => new Lazy<AnimSetIndex?>(() => AnimSetIndex.Read(game, key))).Value;

    /// <summary>
    /// The sequences an animation set lists. A sequence is played by its SequenceName, which is the object's own name
    /// unless it was renamed; the stored names are read (a sequence's whole object) only when a name is not found
    /// among the objects' names.
    /// </summary>
    private sealed class AnimSetIndex
    {
        private readonly ExportGame _game;
        private readonly string _package;
        private readonly int[] _sequences;
        private readonly Dictionary<string, string> _byObjectName = new(StringComparer.OrdinalIgnoreCase);
        private readonly Lazy<Dictionary<string, string>> _byStoredName;

        private AnimSetIndex(ExportGame game, string package, int[] sequences, ExportPackage open)
        {
            _game = game;
            _package = package;
            _sequences = sequences;
            foreach (var sequence in sequences) _byObjectName.TryAdd(open.NameOf(sequence), open.Alias + "." + open.NameOf(sequence));
            _byStoredName = new Lazy<Dictionary<string, string>>(ReadStoredNames);
        }

        public static AnimSetIndex? Read(ExportGame game, string animSet)
        {
            var dot = animSet.IndexOf('.');
            if (dot <= 0) return null;
            try
            {
                using var package = game.OpenPackage(animSet[..dot]);
                if (package is null) return null;
                var setName = animSet[(dot + 1)..];
                var setIndex = 0;
                for (var index = 1; index <= package.Catalog.Exports.Count && setIndex == 0; index++)
                    if (package.ClassOf(index) == "animset" && package.NameOf(index).Equals(setName, StringComparison.OrdinalIgnoreCase)) setIndex = index;
                if (setIndex == 0) return null;
                if (MatineeProperties.ReadPlain(package.Read(setIndex), package.Catalog.Names, out _) is not { } properties) return null;
                var sequences = properties.Find("sequences") is { } list && MatineeProperties.ReferenceArray(list.Value) is { } references
                    ? references.Where(reference => reference > 0 && reference <= package.Catalog.Exports.Count && package.ClassOf(reference) == "animsequence").ToArray()
                    : [];
                // A set whose list does not read still holds its sequences as objects inside it.
                if (sequences.Length == 0)
                    sequences = Enumerable.Range(1, package.Catalog.Exports.Count)
                        .Where(index => package.OuterOf(index) == setIndex && package.ClassOf(index) == "animsequence").ToArray();
                return new AnimSetIndex(game, package.Alias, sequences, package);
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or Packages.PackageFormatException or ArgumentException or
                                                  IndexOutOfRangeException)
            {
                return null;
            }
        }

        public string? Find(string sequence) =>
            _byObjectName.TryGetValue(sequence, out var found) ? found : _byStoredName.Value.GetValueOrDefault(sequence);

        private Dictionary<string, string> ReadStoredNames()
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                using var package = _game.OpenPackage(_package);
                if (package is null) return result;
                foreach (var sequence in _sequences)
                    if (MatineeProperties.ReadPlain(package.Read(sequence), package.Catalog.Names, out _)?.Text("sequencename") is { } name)
                        result.TryAdd(name, package.Alias + "." + package.NameOf(sequence));
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or Packages.PackageFormatException or ArgumentException or
                                                  IndexOutOfRangeException)
            {
            }
            return result;
        }
    }
}
