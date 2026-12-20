namespace Arkive.Core.Audio;

// Only a shared Wwise source or a full WEM hash match can transfer a title.
// A recording used inside a playlist names that part, never the entire arrangement.
internal static class JukeboxMatches
{
    internal static void Apply(List<MusicEntry> entries, IReadOnlyDictionary<uint, uint> aliases)
    {
        uint Id(uint source) => aliases.GetValueOrDefault(source, source);
        var songs = entries.Where(e => e.SongId != null && !string.IsNullOrWhiteSpace(e.Title))
            .SelectMany(e => e.Versions.Where(v => v.Parts.Length == 1)
                .Select(v => (Source: Id(v.Parts[0].Source), Song: e)))
            .GroupBy(p => p.Source)
            .Where(g => g.Select(p => p.Song.SongId).Distinct().Count() == 1)
            .ToDictionary(g => g.Key, g => g.First().Song);
        if (songs.Count == 0) return;
        for (int i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            if (entry.SongId != null) continue;
            MusicVersion[]? versions = null;
            for (int j = 0; j < entry.Versions.Length; j++)
            {
                var version = entry.Versions[j];
                string? title = null;
                foreach (var part in version.Parts.DistinctBy(p => p.Source))
                {
                    if (!songs.TryGetValue(Id(part.Source), out var song)) continue;
                    string note = $"Source {part.Source} uses the same audio as Jukebox #{song.SongId} · {song.Title}.";
                    title = title == null ? note : $"{title}\n{note}";
                }
                if (title == null) continue;
                versions ??= [.. entry.Versions];
                versions[j] = version with { SourceTitle = title };
            }
            if (versions == null) continue;
            var primary = versions[0];
            var source = primary.Parts[0].Source;
            bool whole = versions.Length == 1 && !primary.Loops && primary.Parts is [var only] && only == new MusicPart(source);
            entries[i] = entry with
            {
                Title = whole && !entry.SetupOnly && entry.Assignments.Length == 0 ? songs[Id(source)].Title : entry.Title,
                Versions = versions,
                MatchedSong = string.Join(" ", versions.Select(v => v.SourceTitle).Where(s => s != null).Distinct())
            };
        }
    }
}
