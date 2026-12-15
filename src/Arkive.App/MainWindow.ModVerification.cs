using System.Windows;
using Arkive.Core.Mods;

namespace Arkive.App;

public partial class MainWindow
{
    private enum ModCheckStage { Library, WorkingFiles, Packages, GameFiles, Changes }

    private string? _modCheckIssue;
    private bool _showSelectionSummary;
    private bool _selectionUpToDate;
    private int _lastOutsideCount;

    // The list may be a remembered snapshot. Keep actionable warnings visible while checking,
    // but only say the selection is current when we have a complete result.
    private void UpdateSelectionSummary() =>
        ModLibraryPendingText.Visibility = _showSelectionSummary &&
            (ModHiddenChangesButton.Visibility == Visibility.Visible ||
             (_selectionUpToDate && ModCheckComplete.Visibility != Visibility.Visible))
            ? Visibility.Collapsed : Visibility.Visible;

    private void ShowModCheckStage(ModCheckStage stage, bool background = false)
    {
        // The background pass starts with a full working-file read, then refreshes the library.
        var (step, label) = stage switch
        {
            ModCheckStage.WorkingFiles when background => (1, "Reading all working files"),
            ModCheckStage.Library when background => (2, "Refreshing the mod library"),
            ModCheckStage.Library => (1, "Reading the mod library"),
            ModCheckStage.WorkingFiles => (2, "Checking working files"),
            ModCheckStage.Packages => (3, "Checking installed packages"),
            ModCheckStage.GameFiles => (4, "Checking game files"),
            _ => (5, "Reviewing changes and conflicts"),
        };
        var title = $"{(background ? "Background check  ·  " : string.Empty)}Step {step} of 5  ·  {label}…";
        if (_modsChecking) ReportStartup(title);
        ShowModCheckBanner(title, incomplete: false);
        ModLibraryCheckingText.Text = _modsChecking
            ? "You can browse now. Editing and Apply are paused until the initial file checks finish."
            : "Editing is paused while Arkive synchronises working files.";
        ModLibraryCheckingText.Visibility = _modsChecking || (background && _modLibraryBusy)
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private IProgress<(int Completed, int Total)> PackageCheckProgress(Func<bool> stillChecking)
    {
        var title = ModCheckTitle.Text;
        var shown = 0;
        return new Progress<(int Completed, int Total)>(count =>
        {
            // Parallel checks can report out of order or after a newer refresh has started.
            if (count.Completed <= shown || !stillChecking()) return;
            shown = count.Completed;
            ModCheckTitle.Text = $"{title}  {shown:N0} / {count.Total:N0}";
            if (_modsChecking) ReportStartup(ModCheckTitle.Text);
        });
    }

    private void ShowModCheckBanner(string text, bool incomplete)
    {
        ModCheckComplete.Visibility = Visibility.Collapsed;
        ModCheckIcon.SetResourceReference(System.Windows.Shapes.Path.DataProperty, incomplete ? "Icon.alert" : "Icon.clock");
        ModCheckIcon.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, incomplete ? "WarningTextBrush" : "InfoTextBrush");
        ModCheckTitle.Text = text;
        ModCheckRetry.Visibility = incomplete ? Visibility.Visible : Visibility.Collapsed;
        ModCheckBanner.Visibility = Visibility.Visible;
        UpdateSelectionSummary();
    }

    private void ShowModCheckResult(string? issue, bool provisional = false)
    {
        _modCheckIssue = issue;
        ModLibraryCheckingText.Visibility = Visibility.Collapsed;
        if (issue is not null)
            ShowModCheckBanner($"Check incomplete  ·  {issue}", incomplete: true);
        else if (provisional)
            ShowModCheckBanner("Initial checks complete  ·  Full background check pending", incomplete: false);
        else
        {
            ModCheckBanner.Visibility = Visibility.Collapsed;
            ModCheckComplete.Visibility = Visibility.Visible;
            UpdateSelectionSummary();
        }
    }

    private async Task<(IReadOnlyList<ArkiveModOutsideChange> Changes, string? Issue)> CheckModGameFilesAsync(
        IReadOnlyList<GuidedTexturePackageEntry>? packages, IReadOnlySet<GuidedTexturePackageEntry>? installedHere)
    {
        var previous = _outsideChanges;
        var missing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var folderUnavailable = false;
        try
        {
            var changes = await Task.Run(() => _arkiveModApply.FindOutsideChangesAsync(packages,
                installedByThisArkive: installedHere is null ? null : installedHere.Contains,
                onUnavailable: name =>
                {
                    if (name is null) folderUnavailable = true;
                    else missing.Add(name);
                }));
            if (folderUnavailable) return (previous, "Game folder unavailable. Choose Game folder under More actions.");
            if (missing.Count == 0) return (changes, null);
            Log($"Unavailable game packages: {string.Join(", ", missing)}.");
            var retained = previous.Where(change => missing.Contains(change.PhysicalPackageName));
            return (changes.Concat(retained).ToArray(), missing.Count == 1
                ? $"Game package unavailable: {missing.First()}."
                : $"{missing.Count:N0} game packages unavailable. See Diagnostics for details.");
        }
        catch (Exception exception) when (ArkiveModApplyService.IsOperational(exception))
        {
            Log($"Checking game files for outside changes failed: {exception.Message}");
            return (previous, "Game files could not be checked. See Diagnostics for details.");
        }
    }
}
