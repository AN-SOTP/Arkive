using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using Arkive.Core.Updates;

namespace Arkive.App;

internal static class ReleaseNotes
{
    internal static readonly string VersionText = ArkiveReleasePolicy.CurrentVersion.ToString(3);
    internal static readonly string? Content = ReadNotes();

    private static string? ReadNotes()
    {
        using var stream = typeof(ReleaseNotes).Assembly.GetManifestResourceStream($"Arkive.Notes.{VersionText}.txt");
        if (stream == null) return null;
        using var reader = new StreamReader(stream);
        var notes = reader.ReadToEnd().Trim();
        return notes.Length > 0 ? notes : null;
    }

    // Each channel remembers a high-water mark. Trying a local build must not consume
    // the installed update's notice. Use an exclusive handle for concurrent launches.
    internal static bool RecordLaunch(string dataRoot, string version, bool installed, string? previousInstall,
        bool existingWorkspace)
    {
        var directory = Directory.CreateDirectory(Path.Combine(dataRoot, "state"));
        var path = Path.Combine(directory.FullName, installed ? "release-version.txt" : "preview-version.txt");
        using var file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        using var reader = new StreamReader(file, leaveOpen: true);
        var saved = file.Length <= 64 ? reader.ReadToEnd().Trim() : "";
        var previous = saved.Length != 0 ? saved : installed ? previousInstall : null;
        var current = Version.Parse(version);
        bool upgrade = !installed && file.Length == 0 && existingWorkspace;
        if (Version.TryParse(previous, out var known) && known.Build >= 0)
        {
            // Windows executable versions have four parts. Release tags have three.
            upgrade = new Version(known.Major, known.Minor, known.Build) < current;
            if (!upgrade && saved.Length != 0) return false;
        }
        file.SetLength(0);
        file.Position = 0;
        file.Write(System.Text.Encoding.UTF8.GetBytes(version));
        return upgrade;
    }

    internal static void OnStartup(Window owner, string dataRoot, bool installed, bool existingWorkspace, Action<string> log)
    {
        if (Content == null) return;
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "arkive-previous-version.txt");
            var previous = installed && File.Exists(path) ? File.ReadAllText(path).Trim() : null;
            if (RecordLaunch(dataRoot, VersionText, installed, previous, existingWorkspace)) Show(owner);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log($"Skipped startup release notes: {ex.Message}");
        }
    }

    internal static void Show(Window owner)
    {
        if (Content == null) return;
        var dialog = new DialogWindow(owner, $"What’s new in Arkive {VersionText}", "Release notes", "file", 740)
        {
            ShowArtwork = true,
            MaxHeight = Math.Min(720, SystemParameters.WorkArea.Height - 36)
        };
        foreach (var raw in Content.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            if (line.StartsWith("### ", StringComparison.Ordinal))
            {
                var title = DialogWindow.Text(line[4..], 17, bold: true);
                var bar = new Border { BorderThickness = new Thickness(3, 0, 0, 0),
                    Padding = new Thickness(10, 0, 0, 0), Child = title };
                bar.SetResourceReference(Border.BorderBrushProperty, "AccentBrush");
                dialog.Add(bar, 20);
                continue;
            }
            var bullet = line.StartsWith("- ", StringComparison.Ordinal);
            var quote = line.StartsWith("> ", StringComparison.Ordinal);
            var text = DialogWindow.Text("", 14);
            // Only the small, local release-note format: no browser, links or external content.
            var parts = (bullet || quote ? line[2..] : line).Split("**");
            for (int i = 0; i < parts.Length; i++)
            {
                var spans = parts[i].Split('`');
                for (int j = 0; j < spans.Length; j++)
                {
                    var run = new Run(spans[j]) { FontWeight = i % 2 == 1 ? FontWeights.SemiBold : FontWeights.Normal };
                    if (j % 2 == 1) run.FontFamily = new System.Windows.Media.FontFamily("Consolas");
                    text.Inlines.Add(run);
                }
            }
            if (quote)
            {
                var note = new Border { BorderThickness = new Thickness(3, 0, 0, 0),
                    Padding = new Thickness(12, 9, 12, 9), Child = text };
                note.SetResourceReference(Border.BorderBrushProperty, "InfoTextBrush");
                note.SetResourceReference(Border.BackgroundProperty, "InfoSurfaceBrush");
                dialog.Add(note, 14);
            }
            else if (!bullet) dialog.Add(text);
            else
            {
                var dot = DialogWindow.Text("•", 14, "InfoTextBrush");
                dot.Width = 18;
                dialog.Add(new DockPanel { Children = { dot, text } }, 9);
            }
        }
        dialog.Scroller.Focusable = true;
        dialog.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == System.Windows.Input.Key.PageDown) dialog.Scroller.PageDown();
            else if (e.Key == System.Windows.Input.Key.PageUp) dialog.Scroller.PageUp();
            else return;
            e.Handled = true;
        };
        dialog.AllowCopy(Content);
        dialog.Choice("Close", MessageBoxResult.OK, primary: true);
        dialog.Ask();
    }
}
