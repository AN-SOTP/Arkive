using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using Arkive.Core.Mods;
using static Arkive.App.DialogWindow;
using static Arkive.Core.Mods.ArkiveModApplyService;

namespace Arkive.App;

internal sealed record OverlapComparison(string Winner, string Other, int Assets, bool BySaveTime)
{
    public string WinnerLabel => BySaveTime ? Winner + " · by save time" : Winner;
}

internal static class ModApplyDialogs
{
    private static bool Archive(ArkiveModPackagePlan p) => p.PhysicalPackageName is GameDataPackageName or LooksPackageName or WarningPackageName;
    private static string Symbol(ArkiveModPackagePlan p) => p.PhysicalPackageName switch
    {
        GameDataPackageName => "grid", LooksPackageName => "Customise", _ => "Explore"
    };

    private static string Count(int n, string singular, string? plural = null) =>
        $"{n:N0} {(n == 1 ? singular : plural ?? singular + "s")}";

    private static DialogRow Change(ArkiveModPackagePlan package)
    {
        var (label, glyph) = package.Action switch
        {
            ArkiveModPackageAction.Restore => ("Restore", "restore"),
            ArkiveModPackageAction.Install => ("Install", "down"),
            ArkiveModPackageAction.Rebuild when Archive(package) => ("Update", "Workshop"),
            ArkiveModPackageAction.Rebuild when package.RestoreFirst => ("Restore + rebuild", "Tools"),
            ArkiveModPackageAction.Rebuild => ("Rebuild", "Tools"),
            _ => ("Blocked", "alert")
        };
        var contributors = package.Contributors.Select(item => item.IsDraft ? item.ObjectName + " (draft)" : item.ModName).Distinct();
        return new DialogRow(Symbol(package), package.PackageAlias, label, glyph, string.Join(", ", contributors));
    }

    private static string Summary(ArkiveModPackagePlan[] changes)
    {
        var packages = changes.Where(p => !Archive(p)).ToArray();
        if (packages.Length == changes.Length && packages.All(p => p.Action == ArkiveModPackageAction.Restore))
            return packages.Length == 1 ? "1 package will be restored to its original version." :
                $"{packages.Length:N0} packages will be restored to their original versions.";
        var parts = new List<string>();
        if (packages.Length != 0) parts.Add(Count(packages.Length, "package change"));
        foreach (var archive in changes.Where(Archive))
        {
            if (archive.Action == ArkiveModPackageAction.Restore) parts.Add("restore " + archive.PackageAlias.ToLowerInvariant());
            else if (archive.TargetEntryCount is int count)
                parts.Add(Count(count, archive.PhysicalPackageName == GameDataPackageName ? "table edit" : "item look"));
            else parts.Add(archive.PackageAlias);
        }
        return string.Join(" · ", parts);
    }

    public static bool Review(Window owner, ArkiveModApplyPlan plan, OverlapComparison[] overlaps, bool repair = false)
    {
        if (!plan.CanApply || !plan.HasChanges) return false;
        var changes = plan.Packages.Where(p => p.Action != ArkiveModPackageAction.None).ToArray();
        var dialog = new DialogWindow(owner, repair ? "Repair compatible changes?" : "Apply mod changes?", width: 674);
        dialog.Add(Text(Summary(changes), 17, bold: true));
        dialog.Rows(changes.Select(Change).ToArray());
        if (overlaps.Length != 0)
        {
            var heading = Count(overlaps.Length, "overlap") + " between enabled mods";
            var review = dialog.Add(new Button
            {
                Style = (Style)dialog.FindResource("ReviewOverlaps"),
                HorizontalContentAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(14, 12, 14, 12),
                Content = new DockPanel
                {
                    Children =
                    {
                        Glyph("relationships", "InfoTextBrush", 20),
                        Right(Text("Review all  ›", 13, "InfoTextBrush", true)),
                        new StackPanel
                        {
                            Children =
                            {
                                Text(heading, bold: true),
                                Text(overlaps.Any(o => o.BySaveTime)
                                    ? "Priority decides which version applies. Save time breaks some ties."
                                    : "The higher-priority mod supplies each shared asset.", 13, "TextSecondaryBrush")
                            }
                        }
                    }
                }
            });
            AutomationProperties.SetName(review, heading + ". Review all");
            review.Click += (_, _) => ShowOverlaps(dialog, overlaps);
        }
        if (plan.Warnings.Count > 0) dialog.Note("Warning", "Review before applying", string.Join("\n", plan.Warnings));
        dialog.Note("Warning", "Before applying", "Close Lost Ark, its launcher and Easy Anti-Cheat.");
        dialog.Hint("Arkive prepares the changes together. If installation fails it tries to put the previous files back. If interrupted, use Recover in Mods.");
        dialog.Links.Children.Add(dialog.Link("Plan details", "file", () => ShowDetails(dialog, changes)));
        return dialog.Confirm(repair ? "Repair all" : "Apply changes", "arrow");
    }

