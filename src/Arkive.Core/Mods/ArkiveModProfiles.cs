using System.Text.Json;
using Arkive.Core.Tweaks;

namespace Arkive.Core.Mods;

/// <summary>A local selection, not a backup of the actual mod files.</summary>
public sealed record ModSetting(string ModId, string Name, string FileSha256, bool Enabled, int Priority)
{
    public static ModSetting From(ArkiveModLibraryEntry mod) =>
        new(mod.ModId, mod.Manifest.Name, mod.FileSha256, mod.Enabled, mod.Priority);
}

public sealed record ModProfile(string Name, DateTimeOffset SavedAt, IReadOnlyList<ModSetting> Mods)
{
    public override string ToString() => Name;

    public static ModProfile Capture(string name, IEnumerable<ArkiveModLibraryEntry> mods) =>
        new(name.Trim(), DateTimeOffset.UtcNow, mods.Where(m => !TweakModService.IsTweakMod(m)).Select(ModSetting.From).ToArray());

    // A profile describes the full selection. Later additions are switched off, never removed.
    public ModProfileReview Review(ArkiveModLibraryManifest library, IReadOnlySet<string> missingFiles)
    {
        var saved = Mods.ToDictionary(m => m.ModId, StringComparer.OrdinalIgnoreCase);
        var changes = new List<ModSetting>();
        var notes = new List<string>();
        foreach (var mod in library.Mods.Where(m => !TweakModService.IsTweakMod(m)))
        {
            saved.Remove(mod.ModId, out var prior);
            var target = ModSetting.From(mod) with { Enabled = prior?.Enabled ?? false, Priority = prior?.Priority ?? mod.Priority };
            var detail = new List<string>();
            if (prior is null) detail.Add("added since save");
            else if (prior.FileSha256 != mod.FileSha256) detail.Add("file changed");
            if (missingFiles.Contains(mod.ModId))
            {
                detail.Add("file missing · kept current settings");
                target = ModSetting.From(mod);
            }
            if (target.Enabled != mod.Enabled) detail.Add(target.Enabled ? "enable" : "disable");
            if (target.Priority != mod.Priority) detail.Add($"priority {mod.Priority} → {target.Priority}");
            if (target.Enabled != mod.Enabled || target.Priority != mod.Priority) changes.Add(target);
            if (detail.Count > 0) notes.Add($"{mod.Manifest.Name}  ·  {string.Join(", ", detail)}");
        }
        notes.AddRange(saved.Values.Select(m => $"{m.Name}  ·  no longer in library"));
        return new(changes, notes);
    }
}

public sealed record ModProfileReview(IReadOnlyList<ModSetting> Changes, IReadOnlyList<string> Notes);

public sealed record ModProfiles(int SchemaVersion, IReadOnlyList<ModProfile> Saved, ModProfile? LastApplied);

public sealed class ModProfileStore(string stateDirectory)
{
    public const string SnapshotName = "Last applied";
    private readonly string _path = Path.Combine(stateDirectory, "arkive-mod-profiles.json");

    public ModProfiles Load()
    {
        if (!File.Exists(_path)) return new(1, [], null);
        var data = JsonSerializer.Deserialize<ModProfiles>(File.ReadAllBytes(_path), ArkiveModFileService.JsonOptions);
        if (data is not { SchemaVersion: 1, Saved: not null }) throw new InvalidDataException("Unsupported mod profiles file.");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var profile in data.LastApplied is null ? data.Saved : data.Saved.Append(data.LastApplied))
        {
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (profile?.Mods is null || string.IsNullOrWhiteSpace(profile.Name) || !names.Add(profile.Name) ||
                profile.Mods.Any(m => m is null || string.IsNullOrWhiteSpace(m.ModId) || !ids.Add(m.ModId) ||
                    m.Priority is < ArkiveModLibrary.MinimumPriority or > ArkiveModLibrary.MaximumPriority))
                throw new InvalidDataException("Invalid mod profile. The saved file has not been changed.");
        }
        return data;
    }

    public void Save(ModProfile profile, bool replace = false)
    {
        if (string.IsNullOrWhiteSpace(profile.Name) || profile.Name.Length > 64 || profile.Name.Any(char.IsControl) ||
            profile.Name.Equals(SnapshotName, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Choose a name of 1–64 characters other than Last applied.");
        var data = Load();
        var saved = data.Saved.Where(p => !p.Name.Equals(profile.Name, StringComparison.OrdinalIgnoreCase)).ToList();
        if (!replace && saved.Count != data.Saved.Count) throw new InvalidOperationException("That profile name is already taken.");
        saved.Add(profile);
        Write(data with { Saved = saved.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToArray() });
    }

    public void Delete(string name)
    {
        var data = Load();
        Write(data with { Saved = data.Saved.Where(p => !p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).ToArray() });
    }

    public void RememberApplied(IEnumerable<ArkiveModLibraryEntry> mods) =>
        Write(Load() with { LastApplied = ModProfile.Capture(SnapshotName, mods) });

    private void Write(ModProfiles data)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temp = _path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(data, ArkiveModFileService.JsonOptions));
            File.Move(temp, _path, overwrite: true);
        }
        finally { File.Delete(temp); }
    }
}
