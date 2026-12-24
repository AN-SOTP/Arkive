using System.Diagnostics;
using System.Numerics;
using Arkive.Core.Extraction;

namespace Arkive.Core.Animations;

internal static class MotionCodec
{
    internal static byte[] Encode(string exe, string directory, AnimationSkeleton rig, BakedMotion baked, CancellationToken token)
    {
        var input = Path.Combine(directory, "samples.bin");
        var output = Path.Combine(directory, "motion.acl");
        var check = Path.Combine(directory, "decoded.bin");
        using (var writer = new BinaryWriter(File.Create(input)))
        {
            writer.Write(rig.Bones.Count);
            writer.Write(baked.Frames);
            writer.Write(baked.Hz);
            foreach (var b in rig.Bones) writer.Write(b.ParentIndex < 0 ? ushort.MaxValue : checked((ushort)b.ParentIndex));
            for (int frame = 0; frame < baked.Frames; frame++)
                foreach (var bone in baked.Tracks)
                {
                    var q = ToStored(bone.Rotations[frame]);
                    var t = bone.Positions[frame];
                    writer.Write(q.X); writer.Write(q.Y); writer.Write(q.Z); writer.Write(q.W);
                    writer.Write(t.X); writer.Write(-t.Y); writer.Write(t.Z);
                    writer.Write(1f); writer.Write(1f); writer.Write(1f);
                }
        }
        var info = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true,
            ArgumentList = { input, output, check } };
        using var process = Process.Start(info) ?? throw new IOException("Cannot start motion encoder.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        try { process.WaitForExitAsync(timeout.Token).GetAwaiter().GetResult(); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill();
            process.WaitForExit();
            throw;
        }
        if (process.ExitCode != 0) throw new InvalidDataException($"Animation encoder failed ({process.ExitCode}).");
        Verify(baked, check);
        return File.ReadAllBytes(output);
    }

    // Stored ACL keys mirror ActorX across Y (its own inverse). Conjugating the child
    // rotations belongs to pose evaluation, not serialization.
    internal static Quaternion ToStored(Quaternion q) => new(-q.X, q.Y, -q.Z, q.W);

    internal static (double Degrees, float Centimetres) Verify(BakedMotion baked, string readback)
    {
        using var r = new BinaryReader(File.OpenRead(readback));
        if (r.ReadInt32() != baked.Tracks.Count || r.ReadInt32() != baked.Frames || r.ReadSingle() != baked.Hz)
            throw new InvalidDataException("Compressed animation changed the sample schedule.");
        double degrees = 0;
        float centimetres = 0;
        for (int frame = 0; frame < baked.Frames; frame++)
            foreach (var track in baked.Tracks)
            {
                var q = ToStored(new Quaternion(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle()));
                var t = new Vector3(r.ReadSingle(), -r.ReadSingle(), r.ReadSingle());
                var s = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
                var delta = Quaternion.Normalize(Quaternion.Conjugate(track.Rotations[frame]) * q);
                var sine = new Vector3(delta.X, delta.Y, delta.Z).Length();
                degrees = Math.Max(degrees, 360 / Math.PI * Math.Atan2(sine, Math.Abs(delta.W)));
                centimetres = Math.Max(centimetres, Vector3.Distance(t, track.Positions[frame]));
                if (!(degrees <= .25 && centimetres <= .05f && Vector3.Distance(s, Vector3.One) <= .0001f))
                    throw new InvalidDataException($"Motion readback differs on {track.Bone} at {frame}: {degrees:F5}°, {centimetres:F5} cm, {s}.");
            }
        if (r.BaseStream.Position != r.BaseStream.Length) throw new InvalidDataException("Unexpected trailing samples.");
        return (degrees, centimetres);
    }
}
