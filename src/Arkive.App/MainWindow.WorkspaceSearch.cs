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
        var parsed = new AssetQuery(query);
        foreach (var destination in _destinations.Where(d => parsed.Matches(d.Label, d.Workspace, d.Section)))
            yield return new($"{destination.Workspace}   /   {destination.Label}", () => Navigate(destination));
        if (parsed.Matches("Settings theme density updates"))
            yield return new("Settings", () => AppearanceSettingsButton_Click(this, new RoutedEventArgs()));
        if (parsed.Matches("Index library setup game database"))
            yield return new("Explore   /   Library setup & database", OpenLibrarySetup);
        if (string.IsNullOrWhiteSpace(query)) yield break;
        foreach (var row in _modLibraryRows.Where(row => MatchesMod(row, parsed)).Take(30))
            yield return new($"Mod   /   {row.DisplayName}   ·   {row.Author}", () => SelectLibraryMod(row.Entry.ModId));
        foreach (var row in LibraryGrid.Items.OfType<LibraryAssetRow>().Where(row =>
            parsed.Matches(row.ObjectName, row.PackageAlias, row.ClassName, row.InGameNames)).Take(15))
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
            Style = (Style)FindResource("ArkiveWindowStyle"),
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
        var technical = TechnicalColumns.IsChecked == true;
        LibraryNameColumn.Header = technical ? "In-game name" : "In-game name / object";
        LibraryNameColumn.CellTemplate = (DataTemplate)FindResource(technical ? "LibraryTechnicalName" : "LibraryIdentity");
        LibraryObjectColumn.Visibility = technical ? Visibility.Visible : Visibility.Collapsed;
        LibraryTypeColumn.Header = technical ? "Category" : "Type";
        LibraryTypeColumn.Binding = new System.Windows.Data.Binding(technical ? nameof(LibraryAssetRow.Category) : nameof(LibraryAssetRow.TypeTitle));
        LibraryPackageColumn.Header = technical ? "Decoded filename" : "Package";
        LibrarySizeColumn.Header = technical ? "Bytes" : "Size";
        LibrarySizeColumn.Binding = new System.Windows.Data.Binding(technical ? nameof(LibraryAssetRow.Size) : nameof(LibraryAssetRow.DisplaySize));
        foreach (var column in LibraryGrid.Columns.Skip(5))
            column.Visibility = LibraryObjectColumn.Visibility;
    }

    private void AssetActions_Click(object sender, RoutedEventArgs e)
        => OpenActionsMenu((Button)sender, LibraryGrid.ContextMenu);

    private static void OpenActionsMenu(Button anchor, ContextMenu menu)
    {
        menu.PlacementTarget = anchor;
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

    private void UpdateLibraryProjectActions()
    {
        if (LibraryAddAsset is null || AuthoringModComboBox is null) return;
        var row = LibraryGrid.SelectedItem as LibraryAssetRow;
        var editable = row is not null && CanSendToWorkshop(row);
        var mesh = editable && CanReconnoitreSkeletalMesh(row!.Kind, row.ClassName);
        var ready = editable && AuthoringModComboBox.IsEnabled && !_authoringLoading && !_modSetBusy &&
            _authoringDraft is not null && AuthoringModComboBox.SelectedItem is AuthoringChoice choice &&
            choice.Id == _authoringDraft.DraftId;
        LibraryAddAsset.IsEnabled = ready;
        LibraryAddKit.Visibility = mesh ? Visibility.Visible : Visibility.Collapsed;
        LibraryAddKit.IsEnabled = ready && _skeletalMeshAssetKitService is not null;
        LibraryProjectHint.Text = row is null ? "Select an asset to add to a working mod."
            : !editable ? "This asset cannot be added in Workshop."
            : _authoringDraft is null ? "Choose a mod or create one in Workshop."
            : mesh ? "Linked textures and materials start unchecked."
            : "Creates a working copy in the selected mod.";
    }

    private void LibraryAddAsset_Click(object sender, RoutedEventArgs e)
    {
        UpdateLibraryProjectActions();
        if (sender is not Button { IsEnabled: true } || !ReferenceEquals(LibraryProject.SelectedItem, AuthoringModComboBox.SelectedItem)
            || LibraryGrid.SelectedItem is not LibraryAssetRow row || !ShowInWorkshop(row)) return;
        WorkingFilter.Clear();
        // Use the same extraction, cancellation and progress as the Workshop buttons.
        if (sender == LibraryAddKit) WorkshopExtractAssetKitButton_Click(sender, e);
        else WorkshopBeginButton_Click(sender, e);
    }

    private void FindInWorkshop_Click(object sender, RoutedEventArgs e)
    {
        if (LibraryGrid.SelectedItem is LibraryAssetRow row) ShowInWorkshop(row);
    }

    private bool ShowInWorkshop(LibraryAssetRow row)
    {
        if (_workshopBusy || !CanSendToWorkshop(row)) return false;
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
        return ReferenceEquals(WorkshopSearchResultsGrid.SelectedItem, row);
    }
}
