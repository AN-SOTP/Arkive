using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;

namespace Arkive.Core.Extraction;

/// <summary>One part of a .psa file: its name, the size and number of its records, and where they start.</summary>
public sealed record PsaChunk(string Id, int TypeFlag, int ElementSize, int Count, long Offset);

/// <summary>
/// One bone a .psa file has keys for, with every field of its record as stored. The external tool writes only the
/// name: it gives every bone but the first the parent 0 and leaves the pose at zero, so the hierarchy and the rest
/// pose have to come from the mesh's skeleton.
/// </summary>
public sealed record PsaBone(string Name, int Flags, int ChildCount, int ParentIndex, Quaternion Rotation, Vector3 Position, float Length, Vector3 Size);

/// <summary>One animation of a .psa file, with every field of its record as stored.</summary>
/// <param name="Rate">Keys per second.</param>
/// <param name="FirstRawFrame">The number of the sequence's first frame among all the frames of the file.</param>
public sealed record PsaSequence(
    int Index,
    string Name,
    string Group,
    int BoneCount,
    int RootInclude,
    int KeyCompressionStyle,
    int KeyQuotum,
    float KeyReduction,
    float TrackTime,
    float Rate,
    int StartBone,
    int FirstRawFrame,
    int FrameCount);

/// <summary>
/// Reads an ActorX .psa animation file as the external tool writes it: the bones it has keys for, its sequences, and
/// each sequence's keys (a position and a rotation for every bone on every frame, each relative to the bone's
/// parent). Nothing is converted or dropped: numbers come back as the file holds them, in the game's centimetres and
/// ActorX's axes. Keys are read from the file one sequence at a time, so a file of hundreds of megabytes is never
/// held in memory whole.
/// </summary>
public sealed class PsaFile : IDisposable
{
    /// <summary>Floats in one key: position x, y, z, rotation x, y, z, w, and the key's time field.</summary>
    public const int KeyFloats = 8;

    /// <summary>Floats in one scale key: scale x, y, z and the key's time field.</summary>
    public const int ScaleKeyFloats = 4;

    private const int HeaderSize = 32;
    private const int BoneSize = 120;
    private const int SequenceSize = 168;
    private const int KeySize = KeyFloats * 4;
    private const int ScaleKeySize = ScaleKeyFloats * 4;

    private readonly FileStream _stream;
    private readonly long _keysOffset;
    private readonly long _scaleKeysOffset;

    private PsaFile(string path, FileStream stream)
    {
        Path = path;
        _stream = stream;
        Chunks = ReadChunks(stream);
        var bones = Required("BONENAMES", BoneSize);
        var sequences = Required("ANIMINFO", SequenceSize);
        var keys = Required("ANIMKEYS", KeySize);
        Bones = ReadBones(bones);
        Sequences = ReadSequences(sequences);
        _keysOffset = keys.Offset;
        KeyCount = keys.Count;
        if (Chunks.FirstOrDefault(chunk => chunk.Id == "SCALEKEYS") is { Count: > 0 } scale)
        {
            if (scale.ElementSize != ScaleKeySize || scale.Count != keys.Count)
                throw new InvalidDataException(
                    $"The .psa file has {scale.Count:N0} scale keys of {scale.ElementSize} bytes for {keys.Count:N0} keys; one of {ScaleKeySize} bytes for every key was expected.");
            _scaleKeysOffset = scale.Offset;
            HasScaleKeys = true;
        }
        foreach (var sequence in Sequences)
        {
            if (sequence.BoneCount != Bones.Count)
                throw new InvalidDataException(
                    $"The .psa sequence {sequence.Name} has keys for {sequence.BoneCount} bones, but the file names {Bones.Count}.");
            if (sequence.FirstRawFrame < 0 || sequence.FrameCount < 0 ||
                ((long)sequence.FirstRawFrame + sequence.FrameCount) * Bones.Count > KeyCount)
                throw new InvalidDataException(
                    $"The .psa sequence {sequence.Name} (frames {sequence.FirstRawFrame} to {(long)sequence.FirstRawFrame + sequence.FrameCount}) reaches past the file's {KeyCount:N0} keys.");
        }
    }

