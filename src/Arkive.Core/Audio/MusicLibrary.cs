using System.Globalization;
using System.Text.RegularExpressions;
using Arkive.Core.Extraction;
using Arkive.Core.GameData;
using Microsoft.Data.Sqlite;

namespace Arkive.Core.Audio;

public sealed record JukeboxSong(long Id, string Title, string Album, string Set, string EventBase, double ListedMs)
{
    public int? CoverIndex { get; init; }

    public static async Task<List<JukeboxSong>> ReadAsync(GameDataArchive archive, CancellationToken token)
    {
        var town = await archive.GameDatabaseAsync("EFTable_TownMusic.db", token).ConfigureAwait(false);
        var messages = await archive.GameDatabaseAsync("EFTable_GameMsg.db", token).ConfigureAwait(false);
        return Read(town, messages, token);
    }

    internal static SqliteConnection Open(string path)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        db.Open();
        return db;
    }

    internal static List<JukeboxSong> Read(string town, string messages, CancellationToken token)
    {
        using var names = Open(messages);
        using var labels = names.CreateCommand();
        labels.CommandText = """
            SELECT key, msg FROM GameMsg_English
            WHERE key GLOB 'tip.name.jukebox_*' OR key GLOB 'sys.wallpaper.*'
            """;
        var text = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using (var reader = labels.ExecuteReader())
            while (reader.Read())
            {
                token.ThrowIfCancellationRequested();
                if (!reader.IsDBNull(1)) text[reader.GetString(0)] = reader.GetString(1);
            }

        using var db = Open(town);
        using var songs = db.CreateCommand();
        // Older music tables can still provide titles even if the artwork fields are unavailable.
        songs.CommandText = "SELECT count(*) FROM pragma_table_info('TownMusic') WHERE name IN ('Icon', 'IconIndex')";
        var icon = (long)songs.ExecuteScalar()! == 2 ? "CASE WHEN Icon = 'TownMusic' COLLATE NOCASE THEN IconIndex END" : "NULL";
        songs.CommandText = $"""
            SELECT [PrimaryKey], MusicName, AlbumName, PlayMusic, MusicLength, {icon}
            FROM TownMusic ORDER BY MusicSortIndex, [PrimaryKey]
            """;
        using var rows = songs.ExecuteReader();
        var list = new List<JukeboxSong>();
        while (rows.Read())
        {
            token.ThrowIfCancellationRequested();
            if (rows.IsDBNull(3) || rows.GetString(3).Split('.') is not [var set, var name]) continue;
            var title = text.GetValueOrDefault(rows.GetValue(1).ToString() ?? "");
            var album = text.GetValueOrDefault(rows.GetValue(2).ToString() ?? "");
            list.Add(new(rows.GetInt64(0), string.IsNullOrWhiteSpace(title) ? name : title,
                string.IsNullOrWhiteSpace(album) ? "Jukebox" : album, set, name, rows.IsDBNull(4) ? 0 : rows.GetDouble(4))
                { CoverIndex = rows.GetValue(5) is long value and >= 0 and <= int.MaxValue ? (int)value : null });
        }
        return list;
    }
}

// Timing belongs to the segment timeline. A negative play offset can trim the head of the original file.
public sealed record MusicPart(uint Source, double PlayAtMs = 0, double BeginTrimMs = 0, double EndTrimMs = 0,
    double EntryMs = 0, double? ExitMs = null, double? SegmentMs = null, int Repetitions = 1);

public sealed record MusicVersion(string Label, SoundEvent Sound, MusicPart[] Parts, bool Loops = false, int? RepeatFrom = null)
{
    public override string ToString() => Label;
    public uint? PlaylistId { get; init; }
    public uint? ResumedPlaylist { get; init; }
    public bool ApproximateMix { get; init; }
    public bool AlternateMix { get; init; }
    public bool Component { get; init; }
    public string? SourceTitle { get; init; }
    public int CycleStart => RepeatFrom ?? Parts.Length - 1;
    public bool IsIntroLoop => IsSequence && CycleStart > 0;
    public string? NextSceneEvent { get; init; }
    public string Key { get; init; } = Sound.Name + "/" + string.Join("-", Parts.Select(p =>
        p.Repetitions == 1 ? $"{p.Source}" : $"{p.Source}x{p.Repetitions}")) +
        (RepeatFrom == 0 && Parts.Length > 1 ? "/cycle" : Loops ? "/loop" : Parts[0].ExitMs.HasValue ? "/cue" : "");
    public string SourceText => string.Join(" → ", Parts.Select(p => p.Repetitions == 1 ? $"{p.Source}" : $"{p.Source} ×{p.Repetitions}"));
    public bool IsSequence => Parts.Length > 1;
}

