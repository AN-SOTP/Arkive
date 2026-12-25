using System.Numerics;
using System.Text.Json.Nodes;

namespace Arkive.Core.Extraction;

/// <summary>
/// Which bones take their position from the animation and which keep the skeleton's, as the game decides it for an
/// animation set: a set marked "rotation only" moves only the first bone and the bones it lists, and a bone listed
/// as "mesh translation" never moves.
/// </summary>
public sealed record AnimationTranslationRule(
    bool RotationOnly,
    IReadOnlyCollection<string> UseTranslationBones,
    IReadOnlyCollection<string> ForceMeshTranslationBones)
{
    /// <summary>Every bone takes its position from the animation.</summary>
    public static AnimationTranslationRule AsStored { get; } = new(false, [], []);

    /// <summary>True when the game moves this bone by the animation's position keys.</summary>
    public bool Animates(string boneName, bool firstBone)
    {
        if (ForceMeshTranslationBones.Contains(boneName, StringComparer.OrdinalIgnoreCase)) return false;
        return !RotationOnly || firstBone || UseTranslationBones.Contains(boneName, StringComparer.OrdinalIgnoreCase);
    }
}

/// <summary>What a glTF animation file is written with.</summary>
public sealed record AnimationGltfSettings
{
    /// <summary>The animation set, as package.object, for the file's notes.</summary>
    public string? Source { get; init; }

    public AnimationTranslationRule Translation { get; init; } = AnimationTranslationRule.AsStored;

    public IProgress<ExportProgress>? Progress { get; init; }
}

/// <summary>One sequence as it went into a glTF file, or why it did not.</summary>
/// <param name="Seconds">The time of the last key: (frames - 1) / rate.</param>
/// <param name="GltfPath">The file that holds the clip; null when it was not written.</param>
/// <param name="Channels">Bone tracks written: rotations, positions and scales together.</param>
public sealed record AnimationClip(string Sequence, int Frames, float Rate, double Seconds, string? GltfPath, int Channels, string? NotWritten);

/// <summary>What <see cref="AnimationGltfWriter"/> wrote.</summary>
/// <param name="TracksWithoutBone">Bones the set has keys for that the skeleton does not have; their keys are left out.</param>
/// <param name="BonesWithoutTrack">Bones of the skeleton the set has no keys for; they stay in their rest pose.</param>
public sealed record AnimationGltfResult(
    IReadOnlyList<string> GltfPaths,
    IReadOnlyList<AnimationClip> Clips,
    IReadOnlyList<string> TracksWithoutBone,
    IReadOnlyList<string> BonesWithoutTrack);

/// <summary>
/// Writes the sequences of a .psa file as glTF animations on a skeleton: one node per bone (named as in the game,
/// with the hierarchy and rest pose of the skeleton given), a skin naming them all, and one animation per sequence
/// with keys at frame / rate seconds, joined in straight lines. Units and axes are those of the external tool's own
/// glTF meshes (see <see cref="Conventions"/>), so a clip plays on a mesh that tool exported.
/// A track that never changes within a clip is written as a single key, or not at all when it equals the
/// skeleton's rest pose.
/// </summary>
public static class AnimationGltfWriter
{
    /// <summary>How far a constant rotation may be from the rest pose, per quaternion number, to be left out.</summary>
    public const float RestRotationTolerance = 1e-6f;

    /// <summary>How far a constant position may be from the rest pose, in metres per axis, to be left out.</summary>
    public const float RestPositionTolerance = 1e-6f;

    /// <summary>
    /// A position of a .psa or .psk file (centimetres) as glTF has it (metres, Y up). The game's (x, y, z) becomes
    /// (x, z, y) × 0.01; the files store y negated, so their (x, y, z) becomes (x, z, -y) × 0.01. Every bone alike.
    /// </summary>
    public static Vector3 Position(Vector3 actorX) => new(actorX.X * 0.01f, actorX.Z * 0.01f, -actorX.Y * 0.01f);

