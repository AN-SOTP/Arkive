using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Arkive.Core.Audio;

namespace Arkive.App;

public partial class MainWindow
{
    // The row the listener is browsing and the recording on the audio device are independent.
    private MusicRow? _activeMusicRow;
    private string _musicActivity = "";
    private bool _refreshMusicStars;

    private void SetMusicActivity(string activity)
    {
        _musicActivity = activity;
        var playing = activity == "Playing";
        MusicToggleSymbol.Data = (System.Windows.Media.Geometry)FindResource(playing ? "Player.Pause" : "Player.Play");
        var action = playing ? "Pause" : "Play";
        MusicToggle.ToolTip = action;
        System.Windows.Automation.AutomationProperties.SetName(MusicToggle, action);
        UpdatePlayingRow();
        UpdatePhaseControls();
    }

    private MusicRow? RowFor(MusicEntry entry)
    {
        var rows = MusicGrid.Items.OfType<MusicRow>();
        return (SpecificLocation ? rows.FirstOrDefault(r => r.Entry.Key == entry.Key) : null) ??
            rows.FirstOrDefault(r => SameRecording(r.Entry, entry));
    }

    private void UpdatePlayingRow()
    {
        UpdatePlayerCover();
        UpdatePlayingFavourite();
        var next = _playing == null || _musicActivity == "" ? null : RowFor(_playing.Entry);
        if (_activeMusicRow != null && _activeMusicRow != next) _activeMusicRow.Activity = "";
        _activeMusicRow = next;
        if (next != null) next.Activity = _musicActivity;
        MusicReveal.Visibility = next == null && _playing != null && _musicActivity != ""
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdatePlayingFavourite()
    {
        PlayingFavourite.IsEnabled = _playing != null;
        PlayingFavourite.IsChecked = _playing != null && Starred(_playing.Version);
        PlayingFavourite.ToolTip = PlayingFavourite.IsChecked == true
            ? "Remove playing track from favourites" : "Add playing track to favourites";
    }

    private void PlayingFavourite_Click(object sender, RoutedEventArgs e)
    {
        if (_playing is { } pick) ToggleMusicStar(pick);
    }

    private void MusicReturn_Click(object sender, MouseButtonEventArgs e)
    {
        if (!WorkspaceContent.IsEnabled) return;
        MainTabControl.SelectedItem = MusicTab;
        RevealMusic(_playing);
    }

    private void MusicReveal_Click(object sender, RoutedEventArgs e) => RevealMusic(_playing);

    private void RevealMusic(MusicPick? pick, bool clearIfHidden = true)
    {
        if (pick == null || _music == null) return;
        var row = RowFor(pick.Entry);
        if (row == null && clearIfHidden)
        {
            _musicUpdating = true;
            MusicSearch.Clear();
            MusicStars.IsChecked = false;
            MusicSection.SelectedIndex = 0;
            ChangeMusicSection();
            row = RowFor(pick.Entry);
        }
        if (row == null) return;
        if (clearIfHidden) ShowQueue(false);
        MusicGrid.SelectedItem = row;
        if (SelectedMusic != pick.Entry) SelectMusicVersion(pick.Version.Key);
        MusicVersions.SelectedItem = pick.Version;
        if (pick.Version.Loops) MusicPlays.SelectedItem = pick.Plays;
        ScrollMusicSelection();
    }

    private void MusicGrid_RightClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject origin &&
            ItemsControl.ContainerFromElement(MusicGrid, origin) is DataGridRow { Item: MusicRow row })
            MusicGrid.SelectedItem = row;
    }

    private void MusicGrid_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (SelectedPick is not { } pick || (e.CursorLeft >= 0 && (e.OriginalSource is not DependencyObject origin ||
                ItemsControl.ContainerFromElement((ItemsControl)sender, origin) is not (DataGridRow or ListBoxItem))))
        {
            e.Handled = true;
            return;
        }
        MusicStarMenu.Header = StarMenuText(pick.Version);
        ConfigurePhaseMenu(MusicPhaseMenu, pick);
        MusicCompareMenu.IsEnabled = MusicCompare.IsEnabled;
        MusicInspectMenu.IsEnabled = MusicInspect.IsEnabled;
        MusicSaveMenu.IsEnabled = _musicExport == null;
    }

    private string StarMenuText(MusicVersion v) => Starred(v) ? "Remove from favourites" : "Add to favourites";

    private void MusicExportMenu_Click(object sender, RoutedEventArgs e) => MusicExport_Click(MusicExportButton, e);

    private void MusicNextInQueue_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedPick is not { } pick) return;
        BeforeQueueEdit();
        var position = _resumeQueueAt is int gap
            ? (gap < _order.Count ? _queue.IndexOf(_order[gap]) : _queue.Count)
            : _queue.FindIndex(p => p == _playing) + 1;
        _queue.Insert(position, pick);
        _playNext = pick;
        SaveMusicQueue();
        MusicCount.Text = $"Up next · {pick.Entry.Title}";
    }

    private void MusicList_RightClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is ListBox list && e.OriginalSource is DependencyObject origin &&
            ItemsControl.ContainerFromElement(list, origin) is ListBoxItem item)
            item.IsSelected = true;
    }

    private void MusicList_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        var list = (ListBox)sender;
        if (list.SelectedItem == null || (e.CursorLeft >= 0 && (e.OriginalSource is not DependencyObject origin ||
            ItemsControl.ContainerFromElement(list, origin) is not ListBoxItem)))
        {
            e.Handled = true;
            return;
        }
        if (list.SelectedItem is MusicLink link)
        {
            RelatedStarMenu.Header = StarMenuText(link.Pick.Version);
            ConfigurePhaseMenu(RelatedPhaseMenu, link.Pick);
        }
        if (list.SelectedItem is MusicPick pick)
        {
            QueueStarMenu.Header = StarMenuText(pick.Version);
            ConfigurePhaseMenu(QueuePhaseMenu, pick);
        }
    }

    private void ConfigurePhaseMenu(MenuItem menu, MusicPick pick)
    {
        menu.Visibility = CanEnterPhase(pick) ? Visibility.Visible : Visibility.Collapsed;
        menu.Header = _playing?.Version.Parts[0].ExitMs.HasValue == true ? "Switch at next exit" : "Switch at track end";
    }

    private static MusicPick? MusicMenuPick(object sender) =>
        ((ItemsControl.ItemsControlFromItemContainer((MenuItem)sender) as ContextMenu)?.PlacementTarget as ListBox)?.SelectedItem switch
        {
            MusicLink link => link.Pick,
            MusicPick pick => pick,
            _ => null
        };

    private void MusicListStar_Click(object sender, RoutedEventArgs e)
    {
        if (MusicMenuPick(sender) is { } pick) ToggleMusicStar(pick);
    }
    private void MusicListPlay_Click(object sender, RoutedEventArgs e)
    {
        if (MusicMenuPick(sender) is { } pick) _ = PlayMusicAsync(pick);
    }
    private void MusicListReveal_Click(object sender, RoutedEventArgs e) => RevealMusic(MusicMenuPick(sender));
    private void MusicListQueue_Click(object sender, RoutedEventArgs e)
    {
        if (MusicMenuPick(sender) is { } pick) AppendMusic(pick);
    }
}
