using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Arkive.App;
using Arkive.Core.Assets;
using Arkive.Core.Discovery;
using Arkive.Core.Mods;
using Arkive.Core.Proportions;
using Arkive.Core.Validation;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        var root = Path.Combine(Path.GetTempPath(), "Arkive.UiSmokeTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var app = new App();
        app.Resources.MergedDictionaries.Add(new ResourceDictionary
        { Source = new Uri("pack://application:,,,/Arkive.App;component/Themes/Light.xaml") });
        app.Resources.MergedDictionaries.Add(new ResourceDictionary
        { Source = new Uri("pack://application:,,,/Arkive.App;component/Themes/Base.xaml") });
        app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        UnexpectedErrorChecks.Install();
        app.Startup += async (_, _) =>
        {
            try
            {
                if (args is ["--public-screenshots", var destination])
                    await PublicScreenshotCapture.RunAsync(root, destination);
                else if (args is ["--library", var packages, var index, var mapping, var images])
                    await LibraryChecks.CaptureAsync(CreateWindow(root), packages, index, mapping, images);
                else if (args is ["--studio", var indexPath, var metadataPath])
                    await StudioChecks.VerifyAsync(CreateWindow(root), indexPath, metadataPath);
                else if (args is ["--creator", var gameRoot, var libraryIndex, var toolPath, var imageFolder])
                    await CreatorChecks.VerifyAsync(root, gameRoot, libraryIndex, toolPath, imageFolder);
                else if (args is ["--particles", ..])
                    await ParticlePreviewChecks.VerifyAsync(root, args);
                else if (args is ["--boss-viewer", var packagePath, var dataPath, ..])
                    await BossViewerChecks.RunAsync(CreateWindow(root), root, packagePath, dataPath, args.ElementAtOrDefault(3));
                else if (args is ["--zone-viewer", ..])
                    await ZoneViewerChecks.VerifyAsync(root, args.ElementAtOrDefault(1));
                else if (args is ["--release-screenshots", var shots])
                    await ReleaseScreenshotCapture.RunAsync(shots);
                else if (args is ["--extraction", ..])
                    await ExtractionWindowChecks.VerifyAsync(root);
                else if (args is ["--full-action", _, _, _, _, _, _])
                    await ActionChecks.Run(root, args[1], args[2], args[3], args[4], int.Parse(args[5]), int.Parse(args[6]));
                else if (args is ["--motion-still", var game, var still, .. var parts])
                    await AnimationChecks.CaptureAsync(root, game, still, parts);
                else if (args is ["--upscale-motion", var stock])
                    await CheckMotionBatchAsync(CreateWindow(root), root, stock);
                else if (args is ["--animations"])
                    await AnimationChecks.VerifyAsync(root);
                else if (args is ["--music", ..])
                    await MusicChecks.VerifyAsync(root, args.ElementAtOrDefault(1));
                else if (args is ["--buff-priorities", ..])
                {
                    app.Resources.MergedDictionaries.Add(new ResourceDictionary
                    { Source = new Uri("pack://application:,,,/Arkive.App;component/Themes/Dark.xaml") });
                    BuffPriorityChecks.Verify(root, args.ElementAtOrDefault(1), args.ElementAtOrDefault(2));
                }
                else if (args is ["--sounds", ..])
                    await SoundFavouriteChecks.VerifyAsync(root, args.ElementAtOrDefault(1));
                else if (args is ["--fonts", ..])
                    await FontChecks.VerifyAsync(root, args.ElementAtOrDefault(1));
                else if (args is ["--tooltips", ..])
                    await ToolTipChecks.VerifyAsync(root, args.ElementAtOrDefault(1));
                else if (args is ["--headers", var output])
                    BannerHeaderChecks.Capture(root, output);
                else if (args is ["--mod-gallery", ..])
                {
                    CreateLibraryFixture(root);
                    await ModProfileChecks.LargeAsync(CreateWindow(root), root, args.ElementAtOrDefault(1));
                }
                else if (args is ["--storage-inventory", var folder])
                    await CheckStorageInventoryAsync(root, Path.GetFullPath(folder));
                else if (args is ["--deployment"])
                    await RunAsync(root, null, deploymentOnly: true);
                else if (args is ["--audio-limits"])
                {
                    CreateLibraryFixture(root);
                    var window = CreateWindow(root);
                    await ReadyCheckedChecks.VerifyFirstLaunchAsync(window);
                    window.MainTabControl.SelectedItem = window.TweaksTab;
                    CheckAudioLimitsLayout(window);
                    window.Close();
                }
                else if (args is ["--dialogs", ..])
                    await DialogChecks.VerifyAsync(args.ElementAtOrDefault(1));
                else
                    await RunAsync(root, args.FirstOrDefault());
                UnexpectedErrorChecks.ThrowIfAny();
                Console.WriteLine(args is ["--public-screenshots", _]
                    ? "Arkive public GUI screenshots rendered with fictional data."
                    : "All Arkive authoring UI smoke tests passed.");
                app.Shutdown(0);
            }
            catch (Exception exception)
            {
                Console.Error.WriteLine(exception);
                app.Shutdown(1);
            }
        };
        try { return app.Run(); }
        finally { DeleteFixture(root); }
    }

    // A 3D map's browser processes can hold their data folder (or deny access to it) for a while after the window
    // closes. The folder is temporary, so a file still held after a few seconds must not fail the run.
    private static void DeleteFixture(string root)
    {
        for (var attempt = 0; Directory.Exists(root) && attempt < 40; attempt++)
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(250);
            }
        if (Directory.Exists(root)) Console.WriteLine($"Note: a browser process still held part of {root}; it was left for Windows to clean up.");
    }

    // Exercise the real window against a large tree, without launching a session there or running cleanup.
    private static async Task CheckStorageInventoryAsync(string root, string folder)
    {
        var owner = CreateWindow(root);
        var storage = new StorageWindow(folder, Invoke<ArkiveStorageCleanup>(owner, "StorageCleanup"))
            { ShowActivated = false, Opacity = 0, IsHitTestVisible = false };
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var first = -1d;
        try
        {
            storage.Show();
            await UntilAsync(() =>
            {
                if (first < 0 && storage.Inventory.Items.Count > 0 && storage.ScanProgress.IsVisible)
                    first = clock.Elapsed.TotalSeconds;
                return storage.Status.Text.StartsWith("File sizes", StringComparison.Ordinal);
            }, () => storage.Status.Text, TimeSpan.FromMinutes(2));
            Check(storage.Inventory.Items.Count > 0 && !storage.ScanProgress.IsVisible && storage.Refresh.IsEnabled &&
                storage.Actions.IsEnabled && storage.Policy.IsEnabled, "unfinished storage scan");
            Console.WriteLine($"First rows: {first:N2}s. {storage.Size.Text}. {storage.Status.Text}");
        }
        finally { storage.Close(); owner.Close(); }
    }

    private static void CheckAudioLimitsLayout(MainWindow window)
    {
        var launch = window.TweaksFasterLaunchButton;
        var install = window.AudioLimitsInstall;
        var remove = window.AudioLimitsRemove;
        double Left(Button button) => button.TranslatePoint(new Point(), window).X;
        double Top(Button button) => button.TranslatePoint(new Point(), window).Y;
        foreach (var (sliders, mixer) in new[] { (false, true), (true, false), (true, true), (false, false) })
        {
            window.ShowAudioLimits(new(sliders, mixer, true));
            window.UpdateLayout();
            Check(launch.IsVisible && install.IsVisible == !(sliders && mixer) && remove.IsVisible == (sliders || mixer),
                "The wrong Audio Limits actions were offered.");
            foreach (var button in new[] { install, remove }.Where(b => b.IsVisible))
                Check(Math.Abs(Left(button) - Left(launch)) < 1 && Math.Abs(button.ActualWidth - launch.ActualWidth) < 1,
                    "Audio Limits actions are not aligned with Faster Launch.");
            if (sliders != mixer)
                Check(install.Content as string == "Repair Audio Limits" && Top(remove) - Top(install) - install.ActualHeight >= 7,
                    "The two partial-install actions should be spaced apart.");
            else Check(!window.AudioLimitsActionGap.IsVisible, "A single action retained a blank gap.");
        }
        Console.WriteLine("PASS: Audio Limits actions aligned in all four installation states");
    }

    private static async Task RunAsync(string root, string? screenshotDirectory, bool deploymentOnly = false)
    {
        CheckReleaseNotes(Path.Combine(root, "release-notes"));
        var first = new SessionLog();
        first.Write("First session");
        var second = new SessionLog();
        second.Write("Second session");
        Check(first.FilePath != second.FilePath && File.ReadAllText(first.FilePath).Contains("First session") &&
              !File.ReadAllText(first.FilePath).Contains("Second session"), "Starting another session overwrote an earlier log.");
        CreateLibraryFixture(root);
        var window = CreateWindow(root);
        await ReadyCheckedChecks.VerifyFirstLaunchAsync(window);
        var storage = (StorageWindow)Activator.CreateInstance(typeof(StorageWindow),
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic, null,
            [root, typeof(MainWindow).GetMethod("StorageCleanup", System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.NonPublic)!.Invoke(window, null)!], null)!;
        storage.Owner = window;
        storage.Show();
        await UntilAsync(() => ((TextBlock)storage.FindName("Status")).Text.StartsWith("File sizes", StringComparison.Ordinal),
            () => "Storage inventory did not finish");
        Check(((DataGrid)storage.FindName("Inventory")).Items.Count > 0 &&
              ((ComboBox)storage.FindName("BuildLimit")).SelectedIndex >= 0 && storage.Refresh.IsEnabled &&
              storage.Actions.IsEnabled && !storage.ScanProgress.IsVisible, "Storage preferences or folders missing");
        storage.Close();
        Console.WriteLine("PASS: storage inventory and budget controls");
        var tabs = Control<TabControl>(window, "MainTabControl");
        Check(tabs.SelectedItem == Control<TabItem>(window, "ModifiedUpksTab"), "Mods was not the initial destination.");
        // The game database is not loaded at launch: the Asset Library loads it when first shown, then runs its restored search.
        Check(ReadyCheckedChecks.GameDatabase(window) is null &&
              !Control<TextBlock>(window, "GameMetadataText").Text.Contains("relationships", StringComparison.Ordinal),
            "The game database was loaded at launch.");
        WorkspaceChecks.Open(window, "Explore");
        await UntilAsync(() => Control<DataGrid>(window, "LibraryGrid").Items.Count == 3,
            () => $"The Asset Library did not run its restored search when first shown: {Control<TextBlock>(window, "LibraryCountText").Text}");
        // In-game names come from the game database mapping, which loads after the first search on slow machines.
        await UntilAsync(() => Control<TextBlock>(window, "GameMetadataText").Text.Contains("relationships", StringComparison.Ordinal),
            () => $"The game database mapping did not load: {Control<TextBlock>(window, "GameMetadataText").Text}");
        Check(ReadyCheckedChecks.GameDatabase(window) is not null, "Showing the Asset Library did not load the game database.");
        Console.WriteLine("PASS: the game database loads when the Asset Library is first shown, not at launch, and its restored search runs then");
        WorkspaceChecks.Open(window, "Mods");
        window.UpdateLayout();
        Check(tabs.Items.OfType<TabItem>().Where(tab => tab.Visibility == Visibility.Visible)
                .Select(tab => tab.Header.ToString()).SequenceEqual(["Asset Library", "Create Mod", "Edit Mods", "Simple Upscale", "Character Studio", "Outfit Swap", "Animations", "Sounds", "Login Screen", "Fonts", "Language", "Tweaks", "Boss Attacks", "Mods", "Music"]),
            "Unexpected main navigation destinations.");
        Check(tabs.SelectedItem == Control<TabItem>(window, "ModifiedUpksTab"), "Mods was not the initial destination.");
        var kinds = Control<ComboBox>(window, "WorkshopKindComboBox").Items.OfType<ComboBoxItem>()
            .Select(item => $"{item.Content}={item.Tag}").ToArray();
        Check(kinds.SequenceEqual(["Textures=Texture", "Skeletal meshes=SkeletalMesh", "Static meshes=StaticMesh",
                  "Materials=MaterialInstanceConstant", "Particle effects=ParticleSystem", "Interface movies=InterfaceMovie",
                  "Animations=Animation", "All moddable assets="]) &&
              Control<ComboBox>(window, "WorkshopKindComboBox").SelectedIndex == kinds.Length - 1,
            "Edit mods does not offer the moddable asset types: " + string.Join(", ", kinds));
        Check(Control<Button>(window, "ModLibraryNewButton").IsVisible, "The initial mod library has no visible content.");
        GameUpdateChecks.Verify(window);
        await UnexpectedErrorChecks.VerifyAsync(window);
        SkillPreviewEditChecks.Verify();
        OutfitSwapClassChecks.Verify(window, root);
        // Without the game's EFGame folder the Login screen tab says what it needs instead of failing.
        tabs.SelectedItem = Control<TabItem>(window, "LoginScreenTab");
        await UntilAsync(() => Control<TextBlock>(window, "LoginScreenStatusText").Text.Contains("game folder", StringComparison.Ordinal),
            () => $"The Login screen tab did not explain that it needs the game folder: {Control<TextBlock>(window, "LoginScreenStatusText").Text}");
        Check(!Control<Button>(window, "LoginScreenUseButton").IsEnabled, "Use this screen was enabled with nothing to use.");
        Console.WriteLine("PASS: the Login screen tab explains what it needs when the game folder is unknown");
        tabs.SelectedItem = Control<TabItem>(window, "FontsTab");
        await UntilAsync(() => Control<TextBlock>(window, "FontStatusText").Text.Contains("game folder", StringComparison.Ordinal),
            () => $"The Fonts tab did not explain that it needs the game folder: {Control<TextBlock>(window, "FontStatusText").Text}");
        Check(!Control<Button>(window, "FontApplyButton").IsEnabled && !Control<ItemsControl>(window, "FontSlotList").IsEnabled,
            "The Fonts tab offers choices without a game folder.");
        Console.WriteLine("PASS: the Fonts tab explains what it needs when the game folder is unknown");
        tabs.SelectedItem = Control<TabItem>(window, "LanguageTab");
        await UntilAsync(() => Control<TextBlock>(window, "LanguageStatusText").Text.Contains("game folder", StringComparison.Ordinal),
            () => $"The Language tab did not explain that it needs the game folder: {Control<TextBlock>(window, "LanguageStatusText").Text}");
        Check(!Control<Button>(window, "LanguageUseButton").IsEnabled && !Control<Button>(window, "LanguageRestoreButton").IsEnabled,
            "The Language tab offered a change with no game to change.");
        Console.WriteLine("PASS: the Language tab explains what it needs when the game folder is unknown");
        tabs.SelectedItem = Control<TabItem>(window, "TweaksTab");
        await UntilAsync(() => Control<ItemsControl>(window, "TweakList").Items.Count > 0,
            () => "The Tweaks tab listed no tweaks.");
        var tweakRows = Control<ItemsControl>(window, "TweakList").Items.OfType<TweakRow>().ToArray();
        Check(tweakRows.Count(row => !row.Tweak.RestartOnly) == Arkive.Core.Tweaks.TweakCatalog.All.Count(tweak => tweak.Available && !tweak.RestartOnly) &&
              tweakRows.Single(row => row.Tweak.RestartOnly).Name == "Audio Limits" &&
              tweakRows.All(row => row.On is null && !string.IsNullOrWhiteSpace(row.Description)),
            "The Tweaks tab does not list every finished tweak, with its description and no on/off state while none is installed.");
        await UntilAsync(() => Control<Button>(window, "TweaksInstallAllButton").IsVisible, () => "The Tweaks tab shows no Install All Tweaks button.");
        Check(!Control<Button>(window, "TweaksRemoveAllButton").IsEnabled, "The Tweaks tab offers Remove All Tweaks with nothing installed.");
        Check(Control<Button>(window, "TweaksFasterLaunchButton").Content as string == "Install Faster Launch",
            "The Tweaks tab does not offer Faster Launch on its own.");
        Check(Control<Button>(window, "AudioLimitsInstall") is { Visibility: Visibility.Visible, Content: "Install Audio Limits" } &&
              Control<Button>(window, "AudioLimitsRemove").Visibility == Visibility.Collapsed,
            "The Tweaks tab should offer Audio Limits separately and hide removal on a fresh install.");
        CheckAudioLimitsLayout(window);
        Console.WriteLine($"PASS: the Tweaks tab lists {tweakRows.Length} interface tweaks including Audio Limits, with separate install controls");
        Check(tweakRows.Single(row => row.BuffPickerVisibility == Visibility.Visible).Tweak.Id == "buffstack",
            "Choose buffs should appear only on Buff Icon Stacking.");
        BuffPriorityChecks.Verify(root, null, null);
        tabs.SelectedItem = Control<TabItem>(window, "ModifiedUpksTab");
        Console.WriteLine("PASS: asset discovery, creation, editing, and deployment have separate main tabs");
        tabs.SelectedItem = Control<TabItem>(window, "LibraryTab");
        Check(Control<Button>(window, "BuildGameDatabaseButton").IsEnabled &&
              Control<ComboBox>(window, "GameDatabaseLanguageComboBox").SelectedIndex == 0 &&
              Control<FrameworkElement>(window, "GameDatabaseProgressPanel").Visibility == Visibility.Collapsed,
            "Fresh-install database controls or their initial state are missing.");
        Check(Control<Button>(window, "PackageActionsButton").ContextMenu.Items.OfType<MenuItem>()
            .Any(item => item.Header.ToString() == "About / licence"), "The application licence notice is missing.");
        Check((Control<ComboBox>(window, "LibrarySearchScopeComboBox").SelectedItem as ComboBoxItem)?.Tag?.ToString() == "AllFields",
            "Filename search is not the default library scope.");
        await SearchLibraryAsync(window, "UI fixture boss");
        var results = Control<DataGrid>(window, "LibraryGrid");
        Check(results.Items.Count == 1,
            $"The asset library cannot search by in-game name ({results.Items.Count} results: {Control<TextBlock>(window, "LibraryCountText").Text}).");
        results.SelectedIndex = 0;
        await UntilAsync(
            () => Control<Button>(window, "LibraryInspectButton").IsVisible &&
                  Control<Button>(window, "LibraryCopyIdentityButton").IsEnabled,
            () => "UModel preview or asset information controls are no longer available: " +
                  $"tab={(tabs.SelectedItem as TabItem)?.Name}, results={results.Items.Count}, " +
                  $"selected={results.SelectedIndex}, windowVisible={window.IsVisible}, " +
                  $"inspectVisible={Control<Button>(window, "LibraryInspectButton").IsVisible}, " +
                  $"copyEnabled={Control<Button>(window, "LibraryCopyIdentityButton").IsEnabled}.");
        await SearchLibraryAsync(window, "fixture_sound");
        Check(results.Items.Count == 1, "The asset library hides assets that cannot be modded.");
        await SearchLibraryAsync(window, "fixture-package.upk");
        Check(results.Items.Count == 3, "The asset library cannot search by package filename.");
        await SearchLibraryAsync(window, "fixture_alias.upk");
        Check(results.Items.Count == 3, "The asset library cannot search by decoded filename.");
        WorkspaceChecks.Explore(window);
        if (screenshotDirectory is not null) Capture(window, screenshotDirectory, "asset-library.png");
        Console.WriteLine("PASS: full asset library searches filenames, game names, and metadata-only assets with preview and information controls");
        await CheckProblemReportAsync(window, root);
        CheckSimpleUpscalePresets(window, root);
        CheckEditModsUpscaleAndMeshChecks(window);
        CheckModsEditSimpleUpscale(window);
        CheckEditableComboBox();
        await CheckCleanUpWorkingFilesAsync(window);
        var advanced = Control<Button>(window, "AdvancedSectionsButton").ContextMenu;
        var modTools = advanced.Items.OfType<MenuItem>().Single(item => item.Header.ToString() == "Mod tools");
        modTools.Items.OfType<MenuItem>().Single(item => item.Tag?.ToString() == "PackageProjects")
            .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Check(Control<TabControl>(window, "ModifiedUpksInnerTabControl").SelectedItem ==
              Control<TabItem>(window, "GuidedPackageProjectsTab"), "Advanced package projects became inaccessible.");
        Control<TabControl>(window, "ModifiedUpksInnerTabControl").SelectedItem = Control<TabItem>(window, "ModLibraryTab");
        Check(Control<ProgressBar>(window, "ModLibraryProgressBar").Visibility == Visibility.Collapsed,
            "An idle progress bar is still shown in the main mod workflow.");
        Console.WriteLine("PASS: advanced package navigation remains reachable and idle progress is hidden");
        // Opening an advanced view can reload the package workspace behind the busy card, which refuses clicks until done.
        await UntilAsync(() => Control<Panel>(window, "BusyOverlay").Visibility != Visibility.Visible,
            () => "The package workspace did not finish loading after an advanced view opened.");
        Control<Button>(window, "ModLibraryNewButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(tabs.SelectedItem == Control<TabItem>(window, "CreateModTab"), "New mod did not open the creation tab.");
        Check(Control<ComboBox>(window, "AuthoringModComboBox").Items.Count == 0, "Opening Create mod created an unwanted draft.");
        Control<Button>(window, "CreateModButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(Control<TextBlock>(window, "CreateModStatusText").Text.Contains("Enter a name", StringComparison.Ordinal),
            "An unnamed mod was not refused inline.");
        Console.WriteLine("PASS: creation requires a name and navigation alone does not create a draft");
        Control<TextBox>(window, "CreateModNameTextBox").Text = "UI test outfit";
        Control<TextBox>(window, "CreateModAuthorTextBox").Text = "UI test author";
        Control<TextBox>(window, "CreateModDescriptionTextBox").Text = "UI test description";
        if (screenshotDirectory is not null) Capture(window, screenshotDirectory, "create-mod.png");
        Control<Button>(window, "CreateModButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await UntilAsync(() => Control<Button>(window, "AuthoringSaveButton").IsEnabled,
            () => $"Draft creation did not finish: {Control<TextBlock>(window, "CreateModStatusText").Text}; " +
                  $"{Control<TextBlock>(window, "AuthoringStatusText").Text}; " +
                  $"create enabled={Control<Button>(window, "CreateModButton").IsEnabled}");
        Check(tabs.SelectedItem == Control<TabItem>(window, "WorkshopTab"), "A created mod did not open the editing tab.");
        Check(Control<TextBox>(window, "AuthoringNameTextBox").Text == "UI test outfit" &&
              Control<TextBox>(window, "AuthoringAuthorTextBox").Text == "UI test author" &&
              Control<TextBox>(window, "AuthoringDescriptionTextBox").Text == "UI test description",
            "The editing tab did not retain creation details.");
        Check(Control<Expander>(window, "AuthoringSearchExpander").IsEnabled, "A named draft cannot add assets.");
        Check(!Control<Button>(window, "AuthoringShareButton").IsEnabled, "An unsaved draft can be shared.");
        Control<Button>(window, "AuthoringNewButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(tabs.SelectedItem == Control<TabItem>(window, "CreateModTab") &&
              Control<ComboBox>(window, "AuthoringModComboBox").Items.Count == 1,
            "Opening creation again replaced or duplicated the existing draft.");
        tabs.SelectedItem = Control<TabItem>(window, "WorkshopTab");
        Console.WriteLine("PASS: named creation hands off to editing without publishing, installing, or replacing an existing draft");
        WorkflowLayoutChecks.Exercise(window);
        await AuthoringInteractionChecks.VerifyAsync(window, screenshotDirectory);
        await MultiSelectionChecks.VerifyAsync(window, screenshotDirectory);
        FileAssociationChecks.Verify(window, screenshotDirectory);
        Control<Button>(window, "AuthoringSaveButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await UntilAsync(() => Control<TextBlock>(window, "AuthoringStatusText").Text.Contains("at least one asset", StringComparison.OrdinalIgnoreCase));
        await UntilAsync(() => Control<Button>(window, "AuthoringSaveButton").IsEnabled);
        Check(!Directory.Exists(Path.Combine(root, "mods")) || !Directory.EnumerateFiles(Path.Combine(root, "mods"), "*.arkive").Any(),
            "An empty draft became a portable mod.");
        Console.WriteLine("PASS: incomplete authoring produces an inline actionable message");
        if (screenshotDirectory is not null) Capture(window, screenshotDirectory, "authoring.png");
        await UntilAsync(() => Control<Panel>(window, "WorkspaceTabs").IsEnabled);
        await WorkspaceChecks.WorkshopAsync(window, screenshotDirectory);
        await WorkspaceChecks.GameTablesAsync(root);
        var firstLog = TweakBusChecks.SessionLogPath(window);
        window.Close();
        await UntilAsync(() => !window.IsVisible, () => "The initial test window did not finish closing.");
        window = CreateWindow(root);
        window.Show();
        await ReadyCheckedChecks.UntilCheckedAsync(window);
        await TweakBusChecks.VerifyAsync(window, root, firstLog);
        Control<TabControl>(window, "MainTabControl").SelectedItem = Control<TabItem>(window, "LibraryTab");
        await UntilAsync(() => Control<DataGrid>(window, "LibraryGrid").Items.Count == 3,
            () => "The reopened workspace did not finish restoring its asset library.");
        Control<TabControl>(window, "MainTabControl").SelectedItem = Control<TabItem>(window, "ModifiedUpksTab");
        window.UpdateLayout();
        await UntilAsync(() => Control<ComboBox>(window, "AuthoringModComboBox") is { Items.Count: > 0, IsEnabled: true },
            () => "The restored draft did not appear after reopening.");
        Control<ComboBox>(window, "AuthoringModComboBox").SelectedIndex = 0;
        await UntilAsync(() => Control<TextBox>(window, "AuthoringNameTextBox").Text == "UI test outfit" &&
            Control<Button>(window, "AuthoringSaveButton").IsEnabled,
            () => $"The reopened draft did not load: name={Control<TextBox>(window, "AuthoringNameTextBox").Text}, " +
                  $"status={Control<TextBlock>(window, "AuthoringStatusText").Text}, save={Control<Button>(window, "AuthoringSaveButton").IsEnabled}.");
        Check(Control<TextBox>(window, "AuthoringAuthorTextBox").Text == "UI test author", "Draft details were lost on reopening.");
        Check((Control<ComboBox>(window, "LibrarySearchScopeComboBox").SelectedItem as ComboBoxItem)?.Tag?.ToString() == "AllFields",
            "The all-fields search scope was not restored.");
        Console.WriteLine("PASS: reopening restores authoring identity and metadata");
        WorkflowLayoutChecks.VerifyRestored(window, root);
        await ModLibraryRowChecks.VerifyAsync(window, root);
        await ModPackChecks.VerifyAsync(window, root, screenshotDirectory);
        await ModProfileChecks.VerifyAsync(window, root, screenshotDirectory);
        await ModSearchDropChecks.VerifyAsync(window, root, screenshotDirectory);
        await RefreshOrderChecks.VerifyAsync(window, root);
        var journal = Path.Combine(root, "backups", "installations", ".apply", "pending.json");
        Directory.CreateDirectory(Path.GetDirectoryName(journal)!);
        using (File.Open(journal, FileMode.CreateNew)) { }
        Invoke<object?>(window, "UpdateRepairBanner");
        Invoke<object?>(window, "UpdateModLibraryActionState");
        Check(Control<Button>(window, "ModRepairAllButton").Content?.ToString() == "Recover" &&
              !Control<Button>(window, "ModLibraryApplyButton").IsEnabled &&
              !Control<MenuItem>(window, "ModLibraryCleanUpWorkingFilesButton").IsEnabled,
            "Pending recovery did not block Apply and cleanup.");
        File.Delete(journal);
        Invoke<object?>(window, "UpdateRepairBanner");
        Invoke<object?>(window, "UpdateModLibraryActionState");
        Console.WriteLine("PASS: an interrupted Apply offers recovery and blocks further writes");
        if (deploymentOnly)
        {
            window.Close();
            await UntilAsync(() => !window.IsVisible);
            await ReadyCheckedChecks.VerifyAsync(root, CreateWindow, null);
            return;
        }
        ExtractionWindowChecks.VerifyMainWindow(window);
        await ZoneViewerChecks.VerifyAsync(root, screenshotDirectory);
        await ExtractionWindowChecks.VerifyAsync(root);
        await FontChecks.VerifyAsync(root, screenshotDirectory);
        await SoundFavouriteChecks.VerifyAsync(root, screenshotDirectory);
        if (screenshotDirectory is not null)
        {
            tabs = Control<TabControl>(window, "MainTabControl");
            tabs.SelectedItem = Control<TabItem>(window, "ModifiedUpksTab");
            window.UpdateLayout();
            Capture(window, screenshotDirectory, "mods.png");
        }
        BannerHeaderChecks.Verify();
        ControlThemeChecks.Verify();
        await CloseGuardChecks.VerifyAsync(window);
        window.Close();
        await UntilAsync(() => !window.IsVisible);
        await ReadyCheckedChecks.VerifyAsync(root, CreateWindow, screenshotDirectory);
        await ToolTipChecks.VerifyAsync(Path.Combine(root, "tooltips"), screenshotDirectory);
    }

    private static void CreateLibraryFixture(string root)
    {
        var packages = Path.Combine(root, "Packages");
        var cache = Path.Combine(root, "cache", "library-index");
        Directory.CreateDirectory(packages);
        Directory.CreateDirectory(cache);
        var packagePath = Path.Combine(packages, "fixture-package.upk");
        File.WriteAllBytes(packagePath, []);
        var package = new PackageIndexDocument(packagePath, "fixture-package", "fixture_alias", 0,
            File.GetLastWriteTimeUtc(packagePath).Ticks, DateTimeOffset.UtcNow,
            [
                new IndexedAsset(1, AssetKind.SkeletalMesh, "SkeletalMesh", "fixture_boss_sk", 42, 12),
                new IndexedAsset(2, AssetKind.Texture, "Texture2D", "fixture_cloth_d", 20, 54),
                new IndexedAsset(3, AssetKind.Object, "SoundCue", "fixture_sound", 10, 74),
            ], null);
        File.WriteAllText(Path.Combine(cache, "fixture.json"), JsonSerializer.Serialize(package));
        var metadataPath = Path.Combine(root, "metadata.json");
        var metadata = new GameAssetMetadataDocument(1, "English", root, DateTimeOffset.UtcNow,
            [new GameAssetAssociation("UI fixture boss", "tip.name.fixture.boss", "Npc", 1, "Model",
                "fixture_alias.fixture_boss_sk", "fixture_alias", "fixture_boss_sk")]);
        File.WriteAllText(metadataPath, JsonSerializer.Serialize(metadata));
        File.WriteAllText(Path.Combine(root, "cache", "arkive-settings.json"), JsonSerializer.Serialize(new
        {
            LibraryRootPath = packages,
            GameMetadataPath = metadataPath,
            LibrarySearchText = "fixture-package.upk",
        }));
    }

    internal static T Invoke<T>(MainWindow window, string method, params object?[] arguments) =>
        (T)typeof(MainWindow).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, arguments)!;

    // The button itself shows a message box and Explorer, so the report is made from the same content directly.
    private static async Task CheckProblemReportAsync(MainWindow window, string root)
    {
        await WorkspaceChecks.CheckReportNavigationAsync(window);
        var content = await Invoke<Task<ArkiveProblemReportContent>>(window, "ProblemReportContentAsync");
        var path = await ArkiveProblemReport.CreateAsync(Path.Combine(root, "reports"), content);
        using var zip = ZipFile.OpenRead(path);
        var names = zip.Entries.Select(entry => entry.FullName).ToArray();
        Check(names.Contains("summary.txt") && names.Contains("mods.txt") && names.Contains("mesh-checks.txt") &&
              names.Any(name => name.StartsWith("logs/arkive-", StringComparison.Ordinal)),
            "The problem report is missing parts: " + string.Join(", ", names));
        Check(content.Summary.StartsWith("Arkive ", StringComparison.Ordinal) && content.Summary.Contains("Game Packages folder:", StringComparison.Ordinal) &&
              content.Summary.Contains("Last messages shown:", StringComparison.Ordinal),
            "The problem report summary is incomplete: " + content.Summary);
        Check(!names.Any(name => name.Contains("settings", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".upk", StringComparison.OrdinalIgnoreCase)),
            "The problem report holds settings or game files.");
        Console.WriteLine("PASS: Report a problem packs the summary, recent logs, mod list and mesh checks into one zip");
    }

    // Optional integration fixture: read clean packages, write only to the disposable test root.
    private static async Task CheckMotionBatchAsync(MainWindow window, string root, string stock)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "EFGame", "ReleasePC", "Packages")).FullName;
        foreach (var alias in new[] { "pc_wr_f_av_237a", "pc_wr_f_av_237b", "pc_dl_av_237a", "pc_dl_av_237b" })
        {
            var path = Arkive.Core.Physics.OutfitMotionResolver.PackagePath(stock, alias);
            File.Copy(path, Path.Combine(folder, Path.GetFileName(path)));
        }
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        typeof(MainWindow).GetField("_libraryRootPath", flags)!.SetValue(window, folder);
        var library = (ArkiveModLibrary)typeof(MainWindow).GetField("_arkiveModLibrary", flags)!.GetValue(window)!;
        await library.SetGamePackagesDirectoryAsync(folder);
        BodyProportionPieceRequest Part(string alias, string slot) =>
            new(Arkive.Core.Physics.OutfitMotionResolver.PackagePath(folder, alias), alias, $"{alias}_{slot}_sk", folder);
        var request = new ProportionSaveRequest("Motion preset", BodyProfiles.All.Single(p => p.Id == "female-warrior"),
            [Part("pc_wr_f_av_237b", "upper"), Part("pc_wr_f_av_237b", "lower"), Part("pc_wr_f_av_237a", "dress")],
            new Dictionary<string, double>(), default)
        {
            Motion = new(125, 100) { Belly = 100, Thighs = 80 }, EveryOutfit = true
        };
        var coverage = new List<string>();
        var saved = await Invoke<Task<ArkiveModLibraryEntry>>(window, "CreateProportionModAsync", request, new List<string>(), coverage);
        var settings = BodyProportionModTags.Read(saved.Manifest.Tags, null);
        Check(settings?.Motion == request.Motion && settings.EveryOutfit && settings.MotionOutfit != null &&
              saved.Manifest.Assets.Count(a => a.Mesh != null) == 2 && saved.Manifest.Assets.Count(a => a.Physics != null) == 2 &&
              coverage.Any(c => c.Contains("2/2")), "Body-wide preset lost settings, duplicated shared springs or wrote unchanged geometry.");
        Console.WriteLine("PASS: body-wide motion preset combines two outfits with one controller pair");
    }

    private static void CheckSimpleUpscalePresets(MainWindow window, string root)
    {
        var presets = Control<ComboBox>(window, "ProportionPresetComboBox");
        var body = Control<Button>(window, "ProportionApplyBodyButton");
        Check(!body.IsEnabled && !Control<Button>(window, "ProportionApplyPresetButton").IsEnabled &&
              Control<Button>(window, "ProportionCancelButton").Visibility == Visibility.Collapsed,
            "Simple upscale offers preset actions before a preset is chosen.");
        // A preset saved in the proportion editor's own window appears when the list opens.
        new BodyProportionPresetStore(Path.Combine(root, "presets", "body-proportions")).Save(new BodyProportionPreset(
            "UI preset", "female-warrior", new Dictionary<string, double> { ["chest"] = 30 }, true, true, DateTimeOffset.Now));
        Check(Control<ComboBox>(window, "ProportionBodyComboBox").Items.OfType<string>().Contains("Guardianknight"),
            "Simple upscale does not offer the Guardianknight body.");
        Control<ComboBox>(window, "ProportionBodyComboBox").SelectedIndex =
            1 + BodyProfiles.All.ToList().FindIndex(profile => profile.Id == "female-warrior");
        Invoke<object?>(window, "ProportionPresetComboBox_DropDownOpened", presets, EventArgs.Empty);
        Check((presets.SelectedItem as BodyProportionPreset)?.Name == "UI preset", "A preset saved in the editor did not appear in Simple upscale.");
        Check(body.IsEnabled && body.Content.ToString() == "Apply preset to every outfit of its body",
            "Apply preset to every outfit of its body is not offered for a player body's preset.");
        var together = (int)typeof(MainWindow).GetProperty("ProportionParallelism", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        Check(together == (Environment.ProcessorCount < 4 ? 1 : Math.Clamp(Environment.ProcessorCount / 2, 2, 4)),
            $"Body-wide upscales would run {together} pieces at once on {Environment.ProcessorCount} processor threads.");
        Console.WriteLine("PASS: Simple upscale lists presets saved in the editor and offers them for every outfit of their body");
    }

    private static void CheckEditModsUpscaleAndMeshChecks(MainWindow window)
    {
        Check(Control<Border>(window, "AuthoringCheckPanel").Visibility == Visibility.Collapsed,
            "Edit mods shows a mesh check panel with nothing failing.");
        var proportions = Control<Button>(window, "AuthoringProportionsButton");
        Check(proportions.Visibility == Visibility.Collapsed, "Edit in proportion editor is offered without an upscale mod.");
        var field = typeof(MainWindow).GetField("_authoringDraft", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var previous = field.GetValue(window);
        var warrior = BodyProfiles.All.First(profile => profile.Id == "female-warrior");
        var settings = new BodyProportionModSettings(warrior, new Dictionary<string, double> { ["chest"] = 30 }, BodyProportionFollow.All);
        field.SetValue(window, new ArkiveModAuthoringDraft(1, "ui-upscale-draft", "ui-upscale-mod",
            new ArkiveModMetadata("UI upscale", "1.0.0", Description: BodyProportionModTags.Description(settings, ["pc_wr_f_av_226a_upper_sk"]),
                Tags: BodyProportionModTags.Write(settings)), [], DateTimeOffset.Now));
        Invoke<object?>(window, "UpdateAuthoringActions");
        var shown = proportions.Visibility == Visibility.Visible;
        field.SetValue(window, previous);
        Invoke<object?>(window, "UpdateAuthoringActions");
        Check(shown, "Edit in proportion editor is not offered for a saved upscale mod.");
        Console.WriteLine("PASS: Edit mods offers Edit in proportion editor for upscale mods and keeps the mesh check panel hidden until a mesh fails");
    }

    private static void CheckModsEditSimpleUpscale(MainWindow window)
    {
        var item = (MenuItem)typeof(MainWindow).GetField("ModLibraryRowEditUpscaleItem", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!;
        Check(item.Header.ToString() == "Edit Simple Upscale", "The Mods row menu has no Edit Simple Upscale item.");
        Invoke<object?>(window, "ModLibraryRowMenu_Opened", item, new RoutedEventArgs());
        Check(item.Visibility == Visibility.Collapsed, "Edit Simple Upscale is offered with no mod chosen.");
        var editable = typeof(MainWindow).GetMethod("IsEditableUpscaleMod", BindingFlags.Static | BindingFlags.NonPublic)!;
        var warrior = BodyProfiles.All.First(profile => profile.Id == "female-warrior");
        var settings = new BodyProportionModSettings(warrior, new Dictionary<string, double> { ["chest"] = 30 }, BodyProportionFollow.All);
        bool Offered(int pieces, bool tagged, bool described)
        {
            var names = Enumerable.Range(0, pieces).Select(index => $"pc_wr_f_av_{226 + index}a_upper_sk").ToArray();
            var assets = names.Select(name => new ArkiveModFileAsset(name, UnifiedPackageAssetKind.SkeletalMesh, name,
                new("ui_upscale", "UI_UPSCALE", "SkeletalMesh", name, 1, new string('0', 64), new string('0', 64)), [])).ToArray();
            var now = DateTimeOffset.UtcNow;
            var manifest = new ArkiveModFileManifest("arkive.mod", 1, "ui-upscale", "UI upscale", "1.0.0", null,
                described ? BodyProportionModTags.Description(settings, names) : "A mesh mod.", null,
                tagged ? BodyProportionModTags.Write(settings) : [], "western-global-steam-v1", now, now,
                ArkiveModAuthoringService.CurrentCreatedWith, assets);
            return (bool)editable.Invoke(null, [manifest])!;
        }
        Check(Offered(2, tagged: true, described: true), "Edit Simple Upscale is not offered for a Simple upscale mod.");
        Check(Offered(1, tagged: false, described: true), "Edit Simple Upscale is not offered for an upscale mod saved before its settings were tagged.");
        Check(!Offered(2, tagged: false, described: false), "Edit Simple Upscale is offered for a mesh mod not made with Simple upscale.");
        Check(Offered(21, tagged: true, described: true), "Edit Simple Upscale is not offered for an upscale mod too big to open whole.");
        var preview = typeof(MainWindow).GetMethod("PreviewOutfit", BindingFlags.Static | BindingFlags.NonPublic)!;
        string[] Preview(params string[] names) => [.. (IReadOnlyList<string>)preview.Invoke(null, [names])!];
        Check(Preview("pc_wr_f_av_001a_upper_sk", "pc_wr_f_av_142c_dress_sk", "pc_wr_f_av_200a_dress_sk").SequenceEqual(["pc_wr_f_av_142c_dress_sk"]),
            "A body-wide upscale mod is not previewed in Nightwear.");
        Check(Preview("pc_dk_av_001a_lower_sk", "pc_dk_av_001a_upper_sk", "pc_dk_av_002a_lower_sk").SequenceEqual(["pc_dk_av_001a_lower_sk", "pc_dk_av_001a_upper_sk"]),
            "A large upscale mod without Nightwear is not previewed with a whole outfit.");
        Console.WriteLine("PASS: Mods offers Edit Simple Upscale for upscale mods and previews large ones in one outfit, Nightwear first");
    }

    // Nothing in a fresh library qualifies (and anything under an hour old is kept), so no confirmation opens.
    private static async Task CheckCleanUpWorkingFilesAsync(MainWindow window)
    {
        var field = (string name) => (MenuItem)typeof(MainWindow).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!;
        var cleanUp = field("ModLibraryCleanUpWorkingFilesButton");
        Check(cleanUp.Header.ToString() == "Clean up working files…" &&
              ReferenceEquals(cleanUp.Parent, field("ModLibraryRestoreOtherFolderButton").Parent),
            "Clean up working files is not in Mods > More actions.");
        var status = Control<TextBlock>(window, "ModLibraryStatusText");
        Invoke<object?>(window, "ModLibraryCleanUpWorkingFilesButton_Click", cleanUp, new RoutedEventArgs(MenuItem.ClickEvent));
        await UntilAsync(() => status.Text.StartsWith("No other working files", StringComparison.Ordinal) ||
                               status.Text.StartsWith("Freed", StringComparison.Ordinal) ||
                               status.Text.StartsWith("Working files were not", StringComparison.Ordinal),
            () => $"Clean up working files did not finish: {status.Text}");
        Check(status.Text.Contains("No other working files to clean up", StringComparison.Ordinal),
            "Clean up working files found something to delete in a fresh library: " + status.Text);
        Console.WriteLine("PASS: Mods > More actions > Clean up working files finds nothing to delete in a fresh library without asking");
    }

    private static void CheckEditableComboBox()
    {
        var editable = new ComboBox { IsEditable = true, Width = 200 };
        var fixedChoice = new ComboBox { Width = 200 };
        var host = new Window
        {
            Content = new StackPanel { Children = { editable, fixedChoice } },
            ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -20000, Top = -20000, Width = 300, Height = 200,
        };
        host.Show();
        try
        {
            editable.ApplyTemplate();
            fixedChoice.ApplyTemplate();
            var text = (TextBox)editable.Template.FindName("PART_EditableTextBox", editable);
            text.Text = "Typed name";
            host.UpdateLayout();
            Check(text.IsVisible && editable.Text == "Typed name", "An editable combo box (the Preset box) cannot be typed into.");
            Check(fixedChoice.Template.FindName("PART_EditableTextBox", fixedChoice) is TextBox { IsVisible: false },
                "A choice-only combo box shows a text box.");
            // Typing a new preset name must not pick (and apply) an existing preset whose name starts the same way.
            editable.ItemsSource = new[] { "preset 1" };
            editable.IsTextSearchEnabled = false;
            text.Text = "";
            // Auto-complete only runs while the box has keyboard focus, as when someone types into it.
            host.Activate();
            text.Focus();
            var selections = 0;
            editable.SelectionChanged += (_, _) => selections++;
            foreach (var character in "preset 3")
                System.Windows.Input.TextCompositionManager.StartComposition(
                    new System.Windows.Input.TextComposition(System.Windows.Input.InputManager.Current, text, character.ToString()));
            host.UpdateLayout();
            Check(selections == 0 && editable.Text == "preset 3",
                $"Typing a new preset name selected (and would apply) an existing preset: selections={selections}, text={editable.Text}.");
        }
        finally { host.Close(); }
        Console.WriteLine("PASS: editable combo boxes take typed text, choice-only ones do not, and typing a name selects no preset");
    }

    private static async Task SearchLibraryAsync(MainWindow window, string query)
    {
        Control<TextBox>(window, "LibrarySearchTextBox").Text = query;
        Control<Button>(window, "LibrarySearchButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await UntilAsync(() => Control<TextBlock>(window, "LibraryCountText").Text is var text &&
                               !text.StartsWith("Searching", StringComparison.Ordinal) &&
                               !text.StartsWith("Preparing", StringComparison.Ordinal));
    }

    private static void CheckReleaseNotes(string root)
    {
        bool Launch(string user, string version, string? previous = null, bool installed = true, bool existing = true) =>
            ReleaseNotes.RecordLaunch(Path.Combine(root, user), version, installed, previous, existing);
        Check(!Launch("new", "0.9.8", "0.9.8") && !Launch("new", "0.9.8", "0.9.8.0"),
            "Fresh installation or reinstall showed notes.");
        Check(Launch("upgrade", "0.9.8", "0.9.7.0") && !Launch("upgrade", "0.9.8", "0.9.7.0"),
            "First upgrade from an older updater was missed or duplicated.");
        Check(Launch("upgrade", "0.10.1", "0.9.8.0") && !Launch("upgrade", "0.9.9", "0.10.1.0") &&
            !Launch("upgrade", "0.10.1", "0.9.9.0"), "Skipped versions or downgrade repeated notes.");
        Check(!Launch("unreadable", "0.9.8", "invalid") && !Launch("portable", "0.9.8", installed: false, existing: false) &&
            Launch("portable", "0.9.9", installed: false), "Unrecognised install or portable first run.");
        Check(Launch("shared", "0.9.8", installed: false) && !Launch("shared", "0.9.8", installed: false) &&
            Launch("shared", "0.9.8", "0.9.7.0"), "Preview and installed notes suppressed each other.");
        Console.WriteLine("PASS: release notes on upgrades only, including pre-0.9.8, skipped versions and separate preview history");
    }

    private static MainWindow CreateWindow(string root) => new(root)
    {
        Width = 1440,
        Height = 900,
        Left = -5000,
        Top = -5000,
        // Off screen and never taking focus, so a local run does not get in the way of whoever uses the PC.
        ShowActivated = false,
        WindowStartupLocation = WindowStartupLocation.Manual,
    };

    internal static T Control<T>(MainWindow window, string name) where T : class =>
        window.FindName(name) as T ?? throw new InvalidOperationException($"Missing UI control: {name}");

    internal static async Task UntilAsync(Func<bool> condition, Func<string>? failureMessage = null, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(15));
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException(failureMessage?.Invoke() ?? "The UI operation did not complete.");
            await Task.Delay(25);
        }
    }

    internal static void Capture(Window window, string directory, string name)
    {
        window.UpdateLayout();
        // WPF renders only the client area. Avoid an empty strip for the native frame and title bar.
        CaptureElement(window.Content as FrameworkElement ?? window, directory, name);
    }

    internal static void CaptureElement(FrameworkElement visual, string directory, string name)
    {
        Directory.CreateDirectory(directory);
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(visual.ActualWidth), (int)Math.Ceiling(visual.ActualHeight),
            96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(Path.Combine(directory, name));
        encoder.Save(stream);
    }

    internal static void Check(bool condition, string message)
    { if (!condition) throw new InvalidOperationException(message); }
}