    /// <summary>
    /// A rotation of a .psa or .psk file as glTF has it: (x, y, z, w) becomes (-x, -z, y, w), made unit length. The
    /// files store the first bone's rotation conjugated relative to all the others, so for it
    /// (<paramref name="firstBone"/>) the result is (x, z, -y, w).
    /// </summary>
    /// <exception cref="InvalidDataException">The rotation has no length or is not a number.</exception>
    public static Quaternion Rotation(Quaternion actorX, bool firstBone)
    {
        var length = actorX.Length();
        if (!(length > 1e-8f) || !float.IsFinite(length)) throw new InvalidDataException("A rotation is zero or not a number.");
        var unit = new Quaternion(actorX.X / length, actorX.Y / length, actorX.Z / length, actorX.W / length);
        return firstBone ? new Quaternion(unit.X, unit.Z, -unit.Y, unit.W) : new Quaternion(-unit.X, -unit.Z, unit.Y, unit.W);
    }

    /// <summary>A scale of a .psa file as glTF has it: (x, y, z) becomes (x, z, y).</summary>
    public static Vector3 Scale(Vector3 actorX) => new(actorX.X, actorX.Z, actorX.Y);

    /// <summary>The units and axes of the files this writes, in words, for a file's notes.</summary>
    public static JsonObject Conventions() => new()
    {
        ["units"] = "metres (the game's centimetres × 0.01); times in seconds",
        ["upAxis"] = "+Y",
        ["handedness"] = "right-handed, as glTF requires; the game is left-handed with Z up",
        ["position"] = "game (x, y, z) -> glTF (x, z, y) × 0.01 for every bone. A .psa/.psk stores y negated, so .psa (x, y, z) -> (x, z, -y) × 0.01.",
        ["rotation"] = "quaternion of a .psa/.psk (x, y, z, w) -> glTF (-x, -z, y, w), made unit length; a key's sign is flipped where needed so that neighbouring keys take the short way round.",
        ["firstBone"] = "A .psa/.psk stores the first (root) bone's rotation conjugated relative to all others, so for it (x, y, z, w) -> (x, z, -y, w). Its position is treated like any other bone's.",
        ["relativeTo"] = "Every bone's position and rotation is relative to its parent bone.",
        ["sameAs"] = "The external tool's glTF mesh export: bone names, parents and rest poses are the same, so a clip plays on a mesh exported by that tool.",
        ["keys"] = "One key per frame at frame / rate seconds, LINEAR. A track that never changes within a clip has a single key at 0 seconds, or no channel at all when it equals the skeleton's rest pose " +
                   $"(within {RestRotationTolerance} per quaternion number, {RestPositionTolerance} m per axis).",
    };

    /// <summary>
    /// Writes sequences into one glTF file (<paramref name="gltfPath"/> and its .bin). Nothing is written when no
    /// sequence can be: the result then has no path.
    /// </summary>
    /// <param name="sequences">The sequences to write; all of the file's when null.</param>
    public static AnimationGltfResult WriteSet(PsaFile psa, AnimationSkeleton skeleton, string gltfPath, AnimationGltfSettings settings,
        IReadOnlyList<PsaSequence>? sequences = null, CancellationToken cancellationToken = default)
    {
        sequences ??= psa.Sequences;
        var tracks = new TrackMap(psa, skeleton, RestPose(skeleton));
        var clips = new List<AnimationClip>(sequences.Count);
        var written = 0;
        using (var builder = GltfBuilder.ToFile(gltfPath))
        {
            AddSkeleton(builder, skeleton, tracks.Rest, settings);
            for (var index = 0; index < sequences.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                settings.Progress?.Report(new ExportProgress("clips", index, sequences.Count, sequences[index].Name));
                var clip = AddClip(builder, psa, skeleton, tracks, sequences[index], settings, gltfPath);
                if (clip.NotWritten is null) written++;
                clips.Add(clip);
            }
            // A file with no clip in it is not kept: disposing an unsaved builder removes its .bin.
            if (written > 0) builder.Save();
        }
        return new AnimationGltfResult(written > 0 ? [Path.GetFullPath(gltfPath)] : [], clips, tracks.TracksWithoutBone, tracks.BonesWithoutTrack);
    }

