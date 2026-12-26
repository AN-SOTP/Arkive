using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Arkive.Core.Archives;
using Arkive.Core.Assets;
using Arkive.Core.Baselines;
using Arkive.Core.Discovery;
using Arkive.Core.External;
using Arkive.Core.Exports;
using Arkive.Core.Inspection;
using Arkive.Core.Meshes;
using Arkive.Core.Materials;
using Arkive.Core.Mods;
using Arkive.Core.Packages;
using Arkive.Core.StaticMeshes;
using Arkive.Core.Textures;
using Arkive.Core.Validation;
using Microsoft.Win32;

namespace Arkive.App;

public partial class MainWindow : Window
{
    private async void LibraryBuildButton_Click(object sender, RoutedEventArgs e) =>
        await UpdateLibraryIndexAsync("Build/update index");

    // The last index state shown to the user, so opening the Asset Library again does not repeat the same check.
    private bool _libraryIndexCheckRunning;

    /// <summary>
    /// When the Asset Library is shown: compares the game's package folder with the index (a folder listing, no package
    /// is read) and, when a game update or applied mods left packages the index has not listed, lists just those in the
    /// background, then runs the search again. Until then a search misses new packages and shows old contents for changed
    /// ones. While Lost Ark is running nothing is started; the status line says how to update the index by hand.
    /// </summary>
    private async Task UpdateLibraryIndexIfStaleAsync(string trigger)
    {
        if (_libraryIndexCheckRunning || _libraryIndexCancellation is not null || StartupMeasurement.Current is not null ||
            _umodelBridge is null || _libraryRootPath is not { } root || !Directory.Exists(root)) return;
        _libraryIndexCheckRunning = true;
        try
        {
            // An index that was never built stays the user's choice: listing the whole game takes many minutes.
            if (await _packageIndexStore.GetManifestAsync() is null) return;
            var freshness = await Task.Run(() => _packageIndexStore.GetFreshness(root));
            if (!freshness.NeedsUpdate) return;
            Log($"Library index is behind the game folder: trigger={trigger}, packages={freshness.PackageCount}, " +
                $"new={freshness.NewPackages}, changed={freshness.ChangedPackages}, removed={freshness.RemovedPackages}.");
            var behind = freshness.NewPackages + freshness.ChangedPackages;
            // Most of the game listed again (another game folder, a moved game) is a long job, left for the user to start.
            if (behind > freshness.PackageCount / 2)
            {
                LibraryCountText.Text = $"The index does not cover {behind:N0} of the game's {freshness.PackageCount:N0} packages; choose Build/update index (many minutes)";
                return;
            }
            if (await Task.Run(() => new LostArkProcessGuard().FindBlockingProcesses().Count > 0))
            {
                LibraryCountText.Text = $"{behind:N0} game package(s) changed since the index was built; choose Build/update index (not started while Lost Ark is running)";
                return;
            }
            if (_libraryIndexCancellation is not null) return;
            await UpdateLibraryIndexAsync($"{trigger}: {behind:N0} new or changed package(s)");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Log($"The library index could not be compared with the game folder: {exception.Message}");
        }
        finally
        {
            _libraryIndexCheckRunning = false;
        }
    }

