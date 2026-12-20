using System.Runtime.InteropServices;

namespace Arkive.Core.Audio;

/// <summary>One decoded recording, interleaved by frame. Only PCM data is held while playing.</summary>
public sealed record MusicPcm(int Rate, int Channels, short[] Samples)
{
    public int Frames => Samples.Length / Channels;

    public static MusicPcm Load(string path, CancellationToken token)
    {
        using var input = File.OpenRead(path);
        using var file = new BinaryReader(input);
        if (file.ReadUInt32() != 0x46464952) throw new InvalidDataException("Expected a RIFF preview.");
        input.Position = 8;
        if (file.ReadUInt32() != 0x45564157) throw new InvalidDataException("Expected a WAV preview.");
        int rate = 0, channels = 0;
        while (input.Position + 8 <= input.Length)
        {
            var tag = file.ReadUInt32();
            var size = file.ReadUInt32();
            var end = input.Position + size;
            if (end > input.Length) throw new InvalidDataException("The decoded audio is incomplete.");
            if (tag == 0x20746D66 && size >= 16)
            {
                var codec = file.ReadUInt16();
                channels = file.ReadUInt16();
                rate = file.ReadInt32();
                input.Position += 6;
                if (codec != 1 || file.ReadUInt16() != 16 || channels is < 1 or > 8 || rate is < 8000 or > 192000)
                    throw new InvalidDataException("Expected a 16-bit PCM preview.");
            }
            else if (tag == 0x61746164 && rate > 0 && size is > 0 and <= 536870912 && size % (channels * 2) == 0)
            {
                var samples = new short[size / 2];
                var bytes = MemoryMarshal.AsBytes(samples.AsSpan());
                while (!bytes.IsEmpty)
                {
                    token.ThrowIfCancellationRequested();
                    var count = Math.Min(bytes.Length, 262144);
                    input.ReadExactly(bytes[..count]);
                    bytes = bytes[count..];
                }
                return new(rate, channels, samples);
            }
            input.Position = end + (size & 1);
        }
        throw new InvalidDataException("The preview has no playable PCM audio.");
    }

    public double Similarity(MusicPcm other, CancellationToken token)
    {
        if (Rate != other.Rate || Channels != other.Channels || Math.Abs(Frames - other.Frames) > Rate / 500) return 0;
        double a = 0, b = 0, dot = 0;
        for (var i = 0; i < Math.Min(Samples.Length, other.Samples.Length); i++)
        {
            if ((i & 65535) == 0) token.ThrowIfCancellationRequested();
            double x = Samples[i], y = other.Samples[i];
            a += x * x;
            b += y * y;
            dot += x * y;
        }
        return a == 0 || b == 0 ? 0 : dot / Math.Sqrt(a * b);
    }
}

/// <summary>Sample-clock timeline shared by seeking, playback, waveform and export. Repeats reuse the same PCM.</summary>
public sealed class MusicTimeline
{
    private sealed record Segment(MusicPcm Pcm, int First, int Last, int Offset, int Span, int Tail);
    private readonly Segment[] _segments;
    private readonly int[] _starts;
    private readonly int _maxTail, _maxLead, _firstLoop;
    public IReadOnlyList<int> Boundaries => _starts;

    public int Rate { get; }
    public int Channels { get; }
    public int IntroFrames { get; }
    public int LoopFrames { get; }
    public int Plays { get; }
    public int Frames { get; }
    public int TailFrames { get; }
    public double Seconds => (double)Frames / Rate;

    public static async Task<MusicTimeline> LoadAsync(MusicVersion version, int plays, SoundCatalog catalog,
        SoundPreviewService preview, CancellationToken token, int? outputRate = null)
    {
        var audio = new List<MusicPcm>();
        var decoded = new Dictionary<uint, MusicPcm>();
        foreach (var part in version.Parts)
        {
            token.ThrowIfCancellationRequested();
            if (decoded.TryGetValue(part.Source, out var existing))
            {
                audio.Add(existing);
                continue;
            }
            var clip = catalog.Clip(part.Source) ?? throw new InvalidDataException($"Missing source {part.Source}.");
            var path = await preview.GetWavAsync(clip, token).ConfigureAwait(false);
            var pcm = await Task.Run(() => MusicPcm.Load(path, token), token).ConfigureAwait(false);
            decoded.Add(part.Source, pcm);
            audio.Add(pcm);
        }
        return new(version, audio, plays, outputRate);
    }