public sealed record MusicEntry(string Title, string Album, string Group, string Stage, MusicVersion[] Versions,
    long? SongId = null, double ListedMs = 0)
{
    public int? CoverIndex { get; init; }
    public bool IsActivity => Group is "Raids" or MusicActivities.Dungeons;
    public RaidPosition Raid { get; } = Group is "Raids" or MusicActivities.Dungeons ? RaidMusic.Position(Versions[0].Sound.Name) : NoRaid;
    public uint? PlayingPlaylist => Versions[0].Component ? null : Versions[0].PlaylistId ?? (RaidPlaylists is [var id] ? id : null);
    private static readonly RaidPosition NoRaid = new(0, 0, 0);
    public bool SetupOnly { get; init; }
    public MusicReference[] Assignments
    {
        get;
        init
        {
            field = value;
            ReferenceText = string.Join(" ", value.Select(r => r.SearchText).Distinct());
        }
    } = [];
    public bool IsSceneHandoff { get; init; }
    public uint[] RaidPlaylists { get; init; } = [];
    public bool ResumesPlaylist { get; init; }
    public string? MatchedSong { get; init; }
    public string? Location => Raid.Area ?? MusicLibrary.AreaNote(EventName);
    public string Key => SongId is { } id ? $"song/{id}" : "event/" + Versions[0].Sound.Name;
    public string EventName => Versions[0].Sound.Name;
    public string Form => SongId.HasValue ? "Jukebox" : Versions[0].IsIntroLoop ? "Intro + loop" :
        Versions[0].IsSequence ? "Cycle" :
        Versions[0].Loops ? "Loop" : Versions[0].Parts[0].ExitMs.HasValue ? "Timed cue" :
        Versions.Length > 1 ? $"{Versions.Length} clips" : "Clip";
    public string SearchText => $"{SearchTerms} {MatchedSong} {ReferenceText}";
    internal string SearchAt(MusicReference link) => $"{SearchTerms} {MatchedSong} {link.SearchText}";
    private string SearchTerms => IsSceneHandoff ? $"{OriginalText} {Title} {Stage}" : OriginalText;
    private string ReferenceText { get; init; } = "";
    private string OriginalText { get; } = MusicLibrary.Searchable(string.Join(' ', Title, Album, Group, Stage,
        SongId, MusicLibrary.AreaNote(Versions[0].Sound.Name),
        Group is "Raids" or MusicActivities.Dungeons ? RaidMusic.Position(Versions[0].Sound.Name).Area : null,
        Versions[0].Sound.Set.EndsWith("_finalact", StringComparison.OrdinalIgnoreCase) ? "Final Act" : null,
        string.Join(' ', Versions.Select(v => $"{v.Sound.Name} {v.Sound.Set} {v.SourceText}"))));
}

public sealed class MusicLibrary
{
    private static readonly Dictionary<string, string> Areas = new(StringComparer.OrdinalIgnoreCase)
    {
        ["anihc"] = "Anikka", ["artemis"] = "Rethramis", ["arthetine"] = "Arthetine",
        ["bern_a"] = "North Vern", ["bern_b"] = "South Vern", ["elgacia"] = "Elgacia",
        ["eudia"] = "Yudia", ["faten_ap"] = "Feiton", ["faten_pp"] = "Feiton",
        ["kurzan_n"] = "North Kurzan", ["kurzan_s"] = "South Kurzan", ["limlake_s"] = "Rimeria",
        ["lowen"] = "Rowen", ["luteran_e"] = "East Luterra", ["luteran_w"] = "West Luterra",
        ["papunika"] = "Punika", ["pletze"] = "Pleccia", ["rohendel_ap"] = "Rohendel",
        ["shushire"] = "Shushire", ["tortoyk"] = "Tortoyk", ["trision"] = "Trixion", ["voldaik"] = "Voldis",
        ["commanderraid"] = "Legion Raid", ["kazerothraid"] = "Kazeros Raid",
        ["kazerothraid_finalact"] = "Kazeros Raid · Final Act", ["shadowraid"] = "Shadow Raid"
    };
    // Stable prefixes used by encounter events. Individual phase and gate tokens below remain estimates.
    private static readonly Dictionary<string, string> Encounters = new()
    {
        ["heartrb"] = "Valtan", ["gardentp"] = "Vykas", ["midnightc"] = "Kakul-Saydon",
        ["astalgiap"] = "Brelshaza", ["pandemcl"] = "Akkan", ["valhatrond"] = "Thaemine",
        ["khargah"] = "Echidna", ["froztc"] = "Serca", ["holyrg"] = "Belgardin", ["dkragma"] = "Phaetus An Kragma",
        ["aeuvekv"] = "Aegir", ["sennarb"] = "Brelshaza", ["antaresm"] = "Mordum",
    };

