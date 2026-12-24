using System.Numerics;
using Arkive.Core.External;
using Arkive.Core.Extraction;

namespace Arkive.Core.Animations;

/// <summary>Only authored local curves. The reference rig and compressed data never travel in the mod.</summary>
public sealed record AuthoredMotion(int Frames, float Hz, IReadOnlyList<AuthoredTrack> Tracks)
{
    public bool Valid() =>
        Frames is >= 2 and <= 3600 && Hz is > 0 and <= 240 && Tracks is { Count: > 0 and <= 1024 } &&
        (long)Frames * Tracks.Count <= 500_000 && Tracks.All(t => t is { Bone.Length: > 0 and <= 128 } &&
            t.Rotations != null && t.Rotations.Length == Frames * 4 && t.Rotations.All(float.IsFinite) &&
            (t.Positions == null || t.Positions.Length == Frames * 3 && t.Positions.All(p => Math.Abs(p) < 10000))) &&
        Tracks.Select(t => t.Bone).Distinct(StringComparer.OrdinalIgnoreCase).Count() == Tracks.Count;

    public static AuthoredMotion FromGlb(byte[] glb, AnimationSkeleton rig, AnimationTranslationRule rule, int frames, float hz)
    {
        var baked = BakedMotionReader.Read(glb, rig, rule, frames, hz);
        var tracks = new List<AuthoredTrack>();
        for (int i = 0; i < baked.Tracks.Count; i++)
        {
            var rest = rig.Bones[i];
            var track = baked.Tracks[i];
            bool moves = track.Positions.Any(p => Vector3.Distance(p, rest.Position) > .001f);
            if (!moves && !track.Rotations.Any(q => Math.Abs(Quaternion.Dot(q, rest.Rotation)) < .999999f)) continue;
            if (i == 0) throw new InvalidDataException("Root motion is not supported.");
            tracks.Add(new(track.Bone, track.Rotations.SelectMany(q => new[] { q.X, q.Y, q.Z, q.W }).ToArray(),
                moves ? track.Positions.SelectMany(p => new[] { p.X, p.Y, p.Z }).ToArray() : null));
        }
        var motion = new AuthoredMotion(frames, hz, tracks);
        if (!motion.Valid()) throw new InvalidDataException("No authored tracks or unsupported motion size.");
        return motion;
    }

    internal BakedMotion Bake(AnimationSkeleton rig, AnimationSetInfo set)
    {
        if (!Valid() || set.TrackBones.Count != rig.Bones.Count || rig.Bones.Count > 1024 ||
            rig.Bones.Select(b => b.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != rig.Bones.Count ||
            (long)rig.Bones.Count * Frames > 1_000_000 ||
            !set.TrackBones.SequenceEqual(rig.Bones.Select(b => b.Name), StringComparer.OrdinalIgnoreCase))
            throw new InvalidDataException("Custom clips require the exact ordered reference rig.");
        var tracks = rig.Bones.Select(b => new MotionTrack(b.Name,
            Enumerable.Repeat(b.Rotation, Frames).ToArray(), Enumerable.Repeat(b.Position, Frames).ToArray())).ToArray();
        foreach (var authored in Tracks)
        {
            int index = rig.IndexOf(authored.Bone);
            if (index <= 0 || authored.Positions != null && !set.Translation.Animates(authored.Bone, false))
                throw new InvalidDataException("Unknown, root or translation-locked bone.");
            var track = tracks[index];
            for (int frame = 0; frame < Frames; frame++)
            {
                var r = authored.Rotations.AsSpan(frame * 4, 4);
                var q = new Quaternion(r[0], r[1], r[2], r[3]);
                if (Math.Abs(q.LengthSquared() - 1) > .001f) throw new InvalidDataException("Non-unit rotation.");
                track.Rotations[frame] = Quaternion.Normalize(q);
                if (authored.Positions is { } pos)
                    track.Positions[frame] = new Vector3(pos.AsSpan(frame * 3, 3));
            }
        }
        return new(Frames, Hz, tracks);
    }

    internal byte[] Encode(ExportPackage package, AnimationSetInfo set, int frames, float hz, CancellationToken token)
    {
        if (frames != Frames || hz != Hz) throw new InvalidDataException("Custom motion timing mismatch.");
        string exe = Path.Combine(AppContext.BaseDirectory, "Arkive.MotionCodec.exe");
        if (!File.Exists(exe)) throw new FileNotFoundException("This build lacks the experimental motion encoder.");
        string work = Directory.CreateTempSubdirectory("arkive-motion-").FullName;
        try
        {
            var rig = ReferenceRig(package, set, work, token);
            return MotionCodec.Encode(exe, work, rig, Bake(rig, set), token);
        }
        finally { Directory.Delete(work, true); }
    }

    internal static AnimationSkeleton ReferenceRig(ExportPackage package, AnimationSetInfo set, string work, CancellationToken token)
    {
        if (set.PreviewMesh?.Split('.') is not [var alias, _, var mesh] ||
            !alias.Equals(package.Alias, StringComparison.OrdinalIgnoreCase) ||
            package.Catalog.Assets.Count(a => a.ClassName.Equals("SkeletalMesh", StringComparison.OrdinalIgnoreCase) &&
                a.ObjectName.Equals(mesh, StringComparison.OrdinalIgnoreCase)) != 1)
            throw new InvalidDataException("Custom motion needs matching timing and one local reference mesh.");
        var tool = new UmodelBridge(UmodelLocator.FindExecutable() ?? throw new FileNotFoundException("UModel required."));
        var psk = tool.ExportSkeletonAsync(package.Path, mesh, work, token).GetAwaiter().GetResult();
        var rig = AnimationSkeleton.FromPsk(psk);
        if (!set.TrackBones.SequenceEqual(rig.Bones.Select(b => b.Name), StringComparer.OrdinalIgnoreCase))
            throw new InvalidDataException("The reference mesh does not match all animation tracks.");
        return rig;
    }
}

public sealed record AuthoredTrack(string Bone, float[] Rotations, float[]? Positions);
