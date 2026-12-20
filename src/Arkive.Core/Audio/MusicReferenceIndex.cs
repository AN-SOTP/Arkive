using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Arkive.Core.Extraction;
using Arkive.Core.GameData;

namespace Arkive.Core.Audio;

/// <summary>One explicit level assignment. A scene time is local to the named timeline and track.</summary>
public sealed record MusicReference(int Zone, string Place, string Level, string Package, string Event,
    string Object, string? Volume = null, int? Track = null, double? Seconds = null,
    int? Replay = null, string? Scene = null, string? Remote = null, int? Trigger = null)
{
    [JsonIgnore] public bool IsScene => Track.HasValue;
    [JsonIgnore] public bool SharedLevel { get; init; }
    [JsonIgnore] public string PlaceLabel => $"{Place} · {Zone}";
    [JsonIgnore] internal string SearchText => $"{Place} {Zone} {Volume} {Scene} {Replay}";
    [JsonIgnore] public string Evidence => (!IsScene
        ? $"{PlaceLabel} · Area music" + (string.IsNullOrWhiteSpace(Volume) ? "" : $" · {Volume}")
        : $"{PlaceLabel} · {Scene ?? "Scene"}" + (Replay.HasValue ? $" (#{Replay})" : "") + $" · {Seconds:0.###} s") +
        (SharedLevel && Replay == null ? " · Shared level" : "");
}

/// <summary>Join by qualified event, never by a translated title, a duration or a shared recording.</summary>
public sealed class MusicReferenceIndex
{
    private readonly Dictionary<string, MusicReference[]> _byEvent;
    public IReadOnlyList<MusicReference> All { get; }
    public int SkippedPackages { get; }
    public MusicReferenceIndex(IEnumerable<MusicReference> rows, int skipped = 0)
    {
        var distinct = rows.Distinct().ToArray();
        var shared = distinct.GroupBy(r => r.Level).Where(g => g.Select(r => r.Zone).Distinct().Skip(1).Any())
            .Select(g => g.Key).ToHashSet();
        All = distinct.Select(r => shared.Contains(r.Level) ? r with { SharedLevel = true } : r)
            .OrderBy(r => r.Zone).ThenBy(r => r.Package, StringComparer.Ordinal)
            .ThenBy(r => r.Track).ThenBy(r => r.Seconds).ThenBy(r => r.Object, StringComparer.Ordinal).ToArray();
        SkippedPackages = skipped;
        _byEvent = All.GroupBy(r => r.Event, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.OrdinalIgnoreCase);
    }

    public MusicReference[] For(SoundEvent sound) => _byEvent.GetValueOrDefault($"{sound.Set}.{sound.Name}") ?? [];
    internal bool Contains(string set, string name) => _byEvent.ContainsKey($"{set}.{name}");

    private sealed record Cache(string Stamp, MusicReference[] Rows);
    internal sealed record Zone(int Id, string Place, string Level);
    internal sealed record Replay(int Id, string Title, int Trigger, string Remote);

