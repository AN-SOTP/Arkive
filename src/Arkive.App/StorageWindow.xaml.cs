using System.Diagnostics;
using System.Windows;
using Arkive.Core.Mods;
using static Arkive.App.MainWindow;

namespace Arkive.App;

public partial class StorageWindow : Window
{
    private readonly CancellationTokenSource _stop = new();
    private readonly string _root;
    private readonly ArkiveStorageCleanup _cleanup;
    private readonly int[] _preview = [1, 4, 8, 16];
    private readonly int[] _build = [0, 512, 1024, 2048];

    internal StorageWindow(string root, ArkiveStorageCleanup cleanup)
    {
        InitializeComponent();
        _root = root;
        _cleanup = cleanup;
        Location.Text = root;
        var saved = StoragePreferences.Read(root);
        PreviewLimit.ItemsSource = _preview.Select(i => $"{i} GiB");
        BuildLimit.ItemsSource = _build.Select(i => i == 0 ? "Off" : $"{i} MiB");
        PreviewLimit.SelectedIndex = Array.IndexOf(_preview, saved.PreviewGiB);
        BuildLimit.SelectedIndex = Array.IndexOf(_build, saved.AlternateMiB);
    }

    private void Stop(object? sender, EventArgs e) => _stop.Cancel();
    private void Save_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            new StoragePreferences(_preview[PreviewLimit.SelectedIndex], _build[BuildLimit.SelectedIndex]).Save(_root);
            Status.Text = "Limits saved. No files removed.";
        }
        catch (Exception ex) when (ArkiveModApplyService.IsOperational(ex)) { Status.Text = ex.Message; }
    }

    private async void Scan_Click(object sender, RoutedEventArgs e) => await RunAsync(null);
    private async void Cache_Click(object sender, RoutedEventArgs e) => await RunAsync(false);
    private async void All_Click(object sender, RoutedEventArgs e) => await RunAsync(true);

    private void Display(StorageInventory scan, bool measuring)
    {
        Size.Text = "Arkive storage  ·  " + FormatByteSize(scan.Total) + (measuring ? " so far" : "");
        Inventory.ItemsSource = scan.Folders.Select(f => new { f.Name, f.Files, f.Bytes, Display = FormatByteSize(f.Bytes), f.Location });
    }

    private async Task MeasureAsync(string message, CancellationToken token)
    {
        var clock = Stopwatch.StartNew();
        var complete = false;
        Status.Text = message + "Measuring folders…";
        ScanProgress.Visibility = Visibility.Visible;
        try
        {
            IProgress<(StorageInventory Scan, string Key)> progress = new Progress<(StorageInventory Scan, string Key)>(update =>
            {
                if (token.IsCancellationRequested || complete) return;
                Display(update.Scan, measuring: true);
                var category = update.Key == "." ? "Arkive" : update.Key.Replace('\\', '/');
                Status.Text = $"{message}Measuring {category}…  ·  {update.Scan.Folders.Sum(f => f.Files):N0} files  ·  {clock.Elapsed.TotalSeconds:N1} s";
            });
            var scan = await Task.Run(() => StorageInventory.Scan(_root, token,
                (partial, key) => progress.Report((partial, key))), token);
            token.ThrowIfCancellationRequested();
            Display(scan, measuring: false);
            var files = scan.Folders.Sum(f => f.Files);
            Status.Text = message + $"File sizes · {files:N0} files in {clock.Elapsed.TotalSeconds:N1} s · {FormatByteSize(scan.SharedBytes)} of hard links counted once." +
                (scan.Skipped == 0 ? "" : $" Skipped {scan.Skipped:N0} inaccessible items or links.");
            SessionLog.Current?.Write($"Storage inventory: files={files}, bytes={scan.Total}, shared={scan.SharedBytes}, skipped={scan.Skipped}, seconds={clock.Elapsed.TotalSeconds:N2}.");
        }
        finally
        {
            complete = true;
            ScanProgress.Visibility = Visibility.Collapsed;
        }
    }

    private async Task RunAsync(bool? review)
    {
        var token = _stop.Token;
        Refresh.IsEnabled = Policy.IsEnabled = Actions.IsEnabled = false;
        Status.Text = review == null ? "Measuring folders…" : "Checking file references…";
        var message = "";
        try
        {
            if (review != null)
            {
                var caches = new ArkiveCacheCleanup(_root) { BudgetBytes = (long)_preview[PreviewLimit.SelectedIndex] << 30 };
                var plan = review.Value ? await Task.Run(() => _cleanup.PlanAsync(TimeSpan.FromHours(1), cancellationToken: token), token)
                    : new ArkiveStorageCleanupPlan(new([], []), new([]), TimeSpan.FromHours(1));
                plan = plan with { Caches = await Task.Run(() => caches.Plan(token), token) };
                token.ThrowIfCancellationRequested();
                if (plan.Count == 0) { Status.Text = "No eligible files found."; return; }
                var report = _cleanup.WriteReport(plan, "Storage review", dryRun: true);
                var entries = string.Join("\n", plan.Categories.Select(c => $"{c.Name} · {c.Count:N0} · {FormatByteSize(c.Bytes)}"));
                if (ArkiveDialog.Show(this, $"Remove {plan.Count:N0} items (up to {FormatByteSize(plan.Bytes)})?\n\n{entries}\n\n" +
                    $"This cannot be undone. Full list:\n{report}", "Review cleanup", MessageBoxButton.YesNo,
                    MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
                { Status.Text = "Nothing removed."; return; }
                Status.Text = "Cleaning up…";
                // Keep the library locked until all writes finish.
                Closing += PreventClose;
                try
                {
                    var removed = await Task.Run(async () =>
                    {
                        var bytes = 0L;
                        if (review.Value)
                            bytes = (await _cleanup.RunAsync(plan with { Caches = new([], []) })).Bytes;
                        return bytes + caches.Remove(plan.Caches).Sum(i => i.Bytes);
                    });
                    message = $"Removed {FormatByteSize(removed)}. ";
                }
                finally { Closing -= PreventClose; }
            }
            await MeasureAsync(message, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ArkiveModApplyService.IsOperational(ex)) { Status.Text = ex.Message; }
        finally { Refresh.IsEnabled = Policy.IsEnabled = Actions.IsEnabled = true; }
    }
    private static void PreventClose(object? sender, System.ComponentModel.CancelEventArgs e) => e.Cancel = true;
}