    private static readonly Regex Jukebox = new(@"^bgm_(?:global_)?jukebox_m\d+_(?:2d|3d_[ls])_play$", RegexOptions.IgnoreCase);
    private static readonly Regex Phase = new(@"(\d+)(?:st|nd|rd|th)?phase|phase_?(\d+)");

    public IReadOnlyList<MusicEntry> Entries { get; }
    public IReadOnlyDictionary<uint, WemFormat> Formats { get; }
    public int JukeboxCount { get; }
    public string? Warning { get; }
    public MusicReferenceIndex? Locations { get; private init; }
    public IReadOnlyList<MusicReference> Unresolved { get; private init; } = [];

    private readonly ILookup<uint, (MusicEntry Entry, MusicVersion Version)> _references;

    private readonly ILookup<uint, MusicEntry> _raidCues;
    private readonly Dictionary<string, MusicRecording> _recordings = new(StringComparer.OrdinalIgnoreCase);
    public IReadOnlyList<MusicRecording> Recordings { get; }
    public MusicRecording Recording(MusicEntry entry) => _recordings[entry.Key];

    public static int AlbumOrder(string album) => MusicActivities.AlbumOrder(album);

    public IEnumerable<MusicEntry> RaidCues(MusicEntry entry) =>
        entry.RaidPlaylists.SelectMany(id => _raidCues[id]).Where(x => x != entry).Distinct().OrderBy(x => x.EventName);

    private MusicLibrary(List<MusicEntry> entries, Dictionary<uint, WemFormat> formats, string? warning)
        : this(entries, formats, warning, new Dictionary<uint, uint>()) { }

    private MusicLibrary(List<MusicEntry> entries, Dictionary<uint, WemFormat> formats, string? warning,
        IReadOnlyDictionary<uint, uint> aliases)
    {
        (Entries, Formats, Warning) = (entries, formats, warning);
        Recordings = MusicRecording.Group(entries, aliases);
        foreach (var recording in Recordings)
            foreach (var entry in recording.Events)
                _recordings[entry.Key] = recording;
        JukeboxCount = entries.Count(e => e.SongId.HasValue);
        _raidCues = entries.Where(e => e.IsActivity && e.PlayingPlaylist != null && !e.SetupOnly).ToLookup(e => e.PlayingPlaylist!.Value);
        _references = entries.SelectMany(entry => entry.Versions
                .Where(v => v.Parts.Length == 1 && !v.Loops)
                .DistinctBy(v => (v.Sound.EventId, v.Parts[0].Source))
                .Select(v => (Entry: entry, Version: v)))
            .ToLookup(pair => pair.Version.Parts[0].Source);
    }

    public static bool IsMusic(SoundCatalog catalog, SoundEvent sound) =>
        sound.SourceIds.Any(id => catalog.Clip(id)?.IsMusic == true) || Jukebox.IsMatch(sound.Name);

    public static string Searchable(string value)
    {
        var aliases = SoundCatalog.WesternNames.Where(pair => value.Contains(pair.Internal, StringComparison.OrdinalIgnoreCase))
            .Select(pair => pair.Western);
        return value + " " + string.Join(' ', aliases);
    }

