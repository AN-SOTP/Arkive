using System.Buffers.Binary;
using Arkive.Core.Assets;
using Arkive.Core.Discovery;
using Arkive.Core.Extraction;
using Arkive.Core.Skills;
using Arkive.Core.Viewer;

namespace Arkive.Core.Animations;

/// <summary>
/// Checked sequence-level replacement. A sequence consists of the
/// target's tagged fields followed by a native block (zero raw tracks and one legacy ACL buffer).
/// </summary>
public static class MotionReplacementTrial
{
    public sealed record Result(int TargetExport, int SourceExport, int BeforeSize, int AfterSize, int Tracks, int Frames, float Hz);
    private sealed record Block(int Start, int Tracks, int Frames, float Hz, float Length);

    public static Result Verify(ExportGame game, MotionClip target, MotionClip source)
    {
        using var package = game.OpenPackage(target.Set.Package)
            ?? throw new InvalidDataException("Animation package not found.");
        return Compile(package, target, source).Report;
    }

    internal sealed record Candidate(Result Report, byte[] Bytes, int NativeStart);

    internal static Candidate Compile(ExportPackage package, MotionClip target, MotionClip? source,
        Func<int, float, byte[]>? encode = null)
    {
        if (source != null ? !MotionPreview.Compatible(target, source) :
            encode == null || target.Sequence.Frames is not > 1 || target.Sequence.Notifies.Count != 0 ||
            target.Sequence.RateScale is <= 0)
            throw new InvalidDataException("Only same-set clips with matching schedules and no sequence events are supported.");
        var set = target.Set.Info;
        if (!string.Equals(package.Path, target.Set.Path, StringComparison.OrdinalIgnoreCase) ||
            !package.NameOf(set.ExportIndex).Equals(set.Name, StringComparison.OrdinalIgnoreCase) ||
            package.ClassOf(set.ExportIndex) != "animset")
            throw new InvalidDataException("Animation package changed.");
        var names = package.Catalog.Names;
        var properties = LevelProperties.Read(package.Read(set.ExportIndex), names, out _)
            ?? throw new InvalidDataException("Cannot read the animation set.");
        var refs = properties.Objects("sequences");
        var actual = AnimationSetInfo.Read(package, set.ExportIndex);
        if (actual == null || !actual.TrackBones.SequenceEqual(set.TrackBones, StringComparer.OrdinalIgnoreCase))
            throw new InvalidDataException("Track order changed.");

        int Resolve(MotionClip clip)
        {
            var indexes = actual.Sequences.Select((s, i) => (s, i))
                .Where(item => item.s.Name.Equals(clip.Sequence.Name, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (indexes.Length != 1 || indexes[0].s.Frames != clip.Sequence.Frames ||
                indexes[0].s.LengthSeconds != clip.Sequence.LengthSeconds || indexes[0].s.RateScale != clip.Sequence.RateScale ||
                indexes[0].s.Notifies.Count != 0)
                throw new InvalidDataException("Animation metadata changed or the sequence is ambiguous.");
            var id = refs[indexes[0].i];
            if (id <= 0 || id > package.Catalog.Exports.Count || package.ClassOf(id) != "animsequence")
                throw new InvalidDataException("Expected a local sequence export.");
            return id;
        }

        int to = Resolve(target), from = source == null ? 0 : Resolve(source);
        var original = package.Read(to);
        var a = Read(original, names, target);
        byte[] native;
        if (source != null)
        {
            var donor = package.Read(from);
            var b = Read(donor, names, source);
            if (to == from || a.Hz != b.Hz || a.Length != b.Length)
                throw new InvalidDataException("Sequence identity or timing mismatch.");
            native = donor[b.Start..];
        }
        else
        {
            var encoded = encode!(a.Frames, a.Hz);
            native = new byte[checked(encoded.Length + 8)];
            BinaryPrimitives.WriteInt32LittleEndian(native.AsSpan(4), encoded.Length);
            encoded.CopyTo(native, 8);
        }

        var trial = new byte[checked(a.Start + native.Length)];
        original.AsSpan(0, a.Start).CopyTo(trial);
        native.CopyTo(trial, a.Start);
        var check = Read(trial, names, target);
        if (check != a || !trial.AsSpan(0, check.Start).SequenceEqual(original.AsSpan(0, a.Start)) ||
            !trial.AsSpan(check.Start).SequenceEqual(native) ||
            trial.AsSpan().SequenceEqual(original))
            throw new InvalidDataException("Sequence substitution failed verification.");
        return new(new(to, from, original.Length, trial.Length, a.Tracks, a.Frames, a.Hz), trial, a.Start);
    }

    private static Block Read(byte[] data, IReadOnlyList<UnrealNameEntry> names, MotionClip clip)
    {
        var props = LevelProperties.Read(data, names, out int start)
            ?? throw new InvalidDataException("Unreadable animation properties.");
        var sequence = clip.Sequence;
        bool EnumIs(string field, string expected) =>
            props.Find(field)?.Value is { Length: 8 } bytes &&
            BinaryPrimitives.ReadUInt32LittleEndian(bytes) < names.Count &&
            names[BinaryPrimitives.ReadInt32LittleEndian(bytes)].Value.Equals(expected, StringComparison.OrdinalIgnoreCase) &&
            BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(4)) == 0;

        if (props.Count != 6 || props.Any(p => p.ArrayIndex != 0) ||
            !string.Equals(props.Text("sequencename"), sequence.Name, StringComparison.OrdinalIgnoreCase) ||
            props.Int("numframes") != sequence.Frames || props.Float("sequencelength") != sequence.LengthSeconds ||
            !EnumIs("keyencodingformat", "AKF_ACLDefault") || !EnumIs("rotationcompressionformat", "ACF_Float96NoW") ||
            props.Find("compressedtrackoffsets")?.Value is not { Length: 8 } offsets ||
            BinaryPrimitives.ReadInt64LittleEndian(offsets) != 1)
            throw new InvalidDataException("Unsupported sequence properties, events or offset table.");
        var block = data.AsSpan(start);
        if (block.Length < 48 || BinaryPrimitives.ReadInt32LittleEndian(block) != 0 ||
            BinaryPrimitives.ReadInt32LittleEndian(block[4..]) != block.Length - 8 ||
            BinaryPrimitives.ReadInt32LittleEndian(block[8..]) != block.Length - 8 ||
            BinaryPrimitives.ReadUInt32LittleEndian(block[16..]) != 0xAC10AC10 ||
            BinaryPrimitives.ReadInt32LittleEndian(block[20..]) != 5)
            throw new InvalidDataException("Not the supported legacy ACL layout.");

        // Legacy ACL stores FNV-1a over the tag through the end of the clip, excluding size and checksum.
        uint checksum = 2166136261u;
        foreach (byte value in block[16..]) checksum = unchecked((checksum ^ value) * 16777619u);
        if (checksum != BinaryPrimitives.ReadUInt32LittleEndian(block[12..]))
            throw new InvalidDataException("Damaged animation buffer.");
        int tracks = BinaryPrimitives.ReadUInt16LittleEndian(block[24..]);
        int frames = BinaryPrimitives.ReadInt32LittleEndian(block[36..]);
        float hz = BinaryPrimitives.ReadSingleLittleEndian(block[40..]);
        if (tracks != clip.Set.Info.TrackBones.Count || frames != sequence.Frames ||
            !float.IsFinite(hz) || hz <= 0 || sequence.LengthSeconds is not float duration ||
            !float.IsFinite(duration) || Math.Abs((frames - 1) / hz - duration) > .0001f)
            throw new InvalidDataException("The compressed motion does not match the declared schedule.");
        return new(start, tracks, frames, hz, duration);
    }
}
