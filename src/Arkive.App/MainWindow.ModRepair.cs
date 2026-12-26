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

    private List<ArkiveModOutsideChange> InactiveOutsideChanges(IEnumerable<ModLibraryRow> rows)
    {
        var inactive = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var active = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        foreach (var asset in row.Status.Assets)
        {
            var used = row.Enabled || row.HasActiveAssets || row.AuthoringPending || asset.Edit?.Included == true;
            (used ? active : inactive).Add(ArkiveModFileService.NormalizePhysicalPackageName(asset.Asset.Target.PhysicalPackageName));
        }
        inactive.ExceptWith(active);
        return _outsideChanges.Where(change => inactive.Contains(change.PhysicalPackageName)).ToList();
    }

    private void UpdateRepairBanner()
    {
        var interrupted = _arkiveModApply.RecoveryPending;
        ModRepairAllButton.Content = interrupted ? "Recover" : "Repair all";
        if (interrupted)
        {
            ModRepairBanner.Visibility = Visibility.Visible;
            ModRepairTitle.Text = "An Apply was interrupted";
            ModRepairDetail.Text = "Close the game and recover the last working game files before applying again.";
            return;
        }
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

    private string UpdateDetails()
    {
        var groups = _modLibraryRows.Where(r => r.NeedsAttention).GroupBy(row =>
            row.Status.FileMissing ? "Missing mod file · restore or import again" :
            row.NeedsGameUpdate ? "Changed assets · review before rebasing" :
            row.CheckedIssues.Any(i => i.Affects(row.Status) && i.Blocked) ? "Needs review · not safe to reapply" :
            row.Status.PartiallyApplied ? "Partially installed · check missing components" : "Ready for repair check");
        var sections = groups.Select(group => $"{group.Key} ({group.Count()})\n" +
            string.Join("\n", group.Select(row => $"• {row.DisplayName} — {row.StateDetails}"))).ToList();
        if (_updateReport is { Repairable.Count: > 0 } report && report.Matches(_arkiveModLibraryManifest))
            sections.Insert(0, $"Eligible for repair · {report.Repairable.Count:N0} independent file(s)\n" +
                string.Join(", ", report.Repairable.Take(8)));
        if (_outsideChangesChecked && InactiveOutsideChanges(_modLibraryRows) is { Count: > 0 } inactive)
            sections.Add($"Inactive only · {inactive.Count} file(s) do not affect this selection\n" +
                string.Join(", ", inactive.Take(8).Select(c => c.PackageAlias)));
        sections.Add("Repair all rechecks the files and asks before applying compatible changes. Rebase changed assets separately, then check again.");
        return string.Join("\n\n", sections);
    }

    private async void ModRepairAll_Click(object sender, RoutedEventArgs e)
    {
        if (!_arkiveModApply.RecoveryPending) { await RunModApplyAsync(previewOnly: false, repair: true); return; }
        if (!ModLibraryIdle || ArkiveDialog.Show(this,
            "Put back the game files and installation records from immediately before the interrupted Apply? Your mod choices will stay selected. If a game file changed externally, recovery will stop.",
            "Recover interrupted Apply", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        _modLibraryBusy = true;
        UpdateModLibraryActionState();
        try
        {
            await Task.Run(() => _arkiveModApply.RecoverAsync());
            MarkPackageWorkspaceStale();
            await RefreshArkiveModsAsync("recovery", installRead: InstallStateRead.Recheck);
        }
        catch (Exception ex) when (ArkiveModApplyService.IsOperational(ex))
        {
            ArkiveDialog.Show(this, ex.Message, "Recovery stopped", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _modLibraryBusy = false;
            UpdateRepairBanner();
            UpdateModLibraryActionState();
        }
    }
}
