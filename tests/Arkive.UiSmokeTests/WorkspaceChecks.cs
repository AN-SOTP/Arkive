using System.Collections;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Data;
using System.IO;
using System.Reflection;
using Arkive.App;
using Arkive.Core.GameData;
using Arkive.Core.Mods;
using Microsoft.Data.Sqlite;
using static Program;

internal static class WorkspaceChecks
{
    private static void Click(ButtonBase button)
    {
        Check(button.IsEnabled && button.IsVisible, $"Unavailable workspace action: {button.Content}");
        button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
    }

    public static void Open(MainWindow window, string workspace)
    {
        var tabs = Control<Panel>(window, "WorkspaceTabs").Children.OfType<Button>().ToArray();
        Check(tabs.Select(AutomationProperties.GetName).SequenceEqual(["Mods", "Workshop", "Explore", "Customise", "Tools"]),
            "The main workspaces are missing or out of order.");
        var target = tabs.Single(tab => AutomationProperties.GetName(tab) == workspace);
        Click(target);
        Check(tabs.Single(tab => tab.Tag as string == "Current") == target, $"Wrong current workspace: {workspace}");
    }

    private static string[] Results(MainWindow window, string query) =>
        Invoke<IEnumerable>(window, "SearchWorkspace", query).Cast<object>()
            .Select(item => (string)item.GetType().GetProperty("Text")!.GetValue(item)!).ToArray();

    public static void Explore(MainWindow window)
    {
        var grid = Control<DataGrid>(window, "LibraryGrid");
        var toggle = Control<CheckBox>(window, "TechnicalColumns");
        Check(grid.Columns.Count(c => c.Visibility == Visibility.Visible) == 4 &&
              grid.Columns[0].Header as string == "In-game name / object" && grid.Columns[1].Visibility == Visibility.Collapsed,
            "The default asset list should combine object and in-game names.");
        toggle.IsChecked = true;
        Click(toggle);
        Check(grid.Columns.Count == 9 && grid.Columns.All(c => c.Visibility == Visibility.Visible), "Technical view lost columns.");
        toggle.IsChecked = false;
        Click(toggle);
        Check(grid.Columns.Count(c => c.Visibility == Visibility.Visible) == 4 && grid.Columns[1].Visibility == Visibility.Collapsed,
            "Returning from technical view lost the combined asset layout.");
        Check(Results(window, "diagnostics").Any(s => s.Contains("Tools") && s.Contains("Diagnostics")) &&
              Results(window, "sounds").Any(s => s.StartsWith("Explore") && s.EndsWith("Sounds")) &&
              Results(window, "fixture_boss_sk").Any(s => s.StartsWith("Asset") && s.Contains("fixture_boss_sk")) &&
              Results(window, "missing asset").Any(s => s.Contains("Search the asset index")), "Global search lost a destination.");
        var linked = Control<CheckBox>(window, "LibraryLinkedOnlyCheckBox");
        var sort = Control<ComboBox>(window, "LibrarySortComboBox");
        var ranked = grid.Items.Cast<object>().ToArray();
        var boss = ranked.Single(item => item.ToString()!.Contains("fixture_boss_sk"));
        grid.SelectedItem = boss;
        var gallery = Control<ListBox>(window, "LibraryGallery");
        var galleryMode = Control<CheckBox>(window, "GalleryMode");
        Click(galleryMode);
        window.UpdateLayout();
        Check(gallery.IsVisible && !grid.IsVisible && ReferenceEquals(gallery.SelectedItem, boss)
              && ReferenceEquals(gallery.ContextMenu, grid.ContextMenu), "Gallery lost selection or asset actions.");
        gallery.SelectedIndex = (gallery.SelectedIndex + 1) % gallery.Items.Count;
        Check(ReferenceEquals(gallery.SelectedItem, grid.SelectedItem), "Gallery did not select the matching export.");
        gallery.SelectedItem = boss;
        var favourite = Control<MenuItem>(window, "LibraryStarMenu");
        favourite.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        var collection = Control<ComboBox>(window, "LibraryCollection");
        collection.SelectedIndex = 1;
        Check(grid.Items.Count == 1 && gallery.Items.Count == 1 && ReferenceEquals(gallery.SelectedItem, boss),
            "Favourites did not filter the current results in both views.");
        collection.SelectedIndex = 0;
        favourite.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Click(Control<CheckBox>(window, "ListMode"));
        window.UpdateLayout();
        Check(grid.IsVisible && !gallery.IsVisible && ReferenceEquals(grid.SelectedItem, boss) && grid.Items.Count == ranked.Length,
            "The original list was not restored after switching views.");
        sort.SelectedIndex = 2;
        Check(ReferenceEquals(grid.SelectedItem, boss) && grid.Items.Count == ranked.Length,
            "Changing the order lost the current export or reran the query.");
        linked.IsChecked = true;
        Click(linked);
        Check(grid.Items.Count == 1 && ReferenceEquals(grid.SelectedItem, boss),
            "Database-linked only did not filter the current rows in place.");
        linked.IsChecked = false;
        Click(linked);
        sort.SelectedIndex = 0;
        Check(ranked.SequenceEqual(grid.Items.Cast<object>(), ReferenceEqualityComparer.Instance),
            "Resetting the result view did not restore the same ranked rows.");
        grid.SelectedIndex = 0;
        window.UpdateLayout();
        Check(Control<Button>(window, "AssetActionsButton").IsEnabled, "The asset inspector did not follow selection.");
        Console.WriteLine("PASS: workspace navigation, global tool and asset search, technical columns and asset inspector");
    }

