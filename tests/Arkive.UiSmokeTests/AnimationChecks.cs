using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using Arkive.App;
using Arkive.Core.Extraction;
using Arkive.Core.Skills;
using static Program;

internal static class AnimationChecks
{
    internal static async Task VerifyAsync(string root)
    {
        var window = new MainWindow(root)
        {
            Width = 1100, Height = 740, Left = -5000, Top = -5000,
            ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual
        };
        try
        {
            window.Show();
            await UntilAsync(() => window.WorkspaceContent.IsEnabled && !window.BusyOverlay.IsVisible);
            WorkspaceChecks.Open(window, "Explore");
            window.WorkspacePages.Children.OfType<Button>().Single(b => b.Content as string == "Animations")
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            window.UpdateLayout();
            Check(window.AnimationsTab.IsSelected && window.MotionClass.SelectedValue as string == "BERSERKER_FEMALE",
                "Animation catalogue did not open for Slayer.");
            var one = new AnimationSequenceInfo("First", 3, 1, 1, []);
            var two = one with { Name = "Second" };
            var set = new MotionSet("sample", "", new AnimationSetInfo("sample", 1, null, false, true, ["root"], [], [], [one, two]));
            MotionAction Action(int id, string clip, string title) => new("COMMONACTION",
                new(id, title, [new("Main", 1, 1, [new SkillActionNotify("Anim", 0, 1, null, clip, null, [])])]), new(title, "/" + title));
            MotionClip[] clips = [new(set, one), new(set, two)];
            var rows = AnimationCatalogue.Resolve([Action(1, "First", "A"), Action(2, "Second", "B"), Action(3, "Missing", "C")], clips);
            typeof(MainWindow).GetField("_motions", BindingFlags.NonPublic | BindingFlags.Instance)!
                .SetValue(window, new AnimationCatalogue(new("test", null, new Dictionary<string, LookMesh>(), []), rows, clips));
            window.MotionQuery.Text = "/A";
            window.UpdateLayout();
            Check(window.MotionTable.Items.Count == 1 && window.MotionOriginal.IsEnabled &&
                window.MotionDonor.Items.Count == 1 && window.MotionCompare.IsEnabled && window.MotionSave.IsEnabled, "Compatible pair was not offered.");
            window.MotionQuery.Clear();
            window.MotionLink.SelectedItem = "Unresolved";
            Check(window.MotionTable.Items.Count == 1 && !window.MotionOriginal.IsEnabled &&
                !window.MotionCompare.IsEnabled && !window.MotionSave.IsEnabled && !window.MotionCustom.IsEnabled, "Unresolved target enabled a preview or save.");
            window.MotionQuery.Text = "not found";
            Check(window.MotionTable.Items.Count == 0 && window.MotionTitle.Text == "", "Stale animation inspector.");
        }
        finally { window.Close(); }
    }
}