    private static T Right<T>(T element) where T : FrameworkElement
    {
        DockPanel.SetDock(element, Dock.Right);
        element.VerticalAlignment = VerticalAlignment.Center;
        element.Margin = new Thickness(12, 0, 0, 0);
        return element;
    }

    private static void ShowDetails(Window owner, ArkiveModPackagePlan[] changes)
    {
        var dialog = new DialogWindow(owner, "Plan details", "Apply mod changes", "file", 674);
        var packages = changes.Where(p => !Archive(p)).ToArray();
        int Total(ArkiveModPackageAction action) => packages.Count(p => p.Action == action);
        dialog.Add(Text($"{Total(ArkiveModPackageAction.Rebuild):N0} rebuild · {Total(ArkiveModPackageAction.Install):N0} install · " +
            $"{Total(ArkiveModPackageAction.Restore):N0} restore · {changes.Sum(p => p.Setups.Count):N0} assets to set up", 16, bold: true));
        dialog.Rows(changes.Select(p => new DialogRow(Symbol(p), p.PackageAlias, Detail:
            $"{p.PhysicalPackageName} · {p.Describe}\n{p.Reason}")).ToArray());
        dialog.Hint("Cancelling stops this plan. Edits already saved to your mods will stay saved.", "file");
        dialog.Choice("Back to plan", MessageBoxResult.OK, true, "back");
        dialog.Ask();
    }

