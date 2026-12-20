using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Arkive.Core.Audio;
using Arkive.Core.GameData;
using Arkive.Core.LoginScreens;
using Arkive.Core.Mods;

namespace Arkive.App;

internal sealed class MusicRow(MusicEntry entry, string star, double duration) : System.ComponentModel.INotifyPropertyChanged
{
    public MusicEntry Entry => entry;
    public string Star
    {
        get;
        internal set
        {
            if (field == value) return;
            field = value;
            PropertyChanged?.Invoke(this, new(nameof(Star)));
        }
    } = star;
    public double Duration => duration;
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
    public System.Windows.Media.Brush? Cover
    {
        get;
        internal set
        {
            if (field == value) return;
            field = value;
            PropertyChanged?.Invoke(this, new(nameof(Cover)));
        }
    }
    public string Activity
    {
        get;
        internal set
        {
            if (field == value) return;
            field = value;
            PropertyChanged?.Invoke(this, new(nameof(Activity)));
        }
    } = "";
    public string Title => Entry.Title;
    public string Album => Entry.Album;
    public string Detail => Entry.SongId.HasValue ? $"Jukebox {Entry.Stage}" :
        Entry.SetupOnly && Entry.RaidPlaylists.Length > 1 ? $"{Entry.Raid.OrderLabel}{Entry.RaidPlaylists.Length} playlists" :
        Entry.IsActivity ? Entry.Stage : Entry.Form;
    public string Length => Duration <= 0 ? "—" : MainWindow.FormatLength(TimeSpan.FromMilliseconds(Duration));
}

internal sealed record MusicPick(MusicEntry Entry, MusicVersion Version, int Plays)
{
    public string Label => $"{Entry.Title} · {Version.Label}" + (Version.Loops && Plays > 1 ? $" ×{Plays}" : "");
}

internal sealed record MusicLink(MusicPick Pick, string Reason)
{
    public string Label => Reason == "Raid cue" ? $"{Pick.Entry.Stage} · {Pick.Version.Label} · {Pick.Entry.Title}" :
        $"{Pick.Entry.Title} · {Pick.Version.Label} · {Reason}";
}

public partial class MainWindow
{
    private MusicLibrary? _music;
    private SoundCatalog? _musicCatalog;
    private bool _musicLoading, _musicUpdating;
    private readonly HashSet<string> _musicStars = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource _musicLifetime = new();
    private CancellationTokenSource? _comparison;
    private readonly Dictionary<uint, HashSet<uint>> _musicMatches = [];
    private MusicEntry? SelectedMusic => (MusicUses.SelectedItem as MusicUse)?.Entry ?? (MusicGrid.SelectedItem as MusicRow)?.Entry;
    private string? _activityGroup;
    private bool ActivityCollection => _activityGroup != null;
    private MusicVersion? SelectedVersion => MusicVersions.SelectedItem as MusicVersion;
    private MusicPick? SelectedPick => SelectedMusic is { } entry && SelectedVersion is { } v
        ? new(entry, v, v.Loops && MusicPlays.SelectedItem is int times ? times : 1) : null;

    private void OpenMusic_Click(object sender, RoutedEventArgs e) => MainTabControl.SelectedItem = MusicTab;
    private async void MusicRefresh_Click(object sender, RoutedEventArgs e)
    {
        if (_musicLoading || _soundBusy) return;
        InvalidateMusic();
        _soundCatalog = null;
        SoundResultsGrid.ItemsSource = null;
        await OpenMusicAsync();
    }

    private void InvalidateMusic()
    {
        _comparison?.Cancel();
        _musicExport?.Cancel();
        StopMusic();
        ResetMusicArt();
        _musicMatches.Clear();
        _music = null;
        _musicCatalog = null;
        MusicGrid.ItemsSource = null;
        _queue.Clear();
        SyncQueue();
    }

    private async Task AudioChangedAsync()
    {
        InvalidateMusic();
        _soundCatalog = null;
        SoundResultsGrid.ItemsSource = null;
        if (MainTabControl.SelectedItem == MusicTab) await OpenMusicAsync();
        else if (MainTabControl.SelectedItem == SoundsTab) await SearchSoundsAsync();
    }

