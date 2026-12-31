using System.Text.RegularExpressions;
using Arkive.Core.Extraction;

namespace Arkive.Core.Audio;

// Section is the map number, not necessarily a playable gate. Cue numbers restart on each map.
public sealed record RaidPosition(int Gate, int Section, int Cue, string? Area = null, string? Album = null)
{
    public bool Denouement => Album == RaidMusic.Denouement;
    public bool Legacy => RaidMusic.IsLegacy(Album);
    public bool LegacyBrelshaza => Album == RaidMusic.BrelshazaLegacy;
    // Gate 2-3 starts with The Final Hour on death_05, before the move to
    // death_06. Keep Section and Cue tied to the map for ordering and titles.
    internal int? Subgate => Denouement && Gate == 2 ? (Section, Cue) switch
    {
        (4, _) => 1,
        (5, 6 or 7) or (6, _) => 3,
        (5, _) => 2,
        _ => null
    } : null;

    public string OrderLabel => Legacy ? $"Original G{Gate} · {Cue:00} · " : Subgate is { } subgate
        ? $"Gate {Gate}-{subgate} · " + (Cue > 0 ? $"{Cue:00} · " : "")
        : (Gate > 0 ? $"Gate {Gate} · " : "") +
          (Cue > 0 ? (Section > 0 ? $"{Section:00}.{Cue:00} · " : $"{Cue:00} · ") : "");
}

public static class RaidMusic
{
    public const string BrelshazaLegacy = "Legion Raid · Brelshaza · Legacy";
    public const string VykasLegacy = "Legion Raid · Vykas · Legacy";
    public const string KayangelLegacy = MusicActivities.Kayangel + " · Legacy";
    public const string IvoryLegacy = MusicActivities.Ivory + " · Legacy";
    public static bool IsLegacy(string? album) => album is BrelshazaLegacy or VykasLegacy or KayangelLegacy or IvoryLegacy;
    internal const string Denouement = "Kazeros Raid · Denouement · Final Day";
    private const string Fortress = "Kazeros Raid · Act 4 · Fortress of Destruction";
    private static readonly Regex Map = new(@"^(?:bgm_)?death_0([1-6])(?:_|$)", RegexOptions.IgnoreCase);
    private static readonly Regex Cue = new(@"_m(?:scene)?(\d+)(?:_|$)", RegexOptions.IgnoreCase);
    private static readonly Regex Gate = new(@"(?:_ed_|_gate_?)(\d+)", RegexOptions.IgnoreCase);
    private static readonly Regex ExplicitGate = new(@"(\d+)(?:st|nd|rd|th)gate", RegexOptions.IgnoreCase);

    // English names from the checkpoint reward display. Switch music and battle variants
    // still use their event names so that distinct recordings can be told apart.
    private static readonly Dictionary<string, string[]> Bosses = new(StringComparer.OrdinalIgnoreCase)
    {
        ["pandemcl"] = ["Griefbringer Maurug", "Lord of Degradation Akkan", "Plague Legion Commander Akkan"],
        ["astalgiap"] = ["Gehenna Helkasirs", "Ashtarot", "Primordial Nightmare", "Phantom Legion Commander Brelshaza"],
        ["valhatrond"] = ["Killineza the Dark Worshipper", "Valinak, Knight of Darkness", "Thaemine the Lightqueller", "Darkness Legion Commander Thaemine"],
        ["khargah"] = ["Red Doom Narkiel", "Covetous Master Echidna"],
        ["aeuvekv"] = ["Akkan, Lord of Death", "Aegir, the Oppressor"],
        ["sennarb"] = ["Narok the Butcher", "Phantom Manifester Brelshaza"],
        ["antaresm"] = ["Thaemine, Master of Darkness", "Blossoming Fear, Naitreya", "Mordum, the Abyssal Punisher"],
        ["froztc"] = ["Witch of Agony, Serca", "Corvus Tul Rak"]
    };

