using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Arkive.Core.Audio;

namespace Arkive.App;

public partial class MainWindow
{
    private MusicArtworkReader? _artReader;
    private MusicArtwork? _bannerRequest;
    private MusicEntry? _playerRequest;
    private CancellationTokenSource? _bannerLoad, _playerLoad, _coverLoad;
    private readonly Dictionary<int, ImageBrush> _covers = [];
    private bool _coversReady;
    private bool JukeboxView => MusicSection.SelectedItem as string == "Jukebox";
    private bool GalleryView => JukeboxView && MusicCoverView.IsChecked == true;

    private void ResetMusicArt()
    {
        _bannerLoad?.Cancel();
        _playerLoad?.Cancel();
        _coverLoad?.Cancel();
        _coverLoad = null;
        _artReader = null;
        _bannerRequest = null;
        _playerRequest = null;
        _covers.Clear();
        _coversReady = false;
        MusicHeader.Display(null, null);
        MusicHeader.Visibility = Visibility.Collapsed;
        MusicLayouts.Visibility = Visibility.Collapsed;
        MusicGallery.ItemsSource = null;
        MusicGallery.Visibility = Visibility.Collapsed;
        MusicGrid.Visibility = Visibility.Visible;
        SetPlayerCover(null);
        ShowCover(null);
    }

