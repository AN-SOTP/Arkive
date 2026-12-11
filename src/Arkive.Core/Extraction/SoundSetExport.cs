using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Arkive.Core.Audio;

namespace Arkive.Core.Extraction;

public static partial class SoundSetExporter
{
    /// <summary>The version of the files this export writes; a set written by another version is written again.</summary>
    private const int LayoutVersion = 2;

    /// <summary>
    /// Writes each set's clips under <c>sounds/&lt;set&gt;/</c> and its description as <c>sounds/&lt;set&gt;/&lt;set&gt;.json</c>.
    /// The game's sound banks are read once for the whole run. A set a run before finished is not written again while
    /// its files are unchanged; a file still as listed is not written again either. One clip that cannot be read or
    /// decoded is left out with its reason; the rest of the set is still written. Everything left out is written down
    /// in the manifest with its reason.
    /// </summary>
    /// <exception cref="ArgumentException">The request names no set and no event, or asks for less than one decoder at a time.</exception>
    /// <exception cref="IOException">The drive has too little free space for a set.</exception>
    public static async Task<SoundSetExportResult> ExportAsync(
        ExportGame game,
        ExportManifest manifest,
        SoundSetExportRequest request,
        IProgress<ExportProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (request.Parallelism < 1) throw new ArgumentException("At least one clip must be decoded at a time.", nameof(request));
        if (request.Sets.Count == 0 && request.Events.Count == 0) throw new ArgumentException("Name at least one sound set or event.", nameof(request));

        var onlyEvents = request.Events
            .GroupBy(item => item.Set.Trim().ToLowerInvariant())
            .ToDictionary(group => group.Key, group => (IReadOnlySet<string>)group.Select(item => item.Event.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase));
        var whole = ResolveSets(game, request.Sets);
        foreach (var pattern in request.Sets.Where(IsPattern))
            if (ResolveSets(game, [pattern]).Count == 0) manifest.Skip(pattern, "no sound set matches this pattern");
        var names = whole.Concat(onlyEvents.Keys).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        var wholeSets = whole.ToHashSet(StringComparer.OrdinalIgnoreCase);

        var run = new Run(manifest, request, progress)
        {
            Decoder = !request.UseDecoder ? null : request.DecoderPath ?? SoundPreviewService.FindDecoder(),
        };
        var audioRoot = request.Catalog?.AudioRoot ?? SoundCatalog.AudioRootFor(game.PackagesDirectory);
        var audioStamp = AudioStamp(audioRoot);
        var pending = new List<(string Set, string Inputs, IReadOnlyList<string> Events)>();
        foreach (var set in names)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var folder = "sounds/" + ExportManifest.SafeName(set);
            if (MatchesAny(set, request.ExcludeSets))
            {
                run.LeaveOut(folder, "the set matches an exclude pattern");
                continue;
            }
            if (request.ExcludeKinds.HasFlag(SoundKinds.Music) && IsMusicSet(set))
            {
                run.LeaveOut(folder, MusicLeftOut + $" (a set named {MusicSetPrefix}*)");
                continue;
            }
            if (game.PackageFile(set) is not { } packagePath)
            {
                run.LeaveOut(folder, "the game has no package of this name");
                continue;
            }
            var only = wholeSets.Contains(set) ? null : onlyEvents.GetValueOrDefault(set);
            var inputs = Inputs(request, run.Decoder is not null, packagePath, audioStamp, only);
            if (manifest.UnitDone(folder, inputs))
            {
                run.Keep(folder, set);
                continue;
            }
            try
            {
                var events = ReadEventNames(game, set) ?? [];
                if (only is not null)
                {
                    foreach (var missing in only.Where(name => !events.Contains(name, StringComparer.OrdinalIgnoreCase)))
                        manifest.Skip($"{folder}/{missing}", "the set has no event of this name");
                    events = events.Where(only.Contains).ToArray();
                }
                if (events.Count == 0) run.LeaveOut(folder, "the set's package holds none of the events asked for");
                else pending.Add((set, inputs, events));
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                run.LeaveOut(folder, $"the set's package could not be read: {exception.Message}");
                run.Failures++;
            }
        }

