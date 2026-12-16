using System.IO;
using System.Runtime.InteropServices;
using Arkive.App;
using Arkive.Core.Audio;
using static Program;

internal static class MusicPhaseChecks
{
    internal static void CheckAudio()
    {
        var sound = new SoundEvent("bgm_phase", "s_bgm_commanderraid", 1, [1, 2, 3]);
        // A third, skipped segment has its own pre-entry. It must never bleed into the new phase.
        var original = new MusicTimeline(new("Intro", sound,
            [new(1, ExitMs: 3, SegmentMs: 5), new(2, EntryMs: 1, ExitMs: 4)], true),
            [new(1000, 1, [10,20,30,40,50]), new(1000, 1, [600,700,800,900])], 1);
        var destination = new MusicTimeline(new("Battle", sound, [new(3, EntryMs: 2, ExitMs: 7)]),
            [new(1000, 1, [1,2,3,4,5,6,7])], 1);
        static short[] Read(MusicOutput output, int frames)
        {
            int length = frames * output.WaveFormat.BlockAlign;
            var buffer = new byte[length + 8];
            Check(output.Read(buffer, 4, length) == length, "Output stopped during a transition");
            return MemoryMarshal.Cast<byte, short>(buffer.AsSpan(4, length)).ToArray();
        }

        for (int split = 1; split < 8; split++)
        {
            var player = new MusicOutput(original);
            Check(player.Schedule(destination, false) == 3, "The transition missed the first exit");
            var result = Read(player, split).Concat(Read(player, 8 - split));
            Check(result.SequenceEqual((short[])[10,21,32,43,54,5,6,7]), "Pre-entry or tail changed with the buffer split");
            Check(player.Frame == 5 && player.Music == destination && player.Read(new byte[8], 0, 8) == 0, "Phase end did not stop");
        }
        // Joined queues must finish every segment, including when the last pass is short.
        for (int split = 1; split < 11; split++)
        {
            var player = new MusicOutput(original);
            Check(player.Schedule(destination, false, atEnd: true) == 6, "A gate join cut off the final segment");
            Check(player.Schedule(original, false) < 0, "A pending join was overwritten");
            var joinedCue = Read(player, split).Concat(Read(player, 11 - split)).ToArray();
            Check(joinedCue.SequenceEqual((short[])[10,20,630,555,426,227,3,4,5,6,7]),
                $"A queue boundary changed with buffer size {split} ({string.Join(",", joinedCue)})");
        }
        var ringing = new MusicTimeline(new("Ending", sound, [new(1, ExitMs: 2, SegmentMs: 4)]),
            [new(1000, 2, [10, 10, 20, 20, 28000, 14000, 28000, 14000])], 1);
        var last = new MusicOutput(ringing);
        Check(Read(last, 3).Concat(Read(last, 1)).SequenceEqual((short[])[10,10,20,20,28000,14000,28000,14000]) &&
              last.Read(new byte[4], 0, 4) == 0, "Final cutscene lost or repeated its post-exit tail");
        var loud = new MusicTimeline(new("Next", sound, [new(2, EntryMs: 1, ExitMs: 4)]),
            [new(1000, 2, [0,0,20000,10000,20000,10000,20000,10000])], 1);
        var overlap = new MusicOutput(ringing);
        overlap.Schedule(loud, false, atEnd: true);
        var limited = Read(overlap, 3).Concat(Read(overlap, 2)).ToArray();
        Check(limited[4] == 32000 && limited[5] == 16000 && limited[6] < 32767 && limited[8] < 20000,
              "Overlapping tails clipped, changed the stereo balance or released gain abruptly");
        var fullScale = new MusicTimeline(new("Low", sound, [new(1)]),
            [new(1000, 2, [short.MinValue,0,0,0])], 1);
        var untouched = new MusicOutput(fullScale);
        untouched.Schedule(loud, false, atEnd: true);
        Check(Read(untouched, 2)[0] == short.MinValue, "A silent lead-in changed a valid negative full-scale sample");
        var cancelled = new MusicOutput(original);
        cancelled.Schedule(destination, false);
        Check(cancelled.CancelChange() && Read(cancelled, 4).SequenceEqual((short[])[10,20,630,740]), "Cancellation changed the original music");
        cancelled.Frame = 3;
        Check(cancelled.Schedule(destination, false) == 6, "Scheduling on a boundary chose an exit already passed");
        cancelled.Frame = 0;
        Check(cancelled.Snapshot().Exit < 0, "Seek left a stale switch");
        cancelled.Repeat(1, 2);
        Check(cancelled.Schedule(destination, false) == -1, "An A–B loop was overridden by a phase switch");

        var start = new MusicTimeline(new("Start", sound, [new(1)]), [new(4, 1, [1000,1000,1000,1000,1000,1000])], 1);
        var end = new MusicTimeline(new("End", sound, [new(2)]), [new(4, 1, [99,0,0,0,0,25,35,45,55])], 1);
        var crossfade = new MusicOutput(start);
        crossfade.Repeat(0, start.Frames);
        Check(crossfade.Schedule(end, true, 1) == 4, "Wrong crossfade duration");
        Check(Read(crossfade, 2).SequenceEqual((short[])[750,500]) && !crossfade.CancelChange(), "Unexpected gain or interrupted a live fade");
        Check(Read(crossfade, 7).SequenceEqual((short[])[250,0,25,35,45,55,99]), "Resume or repeat lost samples");
        var positive = new MusicTimeline(new("Loud", sound, [new(1)]), [new(10000, 1, Enumerable.Repeat((short)20000, 100).ToArray())], 1);
        var negative = new MusicTimeline(new("Opposite", sound, [new(2)]), [new(10000, 1, Enumerable.Repeat((short)-20000, 100).ToArray())], 1);
        var edge = new MusicOutput(positive);
        edge.Schedule(negative, false);
        var joined = Read(edge, 83).Concat(Read(edge, 34)).Concat(Read(edge, 83)).ToArray();
        Check(joined[59] == 20000 && joined[99] == 500 && joined[100] == -500 && joined[140] == -20000,
            "Exposed clip ends clicked or changed the transition time");

        var stereo = new MusicTimeline(new("Stereo", sound, [new(1)]), [new(48000, 2, new short[96000])], 1, 44100);
        Check(stereo.Frames == 44100 && stereo.Rate == 44100, "Sample conversion changed the phase length");
        try
        {
            crossfade.Schedule(stereo, true);
            throw new InvalidOperationException("Accepted an incompatible recording");
        }
        catch (InvalidDataException) { Check(crossfade.Music == end, "A rejected switch stopped the current song"); }
        Console.WriteLine("PASS: seamless phase boundaries, lead-ins, tails, crossfades, resume, seek, repeat, cancel and rate conversion");
    }
}
