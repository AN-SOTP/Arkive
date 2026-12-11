using System.Reflection;
using System.Windows.Controls;
using Arkive.App;
using static Program;

/// <summary>The window does not close while work that writes files is running.</summary>
internal static class CloseGuardChecks
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    public static async Task VerifyAsync(MainWindow window)
    {
        var status = Control<TextBlock>(window, "StatusText");
        string[] flags =
        [
            "_authoringBusy", "_modLibraryBusy", "_modSetBusy", "_skeletalMeshDeploymentBusy",
            "_skeletalMeshEditableWorkspaceBusy", "_staticMeshWorkspaceBusy", "_proportionBusy", "_loginScreenBusy",
            "_languageBusy", "_fontsBusy", "_restoringSounds",
        ];
        foreach (var name in flags)
        {
            var field = typeof(MainWindow).GetField(name, Private)!;
            Check(!(bool)field.GetValue(window)!, $"{name} was still set when the close checks began.");
            field.SetValue(window, true);
            try { RefusesToClose(window, status, name); }
            finally { field.SetValue(window, false); }
        }

        // A mesh mod install or restore counts on its own: a status refresh clears the busy flag whoever set it.
        var writes = typeof(MainWindow).GetField("_skeletalMeshDeploymentWrites", Private)!;
        var busy = typeof(MainWindow).GetField("_skeletalMeshDeploymentBusy", Private)!;
        writes.SetValue(window, 1);
        busy.SetValue(window, true);
        try
        {
            await (Task)typeof(MainWindow).GetMethod("RefreshSelectedSkeletalMeshDeploymentAsync", Private)!
                .Invoke(window, ["close check"])!;
            Check(!(bool)busy.GetValue(window)!, "The mesh status refresh no longer clears the busy flag; this check needs another way in.");
            RefusesToClose(window, status, "a mesh mod install after a status refresh");
        }
        finally
        {
            writes.SetValue(window, 0);
            busy.SetValue(window, false);
        }
        Console.WriteLine("PASS: the window refuses to close while mods, meshes, proportions or the login screen are being written");
    }

    private static void RefusesToClose(MainWindow window, TextBlock status, string what)
    {
        status.Text = string.Empty;
        window.Close();
        Check(window.IsVisible && status.Text.StartsWith("Finish or cancel", StringComparison.Ordinal),
            $"The window closed, or said nothing, during {what}: visible={window.IsVisible}, status={status.Text}.");
    }
}
