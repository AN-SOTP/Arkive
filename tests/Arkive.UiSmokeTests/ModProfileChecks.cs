using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Arkive.App;
using Arkive.Core.Mods;
using Arkive.Core.Textures;
using static Program;

internal static class ModProfileChecks
{
    // Optional load check; all files live inside the runner's temporary data folder.
    public static async Task LargeAsync(MainWindow window, string root, string? shots)
    {
        const int count = 160;
        for (var n = 0; n < count; n++)
            ModPackChecks.WriteMod(Path.Combine(root, "mods", $"Palette {n:000}.arkive"), $"Palette {n:000}", colour: n);
        window.Show();
        var grid = Control<DataGrid>(window, "ModLibraryGrid");
        var apply = Control<Button>(window, "ModLibraryApplyButton");
        await UntilAsync(() => grid.Items.Count == count && apply.IsEnabled, timeout: TimeSpan.FromSeconds(60));
        await ReadyCheckedChecks.UntilCheckedAsync(window);
        window.UpdateLayout();
        Check(grid.ItemContainerGenerator.ContainerFromIndex(count - 1) == null, "Offscreen list rows were realised.");
        Invoke<object?>(window, "SetModGallery", true);
        window.UpdateLayout();
        var gallery = Control<ListBox>(window, "ModGallery");
        object row = gallery.Items[0];
        await UntilAsync(() => (bool)row.GetType().GetProperty("HasArtwork")!.GetValue(row)!);
        Check(gallery.ItemContainerGenerator.ContainerFromIndex(count - 1) == null, "Offscreen gallery rows were realised.");
        var library = new ArkiveModLibrary(Path.Combine(root, "mods"), Path.Combine(root, "staging", "mod-library"));
        var before = await library.LoadAsync();
        var store = new ModProfileStore(library.StateDirectory);
        store.Save(ModProfile.Capture("Default", before.Mods));
        bool value = !(bool)row.GetType().GetProperty("Enabled")!.GetValue(row)!;
        var timer = Stopwatch.StartNew();
        var save = Invoke<Task>(window, "SetModEnabledAsync", row, value);
        var first = timer.Elapsed.TotalMilliseconds;
        Check((bool)row.GetType().GetProperty("Enabled")!.GetValue(row)! == value, "Large library did not respond immediately.");
        await save;
        Check(row == gallery.Items[0], "Saving moved the tile.");
        Console.WriteLine($"PASS: {count} mods, {first:F1} ms first toggle, {timer.ElapsedMilliseconds} ms including save");
        if (typeof(MainWindow).GetField("_backgroundCheck", System.Reflection.BindingFlags.Instance |
            System.Reflection.BindingFlags.NonPublic)!.GetValue(window) is Task background) await background;
        await CheckLibraryLayoutAsync(window, gallery, shots);
        if (shots != null)
        {
            window.Width = 2470;
            window.Height = 960;
            var details = Control<TabControl>(window, "ModLibraryDetailTabs");
            details.SelectedItem = details.Items.OfType<TabItem>().First(t => t.Header?.ToString() == "Assets");
            await Task.Delay(450);
            Capture(window, shots, "many-gallery.png");
        }
        bool found = false;
        _ = window.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ApplicationIdle, new Action(() =>
        {
            var dialog = window.OwnedWindows.Cast<Window>().FirstOrDefault(w => w.Title == "Mod profiles");
            if (dialog == null) return;
            if (shots != null) Capture(dialog, shots, "profiles.png");
            var use = Descendants<Button>(dialog).FirstOrDefault(b => b.Content as string == "Use profile");
            found = Descendants<ComboBox>(dialog).Any(box => box.SelectedItem?.ToString() == "Default") && use?.IsEnabled == true;
            if (found) use!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            else dialog.Close();
        }));
        Control<Button>(window, "ModProfilesButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(found, "Mod profiles dialog did not show the named profile.");
        await UntilAsync(() => apply.IsEnabled);
        Check((await library.LoadAsync()).Mods.All(mod => !mod.Enabled), "Using the profile didn't restore the original selection.");
        Console.WriteLine("PASS: list and gallery virtualisation, profile name and Use profile");
        await CheckSavedViewerAsync(window, root);
        window.Close();

        static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                if (child is T match) yield return match;
                foreach (var item in Descendants<T>(child)) yield return item;
            }
        }
    }

    private static async Task CheckLibraryLayoutAsync(MainWindow window, ListBox gallery, string? shots)
    {
        var tabs = window.ModLibraryDetailTabs;
        var previous = tabs.SelectedItem;
        var pending = window.ModLibraryPendingText;
        var hidden = window.ModHiddenChangesButton;
        var progress = window.ModLibraryProgressBar;
        var original = (pending.Text, pending.Visibility, hidden.Content, hidden.Visibility, window.ModLibraryStatusText.Text, progress.Visibility);
        var conflicts = window.ModLibraryConflictsGrid;
        var plan = window.ModLibraryPlanGrid;
        var oldConflicts = conflicts.ItemsSource;
        var oldPlan = plan.ItemsSource;
        var startWidth = window.Width;
        var startHeight = window.Height;
        gallery.SelectedIndex = 0;
        gallery.ScrollIntoView(gallery.Items[0]);
        await Task.Delay(100);
        void ShowWarnings()
        {
            pending.Visibility = hidden.Visibility = progress.Visibility = Visibility.Visible;
            hidden.Content = "33 hidden mods have pending changes.";
            pending.Text = "25 game file(s) were changed outside this Arkive (another Arkive data folder, another tool or a game patch). Restore them with More actions → Restore from another Arkive folder… or Steam’s Verify integrity before applying.";
            window.ModLibraryStatusText.Text = "Verifying mod files, installed packages and archives…";
        }
        object Row(string type, object value) => Activator.CreateInstance(typeof(MainWindow).GetNestedType(type,
            System.Reflection.BindingFlags.NonPublic)!, value)!;
        conflicts.ItemsSource = Enumerable.Range(1, 40).Select(i => Row("ModConflictRow", new ArkiveModPairConflict(
            $"other-{i}", $"Palette {i} · Balanced Profile", 1234, true,
            ["Outfit colours (pc_wr_av_197)"], "Tie — give one mod a higher priority"))).ToArray();
        plan.ItemsSource = Enumerable.Range(1, 80).Select(i => Row("ModPlanRow", new ArkiveModPackagePlan(
            $"LONG_PACKAGE_NAME_{i}.upk", $"pc_wr_av_{i}", null, null, ArkiveModPackageAction.Restore,
            false, null, [], [], "Restore the verified original."))).ToArray();
        foreach (var width in new[] { 1440, 2100, 2470, 980, 1260 })
        {
            window.Width = width;
            window.Height = width == 980 ? 680 : 930;
            ShowWarnings();
            await Task.Delay(100);
            window.UpdateLayout();
            var tile = (ListBoxItem)gallery.ItemContainerGenerator.ContainerFromIndex(0);
            var search = window.ModLibrarySearchTextBox;
            Check(Math.Abs(tile.TranslatePoint(new(), window).X - search.TranslatePoint(new(), window).X) < 2,
                $"Gallery and search left edges differ at {width}.");
            var last = tile;
            for (int i = 1; gallery.ItemContainerGenerator.ContainerFromIndex(i) is ListBoxItem next &&
                next.TranslatePoint(new(), tile).Y < 1; i++) last = next;
            var right = last.TranslatePoint(new Point(last.ActualWidth, 0), window.CompactToggle).X;
            Check(Math.Abs(right - window.CompactToggle.ActualWidth) < 2,
                $"Gallery and toolbar right edges differ at {width}: {right} vs {window.CompactToggle.ActualWidth}.");
            var status = (StackPanel)VisualTreeHelper.GetParent(pending);
            var actions = window.ModFooterActions;
            var bottom = actions.TranslatePoint(new Point(0, actions.ActualHeight), window.WorkspaceContent).Y;
            Check(bottom <= window.ResultsRow.ActualHeight + 1,
                $"Footer actions outside the viewport at {width}: {bottom} / {window.ResultsRow.ActualHeight}.");
            var barBottom = progress.TranslatePoint(new Point(0, progress.ActualHeight), window.WorkspaceContent).Y;
            Check(progress.IsVisible && barBottom <= window.ResultsRow.ActualHeight + 1,
                $"Progress bar outside the viewport at {width}: {barBottom} / {window.ResultsRow.ActualHeight}.");
            Check(status.Parent == window.ModFooter && window.ModFooter.ActualHeight + 1 >= status.ActualHeight,
                $"Footer {window.ModFooter.ActualHeight} vs {status.ActualHeight}, {status.Parent?.GetType().Name} at {width}");
            foreach (var (tab, table) in new[] { (window.ModSavedAssetsTab, window.ModLibraryAssetsGrid),
                (window.ModLibraryConflictsTab, conflicts), (window.ModLibraryPlanTab, plan) })
            {
                tabs.SelectedItem = tab;
                table.SelectedIndex = 0;
                window.UpdateLayout();
                await window.Dispatcher.InvokeAsync(() => window.UpdateLayout(), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                var columns = table.Columns.Where(c => c.Visibility == Visibility.Visible).ToArray();
                string info = $"{table.Name} at {width}: {table.ActualWidth} x {table.ActualHeight} " +
                    string.Join(" ", columns.Select(c => $"{c.Header}:{c.ActualWidth:F0}"));
                Check(table.IsVisible && table.ActualHeight > 35 &&
                    columns.Sum(c => c.ActualWidth) <= table.ActualWidth + 1 && columns.All(c => c.ActualWidth >= 62), info);
                var expander = ((DockPanel)table.Parent).Children.OfType<Expander>().Single();
                Check(expander.DataContext == table.SelectedItem &&
                    !string.IsNullOrWhiteSpace(expander.DataContext?.GetType().GetProperty("FullDetails")?.GetValue(expander.DataContext) as string),
                    "Missing selected row details: " + info);
                if (shots != null && (width is 1440 or 980 && table == plan || width == 2100 && table == conflicts))
                {
                    ShowWarnings();
                    progress.Value = .7;
                    Capture(window, shots, $"{table.Name}-{width}.png");
                    progress.Value = 0;
                }
            }
        }
        (pending.Text, pending.Visibility, hidden.Content, hidden.Visibility, window.ModLibraryStatusText.Text, progress.Visibility) = original;
        conflicts.ItemsSource = oldConflicts;
        plan.ItemsSource = oldPlan;
        tabs.SelectedItem = previous;
        window.Width = startWidth;
        window.Height = startHeight;
        window.UpdateLayout();
        Console.WriteLine("PASS: gallery inset, non-scrolling warnings, inspector columns and selected details across five sizes.");
    }

    private static async Task CheckSavedViewerAsync(MainWindow window, string root)
    {
        var png = Path.Combine(root, "sample.png");
        await PngRgbaCodec.WriteAsync(png, new RgbaImage(4, 4, Enumerable.Repeat((byte)120, 64).ToArray()));
        var now = DateTimeOffset.UtcNow;
        var manifest = ArkiveModAuthoringService.CreateManifest(Guid.NewGuid().ToString("N"),
            new ArkiveModMetadata("Viewer test", "1.0.0"), now, now);
        var assets = new[] { "first_d", "second_d" }.Select((name, index) =>
            new ArkiveModPackAsset(new ArkiveModFileAsset(Guid.NewGuid().ToString("N"), UnifiedPackageAssetKind.Texture2D,
                name, new("fixture_alias", "fixture-package.upk", "Texture2D", name, index + 1,
                    ModPackChecks.FixturePackageHash, new string('B', 64)), [])
                { Texture = new("PF_DXT5", 4, 4, TextureImportAlphaPolicy.PreserveOriginal) },
                [new(ArkiveModFileFormat.ImageRole, png, name + ".png")])).ToArray();
        var saved = await ArkiveModFileService.WriteAsync(Path.Combine(root, "mods", "test.arkive"), manifest, assets);
        var entry = new ArkiveModLibraryEntry(saved.Manifest.ModId, Path.GetFileName(saved.Path), saved.Sha256,
            saved.Bytes, saved.LastWriteTimeUtc, false, 0, ArkiveModOrigin.Created, saved.Manifest, []);
        var status = new ArkiveModStatus(entry, false, saved.Manifest.Assets.Select(a => new ArkiveModAssetStatus(
            a, ArkiveModAssetOutcome.Disabled, null, null, null, ArkiveModSetupState.NotSetUp, false, null)).ToArray());
        var library = new ArkiveModLibraryManifest(1, now, Path.Combine(root, "Packages"), [entry]);
        Invoke<object>(window, "ShowModList", library, new[] { status }, new HashSet<string>(), 0, 0, entry.ModId, false, 0, false);
        var button = Control<Button>(window, "ModViewerButton");
        var context = (MenuItem)typeof(MainWindow).GetField("ModViewerItem",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(window)!;
        Invoke<object?>(window, "ModLibraryRowMenu_Opened", context, new RoutedEventArgs());
        Check(button.Visibility == Visibility.Visible && button.IsEnabled && context.Visibility == Visibility.Visible &&
            context.IsEnabled, "A disabled mod must still be previewable from the inspector and menu.");
        Control<TabItem>(window, "ModSavedAssetsTab").IsSelected = true;
        var grid = Control<DataGrid>(window, "ModLibraryAssetsGrid");
        grid.SelectedIndex = 1;
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await UntilAsync(() => window.OwnedWindows.OfType<TextureViewerWindow>().Any() && button.IsEnabled);
        var viewer = window.OwnedWindows.OfType<TextureViewerWindow>().Single();
        Check(viewer.Title.EndsWith("second_d") && !Directory.EnumerateDirectories(
            Path.Combine(root, "cache"), "mod-preview-*").Any(), "Wrong saved texture opened or temporary files retained.");
        viewer.Close();
        Check((await ArkiveModFileService.ReadAsync(saved.Path, true)).Sha256 == saved.Sha256, "Preview changed the mod.");
        Console.WriteLine("PASS: saved mod viewer menu, disabled mod, selected texture, archive integrity and cleanup");
        CheckUpdateBanner(window, root, library, status);
    }

    private static void CheckUpdateBanner(MainWindow window, string root, ArkiveModLibraryManifest library, ArkiveModStatus original)
    {
        var mod = original.Mod with { Enabled = true };
        var status = original with
        {
            Mod = mod,
            Assets = original.Assets.Select(a => a with
            {
                Setup = ArkiveModSetupState.Ready, InGame = true, Outcome = ArkiveModAssetOutcome.Winning,
                Edit = new(a.Asset.Kind, a.Asset.AssetId, "work", "dress", "fixture-package.upk",
                    a.Asset.Target.ObjectName, true, new ArkiveModIndexedEdit(null, null, false))
            }).ToArray(),
            Looks = new(2, 0, 0, false)
        };
        var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var banner = Control<Border>(window, "ModRepairBanner");
        void Show(ArkiveModStatus current, params ModUpdateIssue[] issues)
        {
            new ModUpdateReport(library.GamePackagesDirectory, issues).Save(Path.Combine(root, "cache", "mod-update-findings.json"));
            typeof(MainWindow).GetField("_reportLoaded", flags)!.SetValue(window, false);
            Invoke<object>(window, "ShowModList", library with { Mods = [current.Mod] }, new[] { current },
                new HashSet<string>(), 0, 0, mod.ModId, false, 0, false);
            Invoke<object?>(window, "UpdateGameUpdateActions");
        }
        var missing = new ModUpdateIssue(mod.ModId, mod.FileSha256, "data4.lpk", "Item looks", "Missing", false, false);
        Show(status, missing);
        var details = Invoke<string>(window, "UpdateDetails");
        Check(banner.Visibility == Visibility.Visible && details.Contains("Partially applied") &&
            details.Contains("2 of 4") && details.Contains("data4.lpk") &&
            Control<Button>(window, "ModRepairAllButton").IsEnabled, "Partial mod missing from repair banner.");
        Show(status, missing, new(mod.ModId, mod.FileSha256, "fixture-package.upk", "Outfit", "Changed", true, true));
        Check(Control<Button>(window, "ModLibraryRebaseButton").Visibility == Visibility.Visible &&
            Invoke<string>(window, "UpdateDetails").Contains("Rebase required"), "Partial state masked a required rebase.");
        Show(status with { Looks = new(2, 0, 0, true) }, missing);
        Check(banner.Visibility == Visibility.Collapsed, "An installed contributor inherited a shared file warning.");
        Show(original, missing);
        Check(banner.Visibility == Visibility.Collapsed, "Disabled mod still requested repair.");
        Console.WriteLine("PASS: post-update warning, persisted findings, joint rebase/repair and clearing");
    }

    public static async Task VerifyAsync(MainWindow window, string root, string? shots)
    {
        var grid = Control<DataGrid>(window, "ModLibraryGrid");
        var gallery = Control<ListBox>(window, "ModGallery");
        var apply = Control<Button>(window, "ModLibraryApplyButton");
        var search = Control<TextBox>(window, "ModLibrarySearchTextBox");
        var library = new ArkiveModLibrary(Path.Combine(root, "mods"), Path.Combine(root, "staging", "mod-library"));
        static T Read<T>(object row, string property) => (T)row.GetType().GetProperty(property)!.GetValue(row)!;
        static ArkiveModLibraryEntry Entry(object row) => Read<ArkiveModLibraryEntry>(row, "Entry");
        await UntilAsync(() => apply.IsEnabled);
        var start = await library.LoadAsync();
        var profile = ModProfile.Capture("Original", start.Mods);
        var store = new ModProfileStore(library.StateDirectory);
        store.Save(profile);
        store.RememberApplied(start.Mods);
        var rejected = false;
        try { store.Save(profile with { Name = "original" }); }
        catch (InvalidOperationException) { rejected = true; }
        Check(rejected && store.Load().LastApplied!.Mods.SequenceEqual(profile.Mods), "Profile overwrite or snapshot protection failed.");
        var first = profile.Mods.First();
        var edited = profile with { Mods = [first with { Enabled = !first.Enabled, Priority = 88, FileSha256 = "changed" },
            first with { ModId = "no-longer-present" }] };
        var review = edited.Review(start, new HashSet<string>());
        Check(review.Changes.Any(m => m.Priority == 88) && review.Notes.Any(n => n.Contains("file changed")) &&
            review.Notes.Any(n => n.Contains("no longer")) && review.Notes.Any(n => n.Contains("added since")) &&
            edited.Review(start, new HashSet<string> { first.ModId }).Changes.All(s => s.ModId != first.ModId),
            "Profile review did not distinguish changed, added, missing and removed mods.");
        store.Save(edited, replace: true);
        Check(store.Load().Saved.Single().Mods.Count == 2, "Overwrite did not replace the named selection.");
        store.Save(profile, replace: true);
        Console.WriteLine("PASS: mod profiles protect snapshots and review changed, new, deleted and missing mods");

        await UntilAsync(() => !Control<Panel>(window, "BusyOverlay").IsVisible && apply.IsEnabled);
        var original = grid.SelectedItem;
        Invoke<object?>(window, "SetModGallery", true);
        window.UpdateLayout();
        Check(gallery.IsVisible && !grid.IsVisible && gallery.SelectedItem == original && gallery.Items.Count == grid.Items.Count,
            "Gallery lost the list selection or rows.");
        gallery.SelectedItem = gallery.Items[0];
        gallery.SelectedItems.Add(gallery.Items[1]);
        Check(grid.SelectedItems.Count == 2, "Gallery multi-selection did not reach the inspector.");
        Check(Control<Button>(window, "ModViewerButton").Visibility == Visibility.Collapsed,
            "A multi-selection offered to open a single mod.");
        search.Text = "UI pack";
        Check(gallery.Items.Count == grid.Items.Count && gallery.Items.Count == 2, "Gallery filtered differently from the list.");
        search.Clear();
        var row = gallery.Items.Cast<object>().First(item => Entry(item).ModId == first.ModId);
        gallery.SelectedItem = row;
        var clock = Stopwatch.StartNew();
        var task = Invoke<Task>(window, "SetModEnabledAsync", row, !first.Enabled);
        var immediate = clock.Elapsed.TotalMilliseconds;
        Check(Read<bool>(row, "Enabled") != first.Enabled, $"Missing feedback: {first.Name}, disk={first.Enabled}, originally={Entry(row).Enabled}, idle={apply.IsEnabled}, task={task.Status}.");
        Check(!apply.IsEnabled, "Apply stayed enabled during the write.");
        Check(!Control<Panel>(window, "BusyOverlay").IsVisible, "Saving blocked the library.");
        for (int n = 0; n < 10; ++n)
            Check(Invoke<Task>(window, "SetModEnabledAsync", row, n % 2 == 0 ? first.Enabled : !first.Enabled) == task,
                "A rapid selection change started a competing write.");
        await task;
        var changed = await library.LoadAsync();
        Check(changed.Mods.Single(m => m.ModId == first.ModId).Enabled != first.Enabled && apply.IsEnabled,
            "Burst did not persist the final checkbox value.");
        Console.WriteLine($"PASS: 11 rapid toggles: {immediate:F1} ms to first feedback, {clock.ElapsedMilliseconds} ms to settle");
        try
        {
            await library.SetSelectionAsync(start, [first]);
            throw new Exception("An obsolete selection replaced newer settings.");
        }
        catch (InvalidOperationException) { }
        await Invoke<Task>(window, "StageSelection", review.Changes, "Test selection");
        var restore = profile.Review(await library.LoadAsync(), new HashSet<string>());
        Check(restore.Changes.Any(s => s.ModId == first.ModId), "Profile did not change priority.");
        await Invoke<Task>(window, "StageSelection", restore.Changes, "Original");
        Check(ModProfile.Capture("Back", (await library.LoadAsync()).Mods).Mods.SequenceEqual(profile.Mods),
            "Restoring a profile changed other settings.");
        store.Delete(profile.Name);
        Check(store.Load().Saved.Count == 0 && store.Load().LastApplied != null, "Deleting a profile deleted the snapshot.");

        row = gallery.Items.Cast<object>().First(item => Entry(item).ModId == first.ModId);
        gallery.SelectedItem = row;
        var cover = Path.Combine(root, "test-cover.png");
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgra32, null,
            new byte[] { 75, 113, 229, 255 }, 4)));
        using (var output = File.Create(cover)) encoder.Save(output);
        var cached = new JpegBitmapEncoder();
        cached.Frames.Add(encoder.Frames[0]);
        using var jpeg = new MemoryStream();
        cached.Save(jpeg);
        await Invoke<Task>(window, "StoreRenderAsync", Entry(row), jpeg.ToArray(), CancellationToken.None);
        await UntilAsync(() => Read<string?>(row, "ArtworkSource") == "Rendered mesh");
        var cachePath = Invoke<string>(window, "RenderPath", Entry(row));
        Check(File.Exists(cachePath) && Invoke<string>(window, "RenderPath", Entry(row) with { FileSha256 = "other" }) != cachePath,
            "A changed mod would reuse a stale still.");
        await Invoke<Task>(window, "ChangeCoverAsync", row, cover);
        await UntilAsync(() => Read<bool>(row, "HasCover"), () => "The selected tile didn't load its local cover.");
        File.Delete(cover);
        var details = Control<TabControl>(window, "ModLibraryDetailTabs");
        var originalTab = details.SelectedIndex;
        details.SelectedItem = details.Items.OfType<TabItem>().First(t => t.Header?.ToString() == "Assets");
        window.UpdateLayout();
        if (shots != null) await WorkspaceChecks.CaptureAtAsync(window, shots, "mod-gallery.png", 1580, 900);
        var assets = Control<DataGrid>(window, "ModLibraryAssetsGrid");
        Check(assets.IsVisible && assets.Columns[0].ActualWidth >= 118 &&
            assets.Columns.Where(c => c.Visibility == Visibility.Visible).Sum(c => c.ActualWidth) <= assets.ActualWidth + 1,
            $"Assets columns overflowed at {assets.ActualWidth}.");
        await Invoke<Task>(window, "ChangeCoverAsync", row, null);
        await UntilAsync(() => Read<string?>(row, "ArtworkSource") == "Rendered mesh",
            () => "Removing the local cover did not restore the cached preview.");
        details.SelectedIndex = originalTab;
        Invoke<object?>(window, "SetModGallery", false);
        Check(grid.SelectedItem == row && grid.IsVisible, "Returning from gallery lost the selected mod.");
        Console.WriteLine("PASS: gallery selection, search, local cover, responsive Assets and profile round trip");
    }
}
