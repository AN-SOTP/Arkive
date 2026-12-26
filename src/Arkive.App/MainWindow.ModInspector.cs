using System.Windows;
using System.Windows.Controls;
using Arkive.Core.Mods;

namespace Arkive.App;

public partial class MainWindow
{
    private void UpdateModInspector(ModLibraryRow[] selected, bool idle)
    {
        var several = selected.Length > 1;
        var row = selected.FirstOrDefault();
        ModSelectionActions.Visibility = several ? Visibility.Collapsed : Visibility.Visible;
        ModViewerButton.Visibility = !several && row != null && DefaultViewerAsset(row.Entry) != null
            ? Visibility.Visible : Visibility.Collapsed;
        ModViewerButton.IsEnabled = idle && row is { Status.FileMissing: false } && _modRender == null;
        ModGroupActions.Visibility = several ? Visibility.Visible : Visibility.Collapsed;
        ModGroupActions.IsEnabled = CanToggleMods;
        ModGroupPriority.IsEnabled = ModGroupPack.IsEnabled = idle;
        ModPriorityActions.Visibility = selected.Length == 1 ? Visibility.Visible : Visibility.Collapsed;
        ModPriorityActions.IsEnabled = idle;
        ModRenameButton.IsEnabled = idle && row is not null && !row.Status.FileMissing;
        ModSelectionTitle.Text = several ? $"{selected.Length:N0} mods selected" : row?.DisplayName ?? "No mod selected";
        ModSelectionTitle.ToolTip = ModSelectionTitle.Text;
        ModSelectionKind.Text = several ? "SELECTION" : row?.Group?.Pack?.Name.ToUpperInvariant() ?? "MOD";
        ModSelectionIcon.Visibility = ModPriorityActions.Visibility;
        ModInspectorBody.MinHeight = several ? 410 : 320;
        if (several)
        {
            var enabled = selected.Count(r => r.Enabled);
            ModGroupEnabled.Text = enabled.ToString("N0");
            ModGroupDisabled.Text = (selected.Length - enabled).ToString("N0");
            ModGroupTotal.Text = selected.Sum(r => r.Entry.Manifest.Assets.Count).ToString("N0");
        }
        ModSelectionMetadata.Text = row is null ? string.Empty
            : string.Join("  ·  ", new[] { row.AuthorText, $"v{row.Version}" }.Where(value => !string.IsNullOrWhiteSpace(value)));
        ModSelectionState.Visibility = ModPriorityActions.Visibility;
        ModOverviewText.Text = row is null ? "Select a mod to see its assets and priority."
            : several ? string.Empty : row.Entry.Manifest.Description ?? string.Empty;
        ModOverviewText.Visibility = string.IsNullOrWhiteSpace(ModOverviewText.Text) ? Visibility.Collapsed : Visibility.Visible;
        ModOverviewFields.Visibility = ModPriorityActions.Visibility;
        ModGroupList.Visibility = ModGroupActions.Visibility;
        ModConflictCard.Visibility = !several && row is not null && HasConflict(row) ? Visibility.Visible : Visibility.Collapsed;
        if (ModConflictCard.Visibility == Visibility.Visible) ShowModOverlapSummary(row!);
        if (several && !ModLibraryPlanTab.IsSelected) ModOverviewTab.IsSelected = true;
        foreach (TabItem tab in ModLibraryDetailTabs.Items)
            if (tab != ModLibraryPlanTab && tab != ModOverviewTab) tab.Visibility = several ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ShowModOverlapSummary(ModLibraryRow row)
    {
        var tied = row.Status.TiedCount > 0;
        var lost = row.Status.OverriddenCount;
        var won = row.Status.WinningCount;
        ModConflictIcon.SetResourceReference(System.Windows.Shapes.Path.DataProperty,
            tied ? "Icon.alert" : lost > 0 ? "Icon.minus" : "Icon.check");
        ModConflictIcon.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty,
            tied ? "WarningTextBrush" : lost > 0 ? "TextSecondaryBrush" : "SuccessTextBrush");
        ModConflictTitle.Text = tied ? "Priority tie"
            : lost == 0 ? "Wins all conflicts"
            : won == 0 ? "Fully overridden" : "Partially overridden";

        // A mod can win one overlap and lose another. Explain a loss first whenever there is one.
        var id = row.Entry.ModId;
        var overlap = _modOverlaps.FirstOrDefault(item => !item.Tied &&
            (lost > 0 ? item.OtherModId == id : item.WinnerModId == id));
        var effect = won == 0 ? "None of this mod’s changes will apply."
            : $"{won:N0} of {won + lost:N0} changes will apply.";
        var reason = overlap is null ? string.Empty
            : overlap.WinnerPriority == overlap.OtherPriority ? $"{overlap.WinnerName} wins by save time."
            : $"{overlap.WinnerName} has higher priority than {overlap.OtherName} ({overlap.WinnerPriority:N0} over {overlap.OtherPriority:N0}).";
        ModConflictSummary.Text = tied ? "Choose which mod takes priority before applying."
            : lost > 0 ? $"{effect} {reason}".TrimEnd()
            : reason;
        ModConflictSummary.Visibility = ModConflictSummary.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void DeselectMod_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ModLibraryRow row }) ModLibraryGrid.SelectedItems.Remove(row);
    }

    private void ModRowActions_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ModLibraryRow row } anchor) return;
        if (!ModLibraryGrid.SelectedItems.Contains(row)) ModLibraryGrid.SelectedItem = row;
        OpenActionsMenu(anchor, ModLibraryRowMenu);
    }

    private void ModInspectorTable_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        // The inspector docks to the right or below. Keep the useful columns readable in
        // both; the details disclosure always contains every field, even without a mouse.
        var grid = (DataGrid)sender;
        ReadOnlySpan<int> widths = grid == ModLibraryAssetsGrid
            ? [0, 0, 552, 752, 920, 398, 1110, 1010, 1240]
            : grid == ModLibraryConflictsGrid
                ? [0, 560, 470, 390, 0, 690]
                : [0, 0, 492, 660, 830];
        for (int i = 0; i < grid.Columns.Count; i++)
            grid.Columns[i].Visibility = e.NewSize.Width >= widths[i] ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowModConflicts_Click(object sender, RoutedEventArgs e) => ModLibraryConflictsTab.IsSelected = true;

    private async void EnableGroup_Click(object sender, RoutedEventArgs e) =>
        await SetModsEnabledAsync(SelectedModRows(), true);

    private async void DisableGroup_Click(object sender, RoutedEventArgs e) =>
        await SetModsEnabledAsync(SelectedModRows(), false);

    private Task AdjustGroupPriorityAsync(int change) =>
        SaveGroupPriorityAsync(SelectedModRows(), change, relative: true);

    private async void GroupPriority_Click(object sender, RoutedEventArgs e)
    {
        var rows = SelectedModRows();
        if (rows.Length == 0 || !ModLibraryIdle) return;
        var input = new TextBox { Text = rows[0].Priority.ToString() };
        var dialog = new DialogWindow(this, "Set mod priority", symbol: "sort");
        dialog.Add(DialogWindow.Text($"Priority for {rows.Length:N0} selected mod(s)", 16, bold: true));
        dialog.Add(DialogWindow.Text($"Enter {ArkiveModLibrary.MinimumPriority} to {ArkiveModLibrary.MaximumPriority}. Higher wins. Equal priorities may conflict.",
            14, "TextSecondaryBrush"), 6);
        dialog.Add(input);
        dialog.Choice("Cancel", MessageBoxResult.Cancel);
        var confirm = dialog.Choice("Set priority", MessageBoxResult.Yes, true, isDefault: true);
        input.TextChanged += (_, _) => confirm.IsEnabled = ReadPriority(input.Text) is not null;
        dialog.ContentRendered += (_, _) => { input.Focus(); input.SelectAll(); };
        if (dialog.Ask() == MessageBoxResult.Yes && ReadPriority(input.Text) is { } priority && ModLibraryIdle)
            await SaveGroupPriorityAsync(rows, priority, relative: false);
    }

    private Task SaveGroupPriorityAsync(ModLibraryRow[] rows, int value, bool relative)
    {
        var settings = rows.Select(row => row.Setting with { Priority = relative ? row.Priority + value : value }).ToArray();
        if (settings.Any(s => s.Priority is < ArkiveModLibrary.MinimumPriority or > ArkiveModLibrary.MaximumPriority))
        {
            ModLibraryStatusText.Text = "A selected mod is already at the priority limit.";
            return Task.CompletedTask;
        }
        return StageSelection(settings, $"Updated {settings.Length} priorities.");
    }
}
