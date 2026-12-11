using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace Arkive.App;

public partial class MainWindow : Window
{
    private double _authoringSearchPaneRatio = 0.65;
    private double _modDetailsPaneRatio = 0.5;
    private bool _wideInspector;
    private double _modInspectorWidthRatio = 0.32;

    private static double WorkflowPaneRatio(double value, double fallback) =>
        double.IsFinite(value) ? Math.Clamp(value, 0.05, 0.95) : fallback;

    private static double ReadWorkflowPaneRatio(RowDefinition upper, RowDefinition lower, double fallback)
    {
        var total = upper.ActualHeight + lower.ActualHeight;
        return total > 0 ? WorkflowPaneRatio(lower.ActualHeight / total, fallback) : fallback;
    }

    private static void SetWorkflowPaneRatio(RowDefinition upper, RowDefinition lower, double ratio)
    {
        upper.Height = new GridLength(1 - ratio, GridUnitType.Star);
        lower.Height = new GridLength(ratio, GridUnitType.Star);
    }

    private void RestoreWorkflowLayout(ArkiveSettings settings)
    {
        _authoringSearchPaneRatio = WorkflowPaneRatio(settings.AuthoringSearchPaneRatio, 0.65);
        _modDetailsPaneRatio = WorkflowPaneRatio(settings.ModDetailsPaneRatio, 0.5);
        _modInspectorWidthRatio = WorkflowPaneRatio(settings.ModInspectorWidthRatio, 0.32);
        SetWorkflowPaneRatio(ModLibraryModsRow, ModLibraryDetailsRow, _modDetailsPaneRatio);
        LibrarySetupExpander.IsExpanded = _libraryRootPath is null || settings.LibrarySetupExpanded;
        AuthoringMetadataExpander.IsExpanded = settings.AuthoringDetailsExpanded;
        AuthoringSearchExpander.IsExpanded = settings.AuthoringSearchExpanded;
    }

    private void CaptureWorkflowLayout()
    {
        if (AuthoringSearchExpander.IsExpanded)
            _authoringSearchPaneRatio = ReadWorkflowPaneRatio(AuthoringAssetsRow, AuthoringSearchRow, _authoringSearchPaneRatio);
        if (_wideInspector) _modInspectorWidthRatio = ModInspectorColumn.Width.Value /
            (ModInspectorColumn.Width.Value + ModListColumn.Width.Value);
        else _modDetailsPaneRatio = ReadWorkflowPaneRatio(ModLibraryModsRow, ModLibraryDetailsRow, _modDetailsPaneRatio);
    }

    private void WorkflowPaneSplitter_DragCompleted(object sender, DragCompletedEventArgs e) => CaptureWorkflowLayout();

    private void WorkshopSearch_SizeChanged(object sender, SizeChangedEventArgs e) =>
        WorkshopSearchTools.MaxHeight = Math.Max(42, e.NewSize.Height - 79);

