using Arkive.Core.Skills;

namespace Arkive.Core.Viewer;

public sealed record SkillAnimationSource(string PackagePath, string Name);

/// <summary>Bind each skill clip to the body, independently of any socketed parts playing the same clip.</summary>
public sealed class SkillAnimationResolver(IEnumerable<string> bodyBones, IEnumerable<string> clips)
{
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    private readonly HashSet<string> _bones = new(bodyBones, Names);
    private readonly HashSet<string> _missing = new(clips, Names);
    private readonly List<ModelViewerAnimationSet> _sets = [];

    public IReadOnlyList<ModelViewerAnimationSet> Sets => _sets;
    public IReadOnlySet<string> Missing => _missing;

    public static IEnumerable<SkillAnimationSource> Candidates(ClassLook look, string actionFile,
        IEnumerable<SkillAnimationSource> sources)
    {
        var attached = look.Weapons.Select(part => part.AnimSetName).OfType<string>().ToHashSet(Names);
        var named = look.AnimSets.Select(set => set.Object).ToHashSet(Names);
        var form = actionFile + "_ani";
        var combat = look.AnimSets.FirstOrDefault(set => !attached.Contains(set.Object))?.Package + "_ani";
        var body = look.DefaultMesh?.Package + "_ani";
        // Some socketed parts share the body's set. Defer their sets, but do not discard them.
        return sources.OrderByDescending(source => Names.Equals(source.Name, form))
            .ThenByDescending(source => Names.Equals(source.Name, combat))
            .ThenByDescending(source => Names.Equals(source.Name, body))
            .ThenBy(source => attached.Contains(source.Name))
            .ThenByDescending(source => named.Contains(source.Name));
    }

    private bool Compatible(IReadOnlyList<string> tracks)
    {
        if (tracks.Count == 0) return false;
        if (_bones.Count == 0) return true; // UModel fallback geometry: the viewer checks the actual glTF joints.
        var matched = tracks.Count(_bones.Contains);
        return (matched > 1 || matched == 1 && _bones.Count == 1) && matched * 2 >= Math.Min(_bones.Count, tracks.Count);
    }

    public bool Include(ModelViewerAnimationSet set, bool includeIdleReference = false)
    {
        if (!Compatible(set.Bones)) return false;
        var found = set.Animations.Where(clip => clip.Frames > 0 && _missing.Remove(clip.Name)).ToArray();
        if (found.Length == 0) return true;
        if (includeIdleReference && !found.Any(IsIdle) && !_sets.Any(s => s.Animations.Any(IsIdle)) &&
            set.Animations.FirstOrDefault(IsIdle) is { } idle)
            found = [.. found, idle];
        _sets.Add(set with { Animations = found });
        return true;

        static bool IsIdle(ModelViewerAnimation clip) => clip.Frames > 0 && Names.Equals(clip.Name, "Idle_Battle_1");
    }
}
