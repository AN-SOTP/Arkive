using Arkive.Core.Extraction;

namespace Arkive.Core.Audio;

// These events restore audio prepared by other events. Keep these rules local to the
// audited encounter. Other multi-target resumes still require independent evidence.
internal static class BrelshazaMusic
{
    private const string First = "bgm_astalgiap_ed_01_";
    private const string Last = "bgm_astalgiap_ed_04_";
    internal const string Outside = First + "m20_battle_2ndgate_7p_outside";
    internal const string OutsideStart = First + "m20_battle_2ndgate_proptouch";
    private const string Inside = First + "m21_battle_2ndgate_1p_inside";
    internal const string FifthReady = Last + "m01_ready_5thgate";
    private const string FifthStart = Last + "m02_scene_5thgatestart_skipend";
    private const string FifthBattle = Last + "m03_battle_5thgate_abrelshud";
    private const string GlobalStart = "bgm_global_astalgiap_ed_04_m05_scene_abrelshudappear_skipend";
    internal const string GlobalReady = "bgm_global_astalgiap_ed_04_m07_ready_6thgate";
    private const string FinalBattle = Last + "m08_battle_6thgate_abrelshud";
    internal const string Continuation = Last + "m11_scene_skilld";
    private const string Illusion = Last + "m12_scene_illusion";

    internal static bool IsGlobal(string name) => name is GlobalReady or GlobalStart;
    internal static string LocalName(string name) => IsGlobal(name) ? name.Replace("bgm_global_", "bgm_") : name;

    internal static string? Title(string name) => name switch
    {
        Outside or OutsideStart => "Prokel’s Spiritual Echo · Outside battle",
        Inside => "Prokel · Inside battle",
        FifthStart => "Monarch of Nightmares · Battle start",
        FifthBattle => "Brelshaza, Monarch of Nightmares · Battle",
        Last + "m05_scene_abrelshudappear" => "Brelshaza · Encounter",
        Last + "m05_scene_intermission_skipend" => "Brelshaza · Prepared transition clips",
        GlobalStart => "Brelshaza · Battle",
        FinalBattle => "Brelshaza · Battle",
        Continuation => "Brelshaza · Battle continuation",
        _ => null
    };