    public static async Task<MusicReferenceIndex> LoadAsync(string packages, string root, GameDataArchive archive,
        IProgress<string>? progress = null, CancellationToken token = default, bool refresh = false)
    {
        progress?.Report("Checking music locations…");
        var map = Path.GetFullPath(Path.Combine(packages, "..", "..", "leveldata1.lpk"));
        var path = Path.Combine(root, "cache", "music-references.json");
        var stamp = Stamp(packages, map, archive.GameVersion(), token);
        if (!refresh && File.Exists(path))
        {
            try
            {
                await using var stream = File.OpenRead(path);
                if (await JsonSerializer.DeserializeAsync<Cache>(stream, cancellationToken: token).ConfigureAwait(false)
                    is { Rows.Length: > 0 } saved && saved.Stamp == stamp)
                    return new(saved.Rows);
            }
            catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { }
        }

        var messages = await archive.GameDatabaseAsync("EFTable_GameMsg.db", token).ConfigureAwait(false);
        var zones = await archive.GameDatabaseAsync("EFTable_ZoneBase.db", token).ConfigureAwait(false);
        var titles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using (var db = JukeboxSong.Open(messages))
        using (var command = db.CreateCommand())
        {
            command.CommandText = """
                SELECT key, msg FROM GameMsg_English
                WHERE key GLOB 'tip.name.zonebase_*' OR key GLOB 'tip.name.scene_name_*'
                """;
            using var rows = command.ExecuteReader();
            while (rows.Read())
                if (!rows.IsDBNull(1) && !string.IsNullOrWhiteSpace(rows.GetString(1)))
                    titles[rows.GetString(0)] = rows.GetString(1).Trim();
        }
        var areas = new List<Zone>();
        using (var db = JukeboxSong.Open(zones))
        using (var command = db.CreateCommand())
        {
            command.CommandText = "SELECT [PrimaryKey], Name, LevelFileName FROM ZoneBase WHERE LevelFileName <> ''";
            using var rows = command.ExecuteReader();
            while (rows.Read())
            {
                int id = rows.GetInt32(0);
                areas.Add(new(id, titles.GetValueOrDefault(rows.GetValue(1).ToString() ?? "") ?? "Zone",
                    rows.GetString(2).ToLowerInvariant()));
            }
        }

        progress?.Report("Matching scene replays to level triggers…");
        var game = ExportGame.Open(packages);
        var skipped = 0;
        ILookup<int, Replay> replays;
        try
        {
            var db = await archive.GameDatabaseAsync("EFTable_SceneReplay.db", token).ConfigureAwait(false);
            replays = MusicSceneLinks.Read(map, db, titles, token);
        }
        catch (Exception e) when (e is IOException or InvalidDataException or Microsoft.Data.Sqlite.SqliteException or UnauthorizedAccessException)
        {
            replays = Array.Empty<Replay>().ToLookup(_ => 0);
            skipped++;
        }

        var levels = new ConcurrentBag<(string Package, Zone Area)>();
        var output = new ConcurrentBag<MusicReference>();
        void Visit(IEnumerable<IGrouping<string, Zone>> groups, string status, Action<ExportPackage, Zone[]> read)
        {
            var work = groups.Where(g => game.PackageFile(g.Key) != null).ToArray();
            int count = 0;
            Parallel.ForEach(work, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = token }, group =>
            {
                try
                {
                    using var package = game.OpenPackage(group.Key)!;
                    read(package, group.Distinct().ToArray());
                }
                catch (Exception e) when (e is IOException or InvalidDataException or ArgumentException or
                    InvalidOperationException or IndexOutOfRangeException or UnauthorizedAccessException or OverflowException)
                {
                    Interlocked.Increment(ref skipped);
                }
                int done = Interlocked.Increment(ref count);
                if (done % 100 == 0 || done == work.Length)
                    progress?.Report($"{status}… {done:N0} of {work.Length:N0}");
            });
        }
        Visit(areas.GroupBy(z => z.Level), "Reading area levels", (package, group) =>
        {
            foreach (var level in MusicLevelReader.StreamedLevels(package).Append(package.Alias))
                foreach (var area in group) levels.Add((level, area));
        });
        // Global templates (standard_track, standard_bossclearcam) are streamed by
        // unrelated levels. Their stock timelines do not identify a local scene.
        Visit(levels.Where(p => p.Package.StartsWith("lv_", StringComparison.Ordinal)).GroupBy(p => p.Package, p => p.Area), "Finding area music and scene cues",
            (package, group) => MusicLevelReader.Read(package, group, replays, output.Add));
        token.ThrowIfCancellationRequested();
        var index = new MusicReferenceIndex(output, skipped);
        if (index.All.Count > 0 && skipped == 0)
        {
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await using (var file = File.Create(temporary))
                    await JsonSerializer.SerializeAsync(file, new Cache(stamp, index.All.ToArray()), cancellationToken: token).ConfigureAwait(false);
                File.Move(temporary, path, true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            finally { try { File.Delete(temporary); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
        }
        return index;
    }

    private static string Stamp(string packages, string map, string version, CancellationToken token)
    {
        var stamp = new StringBuilder("v2|").Append(version).Append('|').Append(map);
        var data = new FileInfo(map);
        if (data.Exists) stamp.Append('|').Append(data.Length).Append('|').Append(data.LastWriteTimeUtc.Ticks);
        foreach (var file in new DirectoryInfo(packages).EnumerateFiles("*.upk").OrderBy(f => f.Name, StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            stamp.Append('|').Append(file.Name).Append('|').Append(file.Length).Append('|').Append(file.LastWriteTimeUtc.Ticks);
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(stamp.ToString())));
    }
}
