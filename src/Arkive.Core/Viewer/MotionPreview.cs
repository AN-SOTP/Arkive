using Arkive.Core.Skills;
using Arkive.Core.Animations;

namespace Arkive.Core.Viewer;

/// <summary>A preview-only projection. Never rename, mutate or duplicate the cached animation files.</summary>
public static class MotionPreview
{
    // The viewer resolves each clip relative to the animation cache. Keep this temporary
    // file separate from its index, with one owner even if multiple viewers are open.
    public sealed class Custom : IDisposable
    {
        private readonly string _path;
        public ModelViewerAnimationOffer Offer { get; }

        public Custom(ModelViewerAnimationSet cache, string rest, MotionClip target, MotionImport imported)
        {
            if (!ReferenceEquals(imported.Target, target))
                throw new InvalidDataException("Import the clip again for the selected animation.");
            var original = Create(cache, rest, target);
            var first = original.Set.Animations.Single();
            var second = first with { Name = "Custom motion", Group = "Replacement", File = $"custom-{Guid.NewGuid():N}.bin" };
            _path = Path.Combine(cache.Directory, second.File);
            try
            {
                using var file = new FileStream(_path, FileMode.CreateNew, FileAccess.Write);
                file.Write(imported.Preview);
            }
            catch { Dispose(); throw; }
            Offer = new(cache with { Animations = [first, second] }, rest) { InitialFile = second.File };
        }

        public void Dispose()
        {
            try { File.Delete(_path); }
            catch (IOException) { } // The viewer cache also expires unused directories.
            catch (UnauthorizedAccessException) { }
        }
    }

    public static bool Compatible(MotionClip target, MotionClip source)
    {
        var a = target.Sequence;
        var b = source.Sequence;
        return ReferenceEquals(target.Set, source.Set) && target.Set.Info.TrackBones.Count > 0 &&
            !a.Name.Equals(b.Name, StringComparison.OrdinalIgnoreCase) &&
            a.Frames > 1 && a.Frames == b.Frames &&
            a.LengthSeconds > 0 && b.LengthSeconds > 0 && Math.Abs(a.LengthSeconds.Value - b.LengthSeconds.Value) < .0001f &&
            (a.RateScale ?? 1) > 0 && (a.RateScale ?? 1) == (b.RateScale ?? 1);
    }

    public static ModelViewerAnimationOffer Create(ModelViewerAnimationSet cache, string restPose,
        MotionClip target, MotionClip? source = null)
    {
        var info = target.Set.Info;
        if (!info.Name.Equals(cache.AnimSetName, StringComparison.OrdinalIgnoreCase) ||
            !info.TrackBones.SequenceEqual(cache.Bones, StringComparer.OrdinalIgnoreCase))
            throw new InvalidDataException("The prepared track list does not match this animation set.");
        if (source != null && !Compatible(target, source))
            throw new InvalidDataException("The two clips must share a set and timing.");

        var original = Find(target) with { Group = "Original" };
        if (source == null)
            return new(cache with { Animations = [original] }, restPose) { InitialFile = original.File };
        var replacement = Find(source) with { Group = "Replacement" };
        if (original.File.Equals(replacement.File, StringComparison.OrdinalIgnoreCase) ||
            Math.Abs(original.Rate - replacement.Rate) > .001)
            throw new InvalidDataException("The prepared clips are not distinct, timing-compatible motions.");
        return new(cache with { Animations = [original, replacement] }, restPose) { InitialFile = replacement.File };

        ModelViewerAnimation Find(MotionClip clip)
        {
            var matches = cache.Animations.Where(a => a.Name.Equals(clip.Sequence.Name, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matches.Length != 1 || matches[0].Frames != clip.Sequence.Frames ||
                !double.IsFinite(matches[0].Rate) || matches[0].Rate <= 0 ||
                !info.Sequences.Contains(clip.Sequence) ||
                info.Sequences.Count(s => s.Name.Equals(clip.Sequence.Name, StringComparison.OrdinalIgnoreCase)) != 1)
                throw new InvalidDataException($"Missing, ambiguous or outdated animation: {clip.Sequence.Name}.");
            var item = matches[0];
            if (Path.GetFileName(item.File) != item.File || !item.File.EndsWith(".bin", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Invalid animation file name.");
            using var file = File.OpenRead(Path.Combine(cache.Directory, item.File));
            using var reader = new BinaryReader(file);
            if (reader.ReadInt32() != item.Frames || reader.ReadInt32() != cache.Bones.Count)
                throw new InvalidDataException("Cached animation dimensions differ from the source.");
            for (int i = 0; i < cache.Bones.Count; i++)
            {
                int flags = reader.ReadByte();
                if (flags > 3) throw new InvalidDataException("Invalid animation track flags.");
                file.Position += 8L * ((flags & 1) != 0 ? item.Frames : 1) + 12L * ((flags & 2) != 0 ? item.Frames : 1);
            }
            if (file.Position != file.Length) throw new InvalidDataException("Incomplete or oversized animation data.");
            return item;
        }
    }
}
