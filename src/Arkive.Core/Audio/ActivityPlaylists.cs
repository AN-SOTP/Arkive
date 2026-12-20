using Arkive.Core.Extraction;

namespace Arkive.Core.Audio;

internal static class ActivityPlaylists
{
    // Some ready events hold the segment open long after its only recording
    // ends. Use the file's sample count for listening, including the full fade.
    // Resolve by playlist so a paused copy on a later event has the same timing.
    internal static void BoundReadyLoops(List<MusicEntry> entries, IReadOnlyDictionary<uint, WemFormat> formats)
    {
        var ends = new Dictionary<uint, (MusicPart Original, MusicPart Playback)>();
        foreach (var entry in entries)
        {
            if (!entry.IsActivity || entry.SetupOnly || !entry.EventName.EndsWith("_ready", StringComparison.Ordinal) ||
                entry.Versions[0] is not { Loops: true, Component: false, ApproximateMix: false, PlaylistId: { } id,
                    Parts: [{ PlayAtMs: 0, EntryMs: 0, BeginTrimMs: 0, EndTrimMs: 0, Repetitions: 1, ExitMs: { } exit } part] } ||
                part.SegmentMs != exit || formats.GetValueOrDefault(part.Source) is not { SampleRate: > 0, SampleCount: > 0 } file)
                continue;
            double end = 1000d * file.SampleCount / file.SampleRate;
            // Leave short rhythmic gaps and marker rounding alone.
            if (exit - end >= 1000) ends[id] = (part, part with { ExitMs = end, SegmentMs = end });
        }
        if (ends.Count == 0) return;
        foreach (var entry in entries)
        {
            for (int i = 0; i < entry.Versions.Length; i++)
            {
                var version = entry.Versions[i];
                if (version is { Loops: true, Component: false, ApproximateMix: false, PlaylistId: { } id, Parts: [var part] } &&
                    ends.TryGetValue(id, out var timing) && part == timing.Original)
                    entry.Versions[i] = version with { Parts = [timing.Playback] };
            }
        }
    }

    internal static IEnumerable<uint> Segments(IReadOnlyList<SoundMusicPlaylistEntry> playlist)
    {
        foreach (var item in playlist)
        {
            if (item.SegmentId != 0) yield return item.SegmentId;
            else foreach (var id in Segments(item.Children)) yield return id;
        }
    }

    // Some encounters run duplicate playlists in parallel. A shared arrangement
    // is safe only if every active target resolves to exactly the same playback.
    internal static bool SamePlayback(MusicVersion a, MusicVersion b) =>
        a.Loops == b.Loops && a.CycleStart == b.CycleStart && a.ApproximateMix == b.ApproximateMix &&
        a.Parts.SequenceEqual(b.Parts);

    internal static MusicVersion[] Resolve(SoundCatalog catalog, SoundLogicIndex index, SoundEvent sound,
        IReadOnlyList<SoundAction> actions)
    {
        if (!sound.Name.StartsWith("bgm_") || sound.Name.EndsWith("_out") || sound.Name.Contains("skip") ||
            sound.Name.Contains("playpause") || sound.Name.Contains("astalgiap_ed_04")) return [];
        var running = RaidMusic.RunningTargets(actions);
        bool unmuteOnly = running.Count == 0;
        if (unmuteOnly)
        {
            // An unmute need not start the playlist. Expose the affected music
            // independently, without asserting that it starts at this point.
            if (actions.Any(a => a.Type is "play" or "resume" or "pause")) return [];
            foreach (var a in actions)
                if (a.Type == "unmute") running.Add(a.TargetId);
                else if (a.Type is "stop" or "mute") running.Remove(a.TargetId);
        }
        if (running.Count == 0) return [];

        var parts = new List<MusicVersion>();
        bool complete = !unmuteOnly;
        foreach (var id in running)
        {
            if (index.Node(id) is not { Read: true, MusicPlaylist: { } playlist } node) return [];
            // Mordum G1 M10 posts a completely empty container alongside a resume.
            if (node.Children.Count == 0 && playlist is [{ SegmentId: 0, Children.Count: 0 }]) continue;
            if (MusicLibrary.TargetVersion(catalog, index, sound, id) is { } plan)
            {
                if (actions.Any(a => a.TargetId == id && a.Type == "resume")) plan = plan with { ResumedPlaylist = id };
                if (!parts.Any(p => SamePlayback(p, plan))) parts.Add(plan);
                continue;
            }
            complete = false;
            // Hall of the Twisted Warlord uses simultaneous music tracks.
            // The individual clips are known, but their in-game mix is not.
            var segments = Segments(playlist).Distinct().ToArray();
            if (!segments.Any(s => index.Node(s) is { Read: true, Children.Count: > 1 })) continue;
            foreach (var segmentId in segments)
            {
                if (!node.Children.Contains(segmentId) ||
                    index.Node(segmentId) is not { Read: true, Children: var tracks }) continue;
                foreach (var track in tracks)
                {
                    if (index.Node(track) is not { Read: true, Track: { TrackType: "normal" } music }) continue;
                    foreach (var clip in music.Clips)
                    {
                        var source = clip.SourceId;
                        if (catalog.Clip(source)?.IsMusic != true) continue;
                        parts.Add(new($"Clip · {source}", sound with { SourceIds = [source] }, [new(source)]));
                    }
                }
            }
        }
        if (complete && parts is [var shared])
            return [shared with { Label = (shared.ResumedPlaylist.HasValue ? "Resumed · " : "Active · ") + shared.Label }];
        return parts.DistinctBy(p => p.Key).Select((part, i) => part with
        {
            Component = true, Label = unmuteOnly ? $"Unmuted {i + 1} · {part.Label}" : $"Part {i + 1} · {part.Label}",
            PlaylistId = null, ResumedPlaylist = null
        }).ToArray();
    }
}