    public MusicTimeline(MusicVersion version, IReadOnlyList<MusicPcm> audio, int plays, int? outputRate = null)
    {
        if (audio.Count != version.Parts.Length || audio.Count is < 1 or > 16 || plays is < 1 or > 32 ||
            (uint)version.CycleStart >= audio.Count || version.Parts.Any(p => p.Repetitions is < 1 or > 16) ||
            version.Parts.Sum(p => p.Repetitions) > 32)
            throw new ArgumentOutOfRangeException(nameof(plays));
        Rate = outputRate ?? audio.Max(a => a.Rate);
        if (Rate <= 0) throw new ArgumentOutOfRangeException(nameof(outputRate));
        Channels = audio[0].Channels;
        if (audio.Any(a => a.Channels != Channels || a.Frames == 0))
            throw new InvalidDataException("The segments have incompatible channels or no samples. Choose a single clip.");
        Plays = version.Loops ? plays : 1;
        var parts = new Segment[audio.Count];
        int FramesAt(double ms) => checked((int)Math.Round(ms * Rate / 1000));
        for (int i = 0; i < audio.Count; i++)
        {
            var part = version.Parts[i];
            var pcm = audio[i];
            var fileLength = (double)pcm.Frames * 1000 / pcm.Rate;
            var end = Math.Min(fileLength, fileLength + part.EndTrimMs);
            var offset = FramesAt(part.PlayAtMs - part.EntryMs);
            var first = FramesAt(Math.Max(0, part.BeginTrimMs));
            var last = FramesAt(end);
            var span = FramesAt((part.ExitMs ?? fileLength) - part.EntryMs);
            var segmentEnd = FramesAt((part.SegmentMs ?? fileLength) - part.EntryMs);
            if (span <= 0 || last <= first || offset + first >= span || offset + last <= 0)
                throw new InvalidDataException("The cue has invalid timing. Choose a single clip instead.");
            parts[i] = new(pcm, first, last, offset, span, Math.Max(0, Math.Min(segmentEnd, offset + last) - span));
        }
        // Store references and sample offsets only. A long repeated raid passage never copies PCM.
        var segments = new List<Segment>();
        var starts = new List<int>();
        int position = 0;
        void Append(int first, int end)
        {
            for (var i = first; i < end; i++)
                for (var r = 0; r < version.Parts[i].Repetitions; r++)
                {
                    starts.Add(position);
                    segments.Add(parts[i]);
                    position = checked(position + parts[i].Span);
                }
        }
        Append(0, version.CycleStart);
        IntroFrames = position;
        _firstLoop = segments.Count;
        for (int pass = 0; pass < Plays; pass++) Append(version.CycleStart, parts.Length);
        Frames = position;
        LoopFrames = (Frames - IntroFrames) / Plays;
        _starts = [.. starts];
        _segments = [.. segments];
        _maxLead = Math.Max(0, parts.Max(s => -(s.Offset + s.First)));
        _maxTail = parts.Max(s => s.Tail);
        TailFrames = _segments[^1].Tail;
    }

    public int LeadFrames => Math.Max(0, -(_segments[0].Offset + _segments[0].First));

    /// <summary>The first segment exit after the generated audio, or the end of a plain clip.</summary>
    public int NextExit(int frame)
    {
        var index = Array.BinarySearch(_starts, frame);
        var next = index >= 0 ? index + 1 : ~index;
        return next < _starts.Length ? _starts[next] : Frames;
    }

    /// <summary>Mix only the incoming segment's pre-entry audio before its entry marker.</summary>
    public void MixLead(int relativeStart, Span<short> samples)
    {
        if (relativeStart >= 0 || relativeStart + samples.Length / Channels > 0)
            throw new ArgumentOutOfRangeException(nameof(relativeStart));
        Mix(_segments[0], -relativeStart, samples);
    }

    /// <summary>Mix up to and past an exit without starting the segments being skipped.</summary>
    public void MixUntilExit(int start, Span<short> samples, int exit, bool continuingLoop)
    {
        if (continuingLoop) Mix(_segments[^1], IntroFrames - _segments[^1].Span - start, samples);
        int first = Array.BinarySearch(_starts, start - _maxTail);
        if (first < 0) first = ~first - 1;
        first = Math.Max(continuingLoop ? _firstLoop : 0, first);
        int count = samples.Length / Channels;
        for (int i = first; i < _starts.Length && _starts[i] < exit && _starts[i] - _maxLead < start + count; i++)
            Mix(_segments[i], _starts[i] - start, samples);
    }