    public static MusicLibrary Build(SoundCatalog catalog, IReadOnlyList<JukeboxSong> songs,
        IProgress<string>? progress = null, CancellationToken token = default, string? warning = null,
        IReadOnlyDictionary<string, string>? musicBoxTitles = null, IProgress<double>? completion = null,
        MusicReferenceIndex? references = null)
    {
        progress?.Report("Finding music in the sound banks…");
        var events = catalog.Search("", int.MaxValue).Where(e => IsMusic(catalog, e)).ToArray();
        var byName = events.ToDictionary(e => e.Name, StringComparer.OrdinalIgnoreCase);
        var used = new HashSet<uint>();
        var entries = new List<MusicEntry>();
        foreach (var song in songs)
        {
            var versions = new List<MusicVersion>();
            foreach (var (suffix, label) in new[] { ("_2d_play", "2D"), ("_3d_l_play", "3D L"), ("_3d_s_play", "3D S") })
            {
                if (!byName.TryGetValue(song.EventBase + suffix, out var sound) ||
                    !song.Set.Equals(sound.Set, StringComparison.OrdinalIgnoreCase) || sound.SourceIds.Count != 1) continue;
                versions.Add(new(label, sound, [new(sound.SourceIds[0])]));
                used.Add(sound.EventId);
            }
            if (versions.Count > 0)
                entries.Add(new(song.Title, song.Album, "Jukebox", $"#{song.Id}", [.. versions], song.Id, song.ListedMs)
                    { CoverIndex = song.CoverIndex });
        }
        progress?.Report("Reading playlist order and cue markers…");
        completion?.Report(.1);
        var remaining = events.Where(e => !used.Contains(e.EventId)).ToArray();
        var direct = events.Select(e => e.EventId).ToHashSet();
        var controls = catalog.MusicNames.Where(e => !direct.Contains(e.Id) &&
            (references?.Contains(e.Set, e.Name) == true || e.Name.StartsWith("bgm_", StringComparison.OrdinalIgnoreCase) &&
             MusicActivities.Collection(e.Name.ToLowerInvariant(), e.Set) != null))
            .GroupBy(e => e.Id).Where(g => g.Count() == 1).Select(g => g.Single())
            .Select(e => new SoundEvent(e.Name, e.Set, e.Id, [])).ToArray();
        SoundLogicIndex? index = null;
        try
        {
            index = SoundLogicIndex.Read(catalog.AudioRoot, remaining.Concat(controls).Select(e => e.EventId).ToHashSet(), token);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            warning = $"Playlist data unavailable. Showing individual clips. {ex.Message}";
        }
        completion?.Report(.4);
        foreach (var sound in remaining.Concat(controls))
        {
            token.ThrowIfCancellationRequested();
            var versions = new List<MusicVersion>();
            var (group, album, stage) = Classify(sound);
            var links = references?.For(sound) ?? [];
            var nodes = index?.NodesUnder(sound.EventId) ?? [];
            var lists = nodes.Where(n => n.MusicPlaylist != null).ToArray();
            if (index != null && lists.Length == 1 && nodes.All(n => n.Read && n.Kind != SoundNodeKind.MusicSwitch)
                && Arrangement(index, sound, lists[0]) is { } sequence) versions.Add(sequence);
            bool isActivity = group is "Raids" or MusicActivities.Dungeons;
            var actions = (isActivity || links.Length > 0) && index != null ? index.ActionsOf(sound.EventId) : [];
            uint? active = actions.Count > 0 ? RaidMusic.ActiveTarget(actions, nameIsWeather: sound.Name.Contains("_weatherchange_")) : null;
            if (index != null && BrelshazaMusic.Resolve(catalog, index, sound, actions) is { Length: > 0 } battle)
            {
                // A preparation event can also play a different, paused playlist.
                // Keep its old versions browsable without making them the battle cue.
                versions.InsertRange(0, battle);
                active = battle[0].PlaylistId;
            }
            else if (index != null && active is { } target &&
                (lists.Length != 1 || lists[0].Id != target || sound.SourceIds.Count == 0 || isActivity && versions.Count == 0) &&
                TargetVersion(catalog, index, sound, target) is { } plan)
            {
                if (actions.Any(a => a.TargetId == target && a.Type == "resume"))
                    versions.Insert(0, plan with { ResumedPlaylist = target, Label = "Resumed · " + plan.Label });
                else if (links.Length > 0 && sound.SourceIds.Count == 0) versions.Insert(0, plan);
                else if (lists.Any(n => n.Id == target) && plan.Parts.All(p => sound.SourceIds.Contains(p.Source)))
                    versions.Insert(0, plan with { Sound = sound, Label = "Active · " + plan.Label });
            }
            if (isActivity && index != null && versions.Count == 0 &&
                ActivityPlaylists.Resolve(catalog, index, sound, actions) is { Length: > 0 } plans)
            {
                versions.AddRange(plans);
                active = plans[0].Component ? null : plans[0].PlaylistId;
            }
            // A few scene songs are ordinary Sound objects. A single resolved leaf is
            // sufficient only when the event plays that exact source and no other.
            var single = links.Length > 0 && active is { } leaf && index != null &&
                SingleSource(index, leaf) is { } source && catalog.SourcesFor(sound.EventId) is [var only] &&
                only == source && catalog.Clip(only) != null;
            if (single && versions.Count == 0 && sound.SourceIds.Count == 0)
            {
                var clips = catalog.SourcesFor(sound.EventId);
                versions.Add(new($"Clip · {clips[0]}", sound with { SourceIds = clips }, [new(clips[0])]));
            }
            // A volume can unmute several layers, or merely prepare another event.
            // Retain the index evidence without attributing an arbitrary preview to it.
            if (!single && (active == null || versions.FirstOrDefault()?.PlaylistId != active))
                links = [];
            if (versions.Count == 0 && sound.SourceIds.Count == 0) continue;
            foreach (var id in sound.SourceIds)
            {
                if (versions.Any(v => v.Component && v.Parts is [var part] && part.Source == id && part.ExitMs == null)) continue;
                string label = versions.FirstOrDefault() is { IsIntroLoop: true } intro && intro.Parts.Count(p => p.Source == id) == 1
                    ? (intro.Parts.Skip(intro.CycleStart).Any(part => part.Source == id) ? "Loop" : "Intro") : "Clip";
                versions.Add(new($"{label} · {id}", sound, [new(id)]));
            }
            var title = isActivity ? RaidMusic.Title(sound.Name) ?? MusicActivities.Label(sound.Name, album, stage) : Pretty(sound.Name);
            if (links.Length > 0)
            {
                if (isActivity && sound.Name.Contains("_scene_") &&
                    sound.Name is not (MusicActivities.SwordScene or MusicActivities.SwordBattle) &&
                    links.Select(r => r.Scene).OfType<string>().Distinct().ToArray() is [var replay] &&
                    !title.Contains(replay, StringComparison.OrdinalIgnoreCase))
                {
                    title = replay + (sound.Name switch
                    {
                        "bgm_death_03_m07_scene_to3rdphase_3rdphaseintro" => " · Phase 3 with intro",
                        _ when sound.Name.EndsWith("_musicstart") => " · Music start",
                        _ when sound.Name.EndsWith("_end") => " · Ending",
                        _ when sound.Name.EndsWith("_normal") => " · Normal ending",
                        _ when sound.Name.EndsWith("_battlemusicstart") => " · Battle start",
                        _ => ""
                    });
                }
                else if (!isActivity && group is "Areas" or "Islands & ocean")
                {
                    title = MusicLocation.Title(sound.Name, links) ?? title;
                    if (sound.Set == "s_music_global" && sound.Name.StartsWith("bgm_global_niatown_") &&
                        links.Any(r => r.Zone == 11401)) album = "Punika";
                }
                if (sound.Name.Contains("skip") && links.Any(r => r.Seconds > 0))
                {
                    stage = stage.Replace("Skip", "Cutscene transition");
                    title = title.Replace(" · Skip", "") + " · Transition";
                }
            }
            if (AreaNote(sound.Name) != null) title = title.Replace("Cradleodr 1End", "Cradle of Order", StringComparison.OrdinalIgnoreCase);
            if (musicBoxTitles?.TryGetValue($"{sound.Set}.{sound.Name}", out var named) == true)
                title = named;
            var resumedId = versions[0].ResumedPlaylist;
            if (sound.Name == BrelshazaMusic.FifthReady && resumedId == null && active != versions[0].PlaylistId)
            {
                title = "Monarch of Nightmares · Prepared clips";
                stage = RaidMusic.Position(sound.Name).OrderLabel + "Setup";
            }
            var primary = versions[0].PlaylistId ?? (lists.Length == 1 ? lists[0].Id : (uint?)null);
            bool setup = isActivity && !versions[0].Component && resumedId == null && (active == null || versions[0].PlaylistId != active) &&
                (lists.Length > 1 || actions.Count > 0 && (active == null || lists.Length == 1 && active != lists[0].Id));
            if (setup && sound.Name.EndsWith("_out"))
            {
                title += " · Reset";
                stage = RaidMusic.Position(sound.Name).OrderLabel + "Setup";
            }
            entries.Add(new(title, album, group, stage, [.. versions])
            {
                Assignments = links,
                RaidPlaylists = !isActivity ? [] : resumedId is { } rid && lists.Length == 0 ? [rid] : lists.Select(n => n.Id).ToArray(),
                SetupOnly = setup,
                ResumesPlaylist = primary != null && actions.Any(a => a.TargetId == primary && a.Type == "resume") &&
                    !actions.Any(a => (a.TargetId == primary || a.TargetId == 0) && a.Type == "stop")
            });
        }

        if (index != null) RaidMusic.LinkTransitions(entries, index.ActionsOf);
        var ids = entries.SelectMany(e => e.Versions).SelectMany(v => v.Parts).Select(p => p.Source).Distinct().ToArray();
        var formats = new Dictionary<uint, WemFormat>();
        for (int i = 0; i < ids.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            if (i % 250 == 0)
            {
                progress?.Report($"Reading track lengths… {i:N0} of {ids.Length:N0}");
                completion?.Report(.55 + .3 * i / ids.Length);
            }
            try
            {
                if (SoundCatalog.ReadFormat(catalog.Clip(ids[i])!) is { } format) formats.Add(ids[i], format);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException) { }
        }
        ActivityPlaylists.BoundReadyLoops(entries, formats);
        if (songs.Count > entries.Count(e => e.SongId.HasValue))
            warning = "Some Jukebox entries have no matching audio in this installation.";
        if (formats.Count != ids.Length) warning += $" {ids.Length - formats.Count} audio headers unavailable.";
        progress?.Report("Checking identical recordings and Jukebox titles…");
        completion?.Report(.85);
        var aliases = MusicRecording.IdenticalSources(entries, catalog, formats, token);
        JukeboxMatches.Apply(entries, aliases);
        var resolved = entries.SelectMany(e => e.Assignments).Select(r => r.Event).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var unresolved = references?.All.Where(r => !resolved.Contains(r.Event) && (!r.IsScene ||
            index?.ActionsOf(SoundCatalog.WwiseId(r.Event.Split('.').Last())).Any(a => a.Type is "play" or "resume") == true))
            .DistinctBy(r => (r.Zone, r.Event, r.IsScene, r.Scene)).ToArray() ?? [];
        var library = new MusicLibrary(entries, formats, warning, aliases) { Locations = references, Unresolved = unresolved };
        completion?.Report(1);
        return library;
    }

