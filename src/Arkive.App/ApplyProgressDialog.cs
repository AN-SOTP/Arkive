using System.Windows;
using System.Windows.Controls;
using Arkive.Core.Mods;
using static Arkive.App.DialogWindow;
using Stage = Arkive.Core.Mods.ArkiveModApplyStage;

namespace Arkive.App;

internal static class ApplyProgressDialog
{
    /// <summary>The same reviewed operation runs once inside the modal dispatcher. There is no safe mid-write cancel.</summary>
    public static Task<ArkiveModApplyResult> Run(Window owner, ArkiveModApplyPlan plan,
        Func<IProgress<ArkiveModApplyProgress>, Task<ArkiveModApplyResult>> apply, Action<ArkiveModApplyProgress> update)
    {
        var dialog = new DialogWindow(owner, "Applying mod changes", symbol: "clock") { Busy = true };
        dialog.Footer.Visibility = Visibility.Collapsed;
        var stages = Stages(plan).ToArray();
        var heading = dialog.Add(Text("", 17, bold: true));
        var bar = dialog.Add(new ProgressBar { Height = 6, Maximum = stages.Length }, 10);
        var message = dialog.Add(Text("Checking that the library and game files still match your plan.", 13, "TextSecondaryBrush"), 10);
        var status = dialog.Add(new StackPanel());
        var labels = new Dictionary<Stage, TextBlock>();
        foreach (var (key, title) in stages)
        {
            var state = Text("Waiting", 13, "TextSecondaryBrush");
            DockPanel.SetDock(state, Dock.Right);
            labels.Add(key, state);
            status.Children.Add(new DockPanel
            {
                Margin = new Thickness(0, 4, 0, 4),
                Children = { state, Text(title, 14, bold: true) }
            });
        }
        dialog.Hint("Editing is paused while Arkive updates and checks your game files. Keep Lost Ark closed.", "clock");
        var latest = 0;
        var started = new HashSet<Stage>();
        void ShowStage(Stage current)
        {
            // Several package operations may belong to one row. Count the rows shown here.
            var index = Array.FindIndex(stages, entry => entry.Item1 == current);
            if (index < 0) return;
            heading.Text = $"Stage {index + 1} of {stages.Length} · {stages[index].Item2}";
            bar.Value = index;
            started.Add(current);
            foreach (var (stage, label) in labels)
            {
                label.Text = stage == current ? "In progress" : stage > current ? "Waiting" :
                    started.Contains(stage) ? "Finished" : "Skipped";
                label.SetResourceReference(Control.ForegroundProperty, stage == current ? "InfoTextBrush" : "TextSecondaryBrush");
            }
        }
        ShowStage(Stage.Checking);
        var progress = new Progress<ArkiveModApplyProgress>(value =>
        {
            // Parallel builders may post steps out of order, including after the result has arrived.
            if (!dialog.Busy || value.Step < latest) return;
            latest = value.Step;
            update(value);
            message.Text = $"{value.Package} · {value.Message}";
            ShowStage(value.Stage);
        });
        var completion = new TaskCompletionSource<ArkiveModApplyResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        async void Start(object? sender, EventArgs args)
        {
            dialog.ContentRendered -= Start;
            try { completion.SetResult(await apply(progress)); }
            catch (Exception exception) { completion.SetException(exception); }
            finally
            {
                dialog.Busy = false;
                dialog.Close();
            }
        }
        dialog.ContentRendered += Start;
        dialog.ShowDialog();
        return completion.Task;
    }

    private static IEnumerable<(Stage, string)> Stages(ArkiveModApplyPlan plan)
    {
        var changes = plan.Packages.Where(p => p.Action != ArkiveModPackageAction.None).ToArray();
        var packages = changes.Where(p => p.PhysicalPackageName is not (ArkiveModApplyService.GameDataPackageName or
            ArkiveModApplyService.LooksPackageName or ArkiveModApplyService.WarningPackageName)).ToArray();
        yield return (Stage.Checking, "Check the plan");
        if (packages.Any(p => p.RestoreFirst || p.Action == ArkiveModPackageAction.Restore))
            yield return (Stage.Restoring, "Restore originals");
        if (packages.Any(p => p.Setups.Count != 0)) yield return (Stage.Setup, "Set up mod assets");
        yield return (Stage.Priorities, "Apply priorities");
        if (packages.Any(p => p.Action == ArkiveModPackageAction.Rebuild)) yield return (Stage.Rebuilding, "Rebuild packages");
        if (packages.Any(p => p.Action is ArkiveModPackageAction.Rebuild or ArkiveModPackageAction.Install))
            yield return (Stage.Installing, "Install and verify packages");
        if (changes.Any(p => p.PhysicalPackageName == ArkiveModApplyService.GameDataPackageName)) yield return (Stage.Tables, "Update game tables");
        if (changes.Any(p => p.PhysicalPackageName == ArkiveModApplyService.LooksPackageName)) yield return (Stage.Looks, "Update item looks");
        if (changes.Any(p => p.PhysicalPackageName == ArkiveModApplyService.WarningPackageName)) yield return (Stage.Warnings, "Update data3.lpk");
        yield return (Stage.Finishing, "Collect results");
    }
}
