using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using Arkive.Core.Discovery;

namespace Arkive.App;

public partial class MainWindow
{
    private sealed record SearchChoice(string Text, Action Open);

    private IEnumerable<SearchChoice> SearchWorkspace(string query)
    {
        foreach (var destination in _destinations.Where(d => AssetSearch.Matches(query, d.Label, d.Workspace, d.Section)))
            yield return new($"{destination.Workspace}   /   {destination.Label}", () => Navigate(destination));
        if (AssetSearch.Matches(query, "Settings theme density updates"))
            yield return new("Settings", () => AppearanceSettingsButton_Click(this, new RoutedEventArgs()));
        if (AssetSearch.Matches(query, "Index library setup game database"))
            yield return new("Explore   /   Library setup & database", OpenLibrarySetup);
        if (string.IsNullOrWhiteSpace(query)) yield break;
        foreach (var row in _modLibraryRows.Where(row =>
            AssetSearch.Matches(query, row.DisplayName, row.Author, row.Group?.Pack?.Name, row.FileName)).Take(30))
            yield return new($"Mod   /   {row.DisplayName}   ·   {row.Author}", () => SelectLibraryMod(row.Entry.ModId));
        foreach (var row in LibraryGrid.Items.OfType<LibraryAssetRow>().Where(row =>
            AssetSearch.Matches(query, row.ObjectName, row.PackageAlias, row.ClassName, row.InGameNames)).Take(15))
            yield return new($"Asset   /   {row.ObjectName}   ·   {row.PackageAlias}", () =>
            {
                MainTabControl.SelectedItem = LibraryTab;
                if (!LibraryGrid.Items.Contains(row)) { SearchIndex(row.ObjectName); return; }
                LibraryGrid.SelectedItem = row;
                LibraryGrid.ScrollIntoView(row);
            });
        yield return new($"Search the asset index for “{query}”", () => SearchIndex(query));
    }

    private void SelectLibraryMod(string id)
    {
        Navigate(_destinations.First(d => d.Page == ModLibraryTab));
        if (_modLibraryRows.FirstOrDefault(row => row.Entry.ModId == id) is not { } row) return;
        RevealMod(row);
        if (row.Group is { IsPack: true } group) group.IsExpanded = true;
        ModLibraryGrid.SelectedItem = row;
        ModLibraryGrid.ScrollIntoView(row);
    }

    private async void SearchIndex(string query)
    {
        MainTabControl.SelectedItem = LibraryTab;
        ResetLibraryFilters();
        LibrarySearchTextBox.Text = query;
        await ApplyLibraryFilterAsync("global search");
    }

    private void WorkspaceSearch_Click(object sender, RoutedEventArgs e)
    {
        if (!WorkspaceContent.IsEnabled || BusyOverlay.IsVisible) return;
        var query = new TextBox { Margin = new Thickness(0, 0, 0, 8) };
        var results = new ListBox { DisplayMemberPath = nameof(SearchChoice.Text), BorderThickness = new Thickness(0) };
        results.SetResourceReference(BackgroundProperty, "SurfaceBrush");
        results.SetResourceReference(ForegroundProperty, "TextPrimaryBrush");
        DockPanel.SetDock(query, Dock.Top);
        var dialog = new Window
        {
            Owner = this, Title = "Search Arkive — tools, mods and assets", Width = 570, Height = 430,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = Background, Foreground = Foreground,
            Content = new DockPanel { Margin = new Thickness(14), Children = { query, results } }
        };
        void Refresh()
        {
            results.ItemsSource = SearchWorkspace(query.Text.Trim()).ToArray();
            results.SelectedIndex = 0;
            if (results.SelectedItem is not null) results.ScrollIntoView(results.SelectedItem);
        }
        query.TextChanged += (_, _) => Refresh();
        dialog.Loaded += (_, _) => query.Focus();
        dialog.PreviewKeyDown += (_, key) =>
        {
            switch (key.Key)
            {
                case Key.Escape: dialog.DialogResult = false; break;
                case Key.Enter: dialog.DialogResult = true; break;
                case Key.Up or Key.Down when results.Items.Count > 0:
                    results.SelectedIndex = Math.Clamp(results.SelectedIndex + (key.Key == Key.Down ? 1 : -1), 0, results.Items.Count - 1);
                    results.ScrollIntoView(results.SelectedItem);
                    break;
                default: return;
            }
            key.Handled = true;
        };
        results.MouseDoubleClick += (_, mouse) =>
        {
            if (ItemsControl.ContainerFromElement(results, mouse.OriginalSource as DependencyObject) is ListBoxItem)
                dialog.DialogResult = true;
        };
        Refresh();
        if (dialog.ShowDialog() == true && results.SelectedItem is SearchChoice choice) choice.Open();
    }

    private void TechnicalColumns_Click(object sender, RoutedEventArgs e)
    {
        foreach (var column in LibraryGrid.Columns.Skip(5))
            column.Visibility = TechnicalColumns.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    }

    private void AssetActions_Click(object sender, RoutedEventArgs e)
    {
        var menu = LibraryGrid.ContextMenu;
        menu.PlacementTarget = (Button)sender;
        menu.Placement = PlacementMode.Bottom;
        menu.Closed += ResetPlacement;
        menu.IsOpen = true;

        void ResetPlacement(object? source, RoutedEventArgs args)
        {
            menu.Closed -= ResetPlacement;
            menu.ClearValue(ContextMenu.PlacementTargetProperty);
            menu.ClearValue(ContextMenu.PlacementProperty);
        }
    }

    private void FindInWorkshop_Click(object sender, RoutedEventArgs e)
    {
        if (LibraryGrid.SelectedItem is not LibraryAssetRow row || _workshopBusy || !CanSendToWorkshop(row)) return;
        MainTabControl.SelectedItem = WorkshopTab;
        AuthoringSearchExpander.IsExpanded = true;
        WorkshopSearchTextBox.Text = row.ObjectName;
        WorkshopKindComboBox.SelectedIndex = WorkshopKindComboBox.Items.Count - 1;
        WorkshopArchetypeComboBox.SelectedIndex = 0;
        WorkshopSearchResultsGrid.ItemsSource = new[] { row };
        WorkshopSearchResultsGrid.SelectedItem = row;
        WorkshopStatusText.Text = _authoringDraft is null
            ? "Choose or create a mod to add the selected library asset."
            : $"Selected from the library: {row.PackageAlias} · export {row.ExportIndex}.";
    }
}
