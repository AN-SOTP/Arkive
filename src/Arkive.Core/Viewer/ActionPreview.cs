using System.Numerics;
using Arkive.Core.Skills;

namespace Arkive.Core.Viewer;

/// <summary>Build a seekable viewer clip, not a replacement asset. Preserve repeated stages and
/// accumulate ground motion in viewer space instead of teleporting to the origin every section.</summary>
public sealed class ActionPreview : IDisposable
{
    private readonly string _file;
    public ModelViewerAnimationOffer Offer { get; }

    public ActionPreview(MotionPath path, IReadOnlyDictionary<MotionSet, ModelViewerAnimationSet> caches,
        string rest, CancellationToken token, ModelViewerAnimationSet? anchor = null)
    {
        if (path.Parts.Count < 2 || path.Seconds is not (> 0 and <= 180))
            throw new InvalidDataException("Invalid action path.");
        var first = anchor ?? caches[path.Parts[0].Clip.Set];
        var frames = checked((int)Math.Ceiling(path.Seconds * 60) + 1);
        var rate = (frames - 1) / path.Seconds;
        if ((long)frames * first.Bones.Count > 4_000_000) throw new InvalidDataException("Action exceeds the preview size limit.");
        var id = $"action-{Guid.NewGuid():N}.bin";
        _file = Path.Combine(first.Directory, id);
        var description = new ModelViewerAnimation($"Full action · {path.Label}", "Action", frames, rate, id);
        Offer = new(first with { Animations = [description] }, rest) { InitialFile = id };
        try
        {
            using var output = new FileStream(_file, FileMode.CreateNew, FileAccess.Write);
            using var writer = new BinaryWriter(output);
            Write(writer, path, caches, first.Bones, frames, rate, token);
        }
        catch { Dispose(); throw; }
    }

    public void Dispose()
    {
        try { File.Delete(_file); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private readonly record struct Key(Quaternion Rotation, Vector3 Position);
    private readonly record struct Ground(Quaternion Yaw, Vector3 Offset)
    {
        public Key Transform(Key key) => new(Yaw * key.Rotation, Vector3.Transform(key.Position, Yaw) + Offset);

        public static Ground Join(Key? last, Key next)
        {
            if (last is not { } end) return new(Quaternion.Identity, Vector3.Zero);
            var forward = Vector3.Transform(Vector3.UnitX, end.Rotation * Quaternion.Inverse(next.Rotation));
            var yaw = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.Atan2(-forward.Z, forward.X));
            var offset = end.Position - Vector3.Transform(next.Position, yaw);
            return new(yaw, new(offset.X, 0, offset.Z));
        }
    }

    private static void Write(BinaryWriter writer, MotionPath path,
        IReadOnlyDictionary<MotionSet, ModelViewerAnimationSet> caches, IReadOnlyList<string> bones,
        int frames, double rate, CancellationToken token)
    {
        writer.Write(frames);
        writer.Write(bones.Count);
        var keys = new Key[checked(frames * bones.Count)];
        int frame = 0;
        double start = 0;
        Key? end = null;
        for (int step = 0; step < path.Parts.Count; step++)
        {
            var part = path.Parts[step];
            token.ThrowIfCancellationRequested();
            var cache = caches[part.Clip.Set];
            if (!bones.SequenceEqual(cache.Bones, StringComparer.OrdinalIgnoreCase))
                throw new InvalidDataException("The action switches skeletons.");
            var clip = MotionPreview.Create(cache, "", part.Clip).Set.Animations.Single();
            using var reader = new BinaryReader(File.OpenRead(Path.Combine(cache.Directory, clip.File)));
            reader.BaseStream.Position = 8;
            double stop = start + part.Seconds;
            int next = step == path.Parts.Count - 1 ? frames : Math.Min(frames - 1, (int)Math.Ceiling(stop * rate));
            double samplesPerSecond = part.Rate * clip.Rate;
            int span = clip.Frames - 1;
            // A clip can end well before a looping hold or chase stage does.
            // Keep an exact final boundary on the last key of the previous cycle.
            double turns = part.Loop && span > 0 ? (part.Seconds - .0001) * samplesPerSecond / span : 0;
            int repeats = turns is >= 1 and <= 4096 ? (int)turns : 0;
            int Cycle(double t) => repeats == 0 ? 0 : Math.Clamp((int)(t * samplesPerSecond / span), 0, repeats);
            var ground = new Ground[repeats + 1];
            for (int bone = 0; bone < bones.Count; bone++)
            {
                int flags = reader.ReadByte();
                var rotations = new Quaternion[(flags & 1) == 0 ? 1 : clip.Frames];
                var positions = new Vector3[(flags & 2) == 0 ? 1 : clip.Frames];
                float Q() => reader.ReadInt16() / 32767f;
                for (int i = 0; i < rotations.Length; i++)
                    rotations[i] = Quaternion.Normalize(new(Q(), Q(), Q(), Q()));
                for (int i = 0; i < positions.Length; i++)
                    positions[i] = new(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());

                Key At(double t)
                {
                    double sample = Math.Clamp(t * samplesPerSecond - (double)Cycle(t) * span, 0, span);
                    int i = (int)sample, j = Math.Min(i + 1, clip.Frames - 1);
                    float mix = (float)(sample - i);
                    return new(rotations.Length == 1 ? rotations[0] : Quaternion.Slerp(rotations[i], rotations[j], mix),
                        positions.Length == 1 ? positions[0] : Vector3.Lerp(positions[i], positions[j], mix));
                }
                if (bone == 0)
                {
                    var firstKey = At(0);
                    var lastKey = new Key(rotations[^1], positions[^1]);
                    ground[0] = Ground.Join(end, firstKey);
                    for (int i = 1; i <= repeats; i++)
                        ground[i] = Ground.Join(ground[i - 1].Transform(lastKey), firstKey);
                    end = ground[^1].Transform(At(part.Seconds));
                }
                for (int k = frame; k < next; k++)
                {
                    double time = k / rate - start;
                    var key = At(time);
                    keys[bone * frames + k] = bone == 0 ? ground[Cycle(time)].Transform(key) : key;
                }
            }
            frame = next;
            start = stop;
        }
        void WriteQ(float value) => writer.Write((short)Math.Clamp(MathF.Round(value * 32767), -32767, 32767));
        for (int bone = 0; bone < bones.Count; bone++)
        {
            token.ThrowIfCancellationRequested();
            var track = keys.AsSpan(bone * frames, frames);
            var first = track[0];
            bool rotates = false, moves = false;
            foreach (var key in track)
            {
                if (!float.IsFinite(key.Rotation.LengthSquared() + key.Position.LengthSquared()))
                    throw new InvalidDataException("Invalid key in action.");
                rotates |= MathF.Abs(Quaternion.Dot(first.Rotation, key.Rotation)) < .9999999f;
                moves |= first.Position != key.Position;
            }
            writer.Write((byte)((rotates ? 1 : 0) | (moves ? 2 : 0)));
            foreach (var key in track[..(rotates ? frames : 1)])
            {
                var q = key.Rotation;
                WriteQ(q.X); WriteQ(q.Y); WriteQ(q.Z); WriteQ(q.W);
            }
            foreach (var key in track[..(moves ? frames : 1)])
            {
                writer.Write(key.Position.X); writer.Write(key.Position.Y); writer.Write(key.Position.Z);
            }
        }
    }
}