    /// <summary>Lists every package the index has not listed as it is now (all of them the first time), with progress and Stop.</summary>
    private async Task UpdateLibraryIndexAsync(string trigger)
    {
        if (_umodelBridge is null || string.IsNullOrEmpty(_libraryRootPath) || _libraryIndexCancellation is not null)
        {
            return;
        }

        _libraryIndexCancellation = new CancellationTokenSource();
        var workers = int.TryParse(
            (LibraryWorkersComboBox.SelectedItem as ComboBoxItem)?.Tag?.ToString(),
            out var selectedWorkers)
            ? selectedWorkers
            : PackageIndexStore.RecommendedMaxParallelism;
        LibraryBuildButton.IsEnabled = false;
        LibraryCancelButton.IsEnabled = true;
        LibraryWorkersComboBox.IsEnabled = false;
        LibraryProgressBar.Value = 0;
        StatusText.Text = "Discovering packages for the library index...";
        Log(
            $"Library index build started with {workers} workers: {_libraryRootPath}; " +
            $"fastScratch={_libraryScratchPath ?? "disabled"}; trigger={trigger}");

        var progress = new Progress<PackageIndexProgress>(value =>
        {
            LibraryProgressBar.Maximum = Math.Max(1, value.TotalPackages);
            LibraryProgressBar.Value = Math.Max(LibraryProgressBar.Value, value.CompletedPackages);
            LibraryCountText.Text =
                $"{value.CompletedPackages:N0}/{value.TotalPackages:N0} packages | " +
                $"cached {value.CachedPackages:N0} | failed {value.FailedPackages:N0}";
            if (!string.IsNullOrEmpty(value.CurrentPackage))
            {
                StatusText.Text = $"Indexing with {workers} workers: {value.CurrentPackage}";
            }
        });

        try
        {
            var report = await _packageIndexStore.BuildAsync(
                _libraryRootPath,
                _umodelBridge,
                progress,
                _libraryIndexCancellation.Token,
                workers,
                _libraryScratchPath);
            StatusText.Text =
                $"Library ready: {report.IndexedAssets:N0} assets from {report.TotalPackages:N0} packages.";
            Log(
                $"Library index completed in {report.Duration.TotalMinutes:N2} minutes: " +
                $"packages={report.TotalPackages}, indexed={report.IndexedPackages}, " +
                $"cached={report.CachedPackages}, failed={report.FailedPackages}, " +
                $"assets={report.IndexedAssets}.");
            Log($"Index provenance manifest committed: {_packageIndexStore.ManifestPath}");
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = "Library indexing cancelled. Completed package entries remain cached.";
            Log("Library index build cancelled; completed cache entries were preserved.");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            StatusText.Text = "Library indexing failed.";
            Log($"Library index failed: {exception}");
            ArkiveDialog.Show(
                this,
                exception.Message,
                "Arkive library index error",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        finally
        {
            // Cleared, so the rest of Arkive (installing an update, the next index check) sees no index work running.
            _libraryIndexCancellation?.Dispose();
            _libraryIndexCancellation = null;
            LibraryBuildButton.IsEnabled = _umodelBridge is not null;
            LibraryCancelButton.IsEnabled = false;
            LibraryWorkersComboBox.IsEnabled = true;
            ResetBossModels();
            ResetPictures();
            await LoadLibraryDocumentsAsync("index build/update completion");
            await RefreshIndexHealthIfShownAsync();
            TrySaveSettings("index build/update finished");
        }
    }

    private void LibraryCancelButton_Click(object sender, RoutedEventArgs e)
    {
        LibraryCancelButton.IsEnabled = false;
        _libraryIndexCancellation?.Cancel();
        StatusText.Text = "Stopping library indexing after the current UModel operation...";
    }

    private async void RefreshIndexStatusButton_Click(object sender, RoutedEventArgs e) =>
        await RefreshIndexHealthAsync();

    private void OpenIndexCacheButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(_packageIndexStore.CacheDirectory);
            Process.Start(new ProcessStartInfo
            {
                FileName = _packageIndexStore.CacheDirectory,
                UseShellExecute = true,
            });
            Log($"Opened index cache folder: {_packageIndexStore.CacheDirectory}");
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            StatusText.Text = $"Could not open index cache: {exception.Message}";
            Log($"Could not open index cache folder: {exception}");
        }
    }

    /// <summary>
    /// True while the Index Status tab shows nothing or out-of-date figures. Reading them stats every cache file
    /// (tens of thousands, 4 to 13 s), so they are read when the tab is opened, not at startup.
    /// </summary>
    private bool _indexHealthStale = true;

    /// <summary>Refreshes the index status if its tab is showing; otherwise it is read when the tab is next opened.</summary>
    private async Task RefreshIndexHealthIfShownAsync()
    {
        if (MainTabControl.SelectedItem == IndexStatusTab) await RefreshIndexHealthAsync();
        else _indexHealthStale = true;
    }

    private async Task RefreshIndexHealthAsync()
    {
        if (IndexHealthSummaryText is null)
        {
            return;
        }

        _indexHealthStale = false;
        IndexHealthSummaryText.Text = "Reading index status...";
        try
        {
            var rootPath = _libraryRootPath;
            var bridge = _umodelBridge;
            var health = await Task.Run(() => _packageIndexStore.GetHealthAsync(rootPath, bridge));
            IndexHealthSummaryText.Text =
                $"{health.CachedDocumentCount:N0} cached packages | " +
                $"{health.IndexedAssetCount:N0} objects | {FormatByteSize(health.CacheBytes)} | " +
                $"{health.FailedDocumentCount:N0} failed | {health.CorruptDocumentCount:N0} unreadable";
            IndexProvenanceText.Text = health.ProvenanceStatus;
            IndexManifestText.Text = health.Manifest is null
                ? $"Manifest: not present | Cache: {health.CacheDirectory}"
                : $"Last completed build: {health.Manifest.CompletedAt.ToLocalTime():g} | " +
                  $"{health.Manifest.PackageCount:N0} packages, " +
                  $"{health.Manifest.AssetCount:N0} objects | " +
                  $"Backend SHA-256: {health.Manifest.BackendSha256[..Math.Min(16, health.Manifest.BackendSha256.Length)]}... | " +
                  $"Root: {health.Manifest.LastRootPath}";
            IndexFailuresGrid.ItemsSource = health.Failures;
            Log(
                $"Index health refreshed: documents={health.CachedDocumentCount}, " +
                $"assets={health.IndexedAssetCount}, failed={health.FailedDocumentCount}, " +
                $"corrupt={health.CorruptDocumentCount}, bytes={health.CacheBytes}, " +
                $"provenanceMatches={health.ProvenanceMatches}, " +
                $"provenanceStatus={health.ProvenanceStatus}, " +
                $"manifestPresent={health.Manifest is not null}.");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            IndexHealthSummaryText.Text = "Index status could not be read.";
            IndexProvenanceText.Text = exception.Message;
            Log($"Index health refresh failed: {exception}");
        }
    }

    internal static string FormatByteSize(long bytes) => bytes switch
    {
        >= 1024L * 1024 * 1024 => $"{bytes / (1024d * 1024 * 1024):N2} GiB",
        >= 1024L * 1024 => $"{bytes / (1024d * 1024):N2} MiB",
        >= 1024L => $"{bytes / 1024d:N2} KiB",
        _ => $"{bytes:N0} bytes",
    };

}
