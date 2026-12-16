using System.Windows;
using Arkive.Core.Audio;

namespace Arkive.App;

internal sealed record MusicUse(MusicEntry Entry)
{
    private static string Role(MusicEntry item)
    {
        var name = item.EventName;
        if (item.SongId != null) return "Jukebox";
        if (name.StartsWith("bgm_memories_mbprop_")) return "Music Box";
        if (name.Contains("skip")) return "Skip";
        if (name.Contains("_weatherchange_")) return "Weather";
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
        if (entry.SongId != null)
            return $"Jukebox #{entry.SongId} · {version.Label} playback in the Stronghold.";
        string description = Role(entry) switch
        {
            "Music Box" => "Plays when you interact with the Music Box of Memories.",
            "Skip" => "Used when the cutscene is skipped. The recording itself can be the full track.",
            "Ready" => "Plays while the group prepares for the encounter.",
            "Weather" => "Switches the music with the weather during the last Argos phase.",
            "Cutscene" => "Music for a scripted scene or transition.",
            "Battle" => "Music associated with the encounter or a battle phase.",
            "Approach" => "Travel or approach music between encounters.",
            "Field" => "Background music while exploring the area.",
            "Setup" => "Prepares audio for other events. Individual clips can be auditioned here.",
            _ => $"Music associated with {entry.Album}."
        };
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

    private MusicPick VisiblePick(MusicRow row, int plays)
    {
        var entry = row.Entry;
        if (MusicStars.IsChecked == true && _music != null)
            entry = _music.Recording(row.Entry).Events.FirstOrDefault(e => e.Versions.Any(Starred)) ?? entry;
        var version = MusicStars.IsChecked == true ? entry.Versions.FirstOrDefault(Starred) ?? entry.Versions[0] : entry.Versions[0];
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
        MusicGate.Width = width < 920 ? 105 : 138;
        MusicSection.Width = width < 880 ? 138 : 166;
        MusicAlbum.Width = Math.Clamp(width - 425 - switcher - MusicSection.Width - (gated ? MusicGate.Width + 8 : 0)
            + (compact ? 90 : 0), 112, 316);
    }
}