    public static async Task CheckReportNavigationAsync(MainWindow window)
    {
        var report = Control<Button>(window, "ReportProblemButton");
        var toggle = Control<Button>(window, "LibraryRailButton");
        var original = window.Width;
        window.UpdateLayout();
        Check(Control<Button>(window, "PackageActionsButton").ContextMenu.Items.OfType<MenuItem>()
            .Any(item => item.Header.ToString() == "Report a problem…" && item.IsEnabled),
            "Report a problem is missing from the header menu.");
        if (!toggle.IsVisible)
            Check(report.IsVisible && report.IsEnabled, "Report a problem is missing from the expanded navigation.");
        try
        {
            // The library starts with navigation tucked away on compact desktops, including CI.
            window.Width = 1024;
            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            window.UpdateLayout();
            Check(toggle.IsVisible && !report.IsVisible, "Compact library did not collapse navigation.");
            Click(toggle);
            window.UpdateLayout();
            Check(report.IsVisible && report.IsEnabled, "Report a problem is unreachable from compact navigation.");
            Click(toggle);
            window.UpdateLayout();
            Check(!report.IsVisible, "Compact navigation did not close.");
        }
        finally
        {
            window.Width = original;
            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            window.UpdateLayout();
        }
    }

    // Match the mockups' client dimensions independently of the Windows frame.
    public static async Task CaptureAtAsync(MainWindow window, string folder, string file, int width, int height)
    {
        var original = (window.Width, window.Height);
        var content = (FrameworkElement)window.Content;
        window.UpdateLayout();
        try
        {
            window.Width += width - content.ActualWidth;
            window.Height += height - content.ActualHeight;
            await window.Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);
            window.UpdateLayout();
            Capture(window, folder, file);
        }
        finally
        {
            (window.Width, window.Height) = original;
            await window.Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);
            window.UpdateLayout();
        }
    }

    public static async Task WorkshopAsync(MainWindow window, string? screenshots)
    {
        Open(window, "Explore");
        window.UpdateLayout();
        var library = Control<DataGrid>(window, "LibraryGrid");
        var asset = library.Items.Cast<object>().First(item => item.ToString()!.Contains("fixture_boss_sk"));
        library.SelectedItem = asset;
        window.UpdateLayout();
        var project = Control<ComboBox>(window, "LibraryProject");
        Check(project.SelectedItem is not null && ReferenceEquals(project.SelectedItem, Control<ComboBox>(window, "AuthoringModComboBox").SelectedItem)
              && Control<Button>(window, "LibraryAddAsset").IsEnabled && Control<Button>(window, "LibraryAddKit").IsVisible,
            "An editable library mesh did not offer the current draft and both add routes.");
        if (screenshots is not null) await CaptureAtAsync(window, screenshots, "add-to-project.png", 1440, 900);
        Click(Control<Button>(window, "FindInWorkshopButton"));
        var results = Control<DataGrid>(window, "WorkshopSearchResultsGrid");
        var width = window.Width;
        var height = window.Height;
        window.Width = window.MinWidth;
        window.Height = window.MinHeight;
        await window.Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);
        window.UpdateLayout();
        Check(results.IsVisible && ReferenceEquals(results.SelectedItem, asset), "Workshop lost the exact library export.");
        Check(results.ActualHeight >= 55 && Control<DataGrid>(window, "AuthoringAssetsGrid").ActualHeight >= 55,
            $"Tables became inaccessible at minimum size: results={results.ActualHeight}, assets={Control<DataGrid>(window, "AuthoringAssetsGrid").ActualHeight}.");
        var panes = Control<Grid>(window, "AuthoringPaneGrid");
        var preview = Control<Button>(window, "AuthoringPreviewChangesButton");
        var bottom = results.TranslatePoint(new Point(0, results.ActualHeight), preview).Y;
        Check(bottom <= 1 && results.TranslatePoint(new Point(0, results.ActualHeight), panes).Y <= panes.ActualHeight + 1,
            $"Workshop results at minimum size: bottom {bottom}px relative to preview, " +
            $"{results.TranslatePoint(new Point(0, results.ActualHeight), panes).Y}px in {panes.ActualHeight}px.");
        var search = Control<TextBox>(window, "WorkshopSearchTextBox");
        var narrowWidth = search.ActualWidth;
        var banner = Control<FrameworkElement>(window, "WorkspaceBanner");
        Check(banner.ActualHeight == 86, $"Unexpected compact header height: {banner.ActualHeight}.");
        if (screenshots is not null) Capture(window, screenshots, "workshop-small.png");
        Check(results.ItemContainerGenerator.ContainerFromIndex(0) is DataGridRow first &&
              first.TranslatePoint(new Point(0, first.ActualHeight), results).Y <= results.ActualHeight + 1,
            "The first search result is cut off at minimum size.");
        var client = (FrameworkElement)window.Content;
        var minHeight = client.MinHeight;
        // Keep the full-size layout under test even if Windows limits the outer window to a short desktop.
        client.MinHeight = 900;
        window.Width = width;
        window.Height = height;
        await window.Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);
        window.UpdateLayout();
        Check(search.ActualWidth > narrowWidth && search.ActualWidth > 220, "Workshop search did not grow with the window.");
        Check(banner.ActualHeight == 116, $"Unexpected full-size header height: {banner.ActualHeight} at {client.ActualHeight}.");
        client.MinHeight = minHeight;
        if (screenshots is not null) Capture(window, screenshots, "workshop.png");
        Console.WriteLine("PASS: opening an exact asset in Workshop and retaining both tables at minimum size");
    }

    public static async Task GameTablesAsync(string root)
    {
        var path = Path.Combine(root, "table-search.db");
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "CREATE TABLE Item (Id INTEGER PRIMARY KEY, Name TEXT, Grade INTEGER);" +
                                  "INSERT INTO Item VALUES (123, 'First', 3), (12, 'Second', 4);";
            command.ExecuteNonQuery();
        }
        var edit = new GameDataCellEdit("EFTable_Item.db", "Item",
            new Dictionary<string, System.Text.Json.JsonElement> { ["Id"] = GameDataValues.From(12) }, "Grade",
            GameDataValues.From(6), GameDataValues.From(4));
        var dialog = new GameDataWindow(new GameDataArchive(root, root, new LostArkProcessGuard()), "Test", false, true, [edit]);
        try
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var type = typeof(GameDataWindow);
            type.GetField("_database", flags)!.SetValue(dialog, edit.Database);
            type.GetField("_databasePath", flags)!.SetValue(dialog, path);
            ((ComboBox)dialog.FindName("TableBox")).Items.Add("Item");
            await (Task)type.GetMethod("ShowChangedRowAsync", flags)!.Invoke(dialog, [edit])!;
            var exact = (CheckBox)dialog.FindName("ExactKeyBox");
            var grid = (DataGrid)dialog.FindName("RowsGrid");
            Check(exact.IsEnabled && exact.IsChecked == true && grid.ItemsSource is DataView { Count: 1 } rows &&
                  (string)rows[0]["Name"] == "Second" && (string)rows[0]["Grade"] == "6",
                "Opening a changed row did not isolate its exact key and overlay the pending cell.");
            exact.IsChecked = false;
            await (Task)type.GetMethod("LoadRowsAsync", flags)!.Invoke(dialog, null)!;
            Check(grid.ItemsSource is DataView { Count: 2 }, "The broad table search lost partial matches.");
            Console.WriteLine("PASS: a changed game table row opens by exact key and retains pending edits");
        }
        finally { dialog.Close(); }
    }

    public static void Mods(MainWindow window, DataGrid grid)
    {
        var pages = Control<Panel>(window, "WorkspacePages").Children.OfType<Button>().ToArray();
        var columns = Control<CheckBox>(window, "ModColumnsToggle");
        columns.IsChecked = true;
        Click(columns);
        Check(grid.Columns.Count == 10 && grid.Columns.All(c => c.Visibility == Visibility.Visible), "Extra mod columns missing.");
        columns.IsChecked = false;
        Click(columns);
        var original = grid.Items.Cast<object>().ToArray();
        var order = Control<ComboBox>(window, "ModSort");
        order.SelectedIndex = 2;
        Check(grid.Items.Cast<object>().SequenceEqual(original.OrderBy(row => row.GetType().GetProperty("DisplayName")!.GetValue(row))),
            "Name order did not sort the mod list.");
        order.SelectedIndex = 1;
        Check(grid.Items.Cast<object>().SequenceEqual(original.OrderByDescending(row => row.GetType().GetProperty("Priority")!.GetValue(row))),
            "Priority order did not sort the mod list.");
        order.SelectedIndex = 0;
        Check(grid.Items.Cast<object>().SequenceEqual(original), "Library order did not restore the original mod list.");
        var total = grid.Items.Count;
        int Filter(string name)
        {
            var button = pages.Single(page => page.Content as string == name);
            Click(button);
            Check(button.Tag as string == "Current", "The selected filter was not highlighted: " + name);
            return grid.Items.Count;
        }
        var enabled = Filter("Enabled");
        var disabled = Filter("Disabled");
        Check(enabled + disabled == total && Filter("All mods") == total, "Mod filters hid or duplicated rows.");
        Check(Results(window, "sky").Any(s => s.StartsWith("Mod") && s.Contains("UI pack - sky")), "Global mod search missed a pack member.");
        Console.WriteLine("PASS: sidebar filters partition mods without changing the library; global search finds pack members");
    }
}
