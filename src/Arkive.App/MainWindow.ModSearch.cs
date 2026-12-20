using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using Arkive.Core.Discovery;
using Arkive.Core.Mods;

namespace Arkive.App;

public partial class MainWindow : Window
{
    /// <summary>Every mod in the library, including mods the search box hides. Read this, not the grid's items.</summary>
    private ModLibraryRow[] _modLibraryRows = [];

    private AssetQuery _modQuery = new(string.Empty);
    private string ModSearchText => ModLibrarySearchTextBox?.Text.Trim() ?? string.Empty;

    private string _modFilter = "All mods";
    private string? _packFilterId;

    private void SetModFilter(string filter, string? packId = null)
    {
        if (filter == _modFilter && packId is null) return;
        _modFilter = filter;
        _packFilterId = packId;
        ApplyModSearch();
        SyncWorkspace();
    }

    private void RevealMod(ModLibraryRow row)
    {
        if (ShowsInModSearch(row)) return;
        ClearModFilters();
        SetModFilter("All mods");
        if (!ShowsInModSearch(row)) ModLibrarySearchTextBox.Clear();
    }

    private static bool HasConflict(ModLibraryRow row) =>
        row.Enabled && (row.Status.TiedCount > 0 || row.Status.OverriddenCount > 0 ||
            row.Status.Assets.Any(asset => asset.Competitor is not null));

    private bool ShowsInModSearch(object item) =>
        item is ModLibraryRow row && (_modFilter switch
        {
            "Enabled" => row.Enabled,
            "Disabled" => !row.Enabled,
            "Conflicts" => HasConflict(row),
            "Pack" => row.Group.Pack?.PackId == _packFilterId,
            _ => true
        }) && MatchesMod(row, _modQuery);

    private void ModSort_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is not ComboBox { SelectedIndex: >= 0 } || ModLibraryGrid?.ItemsSource is not ListCollectionView view) return;
        if (view.IsEditingItem && !ModLibraryGrid.CommitEdit(DataGridEditingUnit.Row, true)) return;
        foreach (var column in ModLibraryGrid.Columns) column.SortDirection = null;
        ApplyModOrder(view);
        RefreshModGallery();
        if (ModLibraryGrid.SelectedItem is { } selected) ModLibraryGrid.ScrollIntoView(selected);
    }

    private void ApplyModOrder(ListCollectionView view)
    {
        using (view.DeferRefresh())
        {
            view.SortDescriptions.Clear();
            if (ModSort.SelectedIndex == 1)
                view.SortDescriptions.Add(new SortDescription(nameof(ModLibraryRow.Priority), ListSortDirection.Descending));
            if (ModSort.SelectedIndex is 1 or 2)
                view.SortDescriptions.Add(new SortDescription(nameof(ModLibraryRow.DisplayName), ListSortDirection.Ascending));
        }
    }

    // A manual column sort supersedes the preset. The grid still handles direction and Shift-click.
    private void ModLibraryGrid_Sorting(object sender, DataGridSortingEventArgs e) => ModSort.SelectedIndex = -1;

    private void ModLibrarySearchTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _modQuery = new AssetQuery(ModSearchText);
        ApplyModSearch();
    }

    private void ModLibrarySearchTextBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || ModLibrarySearchTextBox.Text.Length == 0) return;
        ModLibrarySearchTextBox.Clear();
        e.Handled = true;
    }

    private void ModLibrarySearchClearButton_Click(object sender, RoutedEventArgs e)
    {
        ModLibrarySearchTextBox.Clear();
        ModLibrarySearchTextBox.Focus();
    }

    private void ShowAllModChanges_Click(object sender, RoutedEventArgs e)
    {
        ClearModFilters();
        ModLibrarySearchTextBox.Clear();
        SetModFilter("All mods");
    }

    private void ApplyModSearch()
    {
        if (ModLibraryGrid?.ItemsSource is not ListCollectionView view) return;
        if (view.IsEditingItem) ModLibraryGrid.CommitEdit(DataGridEditingUnit.Row, true);
        if (view.IsEditingItem) return;
        view.Refresh();
        if (ModLibraryGrid.SelectedItem is null && view.Count > 0) ModLibraryGrid.SelectedItem = view.GetItemAt(0);
        RefreshModGallery();
        ShowModSearchCount(view.Count);
    }

    private void ShowModSearchCount(int shown)
    {
        var query = ModSearchText;
        ModLibrarySearchClearButton.IsEnabled = query.Length > 0;
        ModLibrarySearchClearButton.Visibility = query.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        var visible = ModLibraryGrid.Items.OfType<ModLibraryRow>();
        ModLibraryTotals.Text = $"{shown:N0} shown  ·  {visible.Count(row => row.Enabled):N0} enabled";
        var hidden = shown == _modLibraryRows.Length ? 0 :
            _modLibraryRows.Count(row => row.HasPendingChanges) - visible.Count(row => row.HasPendingChanges);
        ModHiddenChangesButton.Visibility = hidden > 0 ? Visibility.Visible : Visibility.Collapsed;
        ModHiddenChangesButton.Content = $"{hidden:N0} hidden {(hidden == 1 ? "mod has" : "mods have")} pending changes.";
        UpdateSelectionSummary();
        ModLibraryApplyButton.Content = hidden > 0 ? "Apply all changes" : "Apply changes";
        var label = ModFilterLabel;
        ModLibrarySearchCountText.Text = label.Length > 0 ? $"{label}  ·  {shown:N0} of {_modLibraryRows.Length:N0} mods" : query.Length == 0
            ? string.Empty
            : shown == 0
                ? string.Format("No mods match “{0}”.", query)
                : string.Format("Showing {0:N0} of {1:N0} mods.", shown, _modLibraryRows.Length);
    }
}
