using System.Buffers.Binary;
using System.Numerics;
using System.Text;

namespace Arkive.Core.Extraction;

/// <summary>
/// One bone of a skeleton: its name as the game writes it, its parent (-1 for the first bone) and its rest pose
/// relative to the parent, in the game's centimetres and ActorX's axes, exactly as a .psk file stores them.
/// </summary>
public sealed record AnimationBone(string Name, int ParentIndex, Quaternion Rotation, Vector3 Position);

/// <summary>
/// The skeleton animations are played on: bone names, which bone hangs from which, and the rest pose. A .psa file
/// has none of this, so it is read from the .psk the external tool writes for a skeletal mesh.
/// </summary>
public sealed class AnimationSkeleton
{
    private const int HeaderSize = 32;
    private const int BoneSize = 120;
    private readonly Dictionary<string, int> _byName = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="source">The mesh the skeleton is of, as package.object.</param>
    /// <exception cref="ArgumentException">There are no bones, or a bone's parent does not come before it.</exception>
    public AnimationSkeleton(IReadOnlyList<AnimationBone> bones, string? source = null)
    {
        if (bones.Count == 0) throw new ArgumentException("A skeleton needs at least one bone.", nameof(bones));
        for (var index = 0; index < bones.Count; index++)
        {
            var parent = bones[index].ParentIndex;
            if (index == 0 ? parent != -1 : parent < 0 || parent >= index)
                throw new ArgumentException($"Bone {index} ({bones[index].Name}) names parent {parent}, which does not come before it.", nameof(bones));
            _byName.TryAdd(bones[index].Name, index);
        }
        Bones = bones;
        Source = source;
    }

    public IReadOnlyList<AnimationBone> Bones { get; }

    /// <summary>The mesh the skeleton is of, as package.object, when known.</summary>
    public string? Source { get; }

    /// <summary>The number of the bone with this name (upper and lower case alike), or -1.</summary>
    public int IndexOf(string boneName) => _byName.GetValueOrDefault(boneName, -1);

    /// <summary>Reads the skeleton of a .psk (or .pskx) file: the records of its REFSKELT part.</summary>
    /// <exception cref="InvalidDataException">The file is cut short or has no usable skeleton.</exception>
    public static AnimationSkeleton FromPsk(string path, string? source = null)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan);
        Span<byte> header = stackalloc byte[HeaderSize];
        long position = 0;
        while (stream.Length - position >= HeaderSize)
        {
            stream.Position = position;
            stream.ReadExactly(header);
            var end = header[..20].IndexOf((byte)0);
            var id = Encoding.Latin1.GetString(end < 0 ? header[..20] : header[..end]);
            var size = BinaryPrimitives.ReadInt32LittleEndian(header[24..]);
            var count = BinaryPrimitives.ReadInt32LittleEndian(header[28..]);
            position += HeaderSize;
            if (size < 0 || count < 0 || (long)size * count > stream.Length - position)
                throw new InvalidDataException($"The .psk file is cut short: its part {id} does not fit in the file.");
            if (id == "REFSKELT")
            {
                if (size != BoneSize || count == 0)
                    throw new InvalidDataException($"The .psk file's skeleton has {count} records of {size} bytes; records of {BoneSize} bytes were expected.");
                var record = new byte[BoneSize];
                var bones = new AnimationBone[count];
                for (var index = 0; index < count; index++)
                {
                    stream.ReadExactly(record);
                    var nameEnd = record.AsSpan(0, 64).IndexOf((byte)0);
                    float Float(int offset) => BinaryPrimitives.ReadSingleLittleEndian(record.AsSpan(offset));
                    bones[index] = new AnimationBone(
                        Encoding.Latin1.GetString(record, 0, nameEnd < 0 ? 64 : nameEnd),
                        // The first bone names itself as its parent.
                        index == 0 ? -1 : BinaryPrimitives.ReadInt32LittleEndian(record.AsSpan(72)),
                        new Quaternion(Float(76), Float(80), Float(84), Float(88)),
                        new Vector3(Float(92), Float(96), Float(100)));
                }
                try
                {
                    return new AnimationSkeleton(bones, source);
                }
                catch (ArgumentException exception)
                {
                    throw new InvalidDataException("The .psk file's skeleton cannot be used: " + exception.Message, exception);
                }
            }
            position += (long)size * count;
        }
        throw new InvalidDataException("The .psk file has no skeleton (no REFSKELT part).");
    }
}