    // Level minimaps LV_KUR_DEATH_ED_01..06 correspond to ZoneBase 37541..37546.
    // ZoneEpicGate starts groups 305 and 306 at 37541 and 37543, with checkpoints
    // at 37542 and 37544. The hidden branch and epilogue follow 37544 in DungeonGroupOrder.
    public static RaidPosition Position(string name)
    {
        name = BrelshazaMusic.LocalName(name);
        static int Number(Match m) => m.Success && int.TryParse(m.Groups[1].Value, out var n) ? n : 0;
        var cue = Number(Cue.Match(name));
        int section = Number(Map.Match(name));
        if (section != 0)
        {
            var area = section switch
            {
                1 => "Covetous Master Echidna",
                2 => "Armoche, Sentinel of the Abyss",
                3 => "Abyss Lord Kazeros",
                4 => "Archdemon Kazeros",
                5 => "Land of Death and Order · Hard+",
                _ => "Collapsed Diaspero · Hard+"
            };
            return new(section switch { 1 or 3 => 1, _ => 2 }, section, cue, area,
                section < 3 ? Fortress : Denouement);
        }
        if (MusicActivities.OtherPosition(name, cue) is { } other) return other;
        int map = Number(Gate.Match(name));
        int gate = Number(ExplicitGate.Match(name));
        if (gate == 0) gate = map;
        var key = name.StartsWith("bgm_", StringComparison.OrdinalIgnoreCase) ? name[4..] : name;
        int separator = key.IndexOf('_');
        if (separator < 0 || !Bosses.TryGetValue(key[..separator], out var bosses)) return new(gate, 0, cue);

        // Akkan G2 and G3 share 37072. Brelshaza G2 and G3 share 37092.
        // Split at the named approaches, keeping the old 2nd/5th gate events out of current queues.
        switch (key[..separator].ToLowerInvariant())
        {
            case "pandemcl" when map == 2 && cue >= 7:
                // The giant form is part of Gate 3, not another checkpoint.
                if (key == MusicActivities.KartheonSkip || key.Contains("giantilliakan3rdphase", StringComparison.OrdinalIgnoreCase))
                    return new(3, section, cue, "Lord of Kartheon Akkan");
                gate = 3;
                break;
            case "astalgiap":
                if (map == 1 && cue >= 16) return new(2, map, cue, "Prokel", BrelshazaLegacy);
                if (map == 4 && cue is > 0 and < 6) return new(5, map, cue, "Brelshaza, Monarch of Nightmares", BrelshazaLegacy);
                section = map;
                gate = map switch { 2 when cue >= 6 => 3, 3 or 4 => 4, _ => map };
                break;
            case "froztc": gate = cue switch { >= 1 and <= 5 => 1, >= 6 and <= 9 => 2, _ => 0 }; break;
        }
        return new(gate, section, cue, gate > 0 && gate <= bosses.Length ? bosses[gate - 1] : null);
    }