    private static uint? SingleSource(SoundLogicIndex index, uint target)
    {
        var node = index.Node(target);
        if (node is { Read: true, MusicPlaylist: not null, Children: [var segment] } &&
            index.Node(segment) is { Read: true, Children: [var track] } &&
            index.Node(track) is { Read: true, Track.SourceIds: [var source] }) return source;
        if (node is { Read: true, Kind: SoundNodeKind.LayerContainer, Children: [var child] }) node = index.Node(child);
        return node is { Read: true, Kind: SoundNodeKind.Sound } ? node.SourceId : null;
    }

    internal static MusicVersion? TargetVersion(SoundCatalog catalog, SoundLogicIndex index, SoundEvent sound, uint target,
        uint? resolvedSegment = null, SoundMusicTrackClip? resolvedClip = null)
    {
        if (index.Node(target) is not { Read: true, MusicPlaylist: not null } list) return null;
        var sources = new HashSet<uint>();
        // Child objects can include unused takes. Follow the written playlist,
        // retaining every exported source as an individual clip in Build.
        foreach (var segmentId in ActivityPlaylists.Segments(list.MusicPlaylist).Distinct())
        {
            if (!list.Children.Contains(segmentId)) return null;
            if (segmentId == resolvedSegment && resolvedClip != null)
            {
                if (catalog.Clip(resolvedClip.SourceId) == null) return null;
                sources.Add(resolvedClip.SourceId);
                continue;
            }
            if (index.Node(segmentId) is not { Read: true, Children: [var track] } ||
                index.Node(track)?.Track?.Clips is not [var clip] || catalog.Clip(clip.SourceId)?.IsMusic != true) return null;
            sources.Add(clip.SourceId);
        }
        if (sources.Count == 0) return null;
        return Arrangement(index, sound with { SourceIds = sources.ToArray() }, list, resolvedSegment, resolvedClip);
    }

