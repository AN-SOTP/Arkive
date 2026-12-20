using System.Security.Cryptography;

namespace Arkive.Core.Audio;

/// <summary>All uses of a primary recording. Event and version keys stay intact for favourites and queues.</summary>
public sealed class MusicRecording
{
    public IReadOnlyList<MusicEntry> Events { get; }
    internal MusicRecording(IEnumerable<MusicEntry> entries)
    {
        Events = entries.OrderBy(Preference).ToArray();
    }

    public static int Preference(MusicEntry e) => e.SongId != null ? 0 : e.SetupOnly ? 6 : e.Versions[0].Component ? 3 :
        e.IsSceneHandoff || !e.IsActivity && e.Assignments.Any(r => !r.IsScene) ? 1 :
        e.EventName == "bgm_astalgiap_ed_04_m07_ready_6thgate" && e.Assignments.Length == 0 ? 2 :
        e.EventName.Contains("skip") ? 5 : e.EventName.EndsWith("_out") ? 4 :
        e.EventName.Contains("battle") || e.EventName.Contains("ready") ? 1 : 2;

    // Never use a matching name, source list, duration or approximate waveform alone.
    private sealed class PlaybackComparer(IReadOnlyDictionary<uint, uint> sources) : IEqualityComparer<MusicVersion>
    {
        private uint Id(uint id) => sources.GetValueOrDefault(id, id);
        public int GetHashCode(MusicVersion v) => HashCode.Combine(Id(v.Parts[0].Source), v.Loops, v.CycleStart, v.Parts.Length);
        public bool Equals(MusicVersion? a, MusicVersion? b)
        {
            if (a == b) return true;
            if (a == null || b == null || a.Loops != b.Loops || a.CycleStart != b.CycleStart ||
                a.Parts.Length != b.Parts.Length) return false;
            for (int i = 0; i < a.Parts.Length; i++)
            {
                var x = a.Parts[i];
                var y = b.Parts[i];
                if (x != y && (Id(x.Source) != Id(y.Source) || (x with { Source = y.Source }) != y)) return false;
            }
            return true;
        }
    }

    internal static MusicRecording[] Group(IEnumerable<MusicEntry> entries, IReadOnlyDictionary<uint, uint> sources) =>
        entries.GroupBy(e => e.Versions[0], new PlaybackComparer(sources)).Select(g => new MusicRecording(g)).ToArray();

    // Shortlist only playback plans with identical timings and media sizes. For
    // different IDs, verify the complete WEM data, including for packed and loose
    // copies of the same track. Failed reads leave the IDs independent.
    internal static Dictionary<uint, uint> IdenticalSources(IReadOnlyList<MusicEntry> entries, SoundCatalog catalog,
        IReadOnlyDictionary<uint, WemFormat> formats, CancellationToken token)
    {
        var result = new Dictionary<uint, uint>();
        var candidates = new Dictionary<uint, SoundClipFile>();
        var sizes = new Dictionary<uint, uint>();
        var buckets = new Dictionary<(long Size, int Channels, int Rate, long Samples), uint>();
        var primary = entries.Select(e => e.Versions[0]).ToArray();
        var jukebox = entries.Where(e => e.SongId != null).SelectMany(e => e.Versions)
            .SelectMany(v => v.Parts).Select(p => p.Source).ToHashSet();
        foreach (var source in entries.SelectMany(e => e.Versions).SelectMany(v => v.Parts).Select(p => p.Source).Distinct())
        {
            token.ThrowIfCancellationRequested();
            if (!formats.TryGetValue(source, out var format) || catalog.Clip(source)?.Files.FirstOrDefault() is not { } file) continue;
            try
            {
                long size;
                if (file.Entry is { } packed) size = packed.Size;
                else
                {
                    using var loose = WwiseAudioFile.Open(file.Path);
                    size = loose.ContentLength;
                }
                var key = (size, format.Channels, format.SampleRate, format.SampleCount);
                buckets.TryAdd(key, source);
                sizes[source] = buckets[key];
                candidates[source] = file;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        var needed = new HashSet<uint>();
        // Also compare individual clips against the named Jukebox sources, regardless
        // of where the clip occurs in a longer arrangement.
        foreach (var bucket in sizes.GroupBy(p => p.Value, p => p.Key))
            if (bucket.Any(jukebox.Contains) && bucket.Any(id => !jukebox.Contains(id))) needed.UnionWith(bucket);
        foreach (var group in primary.GroupBy(v => v, new PlaybackComparer(sizes)))
        {
            if (group.Count() < 2) continue;
            for (int i = 0; i < group.Key.Parts.Length; i++)
            {
                var ids = group.Select(v => v.Parts[i].Source).Distinct().ToArray();
                if (ids.Length > 1) needed.UnionWith(ids);
            }
        }
        var seen = new Dictionary<string, uint>();
        foreach (var source in needed)
        {
            if (!candidates.TryGetValue(source, out var file)) continue;
            try
            {
                token.ThrowIfCancellationRequested();
                using var audio = WwiseAudioFile.Open(file.Path);
                var entry = file.Entry == null ? null : SoundCatalog.ReadCurrentEntry(audio, file.Entry);
                long size = entry?.Size ?? audio.ContentLength;
                long offset = entry?.DataOffset ?? 0;
                if (size <= 0 || size > audio.ContentLength - offset) continue;
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                for (long pos = 0; pos < size; pos += 65536)
                {
                    token.ThrowIfCancellationRequested();
                    hash.AppendData(audio.Read(offset + pos, (int)Math.Min(65536, size - pos)));
                }
                var digest = Convert.ToHexString(hash.GetHashAndReset());
                if (!seen.TryAdd(digest, source)) result[source] = seen[digest];
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException) { }
        }
        return result;
    }
}
