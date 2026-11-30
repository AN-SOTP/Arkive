using System.Buffers.Binary;
using System.Text;
using Arkive.Core.Audio;

namespace Arkive.Core.Extraction;

/// <summary>A loop a .wem file's sampler chunk names: its first and last sample, and how often it plays (0: without end).</summary>
public sealed record SoundWemLoop(long StartSample, long EndSample, long PlayCount);

/// <summary>A cue point of a .wem file: its id, the sample it is at, and its label when it has one.</summary>
public sealed record SoundWemMarker(uint Id, long Sample, string? Label);

/// <summary>
/// What a .wem file says about itself beyond its format: its loop (from the <c>smpl</c> chunk) and its cue points
/// (from the <c>cue </c> chunk, with their labels). Values are the file's own; nothing is worked out.
/// </summary>
public sealed record SoundWemInfo(WemFormat? Format, int BitsPerSample, SoundWemLoop? Loop, IReadOnlyList<SoundWemMarker> Markers)
{
    /// <summary>Reads a whole .wem file's chunks.</summary>
    public static SoundWemInfo Read(ReadOnlySpan<byte> wem)
    {
        var format = WemAudio.ReadFormat(wem);
        if (format is null) return new SoundWemInfo(null, 0, null, []);
        var bits = 0;
        SoundWemLoop? loop = null;
        var cues = new List<(uint Id, long Sample)>();
        var labels = new Dictionary<uint, string>();
        var at = 12;
        while (at + 8 <= wem.Length)
        {
            var size = BinaryPrimitives.ReadUInt32LittleEndian(wem[(at + 4)..]);
            var body = wem[(at + 8)..];
            // The audio itself may be cut short in a file that is only partly there; chunks after it are then not read.
            if (size > (uint)body.Length) break;
            body = body[..(int)size];
            var tag = wem.Slice(at, 4);
            if (tag.SequenceEqual("fmt "u8) && body.Length >= 16)
            {
                bits = BinaryPrimitives.ReadUInt16LittleEndian(body[14..]);
            }
            else if (tag.SequenceEqual("smpl"u8) && body.Length >= 36 + 24 && BinaryPrimitives.ReadUInt32LittleEndian(body[28..]) >= 1)
            {
                var first = body[36..];
                loop = new SoundWemLoop(
                    BinaryPrimitives.ReadUInt32LittleEndian(first[8..]),
                    BinaryPrimitives.ReadUInt32LittleEndian(first[12..]),
                    BinaryPrimitives.ReadUInt32LittleEndian(first[20..]));
            }
            else if (tag.SequenceEqual("cue "u8) && body.Length >= 4)
            {
                var count = BinaryPrimitives.ReadUInt32LittleEndian(body);
                for (var index = 0; index < count && 4 + (index + 1) * 24 <= body.Length; index++)
                {
                    var cue = body[(4 + index * 24)..];
                    cues.Add((BinaryPrimitives.ReadUInt32LittleEndian(cue), BinaryPrimitives.ReadUInt32LittleEndian(cue[20..])));
                }
            }
            else if (tag.SequenceEqual("LIST"u8) && body.Length >= 4 && body[..4].SequenceEqual("adtl"u8))
            {
                ReadLabels(body[4..], labels);
            }
            at += 8 + (int)size + (int)(size & 1);
        }
        var markers = cues.Select(cue => new SoundWemMarker(cue.Id, cue.Sample, labels.GetValueOrDefault(cue.Id))).ToArray();
        return new SoundWemInfo(format, bits, loop, markers);
    }

    private static void ReadLabels(ReadOnlySpan<byte> list, Dictionary<uint, string> labels)
    {
        var at = 0;
        while (at + 8 <= list.Length)
        {
            var size = BinaryPrimitives.ReadUInt32LittleEndian(list[(at + 4)..]);
            if (size > (uint)(list.Length - at - 8)) return;
            var body = list.Slice(at + 8, (int)size);
            if (list.Slice(at, 4).SequenceEqual("labl"u8) && body.Length >= 4)
            {
                var text = Encoding.UTF8.GetString(body[4..]);
                var end = text.IndexOf('\0');
                if (end >= 0) text = text[..end];
                if (text.Length > 0) labels[BinaryPrimitives.ReadUInt32LittleEndian(body)] = text;
            }
            at += 8 + (int)size + (int)(size & 1);
        }
    }
}
