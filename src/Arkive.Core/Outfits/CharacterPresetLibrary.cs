namespace Arkive.Core.Outfits;

public sealed class CharacterPresetLibrary(string projectRoot)
{
    private readonly string _folder = Path.GetFullPath(Path.Combine(projectRoot, "character-presets"));

    public string[] List()
    {
        if (!Directory.Exists(_folder)) return [];
        CheckFolder(_folder);
        return Directory.EnumerateFiles(_folder, "*.cus")
            .Where(path => (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0)
            .Select(path => Path.GetFileNameWithoutExtension(path))
            .Order(StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    private static void CheckFolder(string folder)
    {
        for (var dir = new DirectoryInfo(folder); dir is not null; dir = dir.Parent)
        {
            if (dir.Name.Equals("Customizing", StringComparison.OrdinalIgnoreCase))
                throw new IOException("Choose a folder outside the game's Customizing directory.");
            if (dir.Exists && dir.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("Choose a local folder without symbolic links or junctions.");
        }
    }

    private string FileFor(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 120 || name.Trim() != name ||
            name.EndsWith('.') || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            name.IndexOfAny(['/', '\\', ':']) >= 0)
            throw new ArgumentException("Choose a valid preset name of up to 120 characters.");
        CheckFolder(_folder);
        return Path.Combine(_folder, name + ".cus");
    }

    public CharacterPreset Open(string name)
    {
        var path = FileFor(name);
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("A linked file cannot be opened as a library copy.");
        return CharacterPreset.Open(path);
    }

    public void Add(string name, CharacterPreset preset)
    {
        var path = FileFor(name);
        Directory.CreateDirectory(_folder);
        WriteNew(path, preset.Copy());
    }

    public void Remove(string name, CharacterPreset expected)
    {
        if (!Open(name).Copy().AsSpan().SequenceEqual(expected.Copy()))
            throw new IOException("This preset changed. Reopen the saved copy before removing it.");
        File.Delete(FileFor(name));
    }

    public void ExportWestern(string path, CharacterPreset preset)
    {
        if (preset.Legacy) throw new InvalidDataException("Legacy presets can be previewed but not exported to the current client.");
        var full = Path.GetFullPath(path);
        if (!Path.GetExtension(full).Equals(".cus", StringComparison.OrdinalIgnoreCase) ||
            Path.GetFileName(full).IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new ArgumentException("Choose a .cus file name.");
        var folder = Path.GetDirectoryName(full)!;
        CheckFolder(folder);
        if (folder.Equals(_folder, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Export outside the Character Studio library.");
        WriteNew(full, preset.Copy(western: true));
    }

    private static void WriteNew(string path, byte[] data)
    {
        if (File.Exists(path)) throw new IOException("That name is already in use. Choose another name.");
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        stream.Write(data);
    }
}
