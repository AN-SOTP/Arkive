using System.Windows;
using Arkive.Core.Audio;

namespace Arkive.App;

internal sealed record MusicUse(MusicEntry Entry)
{
    private static string Role(MusicEntry item)
    {
        var name = item.EventName;
        if (item.Versions[0].Component) return "Separate parts";
        if (item.SongId != null) return "Jukebox";
        if (item.IsSceneHandoff) return "Scene transition";
        if (name.StartsWith("bgm_memories_mbprop_")) return "Music Box";
        if (name == "bgm_death_05_m05_monsterskill_kazeroth_light_start") return "Mechanic";
        if (name.Contains("_weatherchange_")) return "Weather";
        if (!item.IsActivity && item.Assignments.Any(r => !r.IsScene)) return "Area music";
        if (name.Contains("skip") && item.Assignments.Any(r => r.Seconds > 0)) return "Scene transition";
        if (item.Assignments.Any(r => r.IsScene)) return "Cutscene";
        if (name.Contains("skip")) return "Skip";
        if (item.SetupOnly) return "Setup";
        if (name.Contains("ready") || name.Contains("standby")) return "Ready";
        if (name.Contains("scene")) return "Cutscene";
        if (name.Contains("battle") || name.Contains("boss")) return "Battle";
        if (name.Contains("keepgoing")) return "Approach";
        if (name.Contains("field")) return "Field";
        return item.Group;
    }

    public string Label
    {
        get
        {
            string role = Role(Entry);
            var suffix = " · " + role;
            var title = Entry.Title.EndsWith(suffix) ? Entry.Title[..^suffix.Length] : Entry.Title;
            return $"{role} · {title}";
        }
    }
    public override string ToString() => Label;

    public static string Purpose(MusicEntry entry, MusicVersion version)
    {
        if (version == entry.Versions[0])
        {
            switch (entry.EventName)
            {
                case "bgm_valhatrond_ed_03_m06_battle_sword":
                    return "Thaemine attacks from his throne while the raid staggers his sword.";
                case "bgm_valhatrond_ed_03_m07_scene_kamenwithsword":
                    return "After the stagger, Thaemine enters the arena and takes up his sword.";
                case "bgm_valhatrond_ed_03_m07_scene_kamenwithsword_battlemusicstart":
                    return "The main battle theme begins as Thaemine takes up his sword and continues until the final phase.";
            }
        }
        if (version.Component && version.Label.StartsWith("Unmuted"))
            return "This event unmutes music that may already be playing. Select a part to hear it from the start.";
        if (version.Component)
            return "Select a part to hear it on its own. The event does not establish a single mix for the gate queue.";
        if (entry.Raid.Album == RaidMusic.VykasLegacy && entry.EventName.EndsWith("_in"))
            return "Original gate 1. The two groups fought different forms of Morphe. The entrance already includes the Incubus loop.";
        if (entry.Raid.Album == RaidMusic.KayangelLegacy)
            return "Original gate 1 in Skygate Nelasia, before Tienis. The transporter and Tienis ready events share the same music.";
        if (entry.EventName == "bgm_astalgiap_ed_04_m01_ready_5thgate" && entry.SetupOnly)
            return "Original gate 5. The ready music is unresolved. These clips are prepared for the battle.";
        if (entry.EventName == "bgm_astalgiap_ed_04_m03_battle_5thgate_abrelshud")
            return "Original gate 5. Skill B changes the level of a second track. Select either layer to hear it separately.";
        if (entry.EventName is "bgm_astalgiap_ed_04_m08_battle_6thgate_abrelshud" or "bgm_astalgiap_ed_04_m11_scene_skilld")
            return "Gate 4 was originally gate 6. The fight switches between battle and illusion music. Select either version to hear it separately.";
        if (entry.EventName == "bgm_astalgiap_ed_01_m20_battle_2ndgate_7p_outside" && version == entry.Versions[0] && !entry.SetupOnly)
            return "Original gate 2. The outside group fights Prokel’s Spiritual Echo while one player duels Prokel inside.";
        if (entry.SongId != null)
            return $"Jukebox #{entry.SongId} · {version.Label} playback in the Stronghold.";
        string description = Role(entry) switch
        {
            "Music Box" => "Plays when you interact with the Music Box of Memories.",
            "Area music" => "Assigned to a location in the level. Movement and game state can change what plays.",
            "Mechanic" => "Triggered by a Kazeros action. Add it individually to hear it in a queue.",
            "Scene transition" => "Scheduled on a scene timeline. This event can also be used when the scene is skipped.",
            "Skip" => "The event name suggests a skipped scene. The recording can be the full track.",
            "Ready" => "Plays while the group prepares for the encounter.",
            "Weather" => "Previews the playlist whose volume is restored during the Argos weather change. Other layers can keep playing.",
            "Cutscene" => "Music for a scripted scene or transition.",
            "Battle" => "Music associated with the encounter or a battle phase.",
            "Approach" => "Travel or approach music between encounters.",
            "Field" => "Background music while exploring the area.",
            "Setup" => "Prepares audio for other events. Individual clips can be auditioned here.",
            _ => $"Music associated with {entry.Album}."
        };
        if (version.NextSceneEvent != null) return "Timed to the next event on the same scene track. Choose the full cue for standalone playback.";
        if (version.ResumedPlaylist is { } id)
            return $"{description} Resumes playlist {id} in game.";
        if (entry.Versions[0].ResumedPlaylist != null)
            return $"{description} This alternative is prepared separately from the resumed music.";
        return version.PlaylistId is { } list ? $"{description} Starts playlist {list}." : description;
    }
}

