using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Arkive.Core.Audio;
using Arkive.Core.Mods;

namespace Arkive.App;

/// <summary>One named game sound in the Sounds tab.</summary>
public sealed record SoundRow(SoundEvent Event, string Length, string Kind, string Status)
{
    public bool IsFavourite { get; init; }
    public Lazy<string>? DeferredLength { get; init; }
    public string DisplayLength => DeferredLength?.Value ?? Length;
    public string Star => IsFavourite ? "★" : string.Empty;
    public string Name => Event.Name;
    public string Set => Event.Set;
    public int ClipCount => Event.SourceIds.Count;
}

public partial class MainWindow
{
    private SoundCatalog? _soundCatalog;
    private string? _soundCatalogRoot;
    private SoundReplacementService? _soundReplacements;
    private SoundPreviewService? _soundPreview;
    private bool _soundBusy;
    private bool _soundSearchPending;
    private bool _restoringSounds;
    private HashSet<string>? _soundFavourites;

    /// <summary>Favourite sounds by name, saved with Arkive's settings.</summary>
    private HashSet<string> FavouriteSounds => _soundFavourites ??= SoundFavourites.Read(_restoredSettings.SoundFavourites);

    private bool SoundFavouritesOnly => SoundFavouritesOnlyToggle.IsChecked == true;

    private SoundReplacementService SoundReplacements =>
        _soundReplacements ??= new SoundReplacementService(_projectRoot, new LostArkProcessGuard());

    private SoundPreviewService SoundPreview => _soundPreview ??= new SoundPreviewService(_projectRoot);

    private async void SoundSearchButton_Click(object sender, RoutedEventArgs e) => await SearchSoundsAsync();