    internal static MusicVersion[]? Resolve(SoundCatalog catalog, SoundLogicIndex index, SoundEvent sound,
        IReadOnlyList<SoundAction> actions)
    {
        if (sound.Name is not (Outside or FifthBattle or FifthStart or FinalBattle or Continuation or GlobalStart) ||
            sound.Set != (sound.Name == GlobalStart ? "s_music_global" : "s_bgm_commanderraid")) return null;
        IReadOnlyList<SoundAction> Actions(string name) => index.ActionsOf(SoundCatalog.WwiseId(name));
        if (sound.Name == Outside)
        {
            // Outside unmutes the playlist started by prop touch and prepares the
            // inside duel in a paused state. The play action alone points at the duel.
            if (RaidMusic.ActiveTarget(Actions(OutsideStart)) is not { } outside ||
                RaidMusic.ActiveTarget(Actions(Inside)) is not { } inside || outside == inside ||
                !actions.Any(a => a.Type == "unmute" && a.TargetId == outside) ||
                !actions.Any(a => a.Type == "pause" && a.TargetId == inside) ||
                RaidMusic.ActiveTarget(actions) != null ||
                MusicLibrary.TargetVersion(catalog, index, sound, outside) is not { } plan) return null;
            return [plan with { Label = "Outside · " + plan.Label, ResumedPlaylist = outside }];
        }

        if (sound.Name is FifthBattle or FifthStart)
        {
            // M01 and M02 lower just one of two simultaneous tracks. Skill B resets
            // that track's volume. The trigger time is dynamic, so offer it separately.
            if (RaidMusic.ActiveTarget(actions) is not { } id ||
                RaidMusic.ActiveTarget(Actions(FifthBattle)) != id ||
                index.Node(id) is not { Read: true, Children: [var segment] } ||
                index.Node(segment) is not { Read: true, Children: [var a, var b] } ||
                Actions(FifthReady).Where(x => x.Type == "setVolume").ToArray() is not [var adjust] ||
                !Actions(Last + "m02_scene_5thgatestart").Any(x => x.Type == "setVolume" && x.TargetId == adjust.TargetId) ||
                !Actions(FifthBattle + "_skillb").Any(x => x.Type == "resetVolume" && x.TargetId == adjust.TargetId) ||
                (adjust.TargetId != a && adjust.TargetId != b)) return null;
            MusicVersion? Track(uint track) => index.Node(track) is
                { Read: true, Track: { TrackType: "normal", Clips: [var clip] } }
                ? MusicLibrary.TargetVersion(catalog, index, sound, id, segment, clip) : null;
            if (Track(adjust.TargetId == a ? b : a) is not { } main || Track(adjust.TargetId) is not { } layer) return null;
            return [main with { ResumedPlaylist = id, Label = "Battle · Main track" },
                layer with { ResumedPlaylist = id, Label = "Battle · Skill B layer", AlternateMix = true }];
        }

        bool start = sound.Name == GlobalStart;
        var targets = actions.Where(a => a.Type == (start ? "play" : "resume")).Select(a => a.TargetId).ToArray();
        var prepared = start ? actions : Actions(GlobalReady);
        if (!start && targets.Any(id => prepared.LastOrDefault(a => a.TargetId == id &&
                a.Type is "play" or "stop" or "resume" or "pause")?.Type != "pause")) return null;
        if (!SplitBattle(targets, prepared, Actions(Illusion), Actions(Illusion + "_skipend"),
                out var live, out var alternate)) return null;
        var illusion = MusicLibrary.TargetVersion(catalog, index, sound, alternate);
        if (illusion == null) return null;
        MusicVersion? mainPlan;
        if (sound.Name == Continuation)
        {
            if (live is not [var target]) return null;
            mainPlan = MusicLibrary.TargetVersion(catalog, index, sound, target);
        }
        else
        {
            // The international bank leaves the first segment empty. The localised
            // Sound starts alongside it, then the playlist takes over at its exit.
            if (live.Where(x => index.Node(x)?.Kind == SoundNodeKind.MusicPlaylist).ToArray() is not [var list] ||
                live.Where(x => x != list).ToArray() is not [var layer] ||
                index.Node(layer) is not { Read: true, Kind: SoundNodeKind.LayerContainer, Children: [var leaf] } ||
                index.Node(leaf) is not { Read: true, Kind: SoundNodeKind.Sound, SourceId: { } source } ||
                index.Node(list)?.MusicPlaylist is not [{ Children: [{ SegmentId: var first }, _] }] ||
                index.Node(first) is not { Read: true, Children.Count: 0, DurationMs: > 0 } blank ||
                catalog.Clip(source) is not { } clip || !illusion.IsIntroLoop) return null;
            double? duration;
            try { duration = SoundCatalog.ReadFormat(clip)?.Duration?.TotalMilliseconds; }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException) { return null; }
            if (duration == null || duration < illusion.Parts[0].ExitMs || duration > blank.DurationMs + 1) return null;
            mainPlan = MusicLibrary.TargetVersion(catalog, index, sound, list, first, new(0, source, 0, 0, 0, duration.Value));
            if (mainPlan is not { IsIntroLoop: true, Parts.Length: 2 } ||
                !mainPlan.Parts.Select(p => p.ExitMs).SequenceEqual(illusion.Parts.Select(p => p.ExitMs))) return null;
        }
        if (mainPlan == null) return null;
        return [mainPlan with { Label = "Battle · " + mainPlan.Label, ResumedPlaylist = start ? null : mainPlan.PlaylistId },
            illusion with { Label = "Illusion · " + illusion.Label, AlternateMix = true, ResumedPlaylist = start ? null : illusion.PlaylistId }];
    }

    // Require agreement between initial mutes and the two reciprocal mix changes.
    // A missing controller must never silently substitute the quieter illusion mix.
    internal static bool SplitBattle(uint[] targets, IReadOnlyList<SoundAction> ready, IReadOnlyList<SoundAction> illusion,
        IReadOnlyList<SoundAction> restore, out uint[] live, out uint alternate)
    {
        live = [];
        alternate = 0;
        if (targets.Length is not (2 or 3) || targets.Distinct().Count() != targets.Length) return false;
        var foreground = new List<uint>();
        foreach (uint id in targets)
        {
            if (!ready.Any(a => a.TargetId == id && a.IsPlay)) return false;
            bool muted = ready.LastOrDefault(a => a.TargetId == id && a.Type is "mute" or "unmute")?.Type == "mute";
            if (illusion.LastOrDefault(a => a.TargetId == id)?.Type != (muted ? "unmute" : "mute") ||
                restore.LastOrDefault(a => a.TargetId == id)?.Type != (muted ? "mute" : "unmute")) return false;
            if (!muted) foreground.Add(id);
            else if (alternate == 0) alternate = id;
            else return false;
        }
        live = [.. foreground];
        return alternate != 0;
    }
}