public partial class MainWindow
{
    private bool SameRecording(MusicEntry a, MusicEntry b) =>
        a.Key == b.Key || _music != null && _music.Recording(a) == _music.Recording(b);

    private MusicEntry VisibleEntry(MusicRow row) =>
        MusicStars.IsChecked == true && _music != null && !ByLocation
            ? _music.Recording(row.Entry).Events.FirstOrDefault(e => e.Versions.Any(Starred)) ?? row.Entry
            : row.Entry;

    private MusicVersion VisibleVersion(MusicEntry entry, string? preferred = null)
    {
        var term = MusicSearch.Text.Trim();
        var candidates = MusicStars.IsChecked == true ? entry.Versions.Where(Starred) : entry.Versions;
        return (preferred == null ? null : candidates.FirstOrDefault(v => v.Key == preferred))
            ?? (term.Length == 0 ? null : candidates.FirstOrDefault(v =>
                v.Sound.Name.Equals(term, StringComparison.OrdinalIgnoreCase) || v.SourceText == term))
            ?? candidates.FirstOrDefault() ?? entry.Versions[0];
    }

    private MusicPick VisiblePick(MusicRow row, int plays)
    {
        if (row == MusicGrid.SelectedItem && SelectedPick is { } selected) return selected;
        var entry = VisibleEntry(row);
        var version = VisibleVersion(entry);
        return new(entry, version, version.Loops ? plays : 1);
    }

    private void MusicFilterBar_SizeChanged(object sender, SizeChangedEventArgs e) => FitMusicFilters();

    private void FitMusicFilters()
    {
        if (MusicFilterBar == null || MusicGate == null || MusicStars == null) return;
        bool gated = MusicGate.Visibility == Visibility.Visible;
        double width = MusicFilterBar.ActualWidth;
        int switcher = MusicLayouts?.Visibility == Visibility.Visible ? 80 : 0;
        bool compact = width < (gated ? 980 : 805) + switcher;
        MusicStars.Content = compact ? "★" : "★ Favourites only";
        MusicGate.Width = MusicGate.Items.OfType<GateFilter>().Any(g => g.Denouement || g.Legacy) ? 162 : width < 920 ? 105 : 138;
        MusicSection.Width = width < 880 ? 138 : 166;
        MusicAlbum.Width = Math.Clamp(width - 425 - switcher - MusicSection.Width - (gated ? MusicGate.Width + 8 : 0)
            + (compact ? 90 : 0), 112, 316);
    }
}
