using System.Windows;
using System.Windows.Controls;
using Arkive.Core.Audio;

namespace Arkive.App;

internal sealed record MusicDestination(MusicEntry Entry, MusicReference? Link)
{
    public string Title => Link?.Place ?? Entry.Album;
    public string Detail
    {
        get
        {
            if (Link == null)
                return Entry.SongId is { } id ? $"Jukebox #{id} · {Entry.Title}" : Entry.Stage + " · Listening arrangement";
            string source = Link.IsScene
                ? $"{Link.Scene ?? "Scene"} · {Link.Seconds:0.###} s" + (Link.Replay is { } replay ? $" · #{replay}" : "")
                : Entry.Title.StartsWith(Link.Place + " · ") ? Entry.Title[(Link.Place.Length + 3)..] :
                    string.IsNullOrWhiteSpace(Link.Volume) ? "Area music" : Link.Volume;
            return $"{source} · Zone {Link.Zone}" + (Link.SharedLevel && Link.Replay == null ? " · Shared level" : "");
        }
    }

    public string Evidence => Link == null ? $"{Entry.Title}\n{Entry.EventName}" :
        $"{Link.Event}\n{Link.Package} · {Link.Object}" + (Link.Track.HasValue ? $" · Track {Link.Track}" : "") +
        (Link.Trigger.HasValue ? $"\nTrigger {Link.Trigger} → {Link.Remote}" : "");
}

public partial class MainWindow
{
    private sealed record MusicBrowseState(string Section, string? Album, int Gate, int Stage, int Kind,
        bool Stars, string Search, MusicPick Pick, MusicReference? Place);
    private MusicBrowseState? _beforeMusicLink;

    private void UpdateReferences(MusicPick? pick)
    {
        MusicEvidence.Children.Clear();
        MusicDestinations.ItemsSource = null;
        MusicWhere.Visibility = Visibility.Collapsed;
        if (pick == null || _music == null) return;
        var entry = pick.Entry;
        var version = pick.Version;
        bool primary = version == entry.Versions[0];
        bool assigned = !version.Component && (primary || version.NextSceneEvent != null);
        var places = assigned ? entry.Assignments : [];
        void Label(string text, string color, string help)
        {
            var dot = new System.Windows.Shapes.Ellipse
            {
                Width = 7, Height = 7, Margin = new Thickness(0, 0, 6, 0),
                Fill = (System.Windows.Media.Brush)new System.Windows.Media.BrushConverter().ConvertFromString(color)!
            };
            var content = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 12, 4), ToolTip = help };
            content.Children.Add(dot);
            content.Children.Add(new TextBlock { Text = text, FontSize = 12, FontWeight = FontWeights.SemiBold });
            MusicEvidence.Children.Add(content);
        }
        if (entry.SongId.HasValue)
            Label("Jukebox", "#A987EC", "The game's TownMusic table names this song and playback version.");
        if (places.Any(r => r.IsScene))
            Label("Scene reference", "#40B788", "This event appears on an enabled scene track. Times are relative to the scene.");
        if (places.Any(r => !r.IsScene))
            Label("Area reference", "#469CE9", "A level music volume names this event. Position and game state can affect playback.");
        if (entry.IsActivity && entry.Raid.Gate > 0 && !entry.SetupOnly && assigned)
            Label("Listening arrangement", "#DEAA43", "Gate order is arranged by Arkive. A scene link only establishes local timing.");
        if (version.Component)
            Label("Separate part", "#A987EC", "The event controls this part. Its timing or balance depends on the state of the game.");
        else if (version.AlternateMix)
            Label("Alternate mix", "#A987EC", "The encounter changes the mix during combat. This version lets you hear the alternate audio on its own.");
        else if (entry.SongId == null && places.Length == 0)
            Label(assigned ? "Unresolved" : "Individual clip", "#9298A5", assigned
                ? "No playable area or scene assignment is confirmed for this event."
                : "An individual source can be only part of the full recording. Location links belong to the event's main version.");

        // Equivalent arrangements can have several events. Never inherit placement from
        // a shared title, one stem, or another version of a recording.
        IEnumerable<MusicEntry> uses = primary ? _music.Recording(entry).Events : [entry];
        var destinations = new List<MusicDestination>();
        var current = (MusicGrid.SelectedItem as MusicRow)?.Place;
        foreach (var use in uses.OrderByDescending(e => e == entry))
        {
            if (assigned)
                destinations.AddRange(use.Assignments.OrderByDescending(r => r == current)
                    .ThenByDescending(r => r.Replay.HasValue).Select(r => new MusicDestination(use, r)));
            if (use.SongId.HasValue || assigned && use.IsActivity && use.Raid.Gate > 0 && !use.SetupOnly)
                destinations.Add(new(use, null));
        }
        if (destinations.Count == 0) return;
        MusicWhere.Header = $"Where this plays ({destinations.Count})";
        MusicWhere.Visibility = Visibility.Visible;
        MusicDestinations.ItemsSource = destinations;
    }

    private void MusicDestination_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: MusicDestination destination } || SelectedPick is not { } selected) return;
        var use = destination.Entry;
        _beforeMusicLink = new((string)MusicSection.SelectedItem, MusicAlbum.SelectedItem as string, MusicGate.SelectedIndex,
            MusicStage.SelectedIndex, MusicLocationType.SelectedIndex, MusicStars.IsChecked == true, MusicSearch.Text, selected,
            (MusicGrid.SelectedItem as MusicRow)?.Place);
        var link = destination.Link;
        var target = use == selected.Entry ? selected : new MusicPick(use, use.Versions[0], 1);
        BrowseMusic(new(link == null ? use.Group : "By location", link?.PlaceLabel ?? use.Album, 0, 0,
            link == null ? 0 : link.IsScene ? 2 : 1, false, "", target, link), gateForEntry: link == null);
    }

    private void MusicBack_Click(object sender, RoutedEventArgs e)
    {
        if (_beforeMusicLink is not { } previous) return;
        _beforeMusicLink = null;
        BrowseMusic(previous, gateForEntry: false);
    }

    private void BrowseMusic(MusicBrowseState state, bool gateForEntry)
    {
        if (_music == null) return;
        var target = state.Pick;
        bool hard = gateForEntry && target.Entry.IsActivity && HiddenRoute(target.Entry);
        _musicUpdating = true;
        try
        {
            MusicSearch.Text = state.Search;
            MusicStars.IsChecked = state.Stars;
            MusicSection.SelectedItem = state.Section;
            ConfigureMusicSection();
            MusicAlbum.SelectedItem = state.Album;
            ResetGateFilter();
            if (gateForEntry && target.Entry.IsActivity)
            {
                var filter = MusicGate.Items.OfType<GateFilter>().FirstOrDefault(g => g.Gate == target.Entry.Raid.Gate && g.Hidden == hard);
                if (filter != null) MusicGate.SelectedItem = filter;
            }
            else MusicGate.SelectedIndex = state.Gate;
            MusicStage.SelectedIndex = state.Stage;
            MusicLocationType.SelectedIndex = state.Kind;
            MusicPlays.SelectedItem = target.Plays;
        }
        finally { _musicUpdating = false; }
        MusicBack.Visibility = _beforeMusicLink == null ? Visibility.Collapsed : Visibility.Visible;
        FilterMusic(target.Entry.Key, state.Place, target.Version.Key);
        MusicWhere.IsExpanded = false;
        ScrollMusicSelection();
    }
}
