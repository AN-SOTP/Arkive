using System.Buffers.Binary;
using Arkive.Core.Skills;

namespace Arkive.Core.Mods;

internal static class NightmareWarnings
{
    private const int Nightmare = 2;
    private sealed record Edit(int At, int Length, byte[] Bytes);
    private sealed record Warning(int Start, int CountAt, SkillActionNotify Notify)
    {
        public long Id => Notify.Decal!.SkillEffectId;
    }

    private sealed record Stage(SkillActionStage Data, int Start, List<Warning> Warnings)
    {
        public string? Animation => Data.Notifies.FirstOrDefault(n => n.Kind == "Anim")?.Asset;
        public float End => Data.Notifies.FirstOrDefault(n => n.Branch != null)?.Start ?? Data.Duration;
        public IEnumerable<long?> Hits => Data.Notifies.Where(n => n.SkillEffectId != null).Select(n => n.SkillEffectId);
        public float? Impact(long id) => Data.Notifies.FirstOrDefault(n => n.SkillEffectId == id)?.Start;
    }

    private static int Word(byte[] data, int at) => BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(at));

    public static byte[] Build(byte[] data)
    {
        var tokens = SkillActionReader.Tokenise(data).Where(t => t.Value.StartsWith("CEFActionNotify_", StringComparison.Ordinal)).ToArray();
        var pos = 0;
        var edits = new List<Edit>();
        foreach (var action in SkillActionReader.Read(data))
        {
            var stages = new List<Stage>();
            foreach (var stage in action.Stages)
            {
                var start = stage.Notifies.Count == 0 ? -1 : tokens[pos].Offset;
                var warnings = new List<Warning>();
                foreach (var notify in stage.Notifies)
                {
                    var token = tokens[pos++];
                    if (token.Value != "CEFActionNotify_" + notify.Kind) throw new InvalidDataException("Unexpected notify order.");
                    if (notify.Decal is not { } decal) continue;
                    if (SkillActionReader.CombatValuesStart(data, token.End) is not { } at || Word(data, at) != 100 ||
                        Word(data, at + 92) != decal.Modes.Count)
                        throw new InvalidDataException("Unknown warning layout.");
                    var end = at + 96 + 4 * decal.Modes.Count;
                    var warning = new Warning(token.Offset, at + 92, notify);
                    warnings.Add(warning);
                    if (decal.Modes.Count > 0 && !decal.Modes.Contains(Nightmare))
                    {
                        edits.Add(new(at + 92, 4, BitConverter.GetBytes(decal.Modes.Count + 1)));
                        edits.Add(new(end, 0, BitConverter.GetBytes(Nightmare)));
                    }
                }
                stages.Add(new(stage, start, warnings));
            }
            var starts = action.VariantStarts.Append(stages.Count).ToArray();
            if (starts.Length < 3 || !stages.Any(s => s.Warnings.Count > 0)) continue;
            var variants = action.VariantStarts.Select((from, i) => stages.GetRange(from, starts[i + 1] - from)).ToArray();
            foreach (var target in variants)
            for (var index = 0; index < target.Count; index++)
            {
                var stage = target[index];
                if (stage.Start < 4 || stage.Animation == null) continue;
                var known = stage.Warnings.Select(w => w.Id).ToHashSet();
                var missing = variants.Where(v => v != target && index < v.Count)
                    .Where(v => v[index].Animation == stage.Animation && v[index].Data.Name == stage.Data.Name)
                    .SelectMany(v => v[index].Warnings.Where(w => !known.Contains(w.Id) &&
                        (stage.Hits.Contains(w.Id) || v[index].Hits.SequenceEqual(stage.Hits) ||
                         LaterImpactMatches(v, target, index, w.Id)) && w.Notify.Start < stage.End)
                        .Select(w => (Warning: w, Source: v[index])))
                    .DistinctBy(pair => (pair.Warning.Id, pair.Warning.Notify.Start)).ToArray();
                if (missing.Length == 0) continue;
                var count = Word(data, stage.Start - 4);
                var section = data.AsSpan(stage.Start);
                var next = section.IndexOf("CEFActionStage\0"u8);
                if (next > 0) section = section[..next];
                if (count != section.Count("CEFActionNotify_"u8))
                    throw new InvalidDataException($"Unrecognised stage count in {action.Id}, stage {index}.");
                var points = new List<(int Offset, float Time)>();
                for (var cursor = 0; points.Count < count;)
                {
                    var indexInStage = section[cursor..].IndexOf("CEFActionNotify_"u8);
                    if (indexInStage < 0) throw new InvalidDataException("Incomplete notify list.");
                    var offset = stage.Start + cursor + indexInStage - 4;
                    cursor += indexInStage + 16;
                    var size = Word(data, offset);
                    if (size is < 17 or > 512 || data[offset + 3 + size] != 0)
                        throw new InvalidDataException("Invalid notify type.");
                    points.Add((offset, BitConverter.ToSingle(data, offset + 4 + size + 16)));
                }
                edits.Add(new(stage.Start - 4, 4, BitConverter.GetBytes(count + missing.Length)));
                foreach (var (warning, source) in missing.OrderBy(pair => pair.Warning.Notify.Start))
                {
                    var copy = new byte[warning.CountAt - warning.Start + 8];
                    data.AsSpan(warning.Start, copy.Length - 8).CopyTo(copy);
                    BinaryPrimitives.WriteInt32LittleEndian(copy.AsSpan(^8), 1);
                    BinaryPrimitives.WriteInt32LittleEndian(copy.AsSpan(^4), Nightmare);
                    const int header = 4 + 32;
                    var sourceEnd = source.Impact(warning.Id) ?? source.End;
                    var targetEnd = stage.Impact(warning.Id) ?? stage.End;
                    var startTime = warning.Notify.Start;
                    if (targetEnd < sourceEnd && Math.Abs(startTime + warning.Notify.Duration - sourceEnd) < .01f)
                    {
                        startTime = Math.Max(0, targetEnd - warning.Notify.Duration);
                        BinaryPrimitives.WriteSingleLittleEndian(copy.AsSpan(header + 16), startTime);
                        BinaryPrimitives.WriteSingleLittleEndian(copy.AsSpan(header + 20), startTime);
                        BinaryPrimitives.WriteSingleLittleEndian(copy.AsSpan(header + 24), targetEnd - startTime);
                    }
                    var at = points.FirstOrDefault(p => p.Time >= startTime, points[^1]).Offset;
                    edits.Add(new(at, 0, copy));
                }
            }
        }
        if (pos != tokens.Length) throw new InvalidDataException("Inconsistent action file.");
        using var output = new MemoryStream(data.Length + 65536);
        var fromByte = 0;
        foreach (var edit in edits.OrderBy(e => e.At))
        {
            output.Write(data, fromByte, edit.At - fromByte);
            output.Write(edit.Bytes);
            fromByte = edit.At + edit.Length;
        }
        output.Write(data, fromByte, data.Length - fromByte);
        return output.ToArray();
    }

    private static bool LaterImpactMatches(List<Stage> source, List<Stage> target, int index, long id)
    {
        for (var i = index; i < Math.Min(source.Count, target.Count); i++)
        {
            if (source[i].Animation != target[i].Animation || source[i].End != target[i].End) return false;
            if (source[i].Impact(id) is { } time) return target[i].Impact(id) == time;
            if (source[i].Data.Notifies.Any(n => n.Branch is { IsNext: false }) ||
                target[i].Data.Notifies.Any(n => n.Branch is { IsNext: false })) return false;
        }
        return false;
    }
}
