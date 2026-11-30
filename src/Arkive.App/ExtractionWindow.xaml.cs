using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Arkive.Core.Extraction;
using Microsoft.Win32;

namespace Arkive.App;

/// <summary>One choice an export offers: a switch (when <see cref="Choices"/> is empty) or a pick of a few words.</summary>
public sealed record ExtractionOption(string Key, string Label, string? Tooltip = null, bool On = true, IReadOnlyList<string>? Choices = null,
    string? Chosen = null);

/// <summary>The choices made in an export window, by option key.</summary>
public sealed class ExtractionChoices(IReadOnlyDictionary<string, object> values)
{
    public bool On(string key) => values.TryGetValue(key, out var value) && value is true;

    public string Choice(string key) => values.TryGetValue(key, out var value) && value is string text ? text : string.Empty;
}

/// <summary>
/// An export the window runs: its title and what it does, its choices, the folder name offered, and the work, which
/// gets the folder, the choices, progress and a stop signal and returns a line saying what was written.
/// </summary>
public sealed record ExtractionJob(string Title, string Explanation, IReadOnlyList<ExtractionOption> Options, string SuggestedFolder,
    Func<string, ExtractionChoices, IProgress<ExportProgress>, CancellationToken, Task<string>> Run, bool EarlyPreview = true);

/// <summary>
/// A small window for exporting game assets to a folder: the export's choices, a folder, progress with a Stop button,
/// and what was written. It never changes game files.
/// </summary>
public partial class ExtractionWindow : Window
{
    private readonly ExtractionJob _job;
    private readonly Dictionary<string, Func<object>> _values = new(StringComparer.Ordinal);
    private CancellationTokenSource? _running;
    private string? _finishedFolder;

    public ExtractionWindow(ExtractionJob job, string? lastFolder)
    {
        InitializeComponent();
        _job = job;
        Title = ExtractionText.WindowTitle(job.Title);
        HeaderText.Text = job.EarlyPreview ? ExtractionText.EarlyPreview(job.Title) : job.Title;
        ExplanationText.Text = job.Explanation;
        foreach (var option in job.Options) AddOption(option);
        FolderTextBox.Text = lastFolder is null ? string.Empty : Path.Combine(lastFolder, job.SuggestedFolder);
        UpdateButtons();
    }

    /// <summary>The folder the last export in this window went to, for the next one.</summary>
    public string? ChosenParent { get; private set; }

    private void AddOption(ExtractionOption option)
    {
        if (option.Choices is { Count: > 0 } choices)
        {
            var row = new DockPanel { Margin = new Thickness(0, 4, 0, 0) };
            var box = new ComboBox { MinWidth = 160, ItemsSource = choices, SelectedItem = option.Chosen ?? choices[0], ToolTip = option.Tooltip };
            DockPanel.SetDock(box, Dock.Right);
            row.Children.Add(box);
            row.Children.Add(new TextBlock { Text = option.Label, VerticalAlignment = VerticalAlignment.Center, ToolTip = option.Tooltip, TextWrapping = TextWrapping.Wrap });
            OptionsPanel.Children.Add(row);
            _values[option.Key] = () => box.SelectedItem as string ?? choices[0];
            return;
        }
        var check = new CheckBox { Content = option.Label, IsChecked = option.On, ToolTip = option.Tooltip, Margin = new Thickness(0, 4, 0, 0) };
        OptionsPanel.Children.Add(check);
        _values[option.Key] = () => check.IsChecked == true;
    }