    private async Task OpenMusicAsync()
    {
        if (_musicLoading || _musicLifetime.IsCancellationRequested) return;
        _musicLoading = true;
        MusicRefresh.IsEnabled = false;
        var token = _musicLifetime.Token;
        try
        {
            if (_music != null && ReferenceEquals(_musicCatalog, _soundCatalog) &&
                !string.IsNullOrWhiteSpace(_libraryRootPath) &&
                SoundCatalog.AudioRootFor(_libraryRootPath).Equals(_musicCatalog?.AudioRoot, StringComparison.OrdinalIgnoreCase))
            {
                if (_refreshMusicStars) FilterMusic(SelectedMusic?.Key);
                if (_musicActivity.Length > 0) RevealMusic(_playing, clearIfHidden: false);
                return;
            }
            InvalidateMusic();
            BeginAudioLoad(MusicProgress);
            if (_readingSounds != null) MusicProgress.Value = Math.Max(2, SoundProgress.Value / 2);
            MusicCount.Text = _readingSounds != null ? SoundStatusText.Text : "Checking the sound index…";
            if (!string.IsNullOrWhiteSpace(_libraryRootPath))
                await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
            token.ThrowIfCancellationRequested();
            if (_music != null) return;
            var catalog = await EnsureSoundCatalogAsync();
            if (catalog == null) { MusicCount.Text = SoundStatusText.Text; return; }
            var efGame = LoginScreenService.EfGameFromPackages(_libraryRootPath);
            var progress = new Progress<string>(message => { if (_musicLoading) MusicCount.Text = message; });
            var completion = new Progress<double>(fraction =>
            {
                if (_musicLoading) MusicProgress.Value = 62 + 36 * fraction;
            });
            MusicProgress.Value = 54;
            MusicCount.Text = "Looking up Jukebox titles and albums…";
            var library = await Task.Run(async () =>
            {
                List<JukeboxSong> titles = [];
                IReadOnlyDictionary<string, string>? boxTitles = null;
                var archive = efGame == null ? null : new GameDataArchive(efGame, _projectRoot, new LostArkProcessGuard());
                string? warning = null;
                try
                {
                    if (archive != null) titles = await JukeboxSong.ReadAsync(archive, token);
                    if (titles.Count == 0) warning = "Jukebox titles unavailable. Showing event names.";
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    warning = $"Using event names. Jukebox lookup failed. {ex.Message}";
                }
                try
                {
                    if (archive != null) boxTitles = await MusicBoxTitles.ReadAsync(archive, token);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    warning ??= "Music Box titles unavailable. Showing the affected event names.";
                }
                return MusicLibrary.Build(catalog, titles, progress, token, warning, boxTitles, completion);
            }, token);
            token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(catalog, _soundCatalog))
            {
                MusicCount.Text = "The sound catalogue changed. Refresh to read the new music.";
                return;
            }
            ShowMusic(library, catalog);
            _ = CompleteAudioLoadAsync(MusicProgress);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            MusicCount.Text = $"Could not read music. {ex.Message}";
            Log($"Music library failed. {ex}");
        }
        finally
        {
            _musicLoading = false;
            MusicRefresh.IsEnabled = true;
            if (MusicProgress.Value < 100) MusicProgress.Visibility = Visibility.Hidden;
        }
    }

    internal void ShowMusic(MusicLibrary library, SoundCatalog catalog)
    {
        ResetMusicArt();
        if (!string.IsNullOrWhiteSpace(_libraryRootPath))
            _artReader = new MusicArtworkReader(_libraryRootPath, _catalogReader, _textureReconnaissanceService,
                _nativeTextureExportService, Log);
        _music = library;
        _musicCatalog = catalog;
        RestoreMusicQueue(library);
        _musicUpdating = true;
        MusicPlays.ItemsSource = Enumerable.Range(1, 16).ToArray();
        MusicPlays.SelectedIndex = 0;
        MusicSection.ItemsSource = new[] { "All music", "Jukebox", "Raids", "Abyssal Dungeons", "Areas", "Login", "Islands & ocean", "Intro + loop", "Other" };
        MusicSection.SelectedIndex = 0;
        _musicUpdating = false;
        ChangeMusicSection();
    }

    private void MusicSection_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_music != null && !_musicUpdating) ChangeMusicSection();
    }

    private IEnumerable<MusicEntry> SectionEntries()
    {
        var section = MusicSection.SelectedItem as string;
        return _music!.Entries.Where(entry => section switch
        {
            "All music" => true,
            "Intro + loop" => entry.Versions[0].IsIntroLoop,
            _ => entry.Group == section
        });
    }

    private void ChangeMusicSection()
    {
        _musicUpdating = true;
        MusicAlbum.ItemsSource = SectionEntries().Select(x => x.Album).Distinct().OrderBy(MusicLibrary.AlbumOrder).ThenBy(a => a).Prepend("All albums & areas").ToArray();
        MusicAlbum.SelectedIndex = 0;
        MusicStage.SelectedIndex = 0;
        ResetGateFilter();
        _musicUpdating = false;
        FilterMusic();
    }

    private void MusicFilter_Changed(object sender, RoutedEventArgs e)
    {
        if (_musicUpdating || _music == null) return;
        if (sender == MusicAlbum) ResetGateFilter();
        FilterMusic();
    }

    private bool Starred(MusicVersion version) => _musicStars.Contains(version.Key) || FavouriteSounds.Contains(version.Sound.Name);

    private void FilterMusic(string? key = null)
    {
        if (_music == null) return;
        var wanted = key == SelectedMusic?.Key ? SelectedVersion?.Key : null;
        var album = MusicAlbum.SelectedIndex > 0 ? MusicAlbum.SelectedItem as string : null;
        var query = new Arkive.Core.Discovery.AssetQuery(MusicSearch.Text);
        var entries = SectionEntries().Where(x => (album == null || album == x.Album) && query.Matches(x.SearchText));
        if (ActivityCollection)
        {
            if (MusicStage.SelectedIndex > 0 && MusicStage.SelectedItem is ComboBoxItem stage)
                entries = (string)stage.Content switch
                {
                    "Multi-playlist" => entries.Where(x => x.RaidPlaylists.Length > 1),
                    "Sequences" => entries.Where(x => x.Versions[0].IsSequence),
                    var kind => entries.Where(x => x.Stage.Contains(kind, StringComparison.OrdinalIgnoreCase))
                };
            if (MusicGate.SelectedItem is GateFilter { Gate: > 0 } filter)
                entries = entries.Where(x => x.Raid.Gate == filter.Gate && RaidMusic.InRoute(x, filter.Hidden));
            entries = RaidMusic.InOrder(entries);
        }
        // Filter event uses before grouping, then show the best matching use of each recording.
        // The original events remain available for gate routes and saved queue keys.
        // The unfiltered library is already grouped in this order on the background worker.
        var all = MusicSection.SelectedIndex == 0 && album == null && MusicSearch.Text.Length == 0;
        IEnumerable<MusicEntry> representatives = all
            ? _music.Recordings.Select(recording => recording.Events[0])
            : entries.GroupBy(_music.Recording).Select(group => group.MinBy(MusicRecording.Preference)!);
        bool starsOnly = MusicStars.IsChecked == true;
        bool hasStars = _musicStars.Count != 0 || FavouriteSounds.Count != 0;
        var rows = new List<MusicRow>(all ? _music.Recordings.Count : 0);
        foreach (var row in representatives)
        {
            bool starred = hasStars && _music.Recording(row).Events.Any(x => x.Versions.Any(Starred));
            if (!starsOnly || starred)
                rows.Add(new MusicRow(row, starred ? "★" : "", _music.DurationMs(row.Versions[0])));
        }
        // A filter can keep the same selected row. Re-resolve the version even if WPF raises no selection event.
        _musicUpdating = true;
        try
        {
            MusicGrid.ItemsSource = rows;
            MusicGrid.SelectedItem = (key == null ? null : rows.FirstOrDefault(r => _music.Recording(r.Entry).Events.Any(e => e.Key == key))) ?? rows.FirstOrDefault();
        }
        finally { _musicUpdating = false; }
        RefreshMusicArt();
        SelectMusicVersion(wanted);
        _refreshMusicStars = false;
        UpdatePlayingRow();
        ScrollMusicSelection();
        var hint = ActivityCollection ? "Gate queues use estimated cue order. Select another cue during playback to switch phase." :
            "Search titles, albums, bosses or IDs. Double-click to play.";
        if (MusicStars.IsChecked == true)
            hint = rows.Count == 0 ? "No favourites match. Change filters or right-click a recording to favourite it." :
                "Favourites only. Turn off the star filter to see all matching recordings.";
        MusicQueueResults.IsEnabled = rows.Count != 0;
        MusicQueueResults.Content = ActivityCollection ? "+ Queue visible" : "+ Queue results";
        MusicCount.Text = $"{rows.Count:N0} of {_music.Recordings.Count:N0} recordings  ·  {_music.JukeboxCount} Jukebox tracks  ·  {_music.Warning ?? hint}";
    }

    private void MusicGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.HeightChanged && MusicQueue != null) MusicQueue.MaxHeight = e.NewSize.Height < 500 ? 58 : 110;
        if (sender is not DataGrid { Columns.Count: 5 } grid || !e.WidthChanged) return;
        // Reserve the scrollbar and keep full titles usable at the minimum workspace width.
        FitMusicFilters();
        double available = e.NewSize.Width - SystemParameters.VerticalScrollBarWidth - 40;
        grid.Columns[4].Width = 68;
        grid.Columns[3].Width = Math.Clamp(available * .24, 88, 236);
        var labels = available - grid.Columns[3].Width.Value - 68;
        grid.Columns[2].Width = Math.Max(94, Math.Floor(labels * .43));
        grid.Columns[1].Width = Math.Max(132, Math.Floor(labels * .57));
    }

    private void MusicSelection_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_musicUpdating) SelectMusicVersion(null);
    }

    private void SelectMusicVersion(string? preferred)
    {
        _comparison?.Cancel();
        var row = MusicGrid.SelectedItem as MusicRow;
        var events = row == null || _music == null ? [] : _music.Recording(row.Entry).Events;
        var item = events.FirstOrDefault(e => preferred != null && e.Versions.Any(v => v.Key == preferred))
            ?? (MusicStars.IsChecked == true ? events.FirstOrDefault(e => e.Versions.Any(Starred)) : null)
            ?? row?.Entry;
        _musicUpdating = true;
        MusicDetailsScroll.ScrollToTop();
        MusicUses.ItemsSource = events.Select(entry => new MusicUse(entry)).ToArray();
        MusicUses.SelectedItem = MusicUses.Items.OfType<MusicUse>().FirstOrDefault(use => use.Entry == item);
        MusicUses.Visibility = events.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        MusicUseTitle.Text = events.Count > 1 ? $"Game events ({events.Count})" : "Playback purpose";
        MusicUseTitle.Visibility = item == null ? Visibility.Collapsed : Visibility.Visible;
        _musicUpdating = false;
        ShowMusicUse(item, preferred);
    }

    private void MusicUse_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_musicUpdating && MusicUses.SelectedItem is MusicUse use) ShowMusicUse(use.Entry, null);
    }

    private void ShowMusicUse(MusicEntry? item, string? preferred)
    {
        ShowCover(item);
        MusicTitle.Text = item?.Title ?? "No track selected";
        MusicSubtitle.Text = item == null ? "" : $"{item.Album}  ·  {(item.Stage.Length > 0 ? item.Stage : item.Form)}";
        _musicUpdating = true;
        MusicVersions.ItemsSource = item?.Versions;
        var term = MusicSearch.Text.Trim();
        if (item != null)
        {
            var candidates = MusicStars.IsChecked == true ? item.Versions.Where(Starred) : item.Versions;
            MusicVersions.SelectedItem = candidates.FirstOrDefault(v => v.Key == preferred)
                ?? candidates.FirstOrDefault(v => v.Sound.Name.Equals(term, StringComparison.OrdinalIgnoreCase) || v.SourceText == term)
                ?? candidates.FirstOrDefault() ?? item.Versions[0];
        }
        _musicUpdating = false;
        UpdateMusicDetails();
    }

    private void MusicVersion_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_musicUpdating && _music != null) UpdateMusicDetails();
    }

    private void UpdateMusicDetails()
    {
        _comparison?.Cancel();
        MusicPlay.IsEnabled = MusicQueueAdd.IsEnabled = MusicFavourite.IsEnabled = MusicInspect.IsEnabled = SelectedPick != null;
        if (_musicExport == null) MusicExportButton.IsEnabled = SelectedPick != null;
        MusicCompare.IsEnabled = false;
        MusicRelated.ItemsSource = null;
        MusicRelated.Visibility = Visibility.Collapsed;
        MusicDetails.Text = MusicPurpose.Text = MusicRelatedHint.Text = MusicEvent.Text = "";
        MusicFavourite.Content = "☆ Favourite";
        MusicPlays.IsEnabled = false;
        UpdateGateButton();
        UpdatePhaseControls();
        if (SelectedPick is not { } pick || _music == null) return;
        var v = pick.Version;
        MusicEvent.Text = v.Sound.Name;
        MusicPurpose.Text = MusicUse.Purpose(pick.Entry, v);
        MusicInspect.IsEnabled = v.ResumedPlaylist == null;
        MusicInspect.ToolTip = v.ResumedPlaylist != null ? "This event resumes a playlist. It has no direct clip to edit." : "Open the event in the Sounds clip inspector.";
        MusicPlays.IsEnabled = v.Loops;
        MusicFavourite.Content = Starred(v) ? "★ Favourited" : "☆ Favourite";
        var format = _music.Formats.GetValueOrDefault(v.Parts[0].Source);
        var length = _music.DurationMs(v, pick.Plays);
        var details = FormatLength(TimeSpan.FromMilliseconds(length));
        if (format != null)
            details += $"  ·  {format.SampleRate / 1000d:0.#} kHz  ·  {(format.Channels == 2 ? "Stereo" : $"{format.Channels} ch")}";
        details += $"\nSource {v.SourceText}";
        if (v.SourceTitle is { } match) details += $"\n{match}";
        if (v.ResumedPlaylist == null && pick.Entry.RaidPlaylists.Length > 1)
            details += $"\n{pick.Entry.RaidPlaylists.Length} playlists. The encounter controls their timing. Select a clip to preview it.";
        else if (v.IsIntroLoop)
            details += $"\nLoop starts at {FormatLength(TimeSpan.FromMilliseconds(_music.IntroMs(v)))}";
        else if (v.IsSequence)
            details += "\nEach loop repeats the full sequence shown above.";
        else if (pick.Entry.ListedMs > 0 && Math.Abs(length - pick.Entry.ListedMs) >= 1500)
            details += $"\nJukebox lists {FormatLength(TimeSpan.FromMilliseconds(pick.Entry.ListedMs))}";
        else if (pick.Entry.SongId == null && pick.Entry.Versions.Length > 1 && v.Parts[0].ExitMs == null)
            details += "\nIndividual clip. In-game playback may vary.";
        if (v.ApproximateMix) details += "\nUses cue timing. Custom transition fades or overlaps may differ in game.";
        if (pick.Entry.Location is { } location && !pick.Entry.Title.StartsWith(location)) details += $"\n{location}";
        MusicDetails.Text = details;
        MusicCompare.IsEnabled = format != null && v.Parts.Length == 1;
        ShowRelated(pick);
    }

    private void MusicStar_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedPick is { } pick) ToggleMusicStar(pick);
    }

    private void ToggleMusicStar(MusicPick pick)
    {
        var version = pick.Version;
        bool removedSound = false;
        if (Starred(version))
        {
            _musicStars.Remove(version.Key);
            removedSound = FavouriteSounds.Remove(version.Sound.Name);
            if (removedSound && SoundResultsGrid.ItemsSource is IReadOnlyList<SoundRow> rows)
                ShowSoundRows(rows.Where(r => !SoundFavouritesOnly || r.Name != version.Sound.Name)
                    .Select(r => r.Name == version.Sound.Name ? r with { IsFavourite = false } : r).ToArray(),
                    SelectedSoundKind(), SoundFavouritesOnly);
        }
        else _musicStars.Add(version.Key);
        TrySaveSettings("music favourites");
        UpdatePlayingFavourite();
        if (_music == null) return;
        // The filter changes membership and a sound can span multiple recordings.
        // Otherwise preserve the listener's selection, scrolling and comparison.
        if (MusicStars.IsChecked == true || removedSound)
        {
            FilterMusic(SelectedMusic?.Key);
            return;
        }
        var row = MusicGrid.Items.OfType<MusicRow>().FirstOrDefault(r => SameRecording(r.Entry, pick.Entry));
        if (row != null)
            row.Star = _music.Recording(row.Entry).Events.Any(e => e.Versions.Any(Starred)) ? "★" : "";
        MusicFavourite.Content = SelectedVersion is { } selected && Starred(selected) ? "★ Favourited" : "☆ Favourite";
    }

    private void MusicInspect_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedVersion is not { ResumedPlaylist: null } version || _musicCatalog == null) return;
        if (!ReferenceEquals(_soundCatalog, _musicCatalog)) { MusicCount.Text = "Refresh the music library before inspecting."; return; }
        PauseMusic();
        OpenSoundWindow(new SoundRow(version.Sound, "", "Music", ""));
    }

    private void ShowRelated(MusicPick selected)
    {
        var links = new List<MusicLink>();
        if (selected.Entry.RaidPlaylists.Length > 1)
            foreach (var cue in _music!.RaidCues(selected.Entry))
                if (!SameRecording(cue, selected.Entry)) links.Add(new(new(cue, cue.Versions[0], 1), "Raid cue"));
        bool linked = links.Count > 0;
        var linkedEvents = links.Select(x => x.Pick.Version.Sound.EventId).ToHashSet();
        foreach (var part in selected.Version.Parts.DistinctBy(part => part.Source))
        {
            void Add(uint source, string reason)
            {
                foreach (var (entry, version) in _music!.References(source))
                    if (!SameRecording(entry, selected.Entry) && version.Sound.EventId != selected.Version.Sound.EventId && !linkedEvents.Contains(version.Sound.EventId))
                        links.Add(new(new(entry, version, 1), reason));
            }
            Add(part.Source, "Shared source");
            if (_musicMatches.TryGetValue(part.Source, out var matches))
                foreach (var other in matches) Add(other, "Similar audio");
        }
        MusicRelated.Visibility = links.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        MusicRelated.ItemsSource = links.DistinctBy(x => x.Pick.Version.Key).ToArray();
        MusicRelatedHint.Text = linked ? "Linked raid cues appear first. Double-click to play or right-click to queue a cue." :
            links.Count > 0 ? "Double-click to listen. Similarity is an estimate." :
            selected.Version.IsSequence ? "Select a clip to compare its recording." : "No shared source found. Compare similar lengths.";
    }

    private async void MusicCompare_Click(object sender, RoutedEventArgs e)
    {
        if (_music is not { } library || _musicCatalog is not { } catalog || SelectedPick is not { } pick) return;
        var id = pick.Version.Parts[0].Source;
        if (!library.Formats.TryGetValue(id, out var fmt)) return;
        _comparison?.Cancel();
        using var comparison = CancellationTokenSource.CreateLinkedTokenSource(_musicLifetime.Token);
        _comparison = comparison;
        var token = comparison.Token;
        MusicCompare.IsEnabled = false;
        var preview = SoundPreview;
        try
        {
            var candidates = library.Formats.Where(x => x.Key != id && x.Value.SampleRate == fmt.SampleRate &&
                x.Value.Channels == fmt.Channels && Math.Abs(x.Value.SampleCount - fmt.SampleCount) <= fmt.SampleRate / 1000).ToArray();
            MusicRelatedHint.Text = $"Comparing {candidates.Length} recordings…";
            async Task<MusicPcm> Load(uint source)
            {
                var wav = await preview.GetWavAsync(catalog.Clip(source)!, token);
                return await Task.Run(() => MusicPcm.Load(wav, token), token);
            }
            var found = new HashSet<uint>();
            if (candidates.Length > 0)
            {
                var original = await Load(id);
                foreach (var candidate in candidates)
                {
                    var other = await Load(candidate.Key);
                    if (await Task.Run(() => original.Similarity(other, token), token) >= 0.99) found.Add(candidate.Key);
                }
            }
            token.ThrowIfCancellationRequested();
            _musicMatches[id] = found;
            foreach (var other in found)
            {
                if (!_musicMatches.TryGetValue(other, out var ids)) _musicMatches.Add(other, ids = []);
                ids.Add(id);
            }
            ShowRelated(pick);
            if (found.Count == 0 && MusicRelated.Items.Count == 0) MusicRelatedHint.Text = "No additional close matches of the same length.";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { if (!token.IsCancellationRequested) MusicRelatedHint.Text = ex.Message; }
        finally
        {
            if (_comparison == comparison)
            {
                _comparison = null;
                if (!token.IsCancellationRequested) MusicCompare.IsEnabled = true;
            }
        }
    }
}
