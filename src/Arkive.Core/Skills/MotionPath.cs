namespace Arkive.Core.Skills;

public sealed record MotionSection(int Stage, MotionClip Clip, double Seconds, double Rate, float Start = 0)
{
    public bool Loop { get; init; }
}

/// <summary>One reachable animation path. Stage destinations restart at each variant.</summary>
public sealed record MotionPath(int Variant, IReadOnlyList<MotionSection> Parts)
{
    public double Seconds => Parts.Sum(p => p.Seconds);
    public string Label => $"Variant {Variant} · {Parts.Count} sections · {Seconds:0.##} s";
    public override string ToString() => $"{Label} · starts at stage {Parts[0].Stage}";
    public string Order => string.Join(" → ", Parts.Select(p => p.Clip.Sequence.Name));

    // Split effects at the same boundaries as the stitched clip. A stage may play
    // more than one animation; never fire all of its effects again on each part.
    public SkillBranch Playback(SkillAction action) => new(Label, Parts.Select((part, index) =>
    {
        var stage = action.Stages[part.Stage - 1];
        float rate = stage.PlaybackRate;
        float duration = (float)part.Seconds;
        bool first = index == 0 || Parts[index - 1].Stage != part.Stage;
        var next = index + 1 < Parts.Count && Parts[index + 1].Stage == part.Stage ? Parts[index + 1] : null;
        var events = new List<SkillActionNotify>
        {
            new("Anim", 0, duration, null, part.Clip.Sequence.Name, null, []) { LoopAnimation = part.Loop }
        };
        foreach (var n in stage.Notifies)
        {
            if (n.Disabled || !n.IsParticle || n.IsCamera || (!first && n.Start < part.Start) ||
                (next != null && n.Start >= next.Start)) continue;
            // The stitched motion trims the initial wait; keep opening cues on frame zero.
            float at = Math.Max(0, n.Start - part.Start) / rate;
            if (at <= duration + .0001f) events.Add(n with { Start = at, Duration = n.Duration / rate });
        }
        return stage with { Duration = duration, Rate = (float)part.Rate, Notifies = events };
    }).ToArray());

    public static IReadOnlyList<MotionPath> For(MotionRow row, IReadOnlyList<MotionRow> catalogue)
    {
        var data = row.Action.Data;
        if (row.Clip is not { } selected || data.Stages.Count < 2) return [];
        var links = catalogue.Where(r => ReferenceEquals(r.Action, row.Action))
            .ToDictionary(r => r.Name, StringComparer.OrdinalIgnoreCase);
        var paths = new List<MotionPath>();
        var starts = data.VariantStarts;
        for (int v = 0; v < starts.Count; v++)
        {
            int first = starts[v], end = v + 1 < starts.Count ? starts[v + 1] : data.Stages.Count;
            var seen = new HashSet<int>();
            // There can be alternate starts in one block, e.g. normal vs identity state.
            for (int entry = first; entry < end; entry++)
            {
                if (seen.Contains(entry)) continue;
                var parts = new List<MotionSection>();
                var visited = new HashSet<int>();
                var valid = true;
                int i = entry;
                while (i >= first && i < end && visited.Add(i))
                {
                    seen.Add(i);
                    var stage = data.Stages[i];
                    var rate = stage.PlaybackRate;
                    var events = stage.Notifies.Where(n => !n.Disabled && n.Kind is "Anim" or "Stance_Anim")
                        .OrderBy(n => n.Start).ToArray();
                    for (int j = 0; j < events.Length; j++)
                    {
                        var n = events[j];
                        string? name = n.Kind == "Anim" ? n.Asset :
                            n.StanceCandidates.FirstOrDefault(s => s.Equals(row.Name, StringComparison.OrdinalIgnoreCase));
                        if (name == null || !links.TryGetValue(name, out var link)) { valid = false; break; }
                        var clip = link.Clip ?? link.Matches.FirstOrDefault(c => ReferenceEquals(c.Set, selected.Set));
                        if (clip == null || clip.Sequence.Frames is not > 0 ||
                            !clip.Set.Info.TrackBones.SequenceEqual(selected.Set.Info.TrackBones, StringComparer.OrdinalIgnoreCase))
                        { valid = false; break; }
                        double until = j + 1 < events.Length ? events[j + 1].Start : stage.Duration;
                        var length = until - n.Start;
                        if (length <= 0) length = n.Duration > 0 ? n.Duration : clip.Sequence.LengthSeconds ?? 0;
                        var speed = rate * (clip.Sequence.RateScale ?? 1);
                        if (!(length > 0 && speed > 0)) { valid = false; break; }
                        parts.Add(new(i + 1, clip, length / rate, speed, n.Start) { Loop = n.LoopAnimation });
                    }
                    if (!valid || stage.NextStage is not { } next || next <= 0 || next >= end - first) break;
                    i = first + next;
                }
                if (valid && parts.Count > 1 && parts.Any(p => ReferenceEquals(p.Clip, selected)) &&
                    parts.Sum(p => p.Seconds) is > 0 and <= 180)
                    paths.Add(new(v + 1, parts));
            }
        }
        return paths;
    }
}
