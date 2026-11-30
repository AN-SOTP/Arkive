using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Arkive.Core.Extraction;

/// <summary>One file an export wrote: where it is in the export folder, what it is, and the game object it came from.</summary>
public sealed record ExportedFile(string Path, string Kind, string? Source, long Bytes, string Sha256);

/// <summary>Something an export left out, and why.</summary>
public sealed record ExportSkipped(string What, string Reason);

/// <summary>How far an export has got, for a progress bar or a console line.</summary>
public sealed record ExportProgress(string Stage, int Done, int Total, string Item);

/// <summary>What <see cref="ExportManifest"/> saves.</summary>
public sealed record ExportManifestDocument(
    int Version,
    string Tool,
    DateTimeOffset UpdatedAt,
    IReadOnlyDictionary<string, string> Facts,
    IReadOnlyList<ExportedFile> Files,
    IReadOnlyList<ExportSkipped> Skipped);

/// <summary>
/// The list an export keeps of every file it wrote (with size and SHA-256, and the game object it came from) and of
/// everything it left out. It is saved in the export folder as <c>arkive-export.json</c>. Run again on the same
/// folder, an export reads it back and does not write again what is still there unchanged. Paths are kept relative
/// to the folder, and no path may lead out of it.
/// </summary>
public sealed class ExportManifest
{
    public const string FileName = "arkive-export.json";
    public const int CurrentVersion = 1;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly object _gate = new();
    private readonly Dictionary<string, ExportedFile> _files = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ExportSkipped> _skipped = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _facts = new(StringComparer.Ordinal);
    private readonly HashSet<string> _verified = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _unitsDone = new(StringComparer.OrdinalIgnoreCase);

