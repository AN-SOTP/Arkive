using System.IO;
using System.Windows;
using Arkive.Core.Mods;

namespace Arkive.App;

public partial class MainWindow
{
    private string UpdateReportPath => Path.Combine(_projectRoot, "cache", "mod-update-findings.json");
    private ModUpdateReport? _updateReport;
    private bool _reportLoaded;

    private void ReadUpdateReport()
    {
        if (_reportLoaded) return;
        _reportLoaded = true;
        try { _updateReport = ModUpdateReport.Load(UpdateReportPath); }
        catch (Exception ex) when (ArkiveModApplyService.IsOperational(ex))
        {
            Log($"Could not read previous mod check: {ex.Message}");
            _reportError = "Previous check unreadable. Check after game update again.";
        }
    }

    private string? _reportError;
    private void RememberUpdateReport(ArkiveModApplyPlan plan)
    {
        _reportLoaded = true;
        _updateReport = ModUpdateReport.From(_arkiveModLibraryManifest, plan);
        try
        {
            _updateReport.Save(UpdateReportPath);
            _reportError = null;
        }
        catch (Exception ex) when (ArkiveModApplyService.IsOperational(ex))
        {
            Log($"Could not save mod check: {ex.Message}");
            _reportError = "Check results could not be saved. Check again before playing.";
        }
    }

    private void UpdateRepairBanner()
    {
        var rows = _modLibraryRows.Where(r => r.NeedsAttention).ToArray();
        ModRepairBanner.Visibility = rows.Length > 0 || _reportError != null ? Visibility.Visible : Visibility.Collapsed;
        var partial = rows.Count(r => r.Status.PartiallyApplied);
        var rebase = rows.Count(r => r.NeedsGameUpdate);
        ModRepairTitle.Text = _reportError ?? (rows.Length == 1 ? "1 mod needs attention" : $"{rows.Length:N0} mods need attention")
            + (partial > 0 ? $"  ·  {partial:N0} partially applied" : "")
            + (rebase > 0 ? $"  ·  {rebase:N0} to rebase" : "");
        ModRepairDetail.Text = string.Join("  ·  ", rows.Take(3).Select(r => r.DisplayName)) +
            (rows.Length > 3 ? $"  ·  and {rows.Length - 3:N0} more" : "");
        ModRepairDetail.ToolTip = string.Join("\n", rows.Take(8).Select(r => $"{r.DisplayName} — {r.State}"));
    }

    private void ModRepairReview_Click(object sender, RoutedEventArgs e)
    {
        if (_modLibraryRows.Any(r => r.NeedsAttention))
            ArkiveDialog.Show(this, "Review the affected mods before playing.\n\n" + UpdateDetails(), "Mods needing attention", MessageBoxButton.OK, MessageBoxImage.Warning);
        else ModLibraryCheckUpdateButton_Click(sender, e);
    }

    private string UpdateDetails() => string.Join("\n\n", _modLibraryRows.Where(row => row.NeedsAttention)
        .OrderByDescending(row => row.Status.PartiallyApplied).ThenByDescending(row => row.NeedsGameUpdate)
        .Select(row => $"{row.DisplayName}\n{row.StateDetails}")) +
        "\n\nRepair all checks the files again and asks before applying compatible changes. Rebase changed assets separately, then review again.";

    private async void ModRepairAll_Click(object sender, RoutedEventArgs e) =>
        await RunModApplyAsync(previewOnly: false, repair: true);
}
