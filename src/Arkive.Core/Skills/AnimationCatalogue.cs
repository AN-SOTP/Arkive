using Arkive.Core.Extraction;

namespace Arkive.Core.Skills;

public sealed record MotionSet(string Package, string Path, AnimationSetInfo Info);
public sealed record MotionClip(MotionSet Set, AnimationSequenceInfo Sequence);
public sealed record MotionLabel(string Name, string Command = "", int Props = 0);
public sealed record MotionAction(string File, SkillAction Data, MotionLabel Label)
{
    public string Title => string.IsNullOrWhiteSpace(Label.Name) ? Data.Name : Label.Name;
    public string Display => $"{Title} · {Data.Id} ({File})";
}
public sealed record MotionUse(int Stage, int Variant, float Start, bool Selector, bool Disabled);

/// <summary>One action and one sequence name. Matches are restricted to the selected character's sets.</summary>
public sealed record MotionRow(MotionAction Action, string Name, IReadOnlyList<MotionUse> Uses,
    IReadOnlyList<MotionClip> Matches, IReadOnlyList<MotionAction> Callers)
{
    public MotionClip? Clip => Matches.Count == 1 ? Matches[0] : null;
    public string SetName => Clip?.Set.Info.Name ?? (Matches.Count > 1 ? "Multiple sets" : "—");
    public string Status => Name.Length == 0 ? "No clip" : Matches.Count == 0 ? "Unresolved" : Uses.Count == 0 ? "Set only" :
        Matches.Count > 1 ? "Ambiguous" : Uses.All(u => u.Disabled) ? "Disabled" :
        Uses.All(u => u.Selector) ? "Stance" : "Direct";
    public string Kind => Action.Label.Command.Length > 0 ? "Emote" : Action.Label.Props > 0 ? "Interaction" :
        Name.StartsWith("Idle", StringComparison.OrdinalIgnoreCase) ? "Idle" :
        Name.StartsWith("Walk", StringComparison.OrdinalIgnoreCase) || Name.StartsWith("Run", StringComparison.OrdinalIgnoreCase)
            ? "Movement" : Uses.Count == 0 ? "Other" : Action.File == AnimationCatalogue.Common ? "Common" : "Class";
    public bool CanCompare => Clip is { } clip &&
        clip.Set.Info.Sequences.Count(s => s.Name.Equals(clip.Sequence.Name, StringComparison.OrdinalIgnoreCase)) == 1;
}

public sealed record AnimationCatalogue(ClassLook Look, IReadOnlyList<MotionRow> Rows, IReadOnlyList<MotionClip> Clips)
{
    public const string Common = "COMMONACTION";
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;

    public static IReadOnlyList<MotionRow> Resolve(IEnumerable<MotionAction> actions, IEnumerable<MotionClip> clips)
    {
        var available = clips.ToLookup(c => c.Sequence.Name, Names);
        var links = new List<(MotionAction Action, string Name, MotionUse[] Uses)>();
        foreach (var action in actions)
        {
            var groups = new Dictionary<string, List<MotionUse>>(Names);
            for (int i = 0; i < action.Data.Stages.Count; i++)
            {
                int variant = action.Data.VariantStarts.Count(v => v <= i);
                foreach (var n in action.Data.Stages[i].Notifies)
                {
                    if (n.Kind is not ("Anim" or "Stance_Anim")) continue;
                    IReadOnlyList<string> names = n.Kind == "Stance_Anim" ? n.StanceCandidates :
                        string.IsNullOrWhiteSpace(n.Asset) ? [] : [n.Asset];
                    foreach (var name in names)
                    {
                        if (!groups.TryGetValue(name, out var uses)) groups.Add(name, uses = []);
                        uses.Add(new MotionUse(i + 1, variant, n.Start, n.Kind == "Stance_Anim", n.Disabled));
                    }
                }
            }
            if (groups.Count == 0) links.Add((action, "", []));
            foreach (var (name, uses) in groups) links.Add((action, name, uses.ToArray()));
        }
        var reverse = links.Where(l => l.Name.Length != 0).ToLookup(l => l.Name, l => l.Action, Names);
        return links.Select(l => new MotionRow(l.Action, l.Name, l.Uses,
            l.Name.Length == 0 ? [] : available[l.Name].ToArray(), reverse[l.Name].ToArray())).ToArray();
    }

    public static AnimationCatalogue Load(string packagesRoot, string classFile, MotionLabels? labels = null,
        CancellationToken token = default)
    {
        var game = ExportGame.Open(packagesRoot);
        var look = CharacterLooks.ForClass(packagesRoot, classFile, token)
            ?? throw new InvalidDataException($"No player appearance found for {classFile}.");
        var actions = new List<MotionAction>();
        using var stream = File.OpenRead(Path.Combine(game.EfGameDirectory, "data3.lpk"));
        foreach (var entry in SkillEffectNameSidecar.FindActionFiles(LostArkDataArchive.ReadEntries(stream, token)))
        {
            var file = Path.GetFileNameWithoutExtension(entry.Path).ToUpperInvariant();
            if (file != Common && !Names.Equals(file, classFile)) continue;
            token.ThrowIfCancellationRequested();
            foreach (var action in SkillActionReader.Read(LostArkDataArchive.Read(stream, entry)))
                actions.Add(new(file, action, labels?.Find(file, action.Id) ?? new MotionLabel("")));
        }
        if (!actions.Any(a => a.File == Common) || !actions.Any(a => Names.Equals(a.File, classFile)))
            throw new InvalidDataException($"Missing common or {classFile} actions.");

        // A class may name only its combat and vehicle sets. Derive the two conventional body
        // aliases from the look, but require actual AnimSet membership, not a package name hit.
        var candidates = look.AnimSets.Where(s => !s.Object.Contains("_Vehicle_", StringComparison.OrdinalIgnoreCase)).ToList();
        if (look.DefaultMesh is { } body) candidates.Add(new(body.Package, body.Package + "_Ani"));
        var code = look.Name.Split('.').Last();
        if (code.StartsWith("PC_", StringComparison.OrdinalIgnoreCase))
            candidates.Add(new(code + "_00", code + "_00_Ani"));
        var clips = new List<MotionClip>();
        foreach (var group in candidates.GroupBy(c => c.Package, Names))
        {
            token.ThrowIfCancellationRequested();
            using var package = game.OpenPackage(group.Key);
            if (package is null) continue;
            foreach (var (index, name) in AnimationSetInfo.SetsOf(package))
            {
                if (!group.Any(c => Names.Equals(c.Object, name)) ||
                    AnimationSetInfo.Read(package, index) is not { } info) continue;
                var set = new MotionSet(group.Key, package.Path, info);
                clips.AddRange(info.Sequences.Where(s => s.Name.Length != 0).Select(s => new MotionClip(set, s)));
            }
        }
        token.ThrowIfCancellationRequested();
        var rows = Resolve(actions, clips).ToList();
        // Locomotion, poses and other engine-driven clips need not have an action record.
        var linked = rows.SelectMany(row => row.Matches).ToHashSet(ReferenceEqualityComparer.Instance);
        foreach (var clip in clips.Where(c => !linked.Contains(c)))
        {
            var name = clip.Sequence.Name;
            rows.Add(new(new(clip.Set.Info.Name, new(0, name, []), new(name)), name, [], [clip], []));
        }
        return new(look, rows, clips);
    }
}
