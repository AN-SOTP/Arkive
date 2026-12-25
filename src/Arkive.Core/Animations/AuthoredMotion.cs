using System.Numerics;
using Arkive.Core.External;
using Arkive.Core.Extraction;
using Arkive.Core.Skills;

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
        return FromBaked(BakedMotionReader.Read(glb, rig, rule, frames, hz), rig);
    }

    internal static AuthoredMotion FromBaked(BakedMotion baked, AnimationSkeleton rig)
    {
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
        var motion = new AuthoredMotion(baked.Frames, baked.Hz, tracks);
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

    internal byte[] Encode(ExportPackage package, AnimationSetInfo set, int frames, float hz, CancellationToken token,
        string? packagesRoot = null)
    {
        if (frames != Frames || hz != Hz) throw new InvalidDataException("Custom motion timing mismatch.");
        string exe = Path.Combine(AppContext.BaseDirectory, "Arkive.MotionCodec.exe");
        if (!File.Exists(exe)) throw new FileNotFoundException("This build lacks the experimental motion encoder.");
        string work = Directory.CreateTempSubdirectory("arkive-motion-").FullName;
        try
        {
            var rig = ReferenceRig(package, set, work, token, packagesRoot);
            return MotionCodec.Encode(exe, work, rig, Bake(rig, set), token);
        }
        finally { Directory.Delete(work, true); }
    }

    internal static AnimationSkeleton ReferenceRig(ExportPackage package, AnimationSetInfo set, string work, CancellationToken token,
        string? packagesRoot = null, bool allowBodyFallback = true)
    {
        if (set.PreviewMesh?.Split('.') is not [var alias, _, var mesh])
            throw new InvalidDataException("The animation set has no reference mesh.");
        // Combat sets commonly reference the base body's package. Resolve the game's alias,
        // never a file path supplied by a mod or GLB. The target itself may be a staged copy.
        using var external = alias.Equals(package.Alias, StringComparison.OrdinalIgnoreCase) ? null :
            ExportGame.Open(packagesRoot ?? Path.GetDirectoryName(package.Path)!).OpenPackage(alias)
                ?? throw new InvalidDataException($"Reference package {alias} not found.");
        var source = external ?? package;
        if (source.Catalog.Assets.Count(a => a.ClassName.Equals("SkeletalMesh", StringComparison.OrdinalIgnoreCase) &&
                a.ObjectName.Equals(mesh, StringComparison.OrdinalIgnoreCase)) != 1)
            throw new InvalidDataException($"Expected one reference mesh: {alias}.{mesh}.");
        var tool = new UmodelBridge(UmodelLocator.FindExecutable() ?? throw new FileNotFoundException("UModel required."));
        var psk = tool.ExportSkeletonAsync(source.Path, mesh, work, token).GetAwaiter().GetResult();
        var rig = AnimationSkeleton.FromPsk(psk);
        if (allowBodyFallback && set.TrackBones.Any(n => rig.IndexOf(n) < 0))
        {
            var root = packagesRoot ?? Path.GetDirectoryName(package.Path)!;
            if (CharacterLooks.BodyForAnimationSet(root, package.Alias, set.Name, token) is { } body &&
                !body.Equals(alias, StringComparison.OrdinalIgnoreCase))
            {
                using var shared = ExportGame.Open(root).OpenPackage(body);
                if (shared != null && AnimationSetInfo.SetsOf(shared)
                        .Where(s => s.Item2.Equals(body + "_ani", StringComparison.OrdinalIgnoreCase)).ToArray() is [var match] &&
                    AnimationSetInfo.Read(shared, match.Item1) is { } full &&
                    full.TrackBones.SequenceEqual(set.TrackBones, StringComparer.OrdinalIgnoreCase) &&
                    full.PreviewMesh?.Split('.') is [var sharedAlias, _, _] && sharedAlias.Equals(body, StringComparison.OrdinalIgnoreCase))
                    return ReferenceRig(shared, full, Path.Combine(work, "body"), token, root, allowBodyFallback: false);
            }
        }
        return OrderTracks(rig, set.TrackBones);
    }

    // Some meshes have extra leaf chains or order sibling branches differently.
    // ACL needs the animation set order, without skipping or reparenting any ancestor.
    internal static AnimationSkeleton OrderTracks(AnimationSkeleton rig, IReadOnlyList<string> names)
    {
        var comparer = StringComparer.OrdinalIgnoreCase;
        if (names.Count == 0 || names.Count > rig.Bones.Count ||
            rig.Bones.Select(b => b.Name).Distinct(comparer).Count() != rig.Bones.Count)
            throw new InvalidDataException("Missing or ambiguous reference bones.");
        var order = new Dictionary<string, int>(comparer);
        var result = new AnimationBone[names.Count];
        for (int i = 0; i < names.Count; i++)
        {
            int index = rig.IndexOf(names[i]);
            if (index < 0 || !order.TryAdd(names[i], i))
                throw new InvalidDataException($"Missing or duplicate reference bone: {names[i]}.");
            var bone = rig.Bones[index];
            int parent = -1;
            if ((i == 0) != (bone.ParentIndex < 0) ||
                i != 0 && !order.TryGetValue(rig.Bones[bone.ParentIndex].Name, out parent))
                throw new InvalidDataException($"Missing or out-of-order parent for {bone.Name}.");
            result[i] = bone with { Name = names[i], ParentIndex = parent };
        }
        return new(result, rig.Source);
    }
}

public sealed record AuthoredTrack(string Bone, float[] Rotations, float[]? Positions);
