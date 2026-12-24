using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Arkive.App;

public partial class MainWindow
{
    private sealed record Destination(string Workspace, string Section, string Label, TabItem Page, string? Advanced = null);
    private readonly List<Destination> _destinations = [];
    private string? _workspace;
    private readonly StackPanel _packLinks = new();

    private void InitializeWorkspaces()
    {
        _destinations.AddRange([
            new("Mods", "Library", "All mods", ModLibraryTab),
            new("Mods", "Manage", "Conflicts & dependencies", ModConflictDependencyTab, "ModDependencies"),
            new("Mods", "Manage", "Mod sets", ModSetsTab, "ModSets"),
            new("Workshop", "Projects", "Edit mods", WorkshopTab),
            new("Workshop", "Projects", "Create mod", CreateModTab),
            new("Workshop", "Authoring", "Character Studio", CharacterStudioTab),
            new("Workshop", "Authoring", "Simple upscale", BodyProportionsTab),
            new("Workshop", "Authoring", "Outfit swap", OutfitSwapTab),
            new("Workshop", "Authoring", "Materials", MaterialEditorTab, "Materials"),
            new("Workshop", "Authoring", "Static meshes", StaticMeshTab, "StaticMeshes"),
            new("Explore", "Catalogue", "Asset library", LibraryTab),
            new("Explore", "Catalogue", "Characters & NPCs", EntityBrowserTab, "Entities"),
            new("Explore", "Catalogue", "Boss attacks", BossAttacksTab),
            new("Explore", "Catalogue", "Animations", AnimationsTab),
            new("Explore", "Catalogue", "Music", MusicTab),
            new("Explore", "Catalogue", "Sounds", SoundsTab),
            new("Explore", "Inspection", "Package assets", AssetsTab, "Assets"),
            new("Explore", "Inspection", "Relationships", RelationshipsTab, "Relationships"),
            new("Explore", "Inspection", "Baselines", BaselinesTab, "Baselines"),
            new("Explore", "Inspection", "Exports", ExportsTab, "Exports"),
            new("Customise", "Game interface", "Tweaks", TweaksTab),
            new("Customise", "Game interface", "Login screen", LoginScreenTab),
            new("Customise", "Game interface", "Fonts", FontsTab),
            new("Customise", "Game interface", "Language", LanguageTab),
            new("Tools", "Maintenance", "Game update safety", ClientUpdateSafetyTab, "GameSafety"),
            new("Tools", "Maintenance", "Index status", IndexStatusTab, "IndexStatus"),
            new("Tools", "Maintenance", "Diagnostics", DiagnosticsTab, "Diagnostics"),
            new("Tools", "Advanced", "Package projects", GuidedPackageProjectsTab, "PackageProjects"),
            new("Tools", "Advanced", "Compressed chunks", CompressedChunksTab, "CompressedChunks"),
            new("Tools", "Advanced", "Texture recon", TextureReconTab, "TextureRecon"),
            new("Tools", "Advanced", "Mesh recon", SkeletalMeshReconTab, "MeshRecon"),
            new("Tools", "Advanced", "Legacy mesh bundles", LegacyMeshBundlesTab, "LegacyBundles"),
        ]);
        foreach (var destination in _destinations.DistinctBy(d => d.Workspace))
        {
            var name = destination.Workspace;
            var button = new Button { Content = name, Style = (Style)FindResource("WorkspaceButton"), DataContext = destination };
            SetNavigationIcon(button, name);
            System.Windows.Automation.AutomationProperties.SetName(button, name);
            button.Click += (_, _) => Navigate(destination);
            WorkspaceTabs.Children.Add(button);
        }
        // Preserve each header's original text for sorting, automation and technical view.
        var caption = (DataTemplate)FindResource("WorkspaceColumnCaption");
        foreach (var table in new[] { ModLibraryGrid, AuthoringAssetsGrid, LibraryGrid, WorkshopSearchResultsGrid })
            foreach (var column in table.Columns)
                column.HeaderTemplate = caption;

        CompactToggle.IsChecked = _compactDensity;
        MainTabControl.SelectionChanged += SyncNavigation;
        ModifiedUpksInnerTabControl.SelectionChanged += SyncNavigation;
        BusyOverlay.IsVisibleChanged += UpdateNavigationEnabled;
        WorkspaceContent.IsEnabledChanged += UpdateNavigationEnabled;
        SizeChanged += (_, _) => UpdateWorkspaceWidth();
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.K || Keyboard.Modifiers != ModifierKeys.Control) return;
            e.Handled = true;
            if (!e.IsRepeat) WorkspaceSearch_Click(this, e);
        };
        UpdateWorkspaceWidth();
        SyncWorkspace();
    }

    private void UpdateNavigationEnabled(object sender, DependencyPropertyChangedEventArgs e) =>
        WorkspaceTabs.IsEnabled = WorkspacePages.IsEnabled = ModRailTools.IsEnabled =
            WorkspaceContent.IsEnabled && !BusyOverlay.IsVisible;

    private void UpdateWorkspaceWidth()
    {
        var client = (FrameworkElement)Content;
        NavigationRail.Width = Math.Clamp(Math.Round(client.ActualWidth * 0.14), 182, 215);
        UpdateLibraryRail();
        // Keep the taller artwork on desktop, but return space to the tables on short displays.
        WorkspaceBanner.Height = Math.Clamp(Math.Round(86 + (client.ActualHeight - 768) / 3), 86, 116);
        foreach (Button tab in WorkspaceTabs.Children)
            tab.Height = client.ActualHeight < 800 ? 42 : 48;
        LibraryOptions.MaxHeight = Math.Max(160, ActualHeight - 342);
        BannerArtworkSurface.Width = Math.Clamp(ActualWidth * 0.47, 420, 655);
        SetBannerCrop(_activeBannerArtwork);
    }

    private void Navigate(Destination destination)
    {
        if (!WorkspaceContent.IsEnabled) return;
        if (destination.Advanced is not null)
            AdvancedNavigationMenuItem_Click(new MenuItem { Tag = destination.Advanced }, new RoutedEventArgs());
        else if (destination.Page == ModLibraryTab)
        {
            MainTabControl.SelectedItem = ModifiedUpksTab;
            ModifiedUpksInnerTabControl.SelectedItem = ModLibraryTab;
            SetModFilter("All mods");
        }
        else MainTabControl.SelectedItem = destination.Page;
    }

    private void SyncNavigation(object sender, SelectionChangedEventArgs e)
    {
        if (ReferenceEquals(e.Source, sender)) SyncWorkspace();
    }

    private void SyncWorkspace()
    {
        var page = MainTabControl.SelectedItem == ModifiedUpksTab
            ? ModifiedUpksInnerTabControl.SelectedItem : MainTabControl.SelectedItem;
        var current = _destinations.FirstOrDefault(d => d.Page == page) ?? _destinations.First(d => d.Page == ModLibraryTab);
        UpdateLibraryRail();
        if (_workspace != current.Workspace)
        {
            _workspace = current.Workspace;
            foreach (Button tab in WorkspaceTabs.Children)
                tab.Tag = ((Destination)tab.DataContext).Workspace == _workspace ? "Current" : null;
            WorkspacePages.Children.Clear();
            foreach (var section in _destinations.Where(d => d.Workspace == _workspace).GroupBy(d => d.Section))
            {
                AddHeading(section.Key);
                foreach (var d in section)
                {
                    AddPage(d.Label, () => Navigate(d), d);
                    if (d.Page != ModLibraryTab) continue;
                    foreach (var filter in new[] { "Enabled", "Disabled", "Conflicts" })
                        AddPage(filter, () =>
                        {
                            MainTabControl.SelectedItem = ModifiedUpksTab;
                            ModifiedUpksInnerTabControl.SelectedItem = ModLibraryTab;
                            SetModFilter(filter);
                        }, d);
                    WorkspacePages.Children.Add(_packLinks);
                }
            }
            ModRailTools.Visibility = _workspace == "Mods" ? Visibility.Visible : Visibility.Collapsed;
            UpdateFilterCounts();
            AddHeading("Shortcuts");
            switch (_workspace)
            {
                case "Explore":
                    AddPage("Open package…", () => OpenPackage_Click(this, new RoutedEventArgs()));
                    AddPage("Library setup", OpenLibrarySetup);
                    break;
                case "Workshop":
                    AddAction(ModLibraryGameTablesButton);
                    AddAction(AuthoringRecolourButton);
                    break;
                case "Customise":
                    AddPage("Library setup", OpenLibrarySetup);
                    break;
                case "Tools":
                    AddPage("Index & game database", OpenLibrarySetup);
                    AddPage("Session logs", () => OpenLogsButton_Click(this, new RoutedEventArgs()));
                    break;
            }
        }
        foreach (var button in WorkspacePages.Children.OfType<Button>())
            button.Tag = ReferenceEquals(button.DataContext, current) && (current.Page != ModLibraryTab ||
                (string)button.Content == _modFilter) ? "Current" : null;
        foreach (var button in _packLinks.Children.OfType<Button>())
            button.Tag = current.Page == ModLibraryTab && (string)button.DataContext == _packFilterId ? "Current" : null;
    }

    private void AddHeading(string text) => AddRailSection(WorkspacePages, text);

    private void AddRailSection(Panel panel, string text)
    {
        var first = panel == WorkspacePages && panel.Children.Count == 0;
        if (!first)
        {
            var divider = new Border { Height = 1, Margin = new Thickness(0, 9, 0, 0) };
            divider.SetResourceReference(Border.BackgroundProperty, "BorderBrush");
            panel.Children.Add(divider);
        }
        panel.Children.Add(new TextBlock
        {
            Text = text.ToUpperInvariant(), Style = (Style)FindResource("SectionLabel"),
            Margin = new Thickness(10, first ? 19 : 13, 0, 8)
        });
    }

    private Button AddPage(string label, Action action, Destination? destination = null)
    {
        var button = new Button
        {
            Content = label, Style = (Style)FindResource("RailButton"), DataContext = destination, ToolTip = label
        };
        SetNavigationIcon(button, label switch
        {
            "All mods" or "Game tables…" or "Index status" => "grid",
            "Enabled" => "on",
            "Disabled" => "off",
            "Conflicts" or "Conflicts & dependencies" => "alert",
            "Mod sets" or "Package projects" or "Open package…" => "folder",
            "Edit mods" or "Recolour…" => "Workshop",
            "Create mod" => "plus",
            "Simple upscale" or "Login screen" or "Texture recon" => "image",
            "Static meshes" or "Mesh recon" or "Package assets" => "Explore",
            "Asset library" => "search",
            "Boss attacks" => "commander",
            "Animations" => "play",
            "Exports" => "down",
            "Tweaks" => "Customise",
            "Relationships" => "relationships",
            "Sounds" => "sound",
            "Music" => "music",
            "Fonts" => "text",
            "Language" => "language",
            "Game update safety" => "shield",
            "Library setup" or "Index & game database" => "settings",
            _ => "file"
        });
        button.Click += (_, _) => action();
        WorkspacePages.Children.Add(button);
        return button;
    }

    private void SetNavigationIcon(Button button, string key) =>
        Navigation.SetIcon(button, (System.Windows.Media.Geometry)FindResource($"Icon.{key}"));

    private void UpdateFilterCounts()
    {
        if (_workspace != "Mods") return;
        _packLinks.Children.Clear();
        if (_modPackManifest.Packs.Count > 0)
            AddRailSection(_packLinks, "Mod packs");
        foreach (var pack in _modPackManifest.Packs)
        {
            var button = new Button
            {
                Content = pack.Name, DataContext = pack.PackId, Style = (Style)FindResource("RailButton"),
                ToolTip = pack.Name, Tag = _packFilterId == pack.PackId && ModLibraryTab.IsSelected ? "Current" : null
            };
            SetNavigationIcon(button, "folder");
            Navigation.SetCount(button, pack.ModIds.Count.ToString("N0"));
            button.Click += (_, _) =>
            {
                MainTabControl.SelectedItem = ModifiedUpksTab;
                ModifiedUpksInnerTabControl.SelectedItem = ModLibraryTab;
                var group = _modLibraryRows.FirstOrDefault(row => row.Group.Pack?.PackId == pack.PackId)?.Group;
                if (group is not null) group.IsExpanded = true;
                SetModFilter("Pack", pack.PackId);
            };
            _packLinks.Children.Add(button);
        }
        var enabled = _modLibraryRows.Count(row => row.Enabled);
        foreach (var button in WorkspacePages.Children.OfType<Button>())
        {
            if (button.DataContext is not Destination destination || destination.Page != ModLibraryTab) continue;
            var count = button.Content switch
            {
                "Enabled" => enabled,
                "Disabled" => _modLibraryRows.Length - enabled,
                "Conflicts" => _modLibraryRows.Count(HasConflict),
                _ => _modLibraryRows.Length
            };
            Navigation.SetCount(button, count.ToString("N0"));
        }
    }

    private void AddAction(Button source)
    {
        var button = AddPage(source.Content.ToString()!, () =>
        {
            if (source.IsEnabled) source.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        });
        button.SetBinding(IsEnabledProperty, new System.Windows.Data.Binding("IsEnabled") { Source = source });
        button.ToolTip = source.ToolTip ?? source.Content;
    }

    private void ModColumns_Click(object sender, RoutedEventArgs e)
    {
        foreach (var column in ModLibraryGrid.Columns.Skip(6))
            column.Visibility = ModColumnsToggle.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Compact_Click(object sender, RoutedEventArgs e)
    {
        _compactDensity = CompactToggle.IsChecked == true;
        _effectiveAppearanceTheme = AppearanceManager.Apply(_appearanceTheme, _compactDensity);
        BannerArtworkManager.ApplyPalette(_activeBannerArtwork, _effectiveAppearanceTheme);
        TrySaveSettings("density changed");
    }

    private void OpenLibrarySetup()
    {
        MainTabControl.SelectedItem = LibraryTab;
        LibrarySetupExpander.IsExpanded = true;
        LibrarySetupExpander.BringIntoView();
    }
}