    // Only emit a plan if one unambiguous continuous playlist accounts for the whole event.
    private static MusicVersion? Arrangement(SoundLogicIndex index, SoundEvent sound, SoundNode list,
        uint? resolvedSegment = null, SoundMusicTrackClip? resolvedClip = null)
    {
        // Sync code 7 is the exit-to-entry pattern observed in the v134 raid banks.
        // A bridge, jump or cue filter can change the order or timing of the segments.
        if (list.MusicTransitions.Count == 0 || list.MusicTransitions.Any(rule => rule is not
            { ExitSync: 7, ExitCue: 0, EntryCue: 0, BridgeSegmentId: null, MatchCue: false,
              JumpTo: 0, EntryKind: 0, JumpKind: 0 })) return null;
        var approximate = list.MusicTransitions is not [{
            From: [uint.MaxValue], To: [uint.MaxValue], ExitFadeMs: 0, ExitOffsetMs: 0,
            EntryFadeMs: 0, EntryOffsetMs: 0, PlayPreEntry: true, PlayPostExit: true
        }];
        if (list.MusicPlaylist is not [{ Type: "sequenceContinuous", LoopRandomMin: 0, LoopRandomMax: 0,
                LoopCount: 0 or 1 } root] || root.Children.Count is < 1 or > 16) return null;

        // Some phase intros lead into a nested repeating sequence of two or more segments.
        // Only flatten a terminal, deterministic cycle. The earlier children still play once.
        var children = root.Children;
        int? nestedStart = null;
        if (children[^1] is { Type: "sequenceContinuous", SegmentId: 0, LoopCount: 0,
            LoopRandomMin: 0, LoopRandomMax: 0, Children.Count: > 0 and <= 16 } cycle)
        {
            if (children.Count - 1 + cycle.Children.Count > 16 ||
                cycle.Children.Any(child => child.LoopCount <= 0)) return null;
            nestedStart = children.Count - 1;
            children = [.. children.Take(nestedStart.Value), .. cycle.Children];
        }
        var parts = new List<MusicPart>();
        var sources = new HashSet<uint>();
        int steps = 0;
        foreach (var child in children)
        {
            if (child is not { SegmentId: > 0, Children.Count: 0, LoopRandomMin: 0, LoopRandomMax: 0, LoopCount: >= 0 and <= 16 } ||
                child.LoopCount == 0 && parts.Count != children.Count - 1 ||
                index.Node(child.SegmentId) is not { Read: true, Markers: { } cues, DurationMs: > 0 } segment ||
                cues.FirstOrDefault(c => c.Id == SoundMusicMarker.EntryCueId) is not { } entry ||
                cues.FirstOrDefault(c => c.Id == SoundMusicMarker.ExitCueId) is not { } exit ||
                exit.PositionMs <= entry.PositionMs) return null;
            var clip = child.SegmentId == resolvedSegment ? resolvedClip :
                segment.Children is [var track] && index.Node(track) is
                    { Read: true, Track: { TrackType: "normal", Clips: [var single] } } ? single : null;
            if (clip == null || !sound.SourceIds.Contains(clip.SourceId)) return null;
            var count = Math.Max(1, child.LoopCount);
            steps += count;
            if (steps > 32) return null;
            sources.Add(clip.SourceId);
            parts.Add(new(clip.SourceId, clip.PlayAtMs, clip.BeginTrimMs, clip.EndTrimMs,
                entry.PositionMs, exit.PositionMs, segment.DurationMs, count));
        }
        if (!sources.SetEquals(sound.SourceIds)) return null;
        // A zero on the last child loops just that child. A zero on the parent
        // with finite children repeats the entire written sequence (e.g. Thaemine G4).
        bool lastLoops = children[^1].LoopCount == 0;
        bool loops = lastLoops || root.LoopCount == 0 || nestedStart != null;
        if (!loops && steps > 1) return null;
        var label = nestedStart is > 0 ? $"Intro → {parts.Count - nestedStart} segment loop" :
            parts.Count == 1 ? loops ? "Timed loop" : "Timed cue" :
            !lastLoops ? $"Full cycle · {steps} segments" : steps > 2 ? $"{steps - 1} intro segments → loop" : "Intro → loop";
        // Preserve the keys of existing timed previews, including those with custom fades.
        if (approximate && (steps > 2 || (steps == 2 && !lastLoops))) return null;
        return new(approximate ? label + " · cue timing only" : label, sound, [.. parts], loops, nestedStart ?? (lastLoops ? parts.Count - 1 : 0))
        {
            PlaylistId = list.Id, ApproximateMix = approximate
        };
    }