        if (pending.Count > 0)
        {
            var clock = Stopwatch.StartNew();
            var catalog = request.Catalog;
            if (catalog is null)
            {
                progress?.Report(new ExportProgress("Reading sound banks", 0, 0, "every bank of the game"));
                catalog = await Task.Run(() => SoundCatalog.Build(audioRoot, [], null, cancellationToken), cancellationToken).ConfigureAwait(false);
            }
            progress?.Report(new ExportProgress("Reading playing rules", 0, 0, "the banks that hold the events"));
            var eventIds = pending.SelectMany(item => item.Events).Select(SoundCatalog.WwiseId).ToHashSet();
            var logic = await Task.Run(() => SoundLogicIndex.Read(audioRoot, eventIds, cancellationToken), cancellationToken).ConfigureAwait(false);
            run.Notes.Add($"Sound banks read in {clock.Elapsed.TotalSeconds:N1} s ({logic.BanksRead:N0} bank(s) hold the events' rules).");
            if (catalog.UnsupportedBankCount > 0)
                run.Notes.Add($"{catalog.UnsupportedBankCount:N0} sound bank(s) are of a version Arkive does not read; their events have no clips here.");
            for (var index = 0; index < pending.Count; index++)
            {
                var (set, inputs, events) = pending[index];
                progress?.Report(new ExportProgress("Sound sets", index, pending.Count, set));
                await run.ExportSetAsync(set, inputs, events, catalog, logic, cancellationToken).ConfigureAwait(false);
                manifest.Save();
            }
            progress?.Report(new ExportProgress("Sound sets", pending.Count, pending.Count, "done"));
        }
        manifest.Save();
        return new SoundSetExportResult(run.Sets, run.SetsKept, run.SetsLeftOut, run.Events, run.Clips, run.ClipsLeftOut, run.FilesWritten, run.FilesKept,
            run.Failures, run.SetFiles, run.Notes);
    }

    /// <summary>Everything a set's files depend on; a set is written again when any of it changes.</summary>
    private static string Inputs(SoundSetExportRequest request, bool decoder, string packagePath, string audioStamp, IReadOnlySet<string>? only)
    {
        var info = new FileInfo(packagePath);
        var onlyHash = only is null
            ? "all"
            : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', only.Select(name => name.ToLowerInvariant()).Order(StringComparer.Ordinal)))), 0, 8);
        var languages = request.AllLanguages ? "all" : string.Join(',', (request.Languages ?? [DefaultLanguage]).Select(name => name.ToLowerInvariant()).Order(StringComparer.Ordinal));
        return $"sounds {LayoutVersion}|{request.Format}|{languages}|out {request.ExcludeKinds}|events {onlyHash}|decoder {(decoder ? "yes" : "no")}|" +
               $"{info.Length}|{info.LastWriteTimeUtc.Ticks}|{audioStamp}";
    }

    private static string AudioStamp(string audioRoot)
    {
        if (!Directory.Exists(audioRoot)) return "none";
        var files = new DirectoryInfo(audioRoot).EnumerateFiles("*", SearchOption.AllDirectories)
            .Where(file => file.Extension.Equals(".pck", StringComparison.OrdinalIgnoreCase) ||
                           file.Extension.Equals(".wem", StringComparison.OrdinalIgnoreCase))
            .Select(file => $"{Path.GetRelativePath(audioRoot, file.FullName)}|{file.Length}|{file.LastWriteTimeUtc.Ticks}")
            .Order(StringComparer.Ordinal);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', files))));
    }

    /// <summary>One copy of a clip to write: where it comes from, the name it gets, and what writing it found.</summary>
    private sealed class ClipWork(SoundClip clip, SoundClipFile file, string baseName, string firstEvent)
    {
        public SoundClip Clip { get; } = clip;
        public SoundClipFile File { get; } = file;
        public string BaseName { get; } = baseName;
        public string FirstEvent { get; } = firstEvent;
        public SoundWemInfo? Info { get; set; }
        public long WemBytes { get; set; }
        public string? WemFile { get; set; }
        public string? WavFile { get; set; }
        public string? Error { get; set; }
        public string? NoWav { get; set; }
    }

    /// <summary>One clip an event names, whether it is music, and the copies of it to write (none when left out).</summary>
    private sealed record PlannedClip(SoundClip Clip, bool Music, List<ClipWork> Works);

    private sealed record PlannedEvent(string Name, uint Id, IReadOnlyList<uint> Sources, List<PlannedClip> Clips, List<(uint Source, string Reason)> LeftOut);

    private sealed class Run(ExportManifest manifest, SoundSetExportRequest request, IProgress<ExportProgress>? progress)
    {
        private int _written, _kept;

        public string? Decoder { get; init; }
        public List<string> Notes { get; } = [];
        public List<string> SetFiles { get; } = [];
        public int Sets { get; private set; }
        public int SetsKept { get; private set; }
        public int SetsLeftOut { get; private set; }
        public int Events { get; private set; }
        public int Clips { get; private set; }
        public int ClipsLeftOut { get; private set; }
        public int FilesWritten => _written;
        public int FilesKept => _kept;
        public int Failures { get; set; }

        private bool WantsWav => request.Format != SoundExportFormat.Wem;

        private bool WantsWem => request.Format != SoundExportFormat.Wav;

        public void LeaveOut(string folder, string reason)
        {
            manifest.Skip(folder, reason);
            SetsLeftOut++;
        }

        /// <summary>A set a run before finished: its files stay, and what it left out is written down again.</summary>
        public void Keep(string folder, string set)
        {
            Sets++;
            SetsKept++;
            _kept += manifest.UnitFiles(folder).Count;
            var jsonFile = $"{folder}/{ExportManifest.SafeName(set)}.json";
            SetFiles.Add(jsonFile);
            try
            {
                var document = JsonNode.Parse(File.ReadAllText(manifest.PathOf(jsonFile)));
                var events = document?["events"]?.AsArray() ?? [];
                Events += events.Count;
                Clips += events.SelectMany(item => item?["clips"]?.AsArray() ?? [])
                    .Where(clip => clip?["audio"]?.AsArray().Count > 0)
                    .Select(clip => clip?["sourceId"]?.GetValue<uint>()).Distinct().Count();
                ClipsLeftOut += events.Sum(item => item?["clipsLeftOut"]?.AsArray().Count ?? 0);
                foreach (var skipped in document?["skipped"]?.AsArray() ?? [])
                    if (skipped?["what"]?.GetValue<string>() is { } what && skipped["reason"]?.GetValue<string>() is { } reason)
                        manifest.Skip(what, reason);
            }
            catch (Exception exception) when (exception is IOException or JsonException or InvalidOperationException or FormatException)
            {
                // The files are as they were written; only the counts of this set are not known.
            }
        }

        public async Task ExportSetAsync(string set, string inputs, IReadOnlyList<string> events, SoundCatalog catalog, SoundLogicIndex logic,
            CancellationToken cancellationToken)
        {
            var folder = "sounds/" + ExportManifest.SafeName(set);
            Directory.CreateDirectory(manifest.PathOf(folder));
            var skipped = new List<(string What, string Reason)>();
            var works = new Dictionary<(uint Source, string Language), ClipWork>();
            var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var plans = new List<PlannedEvent>();
            var excludeMusic = request.ExcludeKinds.HasFlag(SoundKinds.Music);

            foreach (var name in events)
            {
                var id = SoundCatalog.WwiseId(name);
                var sources = catalog.SourcesFor(id);
                var under = logic.NodesUnder(id);
                var plan = new PlannedEvent(name, id, sources, [], []);
                for (var index = 0; index < sources.Count; index++)
                {
                    var clip = catalog.Clip(sources[index])!;
                    var music = IsMusicClip(clip, under);
                    IReadOnlyList<SoundClipFile> files = music && excludeMusic ? [] : ChosenFiles(clip, request, music);
                    if (files.Count == 0)
                    {
                        var reason = music && excludeMusic ? MusicLeftOut
                            : clip.Files.All(file => !IsNoLanguage(file.Language))
                                ? $"voiced in {string.Join(", ", clip.Files.Select(file => file.Language).Distinct(StringComparer.OrdinalIgnoreCase))}; " +
                                  (request.ExcludeKinds.HasFlag(SoundKinds.Voice) ? "voice was left out" : "none of these languages was asked for")
                                : "sound effects were left out";
                        plan.LeftOut.Add((clip.SourceId, reason));
                        skipped.Add(($"{folder}/{name} (clip {clip.SourceId})", reason));
                        ClipsLeftOut++;
                        continue;
                    }
                    var clipWorks = new List<ClipWork>();
                    foreach (var file in files)
                    {
                        var key = (clip.SourceId, file.Language.ToLowerInvariant());
                        if (!works.TryGetValue(key, out var work))
                        {
                            var baseName = $"{ExportManifest.SafeName(name)}_{index + 1}" +
                                           (IsNoLanguage(file.Language) ? string.Empty : "." + LanguageCode(file.Language));
                            // Two names that differ only in characters a file name cannot hold must not share a file.
                            if (!taken.Add(baseName))
                            {
                                baseName += $"~{clip.SourceId}";
                                taken.Add(baseName);
                            }
                            works[key] = work = new ClipWork(clip, file, baseName, name);
                        }
                        clipWorks.Add(work);
                    }
                    plan.Clips.Add(new PlannedClip(clip, music, clipWorks));
                }
                plans.Add(plan);
            }

            var needed = works.Values.Sum(work => (work.File.Entry?.Size ?? 0L) * ((WantsWem ? 1 : 0) + (WantsWav ? 12 : 0)));
            ExportManifest.RequireFreeSpace(manifest.Root, needed + 256L * 1024 * 1024);

            var done = 0;
            await Parallel.ForEachAsync(works.Values, new ParallelOptions { MaxDegreeOfParallelism = request.Parallelism, CancellationToken = cancellationToken },
                async (work, token) =>
                {
                    try
                    {
                        await WriteClipAsync(folder, set, work, token).ConfigureAwait(false);
                    }
                    catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException)
                    {
                        work.Error = exception.Message;
                    }
                    var count = Interlocked.Increment(ref done);
                    if (count % 25 == 0 || count == works.Count)
                        progress?.Report(new ExportProgress("Clips of " + set, count, works.Count, work.BaseName));
                }).ConfigureAwait(false);

            foreach (var work in works.Values.Where(work => work.Error is not null))
            {
                Failures++;
                skipped.Add(($"{folder}/{work.BaseName}", work.Error!));
            }
            if (works.Values.FirstOrDefault(work => work.NoWav is not null && work.Error is null) is { } noWav)
            {
                skipped.Add(($"{folder} (.wav files of compressed clips)", noWav.NoWav!));
                if (!Notes.Contains(noWav.NoWav!)) Notes.Add(noWav.NoWav!);
            }

            var eventsJson = new JsonArray();
            foreach (var plan in plans)
            {
                var json = new JsonObject { ["name"] = plan.Name, ["id"] = plan.Id };
                var actions = logic.ActionsOf(plan.Id);
                if (actions.Count == 0 && plan.Sources.Count == 0)
                {
                    json["notRead"] = "no sound bank holds an event of this name";
                    skipped.Add(($"{folder}/{plan.Name}", "no sound bank holds an event of this name"));
                    eventsJson.Add(json);
                    continue;
                }
                var under = logic.NodesUnder(plan.Id);
                json["clips"] = new JsonArray(plan.Clips.Select(item => (JsonNode)DescribeClip(item.Clip, item.Music, item.Works, under, logic)).ToArray());
                if (plan.LeftOut.Count > 0)
                {
                    json["clipsLeftOut"] = new JsonArray(plan.LeftOut
                        .Select(item => (JsonNode)new JsonObject { ["sourceId"] = item.Source, ["reason"] = item.Reason }).ToArray());
                }
                json["logic"] = logic.Describe(plan.Id);
                eventsJson.Add(json);
            }

            var document = new JsonObject
            {
                ["what"] = "A sound set of the game: every event the set names, the clips each can play (as the audio files beside this file) and the rules the game plays them by.",
                ["set"] = set,
                ["source"] = $"{set} (the package's AkEvent objects) and the Wwise sound banks (version {SoundBankLogic.SupportedVersion}) in WwiseAudioPackage",
                ["audioFormat"] = request.Format.ToString().ToLowerInvariant(),
                ["languages"] = request.AllLanguages ? "all" : new JsonArray((request.Languages ?? [DefaultLanguage]).Select(item => (JsonNode)item).ToArray()),
                ["leftOutKinds"] = request.ExcludeKinds.ToString(),
                ["conventions"] = new JsonArray(Conventions.Select(line => (JsonNode)line).ToArray()),
                ["notRead"] = new JsonArray(SoundBankLogic.NotRead.Select(line => (JsonNode)line).ToArray()),
                ["events"] = eventsJson,
                ["skipped"] = new JsonArray(skipped.Select(item => (JsonNode)new JsonObject { ["what"] = item.What, ["reason"] = item.Reason }).ToArray()),
            };
            var jsonFile = $"{folder}/{ExportManifest.SafeName(set)}.json";
            var text = document.ToJsonString(ExportJson.Indented);
            var jsonPath = manifest.PathOf(jsonFile);
            if (!manifest.Has(jsonFile) || File.ReadAllText(jsonPath) != text)
            {
                File.WriteAllText(jsonPath, text, new UTF8Encoding(false));
                manifest.Add(jsonFile, "sound-set", set);
                _written++;
            }
            else
            {
                _kept++;
            }
            foreach (var (what, reason) in skipped) manifest.Skip(what, reason);

            var written = works.Values.SelectMany(work => new[] { work.WemFile, work.WavFile }).OfType<string>().Append(jsonFile).ToArray();
            // A set with a failed clip is not marked finished, so the next run tries that clip again.
            if (works.Values.All(work => work.Error is null)) manifest.FinishUnit(folder, inputs, written);
            Sets++;
            SetFiles.Add(jsonFile);
            Events += plans.Count;
            Clips += works.Values.Where(work => work.WemFile is not null || work.WavFile is not null).Select(work => work.Clip.SourceId).Distinct().Count();
        }

        private async Task WriteClipAsync(string folder, string set, ClipWork work, CancellationToken cancellationToken)
        {
            var wem = ReadAudio(work.File);
            var fingerprint = Convert.ToHexString(SHA256.HashData(wem));
            work.WemBytes = wem.Length;
            work.Info = SoundWemInfo.Read(wem);
            var source = $"{set}.{work.FirstEvent}";
            var wemFile = $"{folder}/{work.BaseName}.wem";
            var wemPath = manifest.PathOf(wemFile);
            if (WantsWem)
            {
                if (manifest.Fact("input:" + wemFile) == fingerprint && manifest.Has(wemFile))
                {
                    Interlocked.Increment(ref _kept);
                }
                else
                {
                    await WriteAsync(wemPath, wem, cancellationToken).ConfigureAwait(false);
                    manifest.Add(wemFile, "sound-source", source);
                    manifest.Fact("input:" + wemFile, fingerprint);
                    Interlocked.Increment(ref _written);
                }
                work.WemFile = wemFile;
            }
            if (!WantsWav) return;

            var wavFile = $"{folder}/{work.BaseName}.wav";
            var wavPath = manifest.PathOf(wavFile);
            if (manifest.Fact("input:" + wavFile) == fingerprint && manifest.Has(wavFile))
            {
                Interlocked.Increment(ref _kept);
                work.WavFile = wavFile;
                return;
            }
            if (work.Info.Format is not { } format) throw new InvalidDataException("The audio is not a RIFF file, so it cannot be turned into a .wav.");
            if (format.IsPcm && work.Info.BitsPerSample == WemAudio.BitsPerSample)
            {
                await WriteAsync(wavPath, WemAudio.PcmWemToWav(wem), cancellationToken).ConfigureAwait(false);
            }
            else if (Decoder is null)
            {
                work.NoWav = request.UseDecoder
                    ? "Arkive's sound decoder (tools\\external\\vgmstream) is not installed, so compressed clips have no .wav"
                    : "the sound decoder was switched off, so compressed clips have no .wav";
                return;
            }
            else
            {
                // The decoder reads a file and goes by its extension; without a kept .wem the audio goes to a temporary
                // one in the export folder (never Arkive's preview cache).
                var input = WantsWem ? wemPath : manifest.PathOf($"{folder}/{work.BaseName}.decoding.wem");
                var partial = wavPath + ".part.wav";
                try
                {
                    if (!WantsWem) await File.WriteAllBytesAsync(input, wem, cancellationToken).ConfigureAwait(false);
                    await SoundDecoder.DecodeAsync(Decoder, input, partial, cancellationToken).ConfigureAwait(false);
                    File.Move(partial, wavPath, overwrite: true);
                }
                finally
                {
                    if (!WantsWem) File.Delete(input);
                    File.Delete(partial);
                }
            }
            manifest.Add(wavFile, "sound", source);
            manifest.Fact("input:" + wavFile, fingerprint);
            Interlocked.Increment(ref _written);
            work.WavFile = wavFile;
        }

        private static async Task WriteAsync(string path, byte[] bytes, CancellationToken cancellationToken)
        {
            var partial = path + ".part";
            await File.WriteAllBytesAsync(partial, bytes, cancellationToken).ConfigureAwait(false);
            File.Move(partial, path, overwrite: true);
        }

        /// <summary>One copy of a clip as the game holds it now, unscrambled.</summary>
        private static byte[] ReadAudio(SoundClipFile file)
        {
            using var audio = WwiseAudioFile.Open(file.Path);
            if (file.Entry is null) return audio.Read(0, checked((int)audio.ContentLength));
            var entry = SoundCatalog.ReadCurrentEntry(audio, file.Entry);
            return audio.Read(entry.DataOffset, checked((int)entry.Size));
        }

        private static JsonObject DescribeClip(SoundClip clip, bool isMusic, IReadOnlyList<ClipWork> works, IReadOnlyList<SoundNode> under, SoundLogicIndex logic)
        {
            var kind = isMusic ? "music" : works.Any(work => !IsNoLanguage(work.File.Language)) ? "voice" : "effect";
            var json = new JsonObject { ["sourceId"] = clip.SourceId, ["kind"] = kind };
            var audio = new JsonArray();
            foreach (var work in works)
            {
                var item = new JsonObject();
                if (!IsNoLanguage(work.File.Language)) item["language"] = work.File.Language;
                if (work.WavFile is not null) item["wav"] = Path.GetFileName(work.WavFile);
                if (work.WemFile is not null) item["wem"] = Path.GetFileName(work.WemFile);
                if (work.Error is not null) item["notWritten"] = work.Error;
                else if (work.NoWav is not null) item["noWav"] = work.NoWav;
                if (work.WemBytes > 0) item["wemBytes"] = work.WemBytes;
                if (work.Info is { Format: { } format } info)
                {
                    item["codec"] = format.Codec;
                    item["channels"] = format.Channels;
                    item["sampleRate"] = format.SampleRate;
                    if (format.SampleCount > 0)
                    {
                        item["samples"] = format.SampleCount;
                        if (format.Duration is { } duration) item["seconds"] = Math.Round(duration.TotalSeconds, 6);
                    }
                    if (info.Loop is { } loop)
                    {
                        item["loopStartSample"] = loop.StartSample;
                        item["loopEndSample"] = loop.EndSample;
                        item["loopPlayCount"] = loop.PlayCount;
                    }
                    if (info.Markers.Count > 0)
                    {
                        item["markers"] = new JsonArray(info.Markers.Select(marker =>
                        {
                            var cue = new JsonObject { ["id"] = marker.Id, ["sample"] = marker.Sample };
                            if (marker.Label is not null) cue["label"] = marker.Label;
                            return (JsonNode)cue;
                        }).ToArray());
                    }
                }
                audio.Add(item);
            }
            json["audio"] = audio;
            if (DescribeMusic(clip, under, logic) is { } music) json["music"] = music;
            return json;
        }

        /// <summary>
        /// How the music system times a clip under one event: each segment and track that plays it, and the playlists
        /// those segments are in. Null for a clip no music track plays.
        /// </summary>
        private static JsonObject? DescribeMusic(SoundClip clip, IReadOnlyList<SoundNode> under, SoundLogicIndex logic)
        {
            var placements = new JsonArray();
            var segments = new HashSet<uint>();
            foreach (var track in under.Where(node => node.Track is not null))
            {
                foreach (var placed in track.Track!.Clips.Where(item => item.SourceId == clip.SourceId))
                {
                    var item = new JsonObject { ["trackId"] = track.Id };
                    if (logic.Node(track.ParentId) is { Kind: SoundNodeKind.MusicSegment, Read: true } segment)
                    {
                        segments.Add(segment.Id);
                        item["segmentId"] = segment.Id;
                        item["segmentDurationMs"] = segment.DurationMs;
                        if (segment.Markers?.FirstOrDefault(marker => marker.Id == SoundMusicMarker.EntryCueId) is { } entry) item["entryCueMs"] = entry.PositionMs;
                        if (segment.Markers?.FirstOrDefault(marker => marker.Id == SoundMusicMarker.ExitCueId) is { } exit) item["exitCueMs"] = exit.PositionMs;
                    }
                    item["playAtMs"] = placed.PlayAtMs;
                    item["beginTrimMs"] = placed.BeginTrimMs;
                    item["endTrimMs"] = placed.EndTrimMs;
                    item["sourceDurationMs"] = placed.SourceDurationMs;
                    placements.Add(item);
                }
            }
            if (placements.Count == 0 && !clip.IsMusic) return null;
            var json = new JsonObject();
            if (clip.MusicDurationMs is { } duration) json["durationMs"] = duration;
            json["placements"] = placements;
            var playlists = new JsonArray();
            foreach (var node in under.Where(node => node.MusicPlaylist is not null))
            {
                if (!Flatten(node.MusicPlaylist!).Any(entry => segments.Contains(entry.SegmentId))) continue;
                playlists.Add(new JsonObject { ["playlistId"] = node.Id, ["entries"] = SoundLogicIndex.DescribePlaylist(node.MusicPlaylist!) });
            }
            if (playlists.Count > 0) json["playlists"] = playlists;
            return json;
        }

        private static IEnumerable<SoundMusicPlaylistEntry> Flatten(IReadOnlyList<SoundMusicPlaylistEntry> entries) =>
            entries.SelectMany(entry => Flatten(entry.Children).Prepend(entry));
    }

    private static readonly string[] Conventions =
    [
        "File names are relative to this file's folder. A clip is <event>_<n>.<ext>, n being the clip's place (from 1) among the clips the event can play; a voiced clip adds .<language> before the extension (en English(US), ko Korean, es Spanish(Spain)). A clip that several events share is written once, under the first of those events, and each event names that same file.",
        "kind is music (the music system plays it), voice (the game holds it once per language) or effect. clipsLeftOut lists the clips this export was told to leave out, with the reason.",
        "A .wav holds the clip once from start to end as the decoder gives it (a loop is not played again); a .wem is the game's own audio file, unscrambled and otherwise untouched.",
        "ids are Wwise ids. An event's id is the 32-bit FNV-1 hash of its lower-case name. Switches, states, game parameters and buses appear only as ids.",
        "samples, loopStartSample and loopEndSample count sample frames of the audio file; the loop values are the first loop of the file's sampler (smpl) chunk as stored, loopEndSample being the loop's last sample; loopPlayCount 0 means without end. markers are the file's cue points.",
        "Times ending in Ms are milliseconds. Music times (playAtMs, beginTrimMs, endTrimMs, entryCueMs, exitCueMs) are in the segment's own time; a clip sounds from playAtMs + beginTrimMs to playAtMs + sourceDurationMs + endTrimMs.",
        "logic.actions lists what the event does in order. A play action carries the node it starts with everything under it (children), and the nodes above it (parents, nearest first).",
        "volumeDb and makeUpGainDb are decibels, pitchCents cents, lowPass and highPass 0..100. They are the node's own starting values; the game adds the values of the nodes above. A ...Random pair is the low and high bound of a random offset added each time the node plays.",
        "loopCount: 1 plays once, 0 repeats without end, n plays n times. weight is in thousandths (50000 is Wwise's default weight of 50). avoidRepeatCount is how many of the last picks a random choice leaves out.",
        "A node with notRead could not be read for certain and carries only what is sure; nothing in this file is estimated.",
    ];
}