    // English SceneReplay labels where the scene and zone agree. Battle/ready labels
    // describe the event, and are not presented as official soundtrack titles.
    internal static string? Title(string name)
    {
        if (BrelshazaMusic.Title(name) is { } brelshaza) return brelshaza;
        var p = Position(name);
        if (p.Album is not (Fortress or Denouement)) return null;
        if (p.Cue == 0) return p.Area + " · Playlists";
        var title = (p.Section, p.Cue) switch
        {
            (1, 1) => "To the Fortress of Destruction",
            (1, 4) => "Echidna Appears",
            (1, 5) => "Echidna · Phase 1",
            (1, 6) => "Echidna · Dance",
            (1, 8) => "Echidna · Phase 2",
            (1, 10) => "Echidna · Phase 3",
            (1, 11) => "Brelshaza Appears",
            (1, 12) => "Brelshaza and Echidna",
            (1, 13) => "Chaos Invasion",
            (2, 1) => "Enter Diaspero",
            (2, 3) => "Grand Hall of Silence",
            (2, 5) => "Armoche, Sentinel of the Abyss",
            (2, 6) => "Armoche · Battle",
            (2, 7) => "Defeat Armoche",
            (3, 1) => "Stairs of Worship",
            (3, 3) => "Abyss Lord Kazeros",
            (3, 4) => "Abyss Lord Kazeros · Phase 1",
            (3, 5) => "Transition to phase 2",
            (3, 6) => "Abyss Lord Kazeros · Phase 2",
            (3, 7) => name.Contains("3rdphaseintro") ? "Abyss Lord Kazeros · Phase 3 with intro" : "Transition to phase 3",
            (3, 8) => "Abyss Lord Kazeros · Phase 3",
            (3, 9) => "Red Moon Illuminating the Abyss",
            (4, 1) => "Abyssal Horn Rises",
            (4, 4) => "Archdemon Kazeros",
            (4, 5) => "Archdemon Kazeros · Battle",
            (4, 7) => "To the Flickering Land",
            (4, 8) => "Kazeros, The Great Evil",
            (4, 11) => "Raging Sandstorm Within Illusions · Solo / Normal",
            (4, 12) => "Beyond the Storm · Hard+",
            (5, 1) => "Land of Death and Order",
            (5, 3) => "Death Incarnate Kazeros",
            (5, 4) => "Death Incarnate Kazeros · Battle",
            (5, 5) => "Kazeros · Time Reversal · Mechanic",
            (5, 6) => "The Final Hour",
            (5, 7) => "Protector of Order Kazeros",
            (6, 1) => "Diaspero Collapses · Falling Castle",
            (6, 2) => "Collapsed Diaspero · Aftermath",
            _ when name.EndsWith("_ready") => p.Area + " · Ready",
            _ when name.EndsWith("_keepgoing") => p.Area + " · Approach",
            _ => null
        };
        if (title == null) return null;
        return title + (name.Contains("skip") ? " · Skip" : name.EndsWith("_battlemusicstart") ? " · Battle start" : "");
    }

    public static IOrderedEnumerable<MusicEntry> InOrder(IEnumerable<MusicEntry> items) =>
        items.OrderBy(e => MusicActivities.AlbumOrder(e.Album)).ThenBy(e => e.Album).ThenBy(e => e.Raid.Gate).ThenBy(e => e.Raid.Section)
            .ThenBy(MusicActivities.Sequence)
            .ThenBy(e => e.EventName.Contains("keepgoing") ? 0 : e.EventName.Contains("readyfor") ? 1 :
                         e.EventName.Contains("clear") ? 3 : 2)
            .ThenBy(e => e.EventName.Contains("skip")).ThenBy(e => e.EventName, StringComparer.Ordinal);

    public static bool InRoute(MusicEntry item, bool hidden) =>
        !item.Raid.Denouement || item.Raid.Gate != 2 || (item.Raid.Section, item.Raid.Cue) switch
        {
            (4, 11) => !hidden,
            // 37544 clear 203 ends Solo/Normal. Only 204 warps to 37545, then 37546.
            (4, 12) or (5 or 6, _) => hidden,
            _ => true
        };

    public static MusicVersion QueueVersion(MusicEntry item, MusicEntry? next) =>
        next == null ? item.Versions[0] : item.Versions.FirstOrDefault(v => v.NextSceneEvent == next.EventName) ?? item.Versions[0];