    /// <summary>
    /// Writes each sequence into a glTF file of its own in <paramref name="folder"/>, named after the sequence, each
    /// with the whole skeleton. A set of hundreds of clips stays loadable this way.
    /// </summary>
    public static AnimationGltfResult WriteClips(PsaFile psa, AnimationSkeleton skeleton, string folder, AnimationGltfSettings settings,
        IReadOnlyList<PsaSequence>? sequences = null, CancellationToken cancellationToken = default)
    {
        sequences ??= psa.Sequences;
        var tracks = new TrackMap(psa, skeleton, RestPose(skeleton));
        var clips = new List<AnimationClip>(sequences.Count);
        var paths = new List<string>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < sequences.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            settings.Progress?.Report(new ExportProgress("clips", index, sequences.Count, sequences[index].Name));
            // Two sequences whose names differ only in case, or in characters a file name cannot have, get a number.
            var stem = ExportManifest.SafeName(sequences[index].Name);
            var name = stem;
            for (var copy = 2; !names.Add(name); copy++) name = $"{stem}_{copy}";
            var path = Path.GetFullPath(Path.Combine(folder, name + ".gltf"));
            AnimationClip clip;
            using (var builder = GltfBuilder.ToFile(path))
            {
                AddSkeleton(builder, skeleton, tracks.Rest, settings);
                clip = AddClip(builder, psa, skeleton, tracks, sequences[index], settings, path);
                if (clip.NotWritten is null) builder.Save();
            }
            if (clip.NotWritten is null) paths.Add(path);
            clips.Add(clip);
        }
        return new AnimationGltfResult(paths, clips, tracks.TracksWithoutBone, tracks.BonesWithoutTrack);
    }

    /// <summary>Each bone's rest pose in glTF's units and axes, relative to its parent.</summary>
    public static (Vector3 Position, Quaternion Rotation)[] RestPose(AnimationSkeleton skeleton)
    {
        var rest = new (Vector3, Quaternion)[skeleton.Bones.Count];
        for (var index = 0; index < rest.Length; index++)
            rest[index] = (Position(skeleton.Bones[index].Position), Rotation(skeleton.Bones[index].Rotation, index == 0));
        return rest;
    }

    internal static void AddSkeleton(GltfBuilder builder, AnimationSkeleton skeleton, (Vector3 Position, Quaternion Rotation)[] rest,
        AnimationGltfSettings settings)
    {
        builder.AssetExtras["about"] = "Animations of a game animation set on its skeleton. The keys were written by the external tool as an ActorX .psa file and converted by Arkive; the skeleton is the tool's .psk of the mesh named here.";
        if (settings.Source is not null) builder.AssetExtras["source"] = settings.Source;
        if (skeleton.Source is not null) builder.AssetExtras["skeletonOf"] = skeleton.Source;
        builder.AssetExtras["conventions"] = Conventions();
        if (settings.Translation.RotationOnly || settings.Translation.ForceMeshTranslationBones.Count > 0)
            builder.AssetExtras["positions"] = "The set tells the game to take bone positions from the mesh's skeleton, not from the animation" +
                                               (settings.Translation.RotationOnly ? ", except for the first bone and the bones the set lists" : " for the bones it lists") +
                                               "; those bones have no position channel here.";

        var world = new Matrix4x4[rest.Length];
        var inverse = new float[rest.Length * 16];
        for (var index = 0; index < rest.Length; index++)
        {
            var bone = skeleton.Bones[index];
            var (position, rotation) = rest[index];
            var node = new JsonObject
            {
                ["name"] = bone.Name,
                ["translation"] = GltfBuilder.Numbers(position.X, position.Y, position.Z),
                ["rotation"] = GltfBuilder.Numbers(rotation.X, rotation.Y, rotation.Z, rotation.W),
            };
            builder.AddNode(node);
            var local = Matrix4x4.CreateFromQuaternion(rotation) * Matrix4x4.CreateTranslation(position);
            world[index] = index == 0 ? local : local * world[bone.ParentIndex];
            if (index > 0)
            {
                var parent = builder.Node(bone.ParentIndex);
                if (parent["children"] is not JsonArray children) parent["children"] = children = [];
                children.Add(index);
            }
            // A bone squashed flat has no inverse; identity keeps the file readable and such a bone binds nothing here.
            WriteMatrix(inverse.AsSpan(index * 16), Matrix4x4.Invert(world[index], out var inverted) ? inverted : Matrix4x4.Identity);
        }
        builder.AddSkin(new JsonObject
        {
            ["name"] = skeleton.Source ?? "skeleton",
            ["skeleton"] = 0,
            ["joints"] = new JsonArray(Enumerable.Range(0, rest.Length).Select(index => (JsonNode)index).ToArray()),
            ["inverseBindMatrices"] = builder.AddFloats(inverse, "MAT4"),
        });
        builder.AddScene(settings.Source ?? "animations", [0]);
    }

    private static AnimationClip AddClip(GltfBuilder builder, PsaFile psa, AnimationSkeleton skeleton, TrackMap tracks, PsaSequence sequence,
        AnimationGltfSettings settings, string gltfPath)
    {
        var frames = sequence.FrameCount;
        AnimationClip NotWritten(string reason) => new(sequence.Name, frames, sequence.Rate, 0, null, 0, reason);
        if (frames <= 0) return NotWritten("The sequence has no frames.");
        // A rate is never made up: without one the keys have no times.
        if (!(sequence.Rate > 0) || !float.IsFinite(sequence.Rate)) return NotWritten($"The sequence's rate is {sequence.Rate}, so its keys have no times.");

        var keys = psa.ReadKeys(sequence);
        var scales = psa.ReadScaleKeys(sequence);
        foreach (var value in keys)
            if (!float.IsFinite(value)) return NotWritten("A key holds a value that is not a number.");
        var trackCount = psa.Bones.Count;
        // Checked before anything goes into the file, so a clip that is refused leaves nothing behind in it.
        for (var key = 0; key < frames * trackCount; key++)
            if (tracks.BoneOfTrack[key % trackCount] >= 0 && !(RotationKey(keys, key).LengthSquared() > 1e-16f))
                return NotWritten($"A key of bone {psa.Bones[key % trackCount].Name} holds a rotation of no length.");
        var rest = tracks.Rest;
        var samplers = new JsonArray();
        var channels = new JsonArray();
        int allTimes = -1, firstTime = -1;

        int Times(bool everyFrame)
        {
            if (everyFrame)
            {
                if (allTimes >= 0) return allTimes;
                var times = new float[frames];
                for (var frame = 0; frame < frames; frame++) times[frame] = (float)(frame / (double)sequence.Rate);
                return allTimes = builder.AddFloats(times, "SCALAR", bounds: true);
            }
            return firstTime >= 0 ? firstTime : firstTime = builder.AddFloats([0f], "SCALAR", bounds: true);
        }

        void Channel(int bone, string path, float[] values, string type, bool everyFrame)
        {
            samplers.Add(new JsonObject
            {
                ["input"] = Times(everyFrame),
                ["interpolation"] = "LINEAR",
                ["output"] = builder.AddFloats(values, type),
            });
            channels.Add(new JsonObject
            {
                ["sampler"] = samplers.Count - 1,
                ["target"] = new JsonObject { ["node"] = bone, ["path"] = path },
            });
        }

        {
            for (var track = 0; track < trackCount; track++)
            {
                var bone = tracks.BoneOfTrack[track];
                if (bone < 0) continue;

                var rotates = Changes(keys, frames, trackCount, track, PsaFile.KeyFloats, 3, 4);
                var first = Rotation(RotationKey(keys, track), track == 0);
                if (rotates)
                {
                    var values = new float[frames * 4];
                    var previous = first;
                    for (var frame = 0; frame < frames; frame++)
                    {
                        var rotation = Rotation(RotationKey(keys, frame * trackCount + track), track == 0);
                        // q and -q are one rotation; keeping neighbours on one side makes the blend take the short way.
                        if (Quaternion.Dot(previous, rotation) < 0) rotation = Quaternion.Negate(rotation);
                        previous = rotation;
                        values[frame * 4] = rotation.X;
                        values[frame * 4 + 1] = rotation.Y;
                        values[frame * 4 + 2] = rotation.Z;
                        values[frame * 4 + 3] = rotation.W;
                    }
                    Channel(bone, "rotation", values, "VEC4", everyFrame: true);
                }
                else if (!SameRotation(first, rest[bone].Rotation))
                {
                    Channel(bone, "rotation", [first.X, first.Y, first.Z, first.W], "VEC4", everyFrame: false);
                }

                if (settings.Translation.Animates(skeleton.Bones[bone].Name, bone == 0))
                {
                    var moves = Changes(keys, frames, trackCount, track, PsaFile.KeyFloats, 0, 3);
                    var start = Position(PositionKey(keys, track));
                    if (moves)
                    {
                        var values = new float[frames * 3];
                        for (var frame = 0; frame < frames; frame++)
                        {
                            var position = Position(PositionKey(keys, frame * trackCount + track));
                            values[frame * 3] = position.X;
                            values[frame * 3 + 1] = position.Y;
                            values[frame * 3 + 2] = position.Z;
                        }
                        Channel(bone, "translation", values, "VEC3", everyFrame: true);
                    }
                    else if (!SamePosition(start, rest[bone].Position))
                    {
                        Channel(bone, "translation", [start.X, start.Y, start.Z], "VEC3", everyFrame: false);
                    }
                }

                if (scales is null || !Scaled(scales, frames, trackCount, track)) continue;
                var grows = Changes(scales, frames, trackCount, track, PsaFile.ScaleKeyFloats, 0, 3);
                var count = grows ? frames : 1;
                var sizes = new float[count * 3];
                for (var frame = 0; frame < count; frame++)
                {
                    var at = (frame * trackCount + track) * PsaFile.ScaleKeyFloats;
                    var scale = Scale(new Vector3(scales[at], scales[at + 1], scales[at + 2]));
                    sizes[frame * 3] = scale.X;
                    sizes[frame * 3 + 1] = scale.Y;
                    sizes[frame * 3 + 2] = scale.Z;
                }
                Channel(bone, "scale", sizes, "VEC3", grows);
            }
        }

        var seconds = (frames - 1) / (double)sequence.Rate;
        var extras = new JsonObject
        {
            ["sequence"] = sequence.Name,
            ["rate"] = sequence.Rate,
            ["frames"] = frames,
            ["seconds"] = seconds,
        };
        if (settings.Source is not null) extras["set"] = settings.Source;
        var written = channels.Count;
        if (written == 0)
        {
            // glTF has no animation without a channel. The first bone's rest rotation says the same thing.
            var rotation = rest[0].Rotation;
            Channel(0, "rotation", [rotation.X, rotation.Y, rotation.Z, rotation.W], "VEC4", everyFrame: false);
            extras["everyTrackAtRest"] = true;
        }
        builder.AddAnimation(new JsonObject
        {
            ["name"] = sequence.Name,
            ["samplers"] = samplers,
            ["channels"] = channels,
            ["extras"] = extras,
        });
        return new AnimationClip(sequence.Name, frames, sequence.Rate, seconds, Path.GetFullPath(gltfPath), written, null);
    }

    // Sixteen numbers column by column, as glTF stores a matrix.
    private static void WriteMatrix(Span<float> into, Matrix4x4 matrix)
    {
        into[0] = matrix.M11; into[1] = matrix.M12; into[2] = matrix.M13; into[3] = matrix.M14;
        into[4] = matrix.M21; into[5] = matrix.M22; into[6] = matrix.M23; into[7] = matrix.M24;
        into[8] = matrix.M31; into[9] = matrix.M32; into[10] = matrix.M33; into[11] = matrix.M34;
        into[12] = matrix.M41; into[13] = matrix.M42; into[14] = matrix.M43; into[15] = 1; // Rigid inverse binds are affine.
    }

    private static Vector3 PositionKey(float[] keys, int key) =>
        new(keys[key * PsaFile.KeyFloats], keys[key * PsaFile.KeyFloats + 1], keys[key * PsaFile.KeyFloats + 2]);

    private static Quaternion RotationKey(float[] keys, int key) =>
        new(keys[key * PsaFile.KeyFloats + 3], keys[key * PsaFile.KeyFloats + 4], keys[key * PsaFile.KeyFloats + 5], keys[key * PsaFile.KeyFloats + 6]);

    // True when any of a track's numbers differs on any frame from the first frame. The numbers are compared as
    // stored: a track the game keeps as one key comes out of the tool the same on every frame.
    private static bool Changes(float[] keys, int frames, int trackCount, int track, int width, int from, int count)
    {
        var first = track * width + from;
        for (var frame = 1; frame < frames; frame++)
        {
            var at = (frame * trackCount + track) * width + from;
            for (var number = 0; number < count; number++)
                if (keys[at + number] != keys[first + number]) return true;
        }
        return false;
    }

    private static bool Scaled(float[] scales, int frames, int trackCount, int track)
    {
        for (var frame = 0; frame < frames; frame++)
        {
            var at = (frame * trackCount + track) * PsaFile.ScaleKeyFloats;
            if (scales[at] != 1f || scales[at + 1] != 1f || scales[at + 2] != 1f) return true;
        }
        return false;
    }

    private static bool SameRotation(Quaternion value, Quaternion rest)
    {
        if (Quaternion.Dot(value, rest) < 0) value = Quaternion.Negate(value);
        return MathF.Abs(value.X - rest.X) <= RestRotationTolerance && MathF.Abs(value.Y - rest.Y) <= RestRotationTolerance &&
               MathF.Abs(value.Z - rest.Z) <= RestRotationTolerance && MathF.Abs(value.W - rest.W) <= RestRotationTolerance;
    }

    private static bool SamePosition(Vector3 value, Vector3 rest) =>
        MathF.Abs(value.X - rest.X) <= RestPositionTolerance && MathF.Abs(value.Y - rest.Y) <= RestPositionTolerance &&
        MathF.Abs(value.Z - rest.Z) <= RestPositionTolerance;

    /// <summary>Which skeleton bone each of the file's tracks moves, matched by name.</summary>
    private sealed class TrackMap
    {
        public TrackMap(PsaFile psa, AnimationSkeleton skeleton, (Vector3 Position, Quaternion Rotation)[] rest)
        {
            Rest = rest;
            BoneOfTrack = new int[psa.Bones.Count];
            var missing = new List<string>();
            var moved = new bool[skeleton.Bones.Count];
            for (var track = 0; track < BoneOfTrack.Length; track++)
            {
                var bone = skeleton.IndexOf(psa.Bones[track].Name);
                // A second track for one bone would fight the first; the set's first one is kept.
                if (bone >= 0 && moved[bone]) bone = -1;
                BoneOfTrack[track] = bone;
                if (bone < 0) missing.Add(psa.Bones[track].Name);
                else moved[bone] = true;
            }
            TracksWithoutBone = missing;
            BonesWithoutTrack = skeleton.Bones.Where((_, index) => !moved[index]).Select(bone => bone.Name).ToArray();
        }

        public int[] BoneOfTrack { get; }

        public (Vector3 Position, Quaternion Rotation)[] Rest { get; }

        public IReadOnlyList<string> TracksWithoutBone { get; }

        public IReadOnlyList<string> BonesWithoutTrack { get; }
    }
}