    private void WorkshopBody_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var wide = e.NewSize.Width >= 1000;
        DockPanel.SetDock(AuthoringAssetTools, wide ? Dock.Right : Dock.Bottom);
        AuthoringAssetTools.Width = wide ? Math.Clamp(e.NewSize.Width * 0.26, 270, 365) : double.NaN;
        AuthoringAssetTools.MaxHeight = wide ? double.PositiveInfinity : 66;
        WorkingDetails.Visibility = wide ? Visibility.Visible : Visibility.Collapsed;
        WorkingActions.Margin = wide ? new Thickness(16, 18, 11, 12) : new Thickness(0);
        WorkingPrimaryActions.ItemWidth = wide ? AuthoringAssetTools.Width - 44 : double.NaN;
        WorkingPrimaryActions.Orientation = WorkingExtraActions.Orientation = wide ? Orientation.Vertical : Orientation.Horizontal;
    }

    private void WorkflowPaneGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender == AuthoringPaneGrid && AuthoringSearchExpander.IsExpanded)
            ScaleWorkflowPaneMinimums(AuthoringPaneGrid, AuthoringAssetsRow, AuthoringSearchRow, 85, 162);
        else if (sender == ModLibraryPaneGrid)
        {
            var wide = e.NewSize.Width >= 1050 && e.NewSize.Height >= 370;
            if (wide != _wideInspector)
            {
                CaptureWorkflowLayout();
                _wideInspector = wide;
                ModDividerColumn.Width = new GridLength(wide ? 7 : 0);
                ModInspectorColumn.Width = wide ? new GridLength(_modInspectorWidthRatio, GridUnitType.Star) : new GridLength(0);
                ModInspectorColumn.MinWidth = wide ? 330 : 0;
                ModListColumn.MinWidth = wide ? 440 : 0;
                ModListColumn.Width = new GridLength(wide ? 1 - _modInspectorWidthRatio : 1, GridUnitType.Star);
                ModDividerRow.Height = new GridLength(wide ? 0 : 8);
                Grid.SetColumn(ModInspector, wide ? 2 : 0);
                Grid.SetRow(ModInspector, wide ? 0 : 2);
                Grid.SetColumn(ModLibraryPaneSplitter, wide ? 1 : 0);
                Grid.SetRow(ModLibraryPaneSplitter, wide ? 0 : 1);
                ModLibraryPaneSplitter.ResizeDirection = wide ? GridResizeDirection.Columns : GridResizeDirection.Rows;
                ModLibraryPaneSplitter.Width = wide ? 7 : double.NaN;
                ModLibraryPaneSplitter.Height = wide ? double.NaN : 8;
                ModLibraryPaneSplitter.HorizontalAlignment = wide ? HorizontalAlignment.Center : HorizontalAlignment.Stretch;
                ModLibraryPaneSplitter.VerticalAlignment = wide ? VerticalAlignment.Stretch : VerticalAlignment.Center;
                if (wide)
                {
                    ModLibraryDetailsRow.MinHeight = 0;
                    ModLibraryDetailsRow.Height = new GridLength(0);
                    ModLibraryModsRow.Height = new GridLength(1, GridUnitType.Star);
                }
                else SetWorkflowPaneRatio(ModLibraryModsRow, ModLibraryDetailsRow, _modDetailsPaneRatio);
            }
            if (!wide) ScaleWorkflowPaneMinimums(ModLibraryPaneGrid, ModLibraryModsRow, ModLibraryDetailsRow, 120, 140);
        }
    }

    private static void ScaleWorkflowPaneMinimums(Grid grid, RowDefinition upper, RowDefinition lower,
        double upperMinimum, double lowerMinimum)
    {
        var scale = Math.Clamp((grid.ActualHeight - 8) / (upperMinimum + lowerMinimum), 0, 1);
        upper.MinHeight = upperMinimum * scale;
        lower.MinHeight = lowerMinimum * scale;
    }

    private void AuthoringSearchExpander_Expanded(object sender, RoutedEventArgs e)
    {
        if (!ReferenceEquals(e.Source, AuthoringSearchExpander) || AuthoringPaneSplitter is null) return;
        AuthoringSearchRow.MinHeight = 162;
        AuthoringSplitterRow.Height = new GridLength(8);
        AuthoringPaneSplitter.Visibility = Visibility.Visible;
        SetWorkflowPaneRatio(AuthoringAssetsRow, AuthoringSearchRow, _authoringSearchPaneRatio);
        ScaleWorkflowPaneMinimums(AuthoringPaneGrid, AuthoringAssetsRow, AuthoringSearchRow, 85, 162);
    }

    private void AuthoringSearchExpander_Collapsed(object sender, RoutedEventArgs e)
    {
        if (!ReferenceEquals(e.Source, AuthoringSearchExpander) || AuthoringPaneSplitter is null) return;
        if (AuthoringSearchRow.Height.IsStar)
            _authoringSearchPaneRatio = ReadWorkflowPaneRatio(AuthoringAssetsRow, AuthoringSearchRow, _authoringSearchPaneRatio);
        AuthoringSearchRow.MinHeight = 0;
        AuthoringSearchRow.Height = GridLength.Auto;
        AuthoringAssetsRow.Height = new GridLength(1, GridUnitType.Star);
        AuthoringSplitterRow.Height = new GridLength(0);
        AuthoringPaneSplitter.Visibility = Visibility.Collapsed;
    }
}
