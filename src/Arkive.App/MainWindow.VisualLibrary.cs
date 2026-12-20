using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Arkive.Core.Assets;

namespace Arkive.App;

public partial class MainWindow
{
    private long _libraryQuery;
    private GridLength _libraryLeft = new(1, GridUnitType.Star);
    private GridLength _libraryRight = new(.405, GridUnitType.Star);
    private bool _changingView;
    private bool _restoreLibraryPane;
    private readonly List<string> _recentAssets = [];
    private HashSet<string>? _starredAssets;
    private string LibraryStarsPath => Path.Combine(_projectRoot, "cache", "library-favourites.json");

    private void InitializeVisualLibrary()
    {
        _pictureTimer.Tick += LoadPictures;
        LibraryZoom.ValueChanged += (_, _) => SchedulePictures();
        WorkspaceContent.SizeChanged += LibraryWorkspace_SizeChanged;
        LibraryGallery.ContextMenu = LibraryGrid.ContextMenu;
        LibraryCollection.ToolTip = "Filter within these results. Recent includes previews opened this session.";
        LibraryWorkspace.IsVisibleChanged += (_, _) =>
        {
            if (LibraryWorkspace.IsVisible) LayoutLibrary();
            else
            {
                StopPictures();
                _libraryArtwork?.ReleaseSheet();
            }
        };
        LibraryWorkspace.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((_, e) =>
        {
            if (e.VerticalChange != 0) SchedulePictures();
        }));
        Closed += (_, _) => { StopPictures(); _relatedLookup?.Cancel(); };
    }

    private void LibraryWorkspace_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged || !LibraryWorkspace.IsVisible) return;
        LayoutLibrary();
    }

    private void UpdateLibraryRail()
    {
        bool compact = MainTabControl.SelectedItem == LibraryTab && ((FrameworkElement)Content).ActualWidth < 1160;
        if (compact == (LibraryRailButton.Visibility == Visibility.Visible)) return;
        LibraryRailButton.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
        NavigationRail.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
    }

    private void LibraryRail_Click(object sender, RoutedEventArgs e) =>
        NavigationRail.Visibility = NavigationRail.IsVisible ? Visibility.Collapsed : Visibility.Visible;

    private void LayoutLibrary()
    {
        var columns = LibraryWorkspace.ColumnDefinitions;
        bool open = LibraryPane.IsChecked == true;
        bool compact = WorkspaceContent.ActualWidth < 980 || LibraryRailButton.Visibility == Visibility.Visible;
        Grid.SetColumnSpan(LibraryOptions, compact ? 3 : 1);
        Grid.SetRow(LibraryInspector, compact ? 1 : 0);
        Grid.SetRowSpan(LibraryInspector, compact ? 1 : 2);
        Grid.SetRow(LibrarySplit, compact ? 1 : 0);
        Grid.SetRowSpan(LibrarySplit, compact ? 1 : 2);
        columns[0].MinWidth = compact ? 300 : 680;
        columns[2].MinWidth = open ? compact ? Math.Clamp(WorkspaceContent.ActualWidth * .39, 306, 410) : 285 : 0;
        LibraryInspector.Visibility = LibrarySplit.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        SchedulePictures();
    }

    private void SetLibraryInspector(bool open)
    {
        var columns = LibraryWorkspace.ColumnDefinitions;
        if (!open && columns[2].Width.Value > 0)
        {
            _libraryLeft = columns[0].Width;
            _libraryRight = columns[2].Width;
        }
        LibraryPane.IsChecked = open;
        columns[0].Width = open ? _libraryLeft : new(1, GridUnitType.Star);
        columns[1].Width = new(open ? 7 : 0);
        columns[2].Width = open ? _libraryRight : new(0);
        LayoutLibrary();
    }

    private void LibraryPane_Click(object sender, RoutedEventArgs e) =>
        SetLibraryInspector(sender == LibraryPane ? LibraryPane.IsChecked == true : LibraryPane.IsChecked != true);

    private void CloseLibraryInspector_Click(object sender, RoutedEventArgs e) => SetLibraryInspector(false);

    private void LibraryInspector_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        RefreshInspector();
        UpdatePictureSize();
    }

    private void UpdatePictureSize()
    {
        var width = LibraryInspector.ActualWidth;
        LibraryPreviewFrame.Height = Math.Clamp((width - 38) * (width >= 528 ? .85 : .68), 130,
            Math.Max(160, LibraryInspector.ActualHeight - 290));
    }

    private void RefreshInspector()
    {
        var row = LibraryGrid.SelectedItem as LibraryAssetRow;
        bool shared = row is not null && LibraryLooksTab.Visibility == Visibility.Visible;
        bool compact = LibraryInspector.ActualHeight is > 0 and < 490;
        bool material = row?.Kind == AssetKind.Material;
        ArrangeLibrarySections(!shared && !compact && LibraryInspector.ActualWidth >= 528);
        LibraryHeading.Visibility = compact && shared ? Visibility.Collapsed : Visibility.Visible;
        LibraryInspectorName.Text = shared || material || row?.Kind == AssetKind.Texture
            ? row!.ObjectName : row?.Title ?? "Select a result";
        LibraryInspectorDetail.Text = shared || material || row?.Kind == AssetKind.Texture
            ? $"{row!.ClassName} / {row.PackageAlias}" : row?.InspectorSubtitle;
        LibraryPreviewFrame.Visibility = row is null || shared && compact || material ? Visibility.Collapsed : Visibility.Visible;
        LibraryNoPreview.Visibility = material ? Visibility.Visible : Visibility.Collapsed;
        LibraryPreviewButton.Visibility = material ? Visibility.Collapsed : Visibility.Visible;
        LibraryLookScroll.MaxHeight = compact ? 127 : 270;
        int order = compact && shared ? 1 : 0;
        if (LibraryCommandArea.Children.IndexOf(LibraryCommands) != order)
        {
            LibraryCommandArea.Children.Remove(LibraryCommands);
            LibraryCommandArea.Children.Insert(order, LibraryCommands);
        }
        bool wide = LibraryInspector.ActualWidth >= 528 && !(compact && shared);
        static void Place(Button button, int row, int column, int span)
        {
            Grid.SetRow(button, row);
            Grid.SetColumn(button, column);
            Grid.SetColumnSpan(button, span);
        }
        int span = wide ? 1 : 2;
        Place(LibraryPreviewButton, 0, 0, span);
        Place(LibraryInspectButton, 0, material ? 0 : span, material ? 2 : span);
        Place(ExportLibraryAsset, wide || material ? 0 : 1, wide || material ? 2 : 0, span);
        Place(AssetActionsButton, wide ? 0 : 1, wide ? 3 : material ? 0 : 2, material && !wide ? 4 : span);
        if (material) LibraryInspectButton.SetResourceReference(StyleProperty, "PrimaryButtonStyle");
        else LibraryInspectButton.ClearValue(StyleProperty);
        LibraryAddButtons.Orientation = LibraryInspector.ActualWidth < 365 ? Orientation.Vertical : Orientation.Horizontal;
    }

    private void ArrangeLibrarySections(bool wide)
    {
        if (wide == (LibraryDisclosures.Visibility == Visibility.Visible)) return;
        LibraryDisclosures.Visibility = wide ? Visibility.Visible : Visibility.Collapsed;
        LibraryInfo.Visibility = wide ? Visibility.Collapsed : Visibility.Visible;
        void Move(TabItem tab, Expander expander)
        {
            if (wide)
            {
                var content = tab.Content;
                tab.Content = null;
                expander.Content = content;
            }
            else
            {
                var content = expander.Content;
                expander.Content = null;
                tab.Content = content;
            }
        }
        Move(LibraryDetailsTab, LibraryWideDetails);
        Move(LibraryRelatedTab, LibraryWideRelated);
        if (wide)
        {
            LibraryInspectorStack.Children.Remove(LibraryProjectSection);
            LibraryWideProject.Content = LibraryProjectSection;
        }
        else
        {
            LibraryWideProject.Content = null;
            LibraryInspectorStack.Children.Add(LibraryProjectSection);
        }
    }

    private void LibraryWideRelated_Expanded(object sender, RoutedEventArgs e)
    {
        if (LibraryRelatedTab.IsSelected) LoadLibraryRelated();
        else LibraryRelatedTab.IsSelected = true;
    }

    private void EnlargeLibrary_Click(object sender, RoutedEventArgs e)
    {
        if (LibraryInspectorImage.Content is not LibraryPicture { Image: { } image } picture) return;
        var still = new Window
        {
            Owner = this,
            Title = $"{LibraryInspectorName.Text} · {picture.Source}",
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Width = Math.Min(ActualWidth * .8, 1024),
            Height = Math.Min(ActualHeight * .8, 820),
            Background = LibraryPreviewFrame.Background ?? Background,
            Content = new Image { Source = image, Stretch = System.Windows.Media.Stretch.Uniform }
        };
        still.KeyDown += (_, key) => { if (key.Key == Key.Escape) still.Close(); };
        still.SourceInitialized += (_, _) => AppearanceManager.ApplyWindowChrome(still, _effectiveAppearanceTheme);
        still.ShowDialog();
    }

    private void LibraryView_Click(object sender, RoutedEventArgs e)
    {
        var selection = LibraryGrid.SelectedItem;
        bool gallery = sender == GalleryMode;
        bool technical = sender == TechnicalColumns && TechnicalColumns.IsChecked == true;
        bool wasTechnical = LibraryObjectColumn.Visibility == Visibility.Visible;
        _changingView = true;
        try
        {
            StopPictures();
            ListMode.IsChecked = !gallery && !technical;
            GalleryMode.IsChecked = gallery;
            TechnicalColumns.IsChecked = technical;
            if (wasTechnical != technical) SetTechnicalColumns(technical);
            LibraryGrid.Visibility = gallery ? Visibility.Collapsed : Visibility.Visible;
            LibraryTiles.Visibility = gallery ? Visibility.Visible : Visibility.Collapsed;
            LibraryGallery.ItemsSource = gallery ? LibraryGrid.Items : null;
            if (gallery) LibraryGallery.SelectedItem = selection;
            if (technical)
            {
                _restoreLibraryPane = LibraryPane.IsChecked == true;
                SetLibraryInspector(false);
            }
            else if (wasTechnical && _restoreLibraryPane) SetLibraryInspector(true);
            if (selection != null)
            {
                if (gallery) LibraryGallery.ScrollIntoView(selection);
                else LibraryGrid.ScrollIntoView(selection);
            }
            UpdateLibraryLegend();
            SchedulePictures();
        }
        finally { _changingView = false; }
    }

    private void UpdateLibraryLegend()
    {
        if (LibraryTiles.Visibility != Visibility.Visible) return;
        var kind = (LibraryKindComboBox.SelectedItem as ComboBoxItem)?.Tag as string;
        LibraryGallery.Tag = kind == "Texture" ? "Textures" :
            kind == "SkeletalMesh" || LibrarySearchScopeComboBox.SelectedIndex == 1 ? "Names" : "Mixed";
        LibraryArtTitle.Text = kind switch
        {
            "Texture" => "Texture previews",
            "SkeletalMesh" => "Inventory icons",
            null or "" => "Mixed assets",
            _ => "Asset gallery"
        };
        LibraryArtHint.Text = string.IsNullOrEmpty(kind) ? "Source shown on each tile" :
            $"{(LibraryKindComboBox.SelectedItem as ComboBoxItem)?.Content} / {(LibraryArchetypeComboBox.SelectedItem as ComboBoxItem)?.Content}";
    }

    private void LibraryGallery_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_changingView && LibraryGallery.SelectedItem is LibraryAssetRow row && !ReferenceEquals(row, LibraryGrid.SelectedItem))
            LibraryGrid.SelectedItem = row;
    }

    private void LibraryGallery_RightClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject target &&
            ItemsControl.ContainerFromElement(LibraryGallery, target) is ListBoxItem item)
            item.IsSelected = true;
    }

    private void LibraryGallery_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && LibraryPreviewButton.IsEnabled)
        {
            LibraryPreviewButton_Click(sender, e);
            e.Handled = true;
        }
    }

    private void LibrarySelectionChanged()
    {
        var row = LibraryGrid.SelectedItem as LibraryAssetRow;
        if (GalleryMode.IsChecked == true && !ReferenceEquals(LibraryGallery.SelectedItem, row))
        {
            LibraryGallery.SelectedItem = row;
            if (row is not null) LibraryGallery.ScrollIntoView(row);
        }
        UpdatePictureSize();
        LibraryPreviewButton.Content = row switch
        {
            null => "Preview",
            _ when IsLibrarySoundRow(row) => "Listen",
            _ when IsParticleRow(row) => "Preview effect",
            _ when CanViewTexture(row.Kind) => "Preview texture",
            _ when CanPreviewInArkive(row.Kind) => "Preview in 3D",
            _ => "Preview"
        };
        _relatedLookup?.Cancel();
        LibraryWideRelated.IsExpanded = false;
        LibraryInfo.SelectedItem = LibraryDetailsTab;
        LibraryRelated.ItemsSource = null;
        UpdateAppearances();
        SchedulePictures();
    }

    private void UpdateAppearances()
    {
        var looks = LibraryGrid.SelectedItem is LibraryAssetRow row ? _libraryArtwork?.Looks(row) : null;
        if (looks is { Length: > 1 })
        {
            if (LibraryLooks.ItemsSource is LibraryLook[] previous && previous.SequenceEqual(looks)) { RefreshInspector(); return; }
            LibraryLooks.ItemsSource = looks;
            LibraryLooksTab.Header = $"Appearances {looks.Length}";
            LibraryLooksTab.Visibility = Visibility.Visible;
            if (LibraryDetailsTab.IsSelected) LibraryLooksTab.IsSelected = true;
        }
        else
        {
            LibraryLooks.ItemsSource = null;
            LibraryLooksTab.Visibility = Visibility.Collapsed;
            if (LibraryLooksTab.IsSelected) LibraryDetailsTab.IsSelected = true;
        }
        RefreshInspector();
    }

    private CancellationTokenSource? _relatedLookup;

    private void LibraryInfo_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (e.Source == LibraryInfo) LoadLibraryRelated();
    }

    private async void LoadLibraryRelated()
    {
        _relatedLookup?.Cancel();
        if (LibraryRelatedTab?.IsSelected != true || LibraryGrid?.SelectedItem is not LibraryAssetRow row) return;
        var entities = row.GameMetadata.Select(x => (x.EntityType, x.EntityId)).ToHashSet();
        var candidates = LibraryGrid.Items.OfType<LibraryAssetRow>();
        var related = candidates.Where(x => x != row &&
            x.GameMetadata.Any(m => entities.Contains((m.EntityType, m.EntityId)))).Take(12).ToArray();
        LibraryRelatedHint.Text = related.Length > 0 ? "SHARED GAME LINKS IN RESULTS" : "NO SHARED GAME LINKS IN RESULTS";
        LibraryRelated.ItemsSource = related;
        if (row.Kind != AssetKind.Material || row.ClassName != "MaterialInstanceConstant") return;

        using var lookup = new CancellationTokenSource();
        _relatedLookup = lookup;
        try
        {
            var report = await _materialReconnaissanceService.InspectAsync(new(row.SourcePath,
                row.PackageAlias, row.ExportIndex, row.Kind, row.ClassName, row.ObjectName, row.SerialOffset, row.SerialSize), lookup.Token);
            if (lookup.IsCancellationRequested || report.NativeExportIndex != row.ExportIndex + 1) return;
            var references = report.TextureParameters.Where(p => p.ObjectReference > 0)
                .Select(p => p.ObjectReference).ToHashSet();
            var textures = candidates.Where(x => x.SourcePath == row.SourcePath && x.Kind == AssetKind.Texture &&
                references.Contains(x.ExportIndex + 1)).ToArray();
            if (textures.Length == 0) return;
            LibraryRelatedHint.Text = "LINKED TEXTURES IN RESULTS";
            LibraryRelated.ItemsSource = textures;
        }
        catch (OperationCanceledException) when (lookup.IsCancellationRequested) { }
        catch (Exception ex) { Log($"Library material links: {ex.Message}"); }
        finally { if (_relatedLookup == lookup) _relatedLookup = null; }
    }

    private void LibraryRelated_Click(object sender, RoutedEventArgs e)
    {
        if (((Button)sender).DataContext is not LibraryAssetRow row) return;
        LibraryGrid.SelectedItem = row;
        LibraryGrid.ScrollIntoView(row);
    }

    private void LibraryLook_Click(object sender, RoutedEventArgs e)
    {
        if (((Button)sender).DataContext is LibraryLook look) SearchIndex(look.Name);
    }

    private HashSet<string> StarredAssets
    {
        get
        {
            if (_starredAssets is not null) return _starredAssets;
            try
            {
                if (File.Exists(LibraryStarsPath))
                    _starredAssets = JsonSerializer.Deserialize<HashSet<string>>(File.ReadAllText(LibraryStarsPath));
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                Log($"Library favourites unavailable: {ex.Message}");
            }
            return _starredAssets ??= [];
        }
    }

    private void LibraryMenu_Opened(object sender, RoutedEventArgs e)
    {
        LibraryPreviewMenu.Header = LibraryPreviewButton.Content;
        LibraryPreviewMenu.IsEnabled = LibraryPreviewButton.IsEnabled;
        LibraryPaneMenu.Header = LibraryPane.IsChecked == true ? "Hide inspector" : "Show inspector";
        LibraryStarMenu.IsEnabled = LibraryGrid.SelectedItem != null;
        LibraryStarMenu.Header = LibraryGrid.SelectedItem is LibraryAssetRow row && StarredAssets.Contains(row.Identity)
            ? "Remove from favourites" : "Add to favourites";
    }

    private void LibraryStar_Loaded(object sender, RoutedEventArgs e) => RefreshStar((CheckBox)sender);
    private void LibraryStar_Changed(object sender, DependencyPropertyChangedEventArgs e) => RefreshStar((CheckBox)sender);

    private void RefreshStar(CheckBox button) =>
        button.IsChecked = button.DataContext is LibraryAssetRow row && StarredAssets.Contains(row.Identity);

    private void LibraryStar_Click(object sender, RoutedEventArgs e)
    {
        if ((sender is CheckBox check ? check.DataContext : LibraryGrid.SelectedItem) is not LibraryAssetRow row) return;
        if (!StarredAssets.Remove(row.Identity)) StarredAssets.Add(row.Identity);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LibraryStarsPath)!);
            File.WriteAllText(LibraryStarsPath + ".tmp", JsonSerializer.Serialize(StarredAssets));
            File.Move(LibraryStarsPath + ".tmp", LibraryStarsPath, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusText.Text = $"Could not save favourites: {ex.Message}";
        }
        if (LibraryCollection.SelectedIndex == 1) LibraryGrid.Items.Refresh();
        else if (sender == LibraryStarMenu && GalleryMode.IsChecked == true) LibraryGallery.Items.Refresh();
    }

    private void RememberLibraryOpen(LibraryAssetRow row)
    {
        _recentAssets.Remove(row.Identity);
        _recentAssets.Insert(0, row.Identity);
        if (_recentAssets.Count > 100) _recentAssets.RemoveAt(100);
    }

    private void LibraryCloseFacets_Click(object sender, RoutedEventArgs e) => LibraryDiscoveryExpander.IsExpanded = false;

    private void LibraryCollection_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (LibraryGrid is null) return;
        LibraryGrid.Items.Filter = LibraryCollection.SelectedIndex switch
        {
            1 => item => item is LibraryAssetRow row && StarredAssets.Contains(row.Identity),
            2 => item => item is LibraryAssetRow row && _recentAssets.Contains(row.Identity),
            _ => null
        };
    }
}
