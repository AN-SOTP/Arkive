using System.IO;
using System.Runtime.InteropServices;
using Arkive.Core.Audio;
using NAudio.Wave;

namespace Arkive.App;

/// <summary>One output clock for playback and phase changes. Decode and waveform work happen before scheduling.</summary>
internal sealed class MusicOutput(MusicTimeline music, double samplePeak = 1) : IWaveProvider
{
    private sealed record Change(MusicTimeline Next, int Exit, int Overlap, bool Fade, int Start,
        int Tail, int FadeOut, int FadeIn, double Ceiling);
    private readonly object _gate = new();
    private readonly float[] _scratch = new float[2048 * music.Channels];
    private readonly float[] _tailScratch = new float[2048 * music.Channels];
    private MusicTimeline _music = music;
    private Change? _change;
    private MusicTimeline? _outgoing;
    private int _exit, _tailPosition, _tailLength, _riseLength, _risePosition;
    private double _joinGain = 1;
    private double _volume = 1, _ceiling = 1 / Math.Max(1, samplePeak), _outgoingCeiling;
    private int _releaseFrame;
    private int _frame, _repeatStart = -1, _repeatEnd = -1;
    private bool _carryTail, _continued, _outgoingContinued;

    public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(music.Rate, music.Channels);
    public MusicTimeline Music { get { lock (_gate) return _music; } }
    public double Volume
    {
        get { lock (_gate) return _volume; }
        set { lock (_gate) _volume = Math.Clamp(value, 0, 1); }
    }
    public double Ceiling { get { lock (_gate) return _ceiling; } }
    private bool Mixing => _change is { } change && _frame > change.Exit - Math.Max(change.Overlap, change.FadeOut);
    public (MusicTimeline Timeline, int Frame, int Exit, bool Mixing) Snapshot()
    {
        lock (_gate) return (_music, _frame, _change?.Exit ?? -1, Mixing);
    }

    public int Frame
    {
        get { lock (_gate) return _frame; }
        set
        {
            lock (_gate)
            {
                _frame = Math.Clamp(value, 0, _music.Frames);
                _continued = false;
                _change = null;
                _outgoing = null;
                _riseLength = _releaseFrame = 0;
                _joinGain = 1;
            }
        }
    }

    // A cue switch lands exactly on the entry frame. A manual fade advances both clocks for up to one second.
    public int Schedule(MusicTimeline next, bool fade, int start = 0, bool atEnd = false, double samplePeak = 1)
    {
        lock (_gate)
        {
            if (next.Rate != _music.Rate || next.Channels != _music.Channels)
                throw new InvalidDataException("Choose a phase with the same channel layout and output rate.");
            if ((uint)start >= next.Frames) throw new ArgumentOutOfRangeException(nameof(start));
            if (_change != null || _frame >= _music.Frames || (_repeatEnd >= 0 && _repeatEnd != _music.Frames))
                return -1;
            int exit = atEnd ? _music.Frames : _music.NextExit(_frame);
            int overlap = start == 0 ? Math.Min(next.LeadFrames, exit - _frame) : 0;
            if (fade)
            {
                overlap = Math.Min(_music.Rate, Math.Min(_music.Frames - _frame, (next.Frames - start) / 2));
                exit = _frame + overlap;
            }
            // Unrelated clips can end at a non-zero sample. Taper just the exposed edges
            // over 4 ms without moving the cue, trimming frames or fading an authored tail.
            int tail = fade ? 0 : _music.TailAt(exit);
            int ramp = fade ? 0 : _music.Rate / 250;
            int down = tail > 0 ? 0 : Math.Min(ramp, exit - _frame);
            int up = overlap > 0 ? 0 : Math.Min(ramp, (next.Frames - start) / 2);
            _change = new(next, exit, overlap, fade, start, tail, down, up, 1 / Math.Max(1, samplePeak));
            return exit;
        }
    }

    public bool CancelChange()
    {
        lock (_gate)
        {
            // Never cut a fade or an audible pre-entry in half.
            if (_change == null || Mixing) return false;
            _change = null;
            return true;
        }
    }

    public void Repeat(int start, int end, bool carryTail = false)
    {
        lock (_gate)
        {
            _carryTail = carryTail;
            _continued = false;
            if (start >= 0 && start < end && end <= _music.Frames)
            {
                _repeatStart = start;
                _repeatEnd = end;
            }
            else _repeatStart = _repeatEnd = -1;
        }
    }

    private void Enter(Change change)
    {
        bool repeating = _repeatEnd == _music.Frames;
        _tailLength = change.Tail;
        _riseLength = change.FadeIn;
        _risePosition = 0;
        _outgoing = _tailLength > 0 ? _music : null;
        _outgoingContinued = _continued;
        _tailPosition = 0;
        _exit = change.Exit;
        _outgoingCeiling = _ceiling;
        _ceiling = change.Ceiling;
        _releaseFrame = 0;
        _music = change.Next;
        _frame = change.Start + (change.Fade ? change.Overlap : 0);
        _continued = false;
        _change = null;
        _repeatStart = repeating ? (_carryTail ? _music.IntroFrames : 0) : -1;
        _repeatEnd = repeating ? _music.Frames : -1;
    }

    // Apply the slider before device conversion. Use one gain for the entire recording
    // and both channels. Never amplify quiet recordings or round to integer PCM.
    private void ApplyVolume(Span<float> samples, double ceiling)
    {
        double gain = Math.Min(_volume, ceiling);
        if (gain == 1) return;
        for (int i = 0; i < samples.Length; i++) samples[i] = (float)(samples[i] * gain);
    }

