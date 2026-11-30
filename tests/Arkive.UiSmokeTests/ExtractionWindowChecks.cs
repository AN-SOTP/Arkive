using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using Arkive.App;
using Arkive.Core.Extraction;
using static Program;

/// <summary>
/// The export window, off screen with made-up exports (no game files): its choices, the folder, progress, Stop, the
/// result and Open Folder appearing only when there is a folder to open.
/// </summary>
internal static class ExtractionWindowChecks
{
    internal static async Task VerifyAsync(string root)
    {
        var parent = Path.Combine(root, "extraction");
        Directory.CreateDirectory(parent);
        ExtractionChoices? seen = null;
        var job = new ExtractionJob("Export Test Kit", "Writes one file for the test.",
        [
            new ExtractionOption("textures", "Texture Format", Choices: ["DDS", "PNG"], Chosen: "PNG"),
            new ExtractionOption("music", "Leave Out Music"),
            new ExtractionOption("extra", "Extra Things", On: false),
        ],
            "kit",
            async (folder, choices, progress, token) =>
            {
                seen = choices;
                progress.Report(new ExportProgress("Writing", 1, 2, "one.txt"));
                Directory.CreateDirectory(folder);
                await File.WriteAllTextAsync(Path.Combine(folder, "one.txt"), "written", token);
                return "Wrote 1 file.";
            });
        var window = Open(job, parent);
        try
        {
            T Find<T>(string name) where T : class => window.FindName(name) as T ?? throw new InvalidOperationException($"Missing export window control: {name}");
            Check(Find<TextBlock>("HeaderText").Text == "Export Test Kit (Early Preview)" && window.Title == "Arkive · Export Test Kit",
                "The export window does not name its export or mark it Early Preview.");
            Check(Find<TextBox>("FolderTextBox").Text == Path.Combine(parent, "kit"), "The export window does not offer a folder beside the last one.");
            Check(Find<Button>("OpenFolderButton").Visibility == Visibility.Collapsed && Find<Button>("StopButton").Visibility == Visibility.Collapsed,
                "Open Folder or Stop shows before anything ran.");
            Find<Button>("ExportButton").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            await UntilAsync(() => Find<TextBlock>("ResultText").Visibility == Visibility.Visible, () => "The export did not finish.");
            Check(Find<TextBlock>("ResultText").Text == "Wrote 1 file." && File.Exists(Path.Combine(parent, "kit", "one.txt")),
                "The export's result is not shown or its file not written: " + Find<TextBlock>("ResultText").Text);
            Check(seen is not null && seen.Choice("textures") == "PNG" && seen.On("music") && !seen.On("extra"),
                "The export did not get the choices shown.");
            Check(Find<Button>("OpenFolderButton").Visibility == Visibility.Visible && Find<Button>("ExportButton").IsEnabled,
                "Open Folder does not show after the export, or Export cannot run again.");
            Find<TextBox>("FolderTextBox").Text = string.Empty;
            Check(!Find<Button>("ExportButton").IsEnabled, "Export can run without a folder.");
            Console.WriteLine("PASS: the export window runs an export with its choices and shows what it wrote");
        }
        finally
        {
            window.Close();
        }

        var started = new TaskCompletionSource();
        var slow = new ExtractionJob("Export Slow Thing", "Waits until stopped.", [], "slow", async (_, _, _, token) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            return "never";
        });
        window = Open(slow, parent);
        try
        {
            T Find<T>(string name) where T : class => window.FindName(name) as T ?? throw new InvalidOperationException($"Missing export window control: {name}");
            Find<Button>("ExportButton").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Check(Find<Button>("StopButton").Visibility == Visibility.Visible && Find<Button>("ExportButton").Visibility == Visibility.Collapsed &&
                  Find<Border>("ProgressPanel").Visibility == Visibility.Visible && !Find<StackPanel>("OptionsPanel").IsEnabled,
                "A running export does not show Stop and progress, or its choices can still change.");
            Find<Button>("StopButton").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            await UntilAsync(() => Find<TextBlock>("ResultText").Text.StartsWith("Stopped.", StringComparison.Ordinal),
                () => "Stop did not stop the export: " + Find<TextBlock>("ResultText").Text);
            Check(Find<Button>("StopButton").Visibility == Visibility.Collapsed && Find<Button>("OpenFolderButton").Visibility == Visibility.Collapsed,
                "After a stop with nothing written, Stop or Open Folder still shows.");
            Console.WriteLine("PASS: the export window stops a running export");
        }
        finally
        {
            window.Close();
        }
    }

    /// <summary>The main window's export actions show only where they apply.</summary>
    internal static void VerifyMainWindow(MainWindow window)
    {
        var exportSet = Control<Button>(window, "SoundExportSetButton");
        Check((string)exportSet.Content == "Export Set…" && (Control<DataGrid>(window, "SoundResultsGrid").SelectedItem is not null || !exportSet.IsEnabled),
            "The Sounds tab's Export Set can be pressed with no sound chosen.");
        var effect = Control<MenuItem>(window, "LibraryExportEffectButton");
        var animations = Control<MenuItem>(window, "LibraryExportAnimationsButton");
        Check((string)effect.Header == "Export Effect Data…" && (string)animations.Header == "Export Animations…",
            "The Asset Library's export actions are missing or not in Title Case.");
        Check(Control<DataGrid>(window, "LibraryGrid").SelectedItem is not null || effect.Visibility == Visibility.Collapsed && animations.Visibility == Visibility.Collapsed,
            "The Asset Library offers effect or animation export with nothing chosen.");
        Console.WriteLine("PASS: the Sounds tab and Asset Library offer their exports only where they apply");
    }

    private static ExtractionWindow Open(ExtractionJob job, string parent)
    {
        var window = new ExtractionWindow(job, parent)
        {
            Left = -5000, Top = -5000, ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual,
        };
        window.Show();
        return window;
    }
}