    // Only time an existing pair when the same enabled track posts the next event,
    // the new event stops the previous playlist and the measured intervals agree.
    // Keep the full cue and its saved key for standalone playback.
    internal static void LinkTransitions(List<MusicEntry> entries, Func<uint, IReadOnlyList<SoundAction>> actionsOf)
    {
        var tracks = entries.SelectMany((e, i) => e.Assignments.Where(r => e.IsActivity && r.IsScene)
            .Select(r => (Index: i, Link: r))).GroupBy(p => (p.Link.Zone, p.Link.Package, p.Link.Object, p.Link.Track));
        var intervals = new Dictionary<(int From, int To), HashSet<double>>();
        foreach (var track in tracks)
        {
            var ordered = track.OrderBy(p => p.Link.Seconds).ToArray();
            for (int j = 1; j < ordered.Length; j++)
            {
                var (from, a) = ordered[j - 1];
                var (to, b) = ordered[j];
                if (from == to || a.Seconds == null || b.Seconds == null || b.Seconds <= a.Seconds) continue;
                if (!intervals.TryGetValue((from, to), out var times)) intervals[(from, to)] = times = [];
                times.Add(Math.Round((b.Seconds.Value - a.Seconds.Value) * 1000, 3));
            }
        }
        foreach (var ((from, to), times) in intervals)
        {
            var first = entries[from];
            var second = entries[to];
            var full = first.Versions[0];
            if (first.Album != second.Album || first.Raid.Gate != second.Raid.Gate ||
                first.SetupOnly || second.SetupOnly || full.Loops || full.PlaylistId is not { } old ||
                full.Parts is not [{ ExitMs: not null, Repetitions: 1 } part] ||
                second.Versions[0].PlaylistId is not { } next || old == next) continue;
            var actions = actionsOf(second.Versions[0].Sound.EventId);
            if (!actions.Any(a => a.Type == "stop" && a.TargetId == old) || ActiveTarget(actions) != next) continue;
            if (times.Any(t => !double.IsFinite(t) || t < 1 || t > part.ExitMs.Value - part.EntryMs + 5000)) continue;
            // Both enabled Sword of Thaemine timelines start this battle at different
            // offsets. Keep the full scene before it when no single edit is supported.
            if (first.EventName == MusicActivities.SwordScene &&
                second.EventName == MusicActivities.SwordBattle && second.Versions[0].Loops)
                entries[to] = Handoff(second);
            if (times.Count != 1) continue;
            double ms = times.Single();
            // The bank calls these events "skipend", but the enabled scene track
            // schedules them in normal playback. These cues have no subsequent
            // numbered battle/field cue that would play the same arrangement.
            // In Sennar M03 the next numbered battle already plays a byte-identical
            // copy with the same markers, even though the media IDs differ.
            if (second.EventName.Contains("skip"))
            {
                if (second.EventName != first.EventName + "_skipend" ||
                    !second.Versions[0].Loops && first.EventName != "bgm_pandemcl_ed_01_m06_scene_destroywallfirst" ||
                    first.EventName is not (
                        "bgm_valhatrond_ed_04_m07_scene_2ndfakeclear" or
                        "bgm_valhatrond_ed_01_m09_scene_3rdphaseentry" or
                        "bgm_valhatrond_ed_03_m01_scene_enrty3rd" or
                        "bgm_valhatrond_ed_03_m13_scene_shadowworld" or
                        "bgm_desertedar_m03_scene_behemothappear" or
                        "bgm_gardentp_ed_m10_mscene_biackiss_awaken" or
                        "bgm_cradleel_ed_m08_scene_lauriellastphase" or
                        "bgm_pandemcl_ed_01_m06_scene_destroywallfirst" or
                        "bgm_pandemcl_ed_01_m10_scene_bossattackingpriests" or
                        "bgm_pandemcl_ed_02_m07_scene_appearance" or
                        "bgm_sennarb_ed_02_m05_scene_to2ndphase" or
                        "bgm_sennarb_ed_02_m07_scene_to3rdphase" or
                        "bgm_sennarb_ed_02_m09_scene_abrelshud_clear")) continue;
                entries[to] = Handoff(second);
            }
            var timed = full with
            {
                Key = full.Key + "/scene/" + second.EventName,
                NextSceneEvent = second.EventName,
                Label = $"Scene timing · {ms / 1000:0.###} s",
                Parts = [part with { ExitMs = part.EntryMs + ms, SegmentMs = part.EntryMs + ms }]
            };
            entries[from] = first with { Versions = [.. first.Versions, timed] };
        }

        static MusicEntry Handoff(MusicEntry entry) => MusicActivities.BattleTransition(entry.EventName) is { } title
            ? entry with { IsSceneHandoff = true, Title = title, Stage = entry.Raid.OrderLabel + "Battle · Scene transition" }
            : entry with { IsSceneHandoff = true };
    }