    private void Fill(Span<float> samples)
    {
        int channels = _music.Channels;
        int frames = samples.Length / channels;
        Span<float> overlap = default;
        if (_change is { Fade: false } cue)
        {
            samples.Clear();
            _music.MixUntilExit(_frame, samples, cue.Exit, _continued);
            for (int f = Math.Max(0, cue.Exit - cue.FadeOut - _frame); f < frames; f++)
                ScaleFrame(samples, f, channels, (double)(cue.Exit - _frame - f) / cue.FadeOut);
            int from = Math.Max(0, cue.Exit - cue.Overlap - _frame);
            if (from < frames)
            {
                overlap = _scratch.AsSpan(0, samples.Length);
                overlap.Clear();
                cue.Next.MixLead(_frame + from - cue.Exit, overlap[(from * channels)..]);
                ApplyVolume(overlap, cue.Ceiling);
            }
        }
        else _music.RenderFloat(_frame, samples, continuingLoop: _continued);
        ApplyVolume(samples, _ceiling);

        for (int f = 0; f < frames && _risePosition < _riseLength; f++)
            ScaleFrame(samples, f, channels, (double)++_risePosition / _riseLength);

        if (_outgoing != null)
        {
            if (overlap.IsEmpty)
            {
                overlap = _scratch.AsSpan(0, samples.Length);
                overlap.Clear();
            }
            var tail = _tailScratch.AsSpan(0, samples.Length);
            tail.Clear();
            _outgoing.MixUntilExit(_exit + _tailPosition, tail, _exit, _outgoingContinued);
            ApplyVolume(tail, _outgoingCeiling);
            for (int i = 0; i < tail.Length; i++) overlap[i] += tail[i];
            _tailPosition += frames;
            if (_tailPosition >= _tailLength) _outgoing = null;
        }
        if (!overlap.IsEmpty || _joinGain < 1 || _continued || _change != null) MixJoin(samples, overlap);
        if (_change is not { Fade: true } fade) return;
        var incoming = _scratch.AsSpan(0, samples.Length);
        int elapsed = _frame - (fade.Exit - fade.Overlap);
        fade.Next.RenderFloat(fade.Start + elapsed, incoming);
        ApplyVolume(incoming, fade.Ceiling);
        // Complementary gains avoid clipping even for two identical in-phase recordings.
        for (int f = 0; f < frames; f++)
        {
            double gain = (double)(elapsed + f + 1) / fade.Overlap;
            for (int c = 0; c < channels; c++)
            {
                int i = f * channels + c;
                samples[i] = (float)(samples[i] * (1 - gain) + incoming[i] * gain);
            }
        }
    }

    // Preserve headroom when two recordings overlap. Use one gain for the whole
    // frame so a peak in one channel cannot move the stereo image. Release over 80 ms.
    private void MixJoin(Span<float> samples, ReadOnlySpan<float> overlap)
    {
        int channels = _music.Channels;
        double release = 1 / (.08 * _music.Rate);
        for (int i = 0; i < samples.Length; i += channels)
        {
            _joinGain = Math.Min(1, _joinGain + release);
            float peak = 0;
            for (int c = i; c < i + channels; c++)
            {
                float sum = overlap.IsEmpty ? samples[c] : samples[c] + overlap[c];
                samples[c] = sum;
                if (Math.Abs(sum * _joinGain) > 1)
                    peak = Math.Max(peak, Math.Abs(sum));
            }
            if (peak > 0) _joinGain = (32000d / 32768) / peak;
            if (_joinGain < 1) ScaleFrame(samples, i / channels, channels, _joinGain);
        }
    }

    private static void ScaleFrame(Span<float> samples, int frame, int channels, double gain)
    {
        for (int c = 0; c < channels; c++)
        {
            int i = frame * channels + c;
            samples[i] = (float)(samples[i] * gain);
        }
    }

    public int Read(byte[] buffer, int offset, int count)
    {
        lock (_gate)
        {
            var block = WaveFormat.BlockAlign;
            int written = 0;
            while (count - written >= block)
            {
                if (_change is { } ready && _frame == ready.Exit) Enter(ready);
                var end = _change?.Exit ?? (_repeatEnd > 0 ? _repeatEnd : _music.Frames);
                if (_frame >= end)
                {
                    if (_repeatStart < 0)
                    {
                        // The last recording has no successor to carry its post-exit audio.
                        int left = _music.TailAt(_music.Frames) - _releaseFrame;
                        if (left <= 0) break;
                        int bytes = Math.Min(left, (count - written) / block) * block;
                        var tail = MemoryMarshal.Cast<byte, float>(buffer.AsSpan(offset + written, bytes));
                        tail.Clear();
                        _music.MixUntilExit(_music.Frames + _releaseFrame, tail, _music.Frames, _continued);
                        ApplyVolume(tail, _ceiling);
                        MixJoin(tail, default);
                        _releaseFrame += bytes / block;
                        written += bytes;
                        continue;
                    }
                    _frame = _repeatStart;
                    _continued = _carryTail;
                }
                var n = Math.Min(end - _frame, (count - written) / block);
                if (_change != null || _outgoing != null) n = Math.Min(n, _scratch.Length / _music.Channels);
                Fill(MemoryMarshal.Cast<byte, float>(buffer.AsSpan(offset + written, n * block)));
                written += n * block;
                _frame += n;
                if (_change is { } change && _frame == change.Exit) Enter(change);
            }
            return written;
        }
    }
}
