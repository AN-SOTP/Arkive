namespace Arkive.Core.Skills;

public sealed record SkillTrailBinding(string System, string Track, string Actor, int SkillId);

public static class SkillTrailIndex
{
    public static IReadOnlyList<SkillTrailBinding> Read(string archive, IEnumerable<string> aliases, CancellationToken token)
    {
        const string suffix = "_animnotify_trails";
        var actors = aliases.Where(a => a.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            .Select(a => a[..^suffix.Length]).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var result = new List<SkillTrailBinding>();
        using var stream = File.OpenRead(archive);
        foreach (var entry in LostArkDataArchive.ReadEntries(stream, token))
        {
            token.ThrowIfCancellationRequested();
            if (!entry.Path.EndsWith(".loa", StringComparison.OrdinalIgnoreCase)) continue;
            var actor = Path.GetFileNameWithoutExtension(entry.Path);
            if (!actors.Contains(actor)) continue;
            foreach (var skill in SkillActionReader.Read(LostArkDataArchive.Read(stream, entry)))
            foreach (var notify in skill.Notifies)
                if (notify is { Asset: { } asset, TrailTrack: { } track })
                    result.Add(new(asset, track, actor, skill.Id));
        }
        return result;
    }

    public static SkillTrailBinding[] ForSystem(IEnumerable<SkillTrailBinding> bindings, string package, string system)
    {
        var key = package + "." + system;
        return bindings.Where(b => b.System.Equals(key, StringComparison.OrdinalIgnoreCase))
            .DistinctBy(b => b.Track, StringComparer.OrdinalIgnoreCase)
            .OrderBy(b => b.Actor, StringComparer.OrdinalIgnoreCase).ThenBy(b => b.SkillId)
            .ThenBy(b => b.Track, StringComparer.OrdinalIgnoreCase).ToArray();
    }
}