    private void MusicResults_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        // Reserve at least a header and several rows even with the player open.
        double height = e.NewSize.Height;
        MusicHeader.Height = Math.Clamp(height - 185, 78, 150);
        MusicHeader.Visibility = _bannerRequest != null && height >= 218 ? Visibility.Visible : Visibility.Collapsed;
        MusicHero.Height = height < 410 ? 108 : 158;
        MusicCover.Width = MusicCover.Height = MusicHero.Height - 30;
    }

    private void RefreshMusicArt()
    {
        var section = MusicSection.SelectedItem as string ?? "All music";
        string? album = MusicAlbum.SelectedIndex > 0 ? MusicAlbum.SelectedItem as string : null;
        var gate = MusicGate.SelectedItem as GateFilter;
        int number = gate?.Gate ?? 0;
        var art = JukeboxView ? null : MusicArtwork.For(section, album, number);
        MusicLayouts.Visibility = JukeboxView ? Visibility.Visible : Visibility.Collapsed;
        FitMusicFilters();
        if (art != null)
        {
            string tag = album == null ? "Music  /  Collection" : _activityGroup ?? section;
            string title = ByLocation && album?.LastIndexOf(" · ", StringComparison.Ordinal) is >= 0 and var splitAt
                ? album[..splitAt] : album ?? section;
            if (album != null && section is "Raids" or "All music" or "Intro + loop")
            {
                var parts = album.Split(" · ");
                if (parts.Length > 1 && parts[0].EndsWith("Raid", StringComparison.Ordinal))
                {
                    int split = parts.Length > 2 && parts[^1] != "Legacy" ? 2 : 1;
                    tag = string.Join("  /  ", parts.Take(split));
                    title = string.Join(" · ", parts.Skip(split));
                }
            }
            if (number > 0) tag += "  /  " + gate;
            MusicHeader.Describe(tag, title, art);
        }
        if (_bannerRequest != art)
        {
            _bannerLoad?.Cancel();
            if (art != null && _coverLoad != null)
            {
                _coverLoad.Cancel();
                _coverLoad = null;
            }
            _bannerRequest = art;
            MusicHeader.Display(art, null);
            MusicHeader.Visibility = art != null && (MusicResults.ActualHeight == 0 || MusicResults.ActualHeight >= 218)
                ? Visibility.Visible : Visibility.Collapsed;
            if (art != null && _artReader != null) LoadBannerAsync(_artReader, art);
        }
        if (JukeboxView)
        {
            if (MusicGrid.RowHeight != 41) MusicGrid.RowHeight = 41;
            if (!_coversReady && _coverLoad == null && _artReader != null && _music != null)
                LoadCoversAsync(_artReader, _music);
            ApplyCovers();
        }
        else if (MusicGrid.ReadLocalValue(DataGrid.RowHeightProperty) != DependencyProperty.UnsetValue)
            MusicGrid.ClearValue(DataGrid.RowHeightProperty);
        ShowMusicLayout();
    }

    private async void LoadBannerAsync(MusicArtworkReader reader, MusicArtwork art)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_musicLifetime.Token);
        _bannerLoad = request;
        try
        {
            var image = await reader.BannerAsync(art, request.Token);
            if (!request.IsCancellationRequested) MusicHeader.Display(art, image);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex) { Log($"Music banner unavailable. {ex.Message}"); }
        finally { if (_bannerLoad == request) _bannerLoad = null; }
    }

    private static ImageBrush CoverBrush(BitmapSource image)
    {
        var brush = new ImageBrush(image) { Stretch = Stretch.UniformToFill };
        brush.Freeze();
        return brush;
    }

    private async void LoadCoversAsync(MusicArtworkReader reader, MusicLibrary library)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_musicLifetime.Token);
        _coverLoad = request;
        try
        {
            // Decode the selected song first. Batch remaining IDs in atlas order on the worker.
            int? first = (MusicGrid.SelectedItem as MusicRow)?.Entry.CoverIndex;
            if (first is int id)
            {
                var one = await reader.CoversAsync([id], request.Token);
                request.Token.ThrowIfCancellationRequested();
                if (one.TryGetValue(id, out var picture)) _covers[id] = CoverBrush(picture);
                ApplyCovers();
            }
            var ids = library.Entries.Select(e => e.CoverIndex).OfType<int>();
            var pictures = await reader.CoversAsync(ids, request.Token);
            request.Token.ThrowIfCancellationRequested();
            foreach (var (index, image) in pictures) _covers[index] = CoverBrush(image);
            _coversReady = true;
            ApplyCovers();
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex) { Log($"Jukebox artwork unavailable. {ex.Message}"); }
        finally { if (_coverLoad == request) _coverLoad = null; }
    }

    private void ApplyCovers()
    {
        if (!JukeboxView) return;
        foreach (var row in MusicGrid.Items.OfType<MusicRow>())
            if (row.Entry.CoverIndex is int index) row.Cover = _covers.GetValueOrDefault(index);
        ShowCover(SelectedMusic);
    }

    private void ShowCover(MusicEntry? entry)
    {
        var brush = JukeboxView && entry?.CoverIndex is int index ? _covers.GetValueOrDefault(index) : null;
        bool compact = brush != null && GalleryView;
        bool illustrated = brush != null && !compact;
        MusicCompact.Background = compact ? brush : null;
        MusicCompact.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
        MusicHeading.Margin = compact ? new Thickness(0, 0, 0, 12) : default;
        MusicHaze.Background = MusicCover.Background = illustrated ? brush : null;
        MusicHero.Visibility = illustrated ? Visibility.Visible : Visibility.Collapsed;
        MusicTitle.TextAlignment = MusicSubtitle.TextAlignment = illustrated ? TextAlignment.Center : TextAlignment.Left;
        MusicTitle.FontSize = illustrated ? 18 : 17;
        MusicSubtitle.Margin = compact ? new Thickness(0, 6, 0, 0) :
            illustrated ? new Thickness(0, 5, 0, 12) : new Thickness(0, 4, 0, 8);
    }

    private void SetPlayerCover(Brush? cover)
    {
        PlayingArt.Background = cover;
        PlayingArt.Visibility = cover == null ? Visibility.Collapsed : Visibility.Visible;
        MusicLabelColumn.MaxWidth = cover == null ? 250 : 300;
    }

    private async void UpdatePlayerCover()
    {
        var entry = _playing?.Entry;
        if (ReferenceEquals(entry, _playerRequest)) return;
        _playerRequest = entry;
        _playerLoad?.Cancel();
        SetPlayerCover(null);
        if (entry == null || _artReader is not { } reader) return;
        if (entry.CoverIndex is int index && _covers.TryGetValue(index, out var brush))
        {
            SetPlayerCover(brush);
            return;
        }
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_musicLifetime.Token);
        _playerLoad = request;
        try
        {
            BitmapSource? image;
            if (entry.CoverIndex is int id)
                image = (await reader.CoversAsync([id], request.Token)).GetValueOrDefault(id);
            else
            {
                var art = MusicArtwork.For(entry.Group, entry.Album, entry.Raid.Gate);
                var picture = await reader.BannerAsync(art, request.Token);
                image = picture.Portrait ?? picture.Background;
            }
            if (!request.IsCancellationRequested && image != null) SetPlayerCover(CoverBrush(image));
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex) { Log($"Player artwork unavailable. {ex.Message}"); }
        finally { if (_playerLoad == request) _playerLoad = null; }
    }

    private void MusicLayout_Click(object sender, RoutedEventArgs e)
    {
        MusicListView.IsChecked = sender == MusicListView;
        MusicCoverView.IsChecked = sender == MusicCoverView;
        ShowMusicLayout();
        ShowCover(SelectedMusic);
        ScrollMusicSelection();
    }

    private void ShowMusicLayout()
    {
        bool gallery = GalleryView;
        MusicGrid.Visibility = gallery ? Visibility.Collapsed : Visibility.Visible;
        MusicGallery.Visibility = gallery ? Visibility.Visible : Visibility.Collapsed;
        // Snapshot the current sort order, without sharing WPF currency between the two selectors.
        MusicGallery.ItemsSource = gallery ? MusicGrid.Items.Cast<MusicRow>().ToArray() : null;
        if (!gallery) return;
        MusicGallery.ContextMenu = MusicGrid.ContextMenu;
        MusicGallery.SelectedItem = MusicGrid.SelectedItem;
    }

    private void MusicGallery_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_musicUpdating && GalleryView && MusicGallery.SelectedItem is MusicRow row)
            MusicGrid.SelectedItem = row;
    }

    private void ScrollMusicSelection()
    {
        if (MusicGrid.SelectedItem is not MusicRow row) return;
        if (GalleryView)
        {
            MusicGallery.SelectedItem = row;
            MusicGallery.ScrollIntoView(row);
        }
        else MusicGrid.ScrollIntoView(row);
    }
}
