using System.Collections;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using Arkive.App;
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
        Check(grid.Columns.Count(c => c.Visibility == Visibility.Visible) == 5, "Unexpected default asset columns.");
        toggle.IsChecked = true;
        Click(toggle);
        Check(grid.Columns.Count == 9 && grid.Columns.All(c => c.Visibility == Visibility.Visible), "Technical view lost columns.");
        toggle.IsChecked = false;
        Click(toggle);
        Check(Results(window, "diagnostics").Any(s => s.Contains("Tools") && s.Contains("Diagnostics")) &&
              Results(window, "fixture_boss_sk").Any(s => s.StartsWith("Asset") && s.Contains("fixture_boss_sk")) &&
              Results(window, "missing asset").Any(s => s.Contains("Search the asset index")), "Global search lost a destination.");
        grid.SelectedIndex = 0;
        window.UpdateLayout();
        Check(Control<Button>(window, "AssetActionsButton").IsEnabled, "The asset inspector did not follow selection.");
        Console.WriteLine("PASS: workspace navigation, global tool and asset search, technical columns and asset inspector");
    }

    public static void Workshop(MainWindow window, string? screenshots)
    {
        Open(window, "Explore");
        window.UpdateLayout();
        var library = Control<DataGrid>(window, "LibraryGrid");
        var asset = library.Items.Cast<object>().First(item => item.ToString()!.Contains("fixture_boss_sk"));
        library.SelectedItem = asset;
        Click(Control<Button>(window, "FindInWorkshopButton"));
        var results = Control<DataGrid>(window, "WorkshopSearchResultsGrid");
        var width = window.Width;
        var height = window.Height;
        window.Width = window.MinWidth;
        window.Height = window.MinHeight;
        window.UpdateLayout();
        Check(results.IsVisible && ReferenceEquals(results.SelectedItem, asset), "Workshop lost the exact library export.");
        Check(results.ActualHeight >= 55 && Control<DataGrid>(window, "AuthoringAssetsGrid").ActualHeight >= 55,
            $"Tables became inaccessible at minimum size: results={results.ActualHeight}, assets={Control<DataGrid>(window, "AuthoringAssetsGrid").ActualHeight}.");
        var panes = Control<Grid>(window, "AuthoringPaneGrid");
        var preview = Control<Button>(window, "AuthoringPreviewChangesButton");
        var bottom = results.TranslatePoint(new Point(0, results.ActualHeight), preview).Y;
        Check(bottom <= 1 && results.TranslatePoint(new Point(0, results.ActualHeight), panes).Y <= panes.ActualHeight + 1,
            $"The Workshop footer clips the results by {bottom}px at minimum size.");
        var search = Control<TextBox>(window, "WorkshopSearchTextBox");
        var narrowWidth = search.ActualWidth;
        if (screenshots is not null) Capture(window, screenshots, "workshop-small.png");
        window.Width = width;
        window.Height = height;
        window.UpdateLayout();
        Check(search.ActualWidth > narrowWidth && search.ActualWidth > 220, "Workshop search did not grow with the window.");
        Check(Control<FrameworkElement>(window, "WorkspaceBanner").ActualHeight == 116, "Unexpected full-size header height.");
        if (screenshots is not null) Capture(window, screenshots, "workshop.png");
        Console.WriteLine("PASS: opening an exact asset in Workshop and retaining both tables at minimum size");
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