    public static IReadOnlyList<MusicEntry> GateQueue(IEnumerable<MusicEntry> entries, MusicEntry selected, bool hidden)
    {
        if (!selected.IsActivity || selected.Raid.Gate == 0) return [];
        var result = new List<MusicEntry>();
        foreach (var item in InOrder(entries.Where(e => e.Group == selected.Group && e.Album == selected.Album &&
                     e.Raid.Gate == selected.Raid.Gate && e.Raid.Cue > 0 && InRoute(e, hidden))))
        {
            var name = item.EventName;
            var v = item.Versions[0];
            if (item.SetupOnly || v.Component || name.Contains("_weatherchange_") || name.EndsWith("_out") || item.Raid.Cue == 99 || name.EndsWith("_field_clearzone") ||
                name == "bgm_death_05_m05_monsterskill_kazeroth_light_start" ||
                name.Contains("skip") && (!item.IsSceneHandoff || result.Count == 0 ||
                    QueueVersion(result[^1], item).NextSceneEvent == null) ||
                name.Contains("fail") || name.EndsWith("_fromsolo") ||
                name.EndsWith("_battlemusicstart") && (!item.IsSceneHandoff || result.Count == 0 ||
                    name != result[^1].EventName + "_battlemusicstart") ||
                name.EndsWith("_abyss") || name.EndsWith("_abyss_slow") || name.EndsWith("_finishhard") ||
                v.Parts[0].ExitMs == null && item.Versions.Length > 1) continue;
            if (result.Count > 0)
            {
                // A phase-change event and the following battle can use exactly the same music.
                var previous = result[^1].Versions[0];
                if (previous.Parts.SequenceEqual(v.Parts))
                {
                    if (name.Contains("battle") && name != BrelshazaMusic.OutsideStart ||
                        name == BrelshazaMusic.GlobalReady && item.Assignments.Length != 0)
                        result[^1] = item;
                    continue;
                }
                if (previous.IsIntroLoop && previous.Parts.Skip(previous.CycleStart).SequenceEqual(v.Parts)) continue;
                // Argos M07 already includes the entire phase 3 loop. Its standalone
                // resume cue uses the same audio with an exit 125 ms later. Keep both
                // arrangements available separately, but avoid restarting the loop.
                if (item.Album == MusicActivities.Argos && name.EndsWith("_m06_final_phase") &&
                    previous.IsIntroLoop && v.Parts is [var loop] && previous.Parts[^1].Source == loop.Source) continue;
            }
            result.Add(item);
        }
        return result;
    }

    // A play action can preload a *different* playlist and immediately pause it. Resolve
    // only one unambiguously audible playlist, never an arbitrary layer of a controller.
    internal static uint? ActiveTarget(IReadOnlyList<SoundAction> actions, bool nameIsWeather = false)
    {
        // Argos weather events can resume both the base and weather playlists. Only the
        // explicitly restored level is the foreground music. The play action is a short effect.
        if (nameIsWeather)
        {
            var restored = actions.Where(a => a.Type == "resetVolume" &&
                actions.Any(r => r.TargetId == a.TargetId && r.Type == "resume")).ToArray();
            if (restored.Length == 1 && actions.Any(a => a.Type == "setVolume")) return restored[0].TargetId;
        }
        var running = RunningTargets(actions);
        return running.Count == 1 ? running.First() : null;
    }

    internal static HashSet<uint> RunningTargets(IReadOnlyList<SoundAction> actions)
    {
        var running = new HashSet<uint>();
        var muted = new HashSet<uint>();
        foreach (var action in actions)
        {
            var id = action.TargetId;
            switch (action.Type)
            {
                case "play": case "resume": running.Add(id); break;
                case "stop" when id == 0: running.Clear(); break;
                case "stop": case "pause": running.Remove(id); break;
                case "mute": muted.Add(id); break;
                case "unmute": muted.Remove(id); break;
            }
        }
        running.ExceptWith(muted);
        return running;
    }
}