    internal static string Pretty(string name)
    {
        if (name.StartsWith("bgm_", StringComparison.OrdinalIgnoreCase)) name = name[4..];
        foreach (var (western, internalName) in SoundCatalog.WesternNames)
            name = name.Replace(internalName, western, StringComparison.OrdinalIgnoreCase);
        return CultureInfo.InvariantCulture.TextInfo.ToTitleCase(name.Replace('_', ' ').ToLowerInvariant());
    }

    // English GameMsg maps floor_lv_kur_cradleodr_1end_d_ps_1 and _-3 to zonebase_12049
    // and area_12049_04. These identify the level, not which quest triggers a given cue.
    internal static string? AreaNote(string eventName)
    {
        var name = eventName.StartsWith("bgm_", StringComparison.OrdinalIgnoreCase) ? eventName[4..] : eventName;
        return name.Equals("cradleodr_1end", StringComparison.OrdinalIgnoreCase) ||
               name.StartsWith("cradleodr_1end_", StringComparison.OrdinalIgnoreCase)
            ? "Zone 12049 · Cradle of Order includes End of the Abyss." : null;
    }

    internal static (string Group, string Album, string Stage) Classify(SoundEvent sound)
    {
        var key = sound.Set.ToLowerInvariant();
        if (key.StartsWith("s_bgm_")) key = key[6..];
        var name = sound.Name.ToLowerInvariant();
        bool globalRaid = key == "s_music_global" && BrelshazaMusic.IsGlobal(name);
        if (globalRaid)
        {
            name = BrelshazaMusic.LocalName(name);
            key = "commanderraid";
        }
        var album = Areas.GetValueOrDefault(key, Pretty(key));
        if (name.StartsWith("bgm_login_")) return ("Login", "Login themes", "");
        if (Jukebox.IsMatch(name)) return ("Other", "Other Jukebox events", "");
        if (key == "mode" && name.StartsWith("bgm_memories_mbprop_")) return ("Other", "Music Box of Memories", "");
        var collection = MusicActivities.Collection(name, globalRaid ? "s_bgm_commanderraid" : sound.Set);
        if (collection == null)
            return (key.StartsWith("ocean") ? "Islands & ocean" : key is "all" or "mode" or "mode2" ? "Other" : "Areas", album, "");

        static int Number(Match m) => m.Success && int.TryParse(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value, out var n) ? n : 0;
        var position = RaidMusic.Position(name);
        var phase = Number(Phase.Match(name));
        var kind = name == BrelshazaMusic.Continuation ? "Battle · Scene transition" :
            name == MusicActivities.SwordIntro ? "Battle intro" :
            name == MusicActivities.SwordBattle ? "Battle · Scene transition" :
            name.Contains("skip") ? "Skip" : name.Contains("scene") ? "Cutscene" :
            name.Contains("_monsterskill_") ? "Mechanic" :
            name.Contains("_weatherchange_") ? "Weather" :
            name.Contains("victory") || name.Contains("clear") || name.Contains("bossdead") ? "Victory" :
            name.Contains("ready") ? "Ready" :
            name.Contains("battle") || name.Contains("boss") || name.EndsWith("_phase") ? "Battle" : "Cue";
        var location = name.Split('_').Skip(name.StartsWith("bgm_") ? 1 : 0).First();
        var stage = position.OrderLabel + (phase > 0 ? $"Phase {phase} · " : "") + kind;
        if (position.Album != null) return (collection, position.Album, stage);
        if (AreaNote(name) != null) return ("Raids", $"{album} · Cradle of Order", stage);
        return ("Raids", $"{album} · {Encounters.GetValueOrDefault(location, Pretty(location))}", stage);
    }