    public ExportManifest(string root)
    {
        Root = System.IO.Path.GetFullPath(root);
        Directory.CreateDirectory(Root);
        var path = System.IO.Path.Combine(Root, FileName);
        if (!File.Exists(path)) return;
        try
        {
            if (JsonSerializer.Deserialize<ExportManifestDocument>(File.ReadAllText(path), Json) is not { Version: CurrentVersion } saved) return;
            foreach (var file in saved.Files) _files[file.Path] = file;
            foreach (var (name, value) in saved.Facts) _facts[name] = value;
            // What was left out is found again by the run that reads this; only files carry over.
        }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException)
        {
            // An unreadable list means nothing is trusted, and everything is written again.
        }
    }

    /// <summary>The export folder.</summary>
    public string Root { get; }

    public IReadOnlyList<ExportedFile> Files
    {
        get { lock (_gate) return _files.Values.OrderBy(file => file.Path, StringComparer.OrdinalIgnoreCase).ToArray(); }
    }

    public IReadOnlyList<ExportSkipped> Skipped
    {
        get { lock (_gate) return _skipped.Values.ToArray(); }
    }

    /// <summary>
    /// The full path of a file in the export folder. A path that would leave the folder is refused, whatever a game
    /// object is called.
    /// </summary>
    public string PathOf(string relativePath)
    {
        var full = System.IO.Path.GetFullPath(System.IO.Path.Combine(Root, relativePath));
        if (!full.StartsWith(Root.TrimEnd(System.IO.Path.DirectorySeparatorChar) + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"The export path {relativePath} leads outside the export folder.");
        return full;
    }

    /// <summary>The path of a file relative to the export folder, with forward slashes.</summary>
    public string Relative(string fullPath) =>
        System.IO.Path.GetRelativePath(Root, System.IO.Path.GetFullPath(fullPath)).Replace('\\', '/');

    /// <summary>
    /// True when the list has this file and the file on disk still has the size and SHA-256 written down for it, so
    /// it need not be written again. Each file is hashed once per run.
    /// </summary>
    public bool Has(string relativePath)
    {
        var key = Key(relativePath);
        ExportedFile? listed;
        lock (_gate)
        {
            if (_verified.Contains(key)) return true;
            if (!_files.TryGetValue(key, out listed)) return false;
        }
        var path = PathOf(relativePath);
        var info = new FileInfo(path);
        if (!info.Exists || info.Length != listed.Bytes || !Hash(path).Equals(listed.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            lock (_gate) _files.Remove(key);
            return false;
        }
        lock (_gate) _verified.Add(key);
        return true;
    }

    /// <summary>True when every one of these files is listed and unchanged.</summary>
    public bool HasAll(IEnumerable<string> relativePaths) => relativePaths.All(Has);

    /// <summary>Writes down a file that has just been written: its size and SHA-256 are read from disk.</summary>
    public ExportedFile Add(string relativePath, string kind, string? source)
    {
        var key = Key(relativePath);
        var path = PathOf(relativePath);
        var file = new ExportedFile(key, kind, source, new FileInfo(path).Length, Hash(path));
        lock (_gate)
        {
            _files[key] = file;
            _verified.Add(key);
        }
        return file;
    }

    /// <summary>The files written down under a folder of the export (or everything, for an empty prefix).</summary>
    public IReadOnlyList<ExportedFile> Under(string relativeFolder)
    {
        var prefix = Key(relativeFolder).TrimEnd('/') + "/";
        lock (_gate) return _files.Values.Where(file => prefix == "/" || file.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToArray();
    }

    /// <summary>Writes down something that was left out, once.</summary>
    public void Skip(string what, string reason)
    {
        lock (_gate) _skipped[what] = new ExportSkipped(what, reason);
    }

    /// <summary>A fact about the whole export, such as the zone it is of or the units it uses.</summary>
    public void Fact(string name, string value)
    {
        lock (_gate) _facts[name] = value;
    }

    public string? Fact(string name)
    {
        lock (_gate) return _facts.GetValueOrDefault(name);
    }

    /// <summary>
    /// Marks a whole piece of work (a sound set, a mesh with its textures) as finished, by a name and what it was
    /// made from. <see cref="UnitDone"/> answers true for the same name and inputs while every file is unchanged.
    /// </summary>
    public void FinishUnit(string unit, string inputs, IEnumerable<string> relativePaths)
    {
        Fact("unit:" + unit, inputs + "\n" + string.Join('\n', relativePaths.Select(Key)));
        lock (_gate) _unitsDone.Add(unit + "\n" + inputs);
    }

    public bool UnitDone(string unit, string inputs)
    {
        lock (_gate)
            if (_unitsDone.Contains(unit + "\n" + inputs)) return true;
        if (Fact("unit:" + unit) is not { } saved) return false;
        var lines = saved.Split('\n');
        if (lines[0] != inputs || !HasAll(lines.Skip(1).Where(line => line.Length > 0))) return false;
        lock (_gate) _unitsDone.Add(unit + "\n" + inputs);
        return true;
    }

    /// <summary>The files a finished piece of work wrote, as written down by <see cref="FinishUnit"/>.</summary>
    public IReadOnlyList<string> UnitFiles(string unit) =>
        Fact("unit:" + unit) is { } saved ? saved.Split('\n').Skip(1).Where(line => line.Length > 0).ToArray() : [];

    /// <summary>Saves the list. Written to a new file first, so a stop halfway never leaves half a list.</summary>
    public void Save()
    {
        ExportManifestDocument document;
        lock (_gate)
        {
            document = new ExportManifestDocument(CurrentVersion, "Arkive", DateTimeOffset.UtcNow,
                new SortedDictionary<string, string>(_facts, StringComparer.Ordinal),
                _files.Values.OrderBy(file => file.Path, StringComparer.OrdinalIgnoreCase).ToArray(),
                _skipped.Values.OrderBy(item => item.What, StringComparer.OrdinalIgnoreCase).ToArray());
        }
        var path = System.IO.Path.Combine(Root, FileName);
        var temporary = path + ".new";
        File.WriteAllText(temporary, JsonSerializer.Serialize(document, Json), new UTF8Encoding(false));
        File.Move(temporary, path, overwrite: true);
    }

    /// <summary>A game object's name as a file or folder name: characters Windows refuses become an underscore.</summary>
    public static string SafeName(string name)
    {
        var builder = new StringBuilder(name.Length);
        foreach (var character in name)
            builder.Append(character < ' ' || "<>:\"/\\|?*".Contains(character) ? '_' : character);
        var safe = builder.ToString().Trim().TrimEnd('.');
        return safe.Length == 0 ? "_" : safe;
    }

    /// <summary>Refuses to start when the drive of the export folder has less free space than the export needs.</summary>
    public static void RequireFreeSpace(string folder, long bytesNeeded)
    {
        var root = System.IO.Path.GetPathRoot(System.IO.Path.GetFullPath(folder));
        if (string.IsNullOrEmpty(root)) return;
        var free = new DriveInfo(root).AvailableFreeSpace;
        if (free < bytesNeeded)
            throw new IOException($"The export needs about {bytesNeeded / (1024d * 1024 * 1024):N1} GB and {root} has {free / (1024d * 1024 * 1024):N1} GB free.");
    }

    private static string Key(string relativePath) => relativePath.Replace('\\', '/').TrimStart('/');

    private static string Hash(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan);
        return Convert.ToHexString(SHA256.HashData(stream));
    }
}
