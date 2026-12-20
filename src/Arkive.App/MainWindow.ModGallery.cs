using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Arkive.App;

public partial class MainWindow
{
    // The grouped list owns selection, order, search and all existing row commands.
    // Project its visible rows into a flat snapshot for the virtualising tile panel.
    private bool _syncingModGallery;

    private void ModGallery_Click(object sender, RoutedEventArgs e)
    {
        SetModGallery(ModGalleryToggle.IsChecked == true);
        TrySaveSettings("mod view changed");
    }

    private void ShowModListForEdit()
    {
        if (ModGallery.Visibility != Visibility.Visible) return;
        SetModGallery(false);
        ModLibraryGrid.UpdateLayout();
    }

    private void SetModGallery(bool gallery)
    {
        ModGalleryToggle.IsChecked = gallery;
        ModGalleryToggle.Content = gallery ? "List" : "Gallery";
        ModGalleryToggle.Tag = FindResource(gallery ? "Library.List" : "Icon.grid");
        ModColumnsToggle.Visibility = ModLibraryGrid.Visibility = gallery ? Visibility.Collapsed : Visibility.Visible;
        ModGallery.Visibility = gallery ? Visibility.Visible : Visibility.Collapsed;
        ModGallery.ContextMenu = gallery ? ModLibraryRowMenu : null;
        RefreshModGallery();
        if (ModLibraryGrid.SelectedItem is { } row)
        {
            if (gallery) ModGallery.ScrollIntoView(row);
            else ModLibraryGrid.ScrollIntoView(row);
        }
    }

    private void RefreshModGallery()
    {
        _syncingModGallery = true;
        try
        {
            ModGallery.ItemsSource = ModGallery.Visibility == Visibility.Visible
                ? ModLibraryGrid.Items.OfType<ModLibraryRow>().ToArray() : null;
        }
        finally { _syncingModGallery = false; }
        SyncModGallerySelection();
    }

    private void SyncModGallerySelection()
    {
        if (_syncingModGallery || ModGallery?.ItemsSource is null) return;
        _syncingModGallery = true;
        try
        {
            ModGallery.SelectedItems.Clear();
            foreach (var item in ModLibraryGrid.SelectedItems)
                if (ModGallery.Items.Contains(item)) ModGallery.SelectedItems.Add(item);
        }
        finally { _syncingModGallery = false; }
    }

    private void ModGallery_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingModGallery || e.OriginalSource != ModGallery) return;
        _syncingModGallery = true;
        try
        {
            foreach (var row in e.RemovedItems) ModLibraryGrid.SelectedItems.Remove(row);
            foreach (var row in e.AddedItems) ModLibraryGrid.SelectedItems.Add(row);
        }
        finally { _syncingModGallery = false; }
    }

    private void ModGallery_RightClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source &&
            ItemsControl.ContainerFromElement(ModGallery, source) is ListBoxItem { IsSelected: false } tile)
            ModGallery.SelectedItem = tile.Content;
    }
}