    public IEnumerable<MusicEntry> Search(string query, string? group = null, string? album = null)
    {
        var filter = new MusicQuery(query);
        var matches = Entries.Where(e => (group == null || e.Group == group) && (album == null || e.Album == album) &&
            filter.Matches(e, legacyAlbum: RaidMusic.IsLegacy(album)));
        if (filter.HasGate) matches = RaidMusic.InOrder(matches);
        return matches.GroupBy(Recording).Select(g => g.MinBy(MusicRecording.Preference)!);
    }

    private double PartMs(MusicPart p) => p.Repetitions * ((p.ExitMs - p.EntryMs) ??
        Formats.GetValueOrDefault(p.Source)?.Duration?.TotalMilliseconds ?? 0);

    public double IntroMs(MusicVersion version) => version.Parts.Take(version.CycleStart).Sum(PartMs);

    // Remove floating-point residue from repeated markers before formatting (e.g. 431999.9999999999 ms).
    public double DurationMs(MusicVersion version, int plays = 1) =>
        Math.Round(IntroMs(version) + version.Parts.Skip(version.CycleStart).Sum(PartMs) * (version.Loops ? plays : 1), 6);

    public IEnumerable<(MusicEntry Entry, MusicVersion Version)> References(uint source) =>
        _references[source];
}
