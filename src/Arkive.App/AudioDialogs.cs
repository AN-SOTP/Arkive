using System.IO;
using System.Windows;
using static Arkive.App.DialogWindow;
using static Arkive.App.MainWindow;

namespace Arkive.App;

internal static class AudioDialogs
{
    public static bool Replace(Window owner, string sound, int clip, string file, TimeSpan? length, TimeSpan input,
        bool isMusic, int copies, int? placements, string[] linked)
    {
        var dialog = new DialogWindow(owner, "Replace this sound?", "Sounds", "sound");
        dialog.Rows([
            new("music", sound, length is { } duration ? FormatLength(duration) : "", Detail: $"Clip {clip}"),
            new("file", file, FormatLength(input), Detail: "Replacement audio")
        ]);
        if (placements is not null)
            dialog.Note("Warning", "Music timing will change",
                $"The game will play the full {FormatLength(input)} recording and loop it from the end.");
        else if (isMusic && length is { } original && Math.Abs((input - original).TotalSeconds) > .5)
        {
            var difference = (input - original).Duration();
            var delta = difference.TotalSeconds < 60 ? $"{difference.TotalSeconds:0.#} s" : FormatLength(difference);
            dialog.Note("Warning", input > original ? $"The last {delta} will be cut" : $"{delta} of silence will be added",
                "The game will keep the original music timing.");
        }
        var scope = copies == 1 ? "1 file copy" : $"{copies:N0} file copies";
        if (placements is not null) scope += $" · {placements:N0} timed placements";
        if (linked.Length != 0) scope += $" · {linked.Length:N0} other " + (linked.Length == 1 ? "event" : "events");
        dialog.Add(Text("Affected audio", 14, bold: true));
        dialog.Add(Text(scope, 14, "TextSecondaryBrush"), 3);
        if (linked.Length != 0)
        {
            dialog.Add(Text(string.Join(", ", linked.Take(3)), 13, "TextSecondaryBrush"), 4);
            if (linked.Length > 3) dialog.Details(string.Join("\n", linked));
        }
        dialog.Hint("Close Lost Ark first. Arkive checks loose audio backups before writing.");
        return dialog.Confirm("Replace sound", "sound");
    }

    public static bool ChooseAgain(Window owner, string filename, string extension)
    {
        var dialog = new DialogWindow(owner, "Check the file extension", "Music export", "music");
        var name = Path.GetFileName(filename);
        dialog.Rows([new("music", name, Path.GetExtension(name).TrimStart('.').ToUpperInvariant(), "file", Tone: "Warning")]);
        dialog.Add(Text($"You selected {extension.ToUpperInvariant()}. Use {Path.ChangeExtension(name, extension)} " +
            "or cancel and change the export format."));
        return dialog.Confirm("Choose file…", "folder");
    }
}