    public int TailAt(int exit)
    {
        int tail = 0;
        for (int i = 0; i < _starts.Length && _starts[i] < exit; i++)
            tail = Math.Max(tail, _segments[i].Tail - (exit - _starts[i] - _segments[i].Span));
        return tail;
    }

    // Repeat positions are absolute frame counts. Carry post-exit tails over the next entry without introducing a gap.
    public void Render(int start, Span<short> samples, int fadeFrames = 0, bool includeTail = false, bool continuingLoop = false)
    {
        samples.Clear();
        int count = samples.Length / Channels;
        int length = Frames + (includeTail ? TailFrames : 0);
        if (start < 0 || start > length || count > length - start || samples.Length % Channels != 0)
            throw new ArgumentOutOfRangeException(nameof(start));
        MixUntilExit(start, samples, Frames, continuingLoop);
        if (fadeFrames > 0)
        {
            fadeFrames = Math.Min(length, fadeFrames);
            for (var f = Math.Max(0, length - fadeFrames - start); f < count; f++)
            {
                double gain = (double)(length - start - f - 1) / fadeFrames;
                for (var c = 0; c < Channels; c++)
                    samples[f * Channels + c] = (short)(samples[f * Channels + c] * gain);
            }
        }
    }

    private void Mix(Segment s, int entry, Span<short> output)
    {
        int origin = entry + s.Offset;
        var from = Math.Max(0, origin + s.First);
        var to = Math.Min(output.Length / Channels, Math.Min(origin + s.Last, entry + s.Span + s.Tail));
        if (to <= from) return;
        var src = s.Pcm.Samples;
        for (var f = from; f < to; f++)
        {
            var dest = f * Channels;
            var pos = f - origin;
            if (Rate == s.Pcm.Rate)
            {
                for (int c = 0; c < Channels; c++)
                    output[dest + c] = Saturate(output[dest + c] + src[pos * Channels + c]);
                continue;
            }
            double exact = (double)pos * s.Pcm.Rate / Rate;
            var a = Math.Min((int)exact, s.Pcm.Frames - 1);
            var b = Math.Min(a + 1, s.Pcm.Frames - 1);
            for (int c = 0; c < Channels; c++)
            {
                var value = src[a * Channels + c];
                output[dest + c] = Saturate(output[dest + c] + value + (int)((src[b * Channels + c] - value) * (exact - a)));
            }
        }
    }

    private static short Saturate(int sample) => (short)Math.Clamp(sample, short.MinValue, short.MaxValue);

    public double[] Peaks(int bars, CancellationToken token)
    {
        var peaks = new double[bars];
        const int blockFrames = 4096;
        var scratch = new short[Channels * blockFrames];
        for (var i = 0; i < bars; i++)
        {
            var start = (int)((long)Frames * i / bars);
            var end = Math.Max(start + 1, (int)((long)Frames * (i + 1) / bars));
            var peak = 0;
            while (start < end)
            {
                token.ThrowIfCancellationRequested();
                var count = Math.Min(blockFrames, end - start);
                foreach (var sample in PeakSamples(start, scratch.AsSpan(0, count * Channels)))
                    peak = Math.Max(peak, Math.Abs((int)sample));
                start += count;
            }
            peaks[i] = peak / 32768d;
        }
        return peaks;
    }

    private ReadOnlySpan<short> PeakSamples(int start, Span<short> scratch)
    {
        var index = Array.BinarySearch(_starts, start);
        if (index < 0) index = ~index - 1;
        var segment = _segments[index];
        var from = start - _starts[index];
        var to = from + scratch.Length / Channels;
        // Read PCM directly only when no neighbouring lead or tail can enter this block.
        if (segment.Pcm.Rate == Rate && from >= _maxTail && to <= segment.Span - _maxLead &&
            from - segment.Offset >= segment.First && to - segment.Offset <= segment.Last)
            return segment.Pcm.Samples.AsSpan((from - segment.Offset) * Channels, scratch.Length);

        Render(start, scratch);
        return scratch;
    }
}