    private void ChooseFolderButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = ExtractionText.ChooseFolder(_job.Title) };
        if (dialog.ShowDialog(this) != true) return;
        FolderTextBox.Text = Path.Combine(dialog.FolderName, _job.SuggestedFolder);
    }

    private void FolderTextBox_TextChanged(object sender, TextChangedEventArgs e) => UpdateButtons();

    private async void ExportButton_Click(object sender, RoutedEventArgs e)
    {
        if (_running is not null || !TryFolder(out var folder)) return;
        var choices = new ExtractionChoices(_values.ToDictionary(pair => pair.Key, pair => pair.Value()));
        _running = new CancellationTokenSource();
        _finishedFolder = null;
        ResultText.Visibility = Visibility.Collapsed;
        ProgressPanel.Visibility = Visibility.Visible;
        ProgressText.Text = ExtractionText.Starting;
        ProgressBar.IsIndeterminate = true;
        UpdateButtons();
        var progress = new Progress<ExportProgress>(ShowProgress);
        var token = _running.Token;
        try
        {
            var message = await Task.Run(() => _job.Run(folder, choices, progress, token), token);
            ShowResult(message, failed: false);
            _finishedFolder = folder;
            ChosenParent = Path.GetDirectoryName(folder);
        }
        catch (OperationCanceledException)
        {
            ShowResult(ExtractionText.Stopped, failed: false);
            _finishedFolder = Directory.Exists(folder) ? folder : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException or
                                              ArgumentException or NotSupportedException or System.Text.Json.JsonException or
                                              System.ComponentModel.Win32Exception)
        {
            ShowResult(ExtractionText.Failed(exception.Message), failed: true);
            _finishedFolder = Directory.Exists(folder) ? folder : null;
        }
        finally
        {
            _running.Dispose();
            _running = null;
            ProgressPanel.Visibility = Visibility.Collapsed;
            UpdateButtons();
        }
    }

    private bool TryFolder(out string folder)
    {
        folder = string.Empty;
        var text = FolderTextBox.Text.Trim();
        if (text.Length == 0) return false;
        try
        {
            folder = Path.GetFullPath(text);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            ShowResult(ExtractionText.BadFolder, failed: true);
            return false;
        }
        if (!Path.IsPathRooted(text) || folder.StartsWith(Path.GetFullPath(Environment.GetFolderPath(Environment.SpecialFolder.Windows)), StringComparison.OrdinalIgnoreCase))
        {
            ShowResult(ExtractionText.BadFolder, failed: true);
            return false;
        }
        return true;
    }

    private void ShowProgress(ExportProgress update)
    {
        ProgressText.Text = update.Total > 0 ? ExtractionText.Progress(update.Stage, update.Done, update.Total, update.Item) : $"{update.Stage}: {update.Item}";
        ProgressBar.IsIndeterminate = update.Total <= 0;
        if (update.Total > 0) ProgressBar.Value = Math.Clamp(update.Done / (double)update.Total, 0, 1);
    }

    private void ShowResult(string message, bool failed)
    {
        ResultText.Text = message;
        ResultText.Foreground = (System.Windows.Media.Brush)FindResource(failed ? "DangerTextBrush" : "TextPrimaryBrush");
        ResultText.Visibility = Visibility.Visible;
    }

    private void UpdateButtons()
    {
        var running = _running is not null;
        ExportButton.IsEnabled = !running && FolderTextBox.Text.Trim().Length > 0;
        ExportButton.Visibility = running ? Visibility.Collapsed : Visibility.Visible;
        StopButton.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        OpenFolderButton.Visibility = !running && _finishedFolder is not null ? Visibility.Visible : Visibility.Collapsed;
        OptionsPanel.IsEnabled = FolderTextBox.IsEnabled = ChooseFolderButton.IsEnabled = !running;
        CloseButton.Content = running ? ExtractionText.CloseWhenRunning : ExtractionText.Close;
    }

    private void StopButton_Click(object sender, RoutedEventArgs e) => _running?.Cancel();

    private void OpenFolderButton_Click(object sender, RoutedEventArgs e)
    {
        if (_finishedFolder is not null && Directory.Exists(_finishedFolder))
            Process.Start(new ProcessStartInfo { FileName = _finishedFolder, UseShellExecute = true });
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        // Closing while an export runs stops it; what it finished is kept and a later run carries on.
        _running?.Cancel();
        base.OnClosing(e);
    }
}

/// <summary>The export window's words, in one place.</summary>
internal static class ExtractionText
{
    public static string WindowTitle(string job) => $"Arkive · {job}";
    public static string EarlyPreview(string job) => $"{job} (Early Preview)";
    public static string ChooseFolder(string job) => $"Choose the folder for {job}";
    public const string Starting = "Starting…";
    public const string Stopped = "Stopped. What was finished is kept; export again into the same folder to carry on.";
    public const string BadFolder = "Choose a full folder path on a drive, outside Windows' own folders.";
    public const string Close = "Close";
    public const string CloseWhenRunning = "Stop and Close";
    public static string Failed(string reason) => $"The export stopped: {reason}";

    public static string Progress(string stage, int done, int total, string item) =>
        string.IsNullOrEmpty(item) ? $"{stage} ({done:N0} of {total:N0})" : $"{stage} ({done:N0} of {total:N0}): {item}";

    public const string ReadOnlyNote = "Arkive only reads the game's files; nothing in the game folder changes.";
}