    /// <summary>Opens a .psa file and reads its bones and sequences. The file stays open for reading keys until disposed.</summary>
    /// <exception cref="InvalidDataException">The file is not a .psa, is cut short, or its parts do not fit together.</exception>
    public static PsaFile Open(string path)
    {
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.RandomAccess);
        var opened = false;
        try
        {
            var file = new PsaFile(System.IO.Path.GetFullPath(path), stream);
            opened = true;
            return file;
        }
        finally
        {
            // A file that was refused is not left open.
            if (!opened) stream.Dispose();
        }
    }

    public string Path { get; }

    /// <summary>The file's size in bytes.</summary>
    public long Length => _stream.Length;

    /// <summary>Every part of the file in order, also the ones this reader has no use for.</summary>
    public IReadOnlyList<PsaChunk> Chunks { get; }

    public IReadOnlyList<PsaBone> Bones { get; }

    public IReadOnlyList<PsaSequence> Sequences { get; }

    /// <summary>The number of keys in the file: one for every bone on every frame of every sequence.</summary>
    public int KeyCount { get; }

    /// <summary>True when the file also holds a scale for every key.</summary>
    public bool HasScaleKeys { get; }

    /// <summary>
    /// A sequence's keys, frame by frame and bone by bone within a frame: <see cref="KeyFloats"/> floats per key. The
    /// key of bone b on frame f starts at <c>(f * Bones.Count + b) * KeyFloats</c>.
    /// </summary>
    public float[] ReadKeys(PsaSequence sequence) =>
        ReadFloats(_keysOffset, KeySize, sequence);

    /// <summary>
    /// A sequence's scale keys, laid out like <see cref="ReadKeys"/> with <see cref="ScaleKeyFloats"/> floats per key;
    /// null when the file has none.
    /// </summary>
    public float[]? ReadScaleKeys(PsaSequence sequence) =>
        HasScaleKeys ? ReadFloats(_scaleKeysOffset, ScaleKeySize, sequence) : null;

    public void Dispose() => _stream.Dispose();

    private float[] ReadFloats(long chunkOffset, int keySize, PsaSequence sequence)
    {
        var values = new float[checked(sequence.FrameCount * Bones.Count * (keySize / 4))];
        _stream.Position = chunkOffset + (long)sequence.FirstRawFrame * Bones.Count * keySize;
        _stream.ReadExactly(MemoryMarshal.AsBytes(values.AsSpan()));
        if (!BitConverter.IsLittleEndian)
            foreach (ref var value in values.AsSpan())
                value = BitConverter.Int32BitsToSingle(BinaryPrimitives.ReverseEndianness(BitConverter.SingleToInt32Bits(value)));
        return values;
    }

    private static List<PsaChunk> ReadChunks(FileStream stream)
    {
        var chunks = new List<PsaChunk>();
        Span<byte> header = stackalloc byte[HeaderSize];
        long position = 0;
        while (position < stream.Length)
        {
            if (stream.Length - position < HeaderSize)
                throw new InvalidDataException(
                    $"The .psa file is cut short: {stream.Length - position} bytes follow its last part at offset {position:N0}, too few for the start of another.");
            stream.Position = position;
            stream.ReadExactly(header);
            var id = Text(header[..20]);
            var size = BinaryPrimitives.ReadInt32LittleEndian(header[24..]);
            var count = BinaryPrimitives.ReadInt32LittleEndian(header[28..]);
            if (chunks.Count == 0 && id != "ANIMHEAD")
                throw new InvalidDataException("The file is not an ActorX .psa animation file: it does not start with ANIMHEAD.");
            if (size < 0 || count < 0)
                throw new InvalidDataException($"The .psa part {id} at offset {position:N0} has a negative size or count.");
            var bytes = (long)size * count;
            position += HeaderSize;
            if (bytes > stream.Length - position)
                throw new InvalidDataException(
                    $"The .psa file is cut short: its part {id} needs {bytes:N0} bytes from offset {position:N0}, but the file ends at {stream.Length:N0}.");
            chunks.Add(new PsaChunk(id, BinaryPrimitives.ReadInt32LittleEndian(header[20..]), size, count, position));
            position += bytes;
        }
        if (chunks.Count == 0) throw new InvalidDataException("The file is empty, not an ActorX .psa animation file.");
        return chunks;
    }

    private PsaChunk Required(string id, int elementSize)
    {
        var chunk = Chunks.FirstOrDefault(item => item.Id == id)
                    ?? throw new InvalidDataException($"The .psa file has no {id} part.");
        if (chunk.Count > 0 && chunk.ElementSize != elementSize)
            throw new InvalidDataException($"The .psa part {id} has records of {chunk.ElementSize} bytes; {elementSize} were expected.");
        return chunk;
    }

    private List<PsaBone> ReadBones(PsaChunk chunk)
    {
        var bones = new List<PsaBone>(chunk.Count);
        var record = new byte[BoneSize];
        _stream.Position = chunk.Offset;
        for (var index = 0; index < chunk.Count; index++)
        {
            _stream.ReadExactly(record);
            bones.Add(new PsaBone(
                Text(record.AsSpan(0, 64)),
                Int(record, 64), Int(record, 68), Int(record, 72),
                new Quaternion(Float(record, 76), Float(record, 80), Float(record, 84), Float(record, 88)),
                new Vector3(Float(record, 92), Float(record, 96), Float(record, 100)),
                Float(record, 104),
                new Vector3(Float(record, 108), Float(record, 112), Float(record, 116))));
        }
        return bones;
    }

    private List<PsaSequence> ReadSequences(PsaChunk chunk)
    {
        var sequences = new List<PsaSequence>(chunk.Count);
        var record = new byte[SequenceSize];
        _stream.Position = chunk.Offset;
        for (var index = 0; index < chunk.Count; index++)
        {
            _stream.ReadExactly(record);
            sequences.Add(new PsaSequence(
                index,
                Text(record.AsSpan(0, 64)), Text(record.AsSpan(64, 64)),
                Int(record, 128), Int(record, 132), Int(record, 136), Int(record, 140),
                Float(record, 144), Float(record, 148), Float(record, 152),
                Int(record, 156), Int(record, 160), Int(record, 164)));
        }
        return sequences;
    }

    private static int Int(byte[] record, int offset) => BinaryPrimitives.ReadInt32LittleEndian(record.AsSpan(offset));

    private static float Float(byte[] record, int offset) => BinaryPrimitives.ReadSingleLittleEndian(record.AsSpan(offset));

    // A fixed-length name: the bytes up to the first zero.
    private static string Text(ReadOnlySpan<byte> bytes)
    {
        var end = bytes.IndexOf((byte)0);
        return Encoding.Latin1.GetString(end < 0 ? bytes : bytes[..end]);
    }
}
