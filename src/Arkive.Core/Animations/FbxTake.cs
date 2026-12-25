using System.Diagnostics;
using System.Numerics;
using System.Text;

namespace Arkive.Core.Animations;

internal readonly record struct JointPose(Vector3 Position, Quaternion Rotation)
{
    public JointPose Child(JointPose local) => new(Position + Vector3.Transform(local.Position, Rotation),
        Quaternion.Normalize(Rotation * local.Rotation));
}

internal sealed record FbxJoint(string Name, int Id, int Parent, JointPose Rest);
internal sealed record FbxTake(FbxJoint[] Bones, JointPose[][] Samples, double Seconds)
{
    internal static string Helper => Path.Combine(AppContext.BaseDirectory, "Arkive.FbxSamples.exe");

    public static async Task<FbxTake> SampleAsync(string path, int frames, int repeats, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!File.Exists(Helper)) throw new FileNotFoundException("This build does not include the FBX reader.");
        if (frames is < 2 or > 3600 || repeats is < 1 or > 16 || frames - 1 < repeats * 2)
            throw new InvalidDataException("Choose fewer repeats or a longer target animation.");
        var work = Directory.CreateTempSubdirectory("arkive-fbx-").FullName;
        try
        {
            // Only the selected file goes to the decoder. No paths or FBX resources go into the mod.
            await using (var file = File.OpenRead(path))
            {
                if (file.Length is <= 0 or > 128 * 1024 * 1024) throw new InvalidDataException("FBX must be between 1 byte and 128 MiB.");
                await using var copy = File.Create(Path.Combine(work, "source.fbx"));
                await file.CopyToAsync(copy, token).ConfigureAwait(false);
            }
            var info = new ProcessStartInfo(Helper)
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = work, RedirectStandardError = true,
                ArgumentList = { frames.ToString(), repeats.ToString() }
            };
            using var sampler = Process.Start(info) ?? throw new IOException("Could not start FBX reader.");
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
            limit.CancelAfter(TimeSpan.FromSeconds(90));
            var error = sampler.StandardError.ReadToEndAsync();
            try { await sampler.WaitForExitAsync(limit.Token).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                if (!sampler.HasExited) sampler.Kill();
                await sampler.WaitForExitAsync().ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                throw new InvalidDataException("FBX import timed out. Export just the animated skeleton.");
            }
            string message = (await error.ConfigureAwait(false)).Trim();
            if (sampler.ExitCode != 0)
                throw new InvalidDataException(message.Length > 0 ? message : "Failed to read FBX motion.");
            using var reader = new BinaryReader(File.OpenRead(Path.Combine(work, "motion.bin")));
            return Read(reader, frames, token);
        }
        finally { Directory.Delete(work, true); }
    }

    internal static FbxTake Read(BinaryReader reader, int frames, CancellationToken token)
    {
        int count = reader.ReadInt32();
        if (count is < 1 or > 1024 || frames is < 2 or > 3600 || count * frames > 1_500_000 || reader.ReadInt32() != frames)
            throw new InvalidDataException("Invalid FBX sample counts.");
        double duration = reader.ReadDouble();
        if (!(duration > 0 && duration <= 600)) throw new InvalidDataException("Invalid FBX duration.");
        JointPose Pose()
        {
            var p = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
            var q = new Quaternion(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
            if (!float.IsFinite(p.LengthSquared()) || !(Math.Abs(q.LengthSquared() - 1) < .001f))
                throw new InvalidDataException("Invalid transform in the FBX skeleton.");
            return new(p, Quaternion.Normalize(q));
        }

        var bones = new FbxJoint[count];
        var ids = new HashSet<int>();
        for (int i = 0; i < count; i++)
        {
            int length = reader.ReadInt32();
            if (length is < 0 or > 512) throw new InvalidDataException("Invalid FBX bone name.");
            string name = Encoding.UTF8.GetString(reader.ReadBytes(length));
            int id = reader.ReadInt32(), parent = reader.ReadInt32();
            if (id < 0 || !ids.Add(id)) throw new InvalidDataException("Duplicate FBX joint.");
            bones[i] = new(name, id, parent, Pose());
        }
        var samples = new JointPose[frames][];
        for (int frame = 0; frame < frames; frame++)
        {
            token.ThrowIfCancellationRequested();
            samples[frame] = new JointPose[count];
            for (int i = 0; i < count; i++) samples[frame][i] = Pose();
        }
        if (reader.BaseStream.Position != reader.BaseStream.Length) throw new InvalidDataException("Trailing FBX samples.");
        return new(bones, samples, duration);
    }
}