    private async void SoundSearchTextBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        await SearchSoundsAsync();
    }

    private async void SoundKindComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsLoaded && (_soundCatalog is not null || SelectedSoundKind() == "replaced" || SoundFavouritesOnly)) await SearchSoundsAsync();
    }

    private void SoundResultsGrid_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        SoundOpenButton.IsEnabled = SoundExportSetButton.IsEnabled = SoundResultsGrid.SelectedItem is SoundRow && !_soundBusy;

    private void SoundResultsGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left && SoundResultsGrid.SelectedItem is SoundRow row) OpenSoundWindow(row);
    }

    private void SoundOpenButton_Click(object sender, RoutedEventArgs e)
    {
        if (SoundResultsGrid.SelectedItem is SoundRow row) OpenSoundWindow(row);
    }

    private string SelectedSoundKind() => (SoundKindComboBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "all";

    private static void BeginAudioLoad(ProgressBar bar)
    {
        bar.Value = 2;
        bar.Visibility = Visibility.Visible;
    }

    private static async Task CompleteAudioLoadAsync(ProgressBar bar)
    {
        bar.Value = 100;
        await Task.Delay(200);
        if (bar.Value == 100) bar.Visibility = Visibility.Hidden;
    }

    private Task<SoundCatalog?>? _readingSounds;
    private async Task<SoundCatalog?> EnsureSoundCatalogAsync()
    {
        if (_readingSounds != null) return await _readingSounds;
        try { return await (_readingSounds = ReadSoundCatalogAsync()); }
        finally
        {
            _readingSounds = null;
            if (SoundProgress.Value < 100) SoundProgress.Visibility = Visibility.Hidden;
        }
    }

    private async Task<SoundCatalog?> ReadSoundCatalogAsync()
    {
        if (string.IsNullOrWhiteSpace(_libraryRootPath))
        {
            SoundStatusText.Text = "Choose the game's Packages folder in Asset Library first; the sounds are read from the folder beside it.";
            return null;
        }
        var audioRoot = SoundCatalog.AudioRootFor(_libraryRootPath);
        if (_soundCatalog is not null && string.Equals(_soundCatalogRoot, audioRoot, StringComparison.OrdinalIgnoreCase))
            return _soundCatalog;
        if (!Directory.Exists(audioRoot))
        {
            SoundStatusText.Text = $"The game's audio folder was not found at {audioRoot}.";
            return null;
        }

        BeginAudioLoad(SoundProgress);
        SoundStatusText.Text = "Checking the sound index…";
        Progress<SoundCatalogProgress> Stage(double start, double end) => new(report =>
        {
            if (_readingSounds == null || SoundProgress.Value == 100) return;
            var fraction = report.Total > 0 ? (double)report.Completed / report.Total : 0;
            var value = start + (end - start) * fraction;
            if (value < SoundProgress.Value) return;
            SoundProgress.Value = value;
            SoundStatusText.Text = report.Total > 0
                ? $"{report.Stage}… {report.Completed:N0} of {report.Total:N0}"
                : $"{report.Stage}…";
            if (_musicLoading)
            {
                MusicCount.Text = SoundStatusText.Text;
                MusicProgress.Value = Math.Max(MusicProgress.Value, SoundProgress.Value / 2);
            }
        });
        var started = DateTime.UtcNow;
        var indexCache = _packageIndexStore.CacheDirectory;
        var soundCache = Path.Combine(_projectRoot, "cache", "sounds");
        // Even a warm cache enumerates the package index and inflates the event-name table.
        var namesProgress = Stage(2, 25);
        var names = await Task.Run(() => SoundEventNames.LoadAsync(indexCache, soundCache, namesProgress, _musicLifetime.Token));
        if (names.Count == 0)
        {
            SoundStatusText.Text = "Arkive's package index lists no sound names yet. Build the index in Asset Library, then search again.";
            return null;
        }
        var banksProgress = Stage(25, 98);
        var catalog = await Task.Run(() => SoundCatalog.Build(audioRoot, names, banksProgress, _musicLifetime.Token));
        if (string.IsNullOrWhiteSpace(_libraryRootPath) || !SoundCatalog.AudioRootFor(_libraryRootPath)
                .Equals(audioRoot, StringComparison.OrdinalIgnoreCase))
            throw new IOException("The game folder changed. Search again.");
        _soundCatalog = catalog;
        _soundCatalogRoot = audioRoot;
        _ = CompleteAudioLoadAsync(SoundProgress);
        Log($"Sound catalog read: root={audioRoot}, events={catalog.EventCount}, clips={catalog.ClipCount}, " +
            $"banks={catalog.BankCount}, unsupportedBanks={catalog.UnsupportedBankCount}, " +
            $"seconds={(DateTime.UtcNow - started).TotalSeconds:F1}.");
        return catalog;
    }

    private async Task SearchSoundsAsync()
    {
        if (_soundBusy) { _soundSearchPending = true; return; }
        var query = SoundSearchTextBox.Text.Trim();
        var kind = SelectedSoundKind();
        var favouritesOnly = SoundFavouritesOnly;
        if (favouritesOnly && FavouriteSounds.Count == 0)
        {
            ShowSoundRows([], kind, favouritesOnly);
            return;
        }
        if (query.Length == 0 && kind is not ("replaced" or "music") && !favouritesOnly)
        {
            SoundStatusText.Text = "Enter part of a sound's name, for example kazeros battle or bgm login.";
            return;
        }
        _soundBusy = true;
        SoundOpenButton.IsEnabled = SoundExportSetButton.IsEnabled = false;
        try
        {
            var catalog = await EnsureSoundCatalogAsync();
            if (catalog is null) return;
            SoundStatusText.Text = $"Searching for {(query.Length > 0 ? query : favouritesOnly ? "your favourite sounds" : "your replaced sounds")}…";
            var replacements = SoundReplacements;
            var favourites = new HashSet<string>(FavouriteSounds, SoundFavourites.NameComparer);
            var rows = await Task.Run(() => FindSoundRows(catalog, replacements, query, kind, favourites, favouritesOnly));
            if (!_soundSearchPending) ShowSoundRows(rows, kind, favouritesOnly);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            SoundStatusText.Text = $"Arkive could not read the game's sounds: {exception.Message}";
            Log($"Sound search failed: query={query}, error={exception}");
        }
        finally
        {
            _soundBusy = false;
            RunPendingSoundSearch();
            SoundOpenButton.IsEnabled = SoundExportSetButton.IsEnabled = SoundResultsGrid.SelectedItem is SoundRow;
        }
    }

    private void RunPendingSoundSearch()
    {
        if (!_soundSearchPending) return;
        _soundSearchPending = false;
        _ = SearchSoundsAsync();
    }

    /// <summary>Shows search results, or the results after a favourite changed, and says how many there are.</summary>
    private void ShowSoundRows(IReadOnlyList<SoundRow> rows, string kind, bool favouritesOnly, string? select = null)
    {
        SoundResultsGrid.ItemsSource = rows;
        SoundResultsGrid.SelectedItem = rows.FirstOrDefault(row => row.Name == select) ?? rows.FirstOrDefault();
        SoundStatusText.Text = rows.Count == 0
            ? favouritesOnly
                ? FavouriteSounds.Count == 0
                    ? "No favourite sounds yet. Right-click a sound to add it."
                    : "None of your favourite sounds matched. Clear the search or choose All sounds to see them all."
                : kind == "replaced"
                    ? "You have not replaced any sounds."
                    : "No sound matched. Try fewer or shorter words; names use the developers' terms (bgm for music, vox for voices)."
            : favouritesOnly
                ? $"{rows.Count:N0} favourite sound(s). Double-click one to listen and replace its clips."
                : $"{rows.Count:N0} sound(s). Double-click one to listen and replace its clips; right-click one to add it to your favourites.";
    }

    private async void SoundFavouritesOnlyToggle_Click(object sender, RoutedEventArgs e)
    {
        TrySaveSettings("sound favourites filter");
        // Turning the filter off with no search leaves nothing to show, rather than the favourites as if they were a search.
        if (!SoundFavouritesOnly && SoundSearchTextBox.Text.Trim().Length == 0 && SelectedSoundKind() != "replaced")
            SoundResultsGrid.ItemsSource = Array.Empty<SoundRow>();
        await SearchSoundsAsync();
    }

    private void SoundResultsGrid_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (SoundResultsGrid.SelectedItem is not SoundRow row || _soundBusy)
        {
            e.Handled = true;
            return;
        }
        SoundFavouriteMenuItem.Header = row.IsFavourite ? "Remove from Favourites" : "Add to Favourites";
    }

    private void SoundFavouriteMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (SoundResultsGrid.SelectedItem is SoundRow row && !_soundBusy) ToggleSoundFavourite(row);
    }

    private void ToggleSoundFavourite(SoundRow row)
    {
        var favourite = SoundFavourites.Toggle(FavouriteSounds, row.Name);
        _refreshMusicStars = true;
        UpdatePlayingFavourite();
        TrySaveSettings(favourite ? "sound favourite added" : "sound favourite removed");
        Log($"Sound favourite {(favourite ? "added" : "removed")}: {row.Name}.");
        var favouritesOnly = SoundFavouritesOnly;
        var rows = (SoundResultsGrid.ItemsSource as IEnumerable<SoundRow> ?? [])
            .Select(item => SoundFavourites.NameComparer.Equals(item.Name, row.Name) ? item with { IsFavourite = favourite } : item)
            .Where(item => item.IsFavourite || !favouritesOnly)
            .ToArray();
        ShowSoundRows(rows, SelectedSoundKind(), favouritesOnly, row.Name);
    }

    private void RestoreSoundFavourites(ArkiveSettings settings)
    {
        _soundFavourites = SoundFavourites.Read(settings.SoundFavourites);
        SoundFavouritesOnlyToggle.IsChecked = settings.SoundFavouritesOnly;
        _musicStars.UnionWith(settings.MusicFavourites ?? []);
        _savedQueue = settings.MusicQueue ?? [];
        MusicVolume.Value = Math.Clamp(settings.MusicVolume, 0, 1);
    }

    private static IReadOnlyList<SoundRow> FindSoundRows(
        SoundCatalog catalog, SoundReplacementService replacements, string query, string kind,
        IReadOnlySet<string> favourites, bool favouritesOnly)
    {
        var state = replacements.LoadState();
        var replaced = state.Replacements.Select(record => record.SourceId).ToHashSet();
        IEnumerable<SoundEvent> events;
        if (kind == "replaced" || favouritesOnly)
        {
            var names = new HashSet<string>(SoundFavourites.NameComparer);
            if (favouritesOnly) names.UnionWith(favourites);
            if (kind == "replaced")
            {
                var replacedNames = state.Replacements.Select(record => record.SoundName);
                if (favouritesOnly) names.IntersectWith(replacedNames);
                else names = replacedNames.ToHashSet(SoundFavourites.NameComparer);
            }
            events = catalog.SearchAmong(names, query, int.MaxValue);
        }
        else
        {
            events = catalog.Search(query, int.MaxValue);
        }

        var rows = new List<SoundRow>();
        // Defer header reads to virtualised rows. A broad query can match over 100,000 events.
        var lengths = new System.Collections.Concurrent.ConcurrentDictionary<uint, Lazy<TimeSpan?>>();
        TimeSpan? Length(SoundClip clip) =>
            lengths.GetOrAdd(clip.SourceId, _ => new Lazy<TimeSpan?>(() => SoundLength(clip))).Value;
        foreach (var item in events)
        {
            var clips = item.SourceIds.Select(catalog.Clip).OfType<SoundClip>().ToArray();
            if (clips.Length == 0) continue;
            var isMusic = MusicLibrary.IsMusic(catalog, item);
            if (kind == "music" && !isMusic || kind == "effects" && isMusic) continue;
            var replacedCount = clips.Count(clip => replaced.Contains(clip.SourceId));
            rows.Add(new SoundRow(
                item,
                string.Empty,
                isMusic ? "Music" : clips.Any(clip => clip.Files.Any(file => file.Language != "sfx")) ? "Voice" : "Effect",
                replacedCount == 0 ? string.Empty : replacedCount == clips.Length ? "Replaced" : $"{replacedCount} of {clips.Length} replaced")
            {
                DeferredLength = new Lazy<string>(() => FormatLengths(clips.Select(Length).OfType<TimeSpan>().ToArray())),
                IsFavourite = favourites.Contains(item.Name),
            });
        }
        return rows;
    }

    internal static TimeSpan? SoundLength(SoundClip clip)
    {
        try
        {
            return SoundCatalog.ReadFormat(clip)?.Duration ??
                   (clip.MusicDurationMs is { } ms ? TimeSpan.FromMilliseconds(ms) : null);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static string FormatLength(TimeSpan length) =>
        length.TotalSeconds < 60
            ? $"{length.TotalSeconds:0.0} s"
            : $"{(int)length.TotalMinutes}:{length.Seconds:00}";

    private static string FormatLengths(IReadOnlyList<TimeSpan> lengths)
    {
        if (lengths.Count == 0) return "unknown";
        var shortest = lengths.Min();
        var longest = lengths.Max();
        return Math.Abs((longest - shortest).TotalSeconds) < 0.05
            ? FormatLength(longest)
            : $"{FormatLength(shortest)} – {FormatLength(longest)}";
    }

    private void OpenSoundWindow(SoundRow row)
    {
        if (_soundCatalog is not { } catalog) return;
        var window = new SoundWindow(catalog, row.Event, SoundReplacements, SoundPreview, Log) { Owner = this };
        window.Closed += async (_, _) =>
        {
            if (window.AudioChanged) await AudioChangedAsync();
        };
        window.Show();
    }

    private async void SoundRestoreAllButton_Click(object sender, RoutedEventArgs e)
    {
        var records = SoundReplacements.LoadState().Replacements;
        if (records.Count == 0)
        {
            SoundStatusText.Text = "You have not replaced any sounds, so there is nothing to restore.";
            return;
        }
        if (ArkiveDialog.Show(this,
                $"Put the game's original audio back for all {records.Count:N0} clip(s) you replaced?",
                "Restore all sounds", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;
        _restoringSounds = true;
        SoundRestoreAllButton.IsEnabled = false;
        try
        {
            foreach (var record in records)
            {
                SoundStatusText.Text = $"Restoring {record.SoundName}…";
                await SoundReplacements.RestoreAsync(record.SourceId);
            }
            SoundStatusText.Text = $"Restored {records.Count:N0} clip(s). The game plays its original sounds again.";
            Log($"Sounds restored: clips={records.Count}.");
            await AudioChangedAsync();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException)
        {
            SoundStatusText.Text = exception.Message;
            Log($"Restoring all sounds failed: {exception}");
        }
        finally
        {
            _restoringSounds = false;
            SoundRestoreAllButton.IsEnabled = true;
        }
    }
}
