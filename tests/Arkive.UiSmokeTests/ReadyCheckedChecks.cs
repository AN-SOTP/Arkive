using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using Arkive.App;
using Arkive.Core.Mods;
using static Program;

/// <summary>
/// Launch shows the Mods list Arkive last verified at once (Ready) and keeps every change closed, with a note saying why,
/// until the mods have been checked again (Checked).
/// </summary>
internal static class ReadyCheckedChecks
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private static readonly PropertyInfo CheckDelay = typeof(MainWindow).GetProperty("ModsCheckDelayForTests",
        BindingFlags.Static | BindingFlags.NonPublic)!;

    /// <summary>The game database the window has loaded, or null.</summary>
    public static object? GameDatabase(MainWindow window) =>
        typeof(MainWindow).GetField("_gameMetadataIndex", Private)!.GetValue(window);

    private static bool Checking(MainWindow window) => (bool)typeof(MainWindow).GetField("_modsChecking", Private)!.GetValue(window)!;

    /// <summary>Waits until launch has checked the mods, so the Mods tab's actions are open.</summary>
    public static Task UntilCheckedAsync(MainWindow window) =>
        UntilAsync(() => !Checking(window), () => "Launch did not finish checking the mods.", TimeSpan.FromSeconds(60));

    public static async Task VerifyFirstLaunchAsync(MainWindow window)
    {
        CheckDelay.SetValue(null, TimeSpan.FromSeconds(3));
        try
        {
            window.Show();
            var stage = Control<TextBlock>(window, "ModCheckTitle");
            await UntilAsync(() => stage.Text.Contains("2 of 5"), () => "First launch did not reach the working file check.");
            await Task.Delay(1800); // The former startup window appeared after 1.5 seconds.
            Check(Checking(window) && stage.IsVisible && stage.Text.Contains("working files") &&
                  !window.OwnedWindows.OfType<Window>().Any(w => w.IsVisible),
                "A slow first launch should show progress only in the Mods banner.");
            await UntilCheckedAsync(window);
            Console.WriteLine("PASS: slow first launch shows mod progress inline without a separate window");
        }
        finally
        {
            CheckDelay.SetValue(null, TimeSpan.Zero);
        }
    }

    public static async Task VerifyAsync(string root, Func<string, MainWindow> create, string? screenshotDirectory)
    {
        var remembered = Path.Combine(root, "cache", "mods-list-state.json");
        // The window just closed remembered its last verified list (written in the background after each refresh).
        await UntilAsync(() => File.Exists(remembered), () => "No Mods list was remembered for the next launch.");
        await Task.Delay(500);
        CheckDelay.SetValue(null, TimeSpan.FromSeconds(6));
        MainWindow? window = null;
        try
        {
            window = create(root);
            window.Show();
            var grid = Control<DataGrid>(window, "ModLibraryGrid");
            await UntilAsync(() => grid.Items.Count > 0, () => "The remembered Mods list did not appear before the mods were checked.");
            Check(Checking(window), "The remembered list was not on screen while the mods were being checked.");
            Check(Control<TextBlock>(window, "ModLibraryCheckingText").Visibility == Visibility.Visible,
                "The Mods tab does not say it is checking the mods' files.");
            var stage = Control<TextBlock>(window, "ModCheckTitle");
            var complete = Control<StackPanel>(window, "ModCheckComplete");
            await UntilAsync(() => stage.Text.Contains("2 of 5"), () => "Did not reach the working file check: " + stage.Text);
            Check(stage.Text.Contains("working files") &&
                  Control<TextBlock>(window, "ModLibraryCheckingText").Text.Contains("Editing") &&
                  complete.Visibility == Visibility.Collapsed,
                "A remembered list did not explain which checks are blocking edits: " + stage.Text);
            if (screenshotDirectory is not null) Capture(window, screenshotDirectory, "mods-checking.png");
            string[] closed =
            [
                "ModLibraryApplyButton", "ModLibraryNewButton", "ModLibraryImportButton", "ModLibraryRefreshButton",
                "ModLibraryEnableButton", "ModLibraryRemoveButton", "ModLibraryCleanUpWorkingFilesButton",
                "ModLibraryPriorityUpButton", "ModLibraryPriorityDownButton", "ModLibraryEditButton", "ModLibrarySaveButton",
                "ModLibraryRestoreAllButton", "ModDetailsSaveButton",
            ];
            var open = closed.Where(name => Control<UIElement>(window, name).IsEnabled).ToArray();
            Check(open.Length == 0, "Actions that change mods were open before the mods were checked: " + string.Join(", ", open));

            // Browsing works meanwhile: choosing another mod shows its details, and the search box filters.
            var rows = grid.Items.Cast<object>().ToArray();
            var last = rows[^1];
            grid.SelectedItem = last;
            var name = (string)last.GetType().GetProperty("DisplayName")!.GetValue(last)!;
            Check(Control<TextBox>(window, "ModDetailsNameTextBox").Text == name, "Choosing a mod while checking did not show its details.");
            var search = Control<TextBox>(window, "ModLibrarySearchTextBox");
            search.Text = name;
            await UntilAsync(() => grid.Items.Count >= 1 && grid.Items.Count <= rows.Length,
                () => "The search box did not filter the remembered list.");
            search.Text = string.Empty;

            // A mod's On box does nothing while checking: the library file stays as it is and the box shows the mod as it is.
            var library = Path.Combine(root, "staging", "mod-library", "arkive-mod-library.json");
            var before = File.ReadAllBytes(library);
            var box = new CheckBox { DataContext = last, IsChecked = !(bool)last.GetType().GetProperty("Enabled")!.GetValue(last)! };
            typeof(MainWindow).GetMethod("ModLibraryEnabledCheckBox_Click", Private)!.Invoke(window, [box, new RoutedEventArgs()]);
            Check(box.IsChecked == (bool)last.GetType().GetProperty("Enabled")!.GetValue(last)! &&
                  File.ReadAllBytes(library).SequenceEqual(before),
                "Clicking a mod's On box while checking changed it.");
            Console.WriteLine("PASS: launch shows the remembered Mods list at once, with changes closed and a note, while browsing works");

            await UntilCheckedAsync(window);
            await UntilAsync(() => Control<Panel>(window, "BusyOverlay").Visibility != Visibility.Visible);
            Check(Control<TextBlock>(window, "ModLibraryCheckingText").Visibility == Visibility.Collapsed &&
                  new[] { "ModLibraryApplyButton", "ModLibraryNewButton", "ModLibraryRefreshButton", "ModLibraryImportButton",
                      "ModLibraryCleanUpWorkingFilesButton" }.All(name => Control<UIElement>(window, name).IsEnabled),
                "The Mods tab's actions did not open once the mods were checked.");
            Check(grid.Items.Count == rows.Length, "The checked Mods list does not hold the mods the remembered one showed.");
            var logPath = (string)typeof(MainWindow).GetField("_sessionLog", Private)!.GetValue(window)!
                .GetType().GetProperty("FilePath")!.GetValue(typeof(MainWindow).GetField("_sessionLog", Private)!.GetValue(window))!;
            string log;
            using (var stream = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var reader = new StreamReader(stream))
                log = reader.ReadToEnd();
            var ready = log.IndexOf("Startup ready in", StringComparison.Ordinal);
            var checkedAt = log.IndexOf("Startup checked in", StringComparison.Ordinal);
            Check(ready >= 0 && checkedAt > ready && log.IndexOf("(remembered list)", ready, StringComparison.Ordinal) is var note &&
                  note > ready && note < checkedAt,
                "The session log does not show Ready from the remembered list before Checked.");
            Console.WriteLine("PASS: once the mods are checked the note goes and every action opens; the log has Ready, then Checked");
            if (typeof(MainWindow).GetField("_backgroundCheck", Private)!.GetValue(window) is Task background) await background;
            await UntilAsync(() => complete.IsVisible, () => "A clean check did not show completion: " + stage.Text);

            var store = new ArkiveModLibrary(Path.Combine(root, "mods"), Path.Combine(root, "staging", "mod-library"));
            var broken = Directory.CreateDirectory(Path.Combine(root, "unreadable-game")).FullName;
            File.WriteAllBytes(Path.Combine(broken, "fixture-package.upk"), [1, 2, 3]);
            await store.SetGamePackagesDirectoryAsync(broken);
            // Model a warning from a previous launch, then exercise the real game-file reader and Retry.
            typeof(MainWindow).GetField("_lastOutsideCount", Private)!.SetValue(window, 1);
            Control<MenuItem>(window, "ModLibraryRefreshButton").RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            var retry = Control<Button>(window, "ModCheckRetry");
            await UntilAsync(() => retry.IsVisible, () => "An unreadable package was shown as checked: " + stage.Text);
            var pending = Control<TextBlock>(window, "ModLibraryPendingText");
            Check(!complete.IsVisible && stage.Text.Contains("Check incomplete") && pending.Text.Contains("Unverified") &&
                  pending.Text.Contains("1 game file") && retry.IsEnabled,
                $"The check lost an earlier warning: {stage.Text}, {pending.Text}");
            if (screenshotDirectory is not null) Capture(window, screenshotDirectory, "mods-incomplete.png");
            await store.SetGamePackagesDirectoryAsync(Directory.CreateDirectory(Path.Combine(root, "empty-game")).FullName);
            retry.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await UntilAsync(() => retry.IsVisible && stage.Text.Contains("fixture-package.upk"),
                () => "A missing game file was not identified: " + stage.Text);
            Check(!complete.IsVisible && pending.Text.Contains("Unverified"), "Missing files cleared a previous warning.");
            await store.SetGamePackagesDirectoryAsync(Path.Combine(root, "Packages"));
            retry.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await UntilAsync(() => complete.IsVisible, () => "Retry did not complete: " + stage.Text);
            Check(!retry.IsVisible && !pending.Text.Contains("Unverified"),
                "Retry left the previous warning on a verified clean list.");
            Console.WriteLine("PASS: unreadable and missing game files preserve the previous warning until a successful retry");

            var mixed = Path.Combine(root, "downloads", "Mixed priority.arkive");
            ModPackChecks.WriteMod(mixed, "Mixed priority", includeUniqueAsset: true);
            var imported = await store.ImportAsync(mixed);
            await store.SetEnabledAsync(imported.Entry.ModId, true);
            Control<MenuItem>(window, "ModLibraryRefreshButton").RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await UntilAsync(() => complete.IsVisible && grid.Items.Count > rows.Length);
            grid.SelectedItem = grid.Items.Cast<object>().Single(row =>
                row.GetType().GetProperty("DisplayName")!.GetValue(row) as string == "Mixed priority");
            Check(Control<TextBlock>(window, "ModConflictTitle").Text == "Partially overridden" &&
                  Control<TextBlock>(window, "ModConflictSummary").Text.Contains("1 of 2 changes will apply"),
                "The partial override did not say how many changes apply.");
            if (screenshotDirectory is not null) Capture(window, screenshotDirectory, "mods-partial.png");
            Control<TextBox>(window, "ModLibrarySearchTextBox").Text = "sky";
            Check(Control<Button>(window, "ModHiddenChangesButton").Content as string == "2 hidden mods have pending changes.",
                "The filtered count included a fully overridden mod or missed a partial one.");
            Console.WriteLine("PASS: a partial override identifies the winning share and counts once toward pending changes");
        }
        finally
        {
            CheckDelay.SetValue(null, TimeSpan.Zero);
            if (window is not null)
            {
                window.Close();
                await UntilAsync(() => !window.IsVisible);
            }
        }
    }
}
