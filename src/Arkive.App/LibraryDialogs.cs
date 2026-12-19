using System.IO;
using System.Windows;
using Arkive.Core.Mods;
using static Arkive.App.DialogWindow;

namespace Arkive.App;

internal static class LibraryDialogs
{
    public static bool Import(Window owner, IReadOnlyList<string> paths)
    {
        var count = paths.Count == 1 ? "1 mod" : $"{paths.Count:N0} mods";
        var dialog = new DialogWindow(owner, $"Import {count}?", symbol: "down");
        dialog.Rows(paths.Select(path => new DialogRow("file", Path.GetFileName(path))).ToArray());
        dialog.Note("Info", "New mods start enabled",
            "You can switch them off or change their priority before you choose Apply changes. Importing alone leaves game files untouched.", "help");
        return dialog.Confirm("Import " + count, "down");
    }

    public static bool Replace(Window owner, string reason, string path, ArkiveModImportConflict? conflict)
    {
        var dialog = new DialogWindow(owner, "Replace this mod?", "Import mod", "restore");
        dialog.Note("Warning", "A copy already exists in your library.", reason);
        dialog.Rows([
            new("folder", "Current copy", conflict?.CurrentVersion ?? "", Detail: conflict?.CurrentFile ?? ""),
            new("down", "Incoming file", conflict?.IncomingVersion ?? "", Detail: Path.GetFileName(path))
        ]);
        dialog.Hint("To keep the current copy, cancel and use Share / export first.", "share");
        return dialog.Confirm("Replace mod", "restore", cancel: "Keep current");
    }

    public static MessageBoxResult Share(Window owner, string name, string file)
    {
        var dialog = new DialogWindow(owner, "Save edits before sharing?", "Share mod", "share");
        dialog.Rows([new("Mods", name, "Unsaved edits", "Workshop", file, "Warning")]);
        dialog.Add(Text("Save and share updates the .arkive file with your edits. Share saved copy leaves those edits out of the file you share."));
        dialog.Choice("Cancel", MessageBoxResult.Cancel, isDefault: true);
        dialog.Choice("Share saved copy", MessageBoxResult.No);
        dialog.Choice("Save and share", MessageBoxResult.Yes, true, "share");
        return dialog.Ask();
    }

    public static bool Delete(Window owner, (string Name, string File, bool Unsaved)[] mods)
    {
        var one = mods.Length == 1;
        var dialog = new DialogWindow(owner, one ? "Delete this mod?" : $"Delete these {mods.Length:N0} mods?", symbol: "trash");
        var unsaved = mods.Count(m => m.Unsaved);
        dialog.Note("Danger", unsaved == 0 ? "This removes the mod files" :
            one ? "Unsaved edits will be lost" : $"Unsaved edits will be lost in {unsaved:N0} of {mods.Length:N0} mods",
            "Use Share / export first if you want to keep a copy.", "trash");
        dialog.Rows(mods.Select(m => new DialogRow("file", m.Name, m.Unsaved ? "Unsaved edits" : "Delete",
            "trash", m.File, "Danger")).Append(new DialogRow("Workshop", "Drafts and working files", "Delete", "trash",
                "Includes edited textures, meshes, materials and effects. Any unsaved changes to these files will be lost.", "Danger")).ToArray());
        dialog.Hint("Arkive keeps working files used by other mods or drafts.");
        return dialog.Confirm(one ? "Delete mod" : $"Delete {mods.Length:N0} mods", "trash", destructive: true);
    }

    public static bool Restore(Window owner, DialogRow[] packages, int looks, int cells)
    {
        var dialog = new DialogWindow(owner, "Restore mod changes?", symbol: "restore");
        dialog.Add(Text("Return game files to their original state", 17, bold: true));
        if (packages.Length != 0)
        {
            dialog.Add(Text("Arkive checks all package targets first and restores their verified originals as one transaction."), 5);
            dialog.Rows(packages);
        }
        if (looks + cells > 0)
        {
            var separate = new List<DialogRow>();
            if (looks > 0) separate.Add(new("Customise", "Item looks", $"{looks:N0} to restore", "restore"));
            if (cells > 0) separate.Add(new("grid", "Table edits", $"{cells:N0} to restore", "restore"));
            dialog.Rows(separate);
            dialog.Hint("Item looks and table edits are separate steps. If one fails, earlier changes may remain in the game.");
        }
        dialog.Hint("Language, fonts, sounds, login and launch settings stay as they are.", "settings");
        dialog.Note("Warning", "Before restoring", "Close Lost Ark, its launcher and Easy Anti-Cheat.");
        return dialog.Confirm("Restore originals", "restore");
    }
}