    private static void ShowOverlaps(Window owner, OverlapComparison[] overlaps)
    {
        var dialog = new DialogWindow(owner, "Priority overlaps", "Apply mod changes", "relationships", 806);
        dialog.Add(Text("Only the winning version of each shared asset applies. Other assets in the overridden mod can still apply.", 14, "TextSecondaryBrush"));
        var count = Right(Text("", 13, "TextSecondaryBrush"));
        var search = new TextBox { ToolTip = "Filter by either mod name", MinHeight = 34, Padding = new Thickness(34, 6, 8, 6) };
        AutomationProperties.SetName(search, "Filter by either mod name");
        var hint = Text("Filter by either mod name…", 13, "TextSecondaryBrush");
        hint.IsHitTestVisible = false;
        hint.VerticalAlignment = VerticalAlignment.Center;
        hint.Margin = new Thickness(38, 0, 0, 0);
        var glass = Glyph("search", "TextSecondaryBrush", 15);
        glass.IsHitTestVisible = false;
        glass.Margin = new Thickness(12, 0, 0, 0);
        glass.HorizontalAlignment = HorizontalAlignment.Left;
        glass.VerticalAlignment = VerticalAlignment.Center;
        dialog.Add(new DockPanel { Children = { count, new Grid { Children = { search, glass, hint } } } });
        var grid = dialog.Add(new DataGrid
        {
            AutoGenerateColumns = false, IsReadOnly = true, CanUserAddRows = false, EnableRowVirtualization = true,
            FontSize = 13, Height = Math.Min(366, dialog.MaxHeight * .48), RowHeight = double.NaN, MinRowHeight = 38,
            Columns =
            {
                Column("Takes priority", nameof(OverlapComparison.WinnerLabel), bold: true),
                Column("Overridden on shared assets", nameof(OverlapComparison.Other)),
                Column("Assets", nameof(OverlapComparison.Assets), number: true)
            }
        }, 12);
        var empty = dialog.Add(Text("No matching mods. Try a different name.", 13, "TextSecondaryBrush"), 8);
        void Filter()
        {
            var query = search.Text.Trim();
            hint.Visibility = search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            var matches = query.Length == 0 ? overlaps : overlaps.Where(o =>
                o.Winner.Contains(query, StringComparison.OrdinalIgnoreCase) || o.Other.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
            count.Text = $"{matches.Length:N0} of {Count(overlaps.Length, "overlap")}";
            grid.ItemsSource = matches;
            empty.Visibility = matches.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        search.TextChanged += (_, _) => Filter();
        Filter();
        dialog.Choice("Back to plan", MessageBoxResult.OK, true, "back");
        dialog.ContentRendered += (_, _) => search.Focus();
        dialog.Ask();

        static DataGridTextColumn Column(string header, string path, bool bold = false, bool number = false)
        {
            var style = new Style(typeof(TextBlock));
            style.Setters.Add(new Setter(TextBlock.TextWrappingProperty, TextWrapping.Wrap));
            style.Setters.Add(new Setter(FrameworkElement.MarginProperty, new Thickness(9, 7, 9, 7)));
            style.Setters.Add(new Setter(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center));
            if (bold) style.Setters.Add(new Setter(TextBlock.FontWeightProperty, FontWeights.SemiBold));
            else if (!number) style.Setters.Add(new Setter(TextBlock.ForegroundProperty, new DynamicResourceExtension("TextSecondaryBrush")));
            if (number) style.Setters.Add(new Setter(TextBlock.TextAlignmentProperty, TextAlignment.Center));
            return new DataGridTextColumn
            {
                Header = header, Binding = new Binding(path), ElementStyle = style,
                Width = number ? new DataGridLength(86) : new DataGridLength(1, DataGridLengthUnitType.Star)
            };
        }
    }

    public static bool Blocked(Window owner, ArkiveModApplyPlan plan)
    {
        var dialog = new DialogWindow(owner, "Changes blocked", symbol: "alert", width: 674) { ShowArtwork = true };
        dialog.Note("Warning", "No game files changed", "Resolve the following problems before applying changes.");
        dialog.Rows(plan.BlockingProblems.Select(problem => new DialogRow("alert", problem)).ToArray());
        dialog.AllowCopy(string.Join(Environment.NewLine, plan.BlockingProblems));
        if (plan.Resolution.BlockingTies.Count != 0)
        {
            dialog.Hint("Raise the priority of the mod you want to use for the shared assets, then preview changes again.", "relationships");
            return dialog.Confirm("View conflicts", "relationships", cancel: "Close");
        }
        dialog.Choice("Close", MessageBoxResult.OK, true);
        dialog.Ask();
        return false;
    }

    public static bool Result(Window owner, ArkiveModApplyResult result)
    {
        var changes = result.Plan.Packages.Where(p => p.Action != ArkiveModPackageAction.None).ToArray();
        var byName = result.Packages.ToDictionary(p => p.PhysicalPackageName, StringComparer.OrdinalIgnoreCase);
        var complete = result.Succeeded && changes.Length > 0 && changes.All(p =>
            byName.TryGetValue(p.PhysicalPackageName, out var outcome) && outcome.Finalised);
        var dialog = new DialogWindow(owner, complete ? "Changes applied" : "Apply incomplete",
            symbol: complete ? "shield" : "alert", width: 674) { ShowArtwork = !complete };
        if (complete)
        {
            dialog.Note("Success", "All steps completed",
                $"{Count(changes.Length, "change")} processed in {result.Duration.TotalSeconds:N1} seconds.", "shield");
        }
        else dialog.Note("Danger", "Earlier changes may still be in the game",
            "Review the steps below and preview remaining changes before trying again.");
        dialog.Rows(changes.OrderBy(p => !byName.TryGetValue(p.PhysicalPackageName, out var entry) ? 1 :
                !entry.Succeeded ? 0 : !entry.Finalised ? 1 : 2)
            .Select(p =>
            {
                if (!byName.TryGetValue(p.PhysicalPackageName, out var entry) || (entry.Succeeded && !entry.Finalised))
                    return new DialogRow(Symbol(p), p.PackageAlias, "Unconfirmed", "alert", entry?.Message ?? "No result reported.", "Warning");
                if (!entry.Succeeded)
                    return new DialogRow(Symbol(p), p.PackageAlias, "Failed", "alert", entry.Message, "Danger");
                var state = entry.Action == ArkiveModPackageAction.Restore ? "Restored" : entry.Verified ? "Verified" : "Done";
                return new DialogRow(Symbol(p), p.PackageAlias, state, "check", entry.Message, "Success");
            }).ToArray());
        if (!complete || result.ErrorDetails.Count > 0)
            dialog.Details(string.Join("\n", result.Packages.Select(p => $"{p.PhysicalPackageName} · {p.Message}").Concat(result.ErrorDetails)));
        if (!complete) return dialog.Confirm("Preview changes", "play", cancel: "Close");
        dialog.Choice("Done", MessageBoxResult.OK, true);
        dialog.Ask();
        return false;
    }
}
