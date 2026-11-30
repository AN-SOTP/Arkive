using System.Buffers.Binary;
using Arkive.Core.LoginScreens;

namespace Arkive.Core.Extraction;

/// <summary>
/// A game video's scramble key and what its header says once unscrambled.
/// </summary>
/// <param name="Key">The 48-byte key; all zero for a file that is not scrambled.</param>
/// <param name="Format">"Bink 2" or "Bink 1".</param>
/// <param name="Revision">The letter after the format's signature.</param>
/// <param name="FrameRate">Frames per <paramref name="FrameRateBase"/> seconds (30 and 1, or 10000000 and 333333).</param>
/// <param name="Scrambled">False when the file is a plain video already.</param>
public sealed record VideoKey(
    byte[] Key, string Format, char Revision, int Frames, int Width, int Height, uint FrameRate, uint FrameRateBase, int AudioTracks, bool Scrambled)
{
    /// <summary>The file extension the plain video takes: .bk2 or .bik.</summary>
    public string Extension => Format == "Bink 2" ? ".bk2" : ".bik";
}

/// <summary>
/// Finds the key of any video in the game's Movies folder. Every video is a Bink file XORed with a 48-byte key that
/// is one shared part XOR 16 bytes of the file's own (see <see cref="LoginVideoCipher"/>). The login videos' way of
/// finding those 16 bytes expects a video without sound and one of a few frame rates; this one makes neither
/// assumption. Twelve of the bytes follow from header fields with known values (the signature, the file size, and
/// the frame count, which the header holds twice); the last four are the ones for which every fourth entry of the
/// frame index falls between its neighbours. A key is given only when the unscrambled file then proves itself: the
/// signature, both frame counts, a frame index that starts right after itself, rises all the way and ends at the
/// file's size, and a largest-frame field equal to the largest step of that index. Should several keys prove
/// themselves, the one with a usual frame rate is taken when it is the only one.
/// </summary>
public static class VideoKeys
{
    private const int KeyLength = LoginVideoCipher.KeyLength;
    private const int MaxFrames = 2_000_000;
    private const int MaxAudioTracks = 16;
    private const long MaxTries = 64L * 1024 * 1024;
    private static readonly double[] UsualFrameRates = [23.976, 24, 25, 29.97, 30, 48, 50, 59.94, 60, 120];
    private static readonly byte[][] Signatures = ["KB2"u8.ToArray(), "BIK"u8.ToArray()];

    /// <summary>The video's key and header, or null when the file does not prove to be a Bink video under any key.</summary>
    /// <exception cref="IOException">The file could not be read.</exception>
    public static VideoKey? Find(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var size = stream.Length;
        if (size < 64) return null;
        var head = new byte[64];
        stream.ReadExactly(head);

        // A file that is a plain video already.
        if (Signatures.Any(signature => head.AsSpan(0, 3).SequenceEqual(signature)) && Check(stream, new byte[KeyLength], size, scrambled: false) is { } plain)
            return plain;

        var reference = LoginVideoCipher.ReferenceKey.ToArray();
        var word = new byte[4];
        var proven = new Dictionary<string, VideoKey>(StringComparer.Ordinal);
        foreach (var signature in Signatures)
        {
            var pattern = new byte[16];
            void Learn(int at, ReadOnlySpan<byte> known)
            {
                for (var index = 0; index < known.Length; index++)
                    pattern[(at + index) % 16] = (byte)(head[at + index] ^ reference[(at + index) % KeyLength] ^ known[index]);
            }
            uint Decode(ReadOnlySpan<byte> scrambled, long at)
            {
                var value = 0u;
                for (var index = 0; index < 4; index++)
                    value |= (uint)(scrambled[index] ^ reference[(int)((at + index) % KeyLength)] ^ pattern[(int)((at + index) % 16)]) << (8 * index);
                return value;
            }

            Learn(0, signature);
            // The frame count is held at 8 and again at 16; no video has 16 million frames, so its top byte is 0.
            pattern[3] = (byte)(head[19] ^ reference[19]);
            var frames = Decode(head.AsSpan(16), 16);
            if (frames is 0 or > MaxFrames) continue;
            BinaryPrimitives.WriteUInt32LittleEndian(word, (uint)(size - 8));
            Learn(4, word);
            BinaryPrimitives.WriteUInt32LittleEndian(word, frames);
            Learn(8, word);
            var tracks = Decode(head.AsSpan(40), 40);
            if (tracks > MaxAudioTracks) continue;

            // The frame index follows the header and 12 bytes per sound track; newer Bink 2 headers are 4 bytes longer.
            foreach (var headerLength in new[] { 48, 44 })
            {
                var start = headerLength + 12 * (int)tracks;
                var indexLength = 4L * (frames + 1);
                if (start + indexLength > size) continue;
                var index = new byte[indexLength];
                stream.Position = start;
                stream.ReadExactly(index);
                uint Entry(long entry) => Decode(index.AsSpan((int)(4 * entry)), start + 4 * entry);

                // The entries whose bytes use the four unknown key bytes: every fourth, starting at this one.
                var unknown = ((12 - start % 16) % 16 + 16) % 16 / 4;
                var firstOffset = (uint)(start + indexLength);
                var candidates = new List<uint>();
                if (unknown == 0)
                {
                    // The first frame is a key frame, which the lowest bit of its entry marks.
                    candidates.Add(firstOffset | 1);
                    candidates.Add(firstOffset);
                }
                else
                {
                    if ((Entry(0) & ~1u) != firstOffset || unknown > frames) continue;
                    long low = Entry(unknown - 1) & ~1u;
                    var high = unknown + 1 <= frames ? Entry(unknown + 1) & ~1u : size;
                    if (high <= low || high > size || high - low > MaxTries) continue;
                    for (var value = low + 1; value < high; value++) candidates.Add((uint)value);
                }

                var scrambledEntry = BinaryPrimitives.ReadUInt32LittleEndian(index.AsSpan(4 * unknown)) ^
                                     BinaryPrimitives.ReadUInt32LittleEndian(reference[((start + 4 * unknown) % KeyLength)..]);
                foreach (var candidate in candidates)
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(pattern.AsSpan(12), scrambledEntry ^ candidate);
                    if (!Rises(unknown, frames, size, Entry)) continue;
                    var key = new byte[KeyLength];
                    for (var at = 0; at < KeyLength; at++) key[at] = (byte)(reference[at] ^ pattern[at % 16]);
                    if (Check(stream, key, size, scrambled: true) is { } video) proven.TryAdd(Convert.ToHexString(key), video);
                }
            }
        }
        return Decide(proven.Values);
    }

    /// <summary>
    /// The one key among those that proved themselves. When several did (a short video's index leaves room for that),
    /// the one whose frame rate is a usual one is taken, if it is the only such; otherwise none is, since two keys that
    /// both prove themselves prove nothing.
    /// </summary>
    private static VideoKey? Decide(ICollection<VideoKey> proven)
    {
        if (proven.Count == 1) return proven.First();
        var usual = proven.Where(key => UsualFrameRates.Any(rate => Math.Abs((double)key.FrameRate / key.FrameRateBase - rate) < rate * 0.0005)).ToArray();
        return usual.Length == 1 ? usual[0] : null;
    }

    /// <summary>The video's header under a key, or null when the file does not prove to be a Bink video with it.</summary>
    /// <exception cref="IOException">The file could not be read.</exception>
    public static VideoKey? Check(string path, byte[] key)
    {
        if (key.Length != KeyLength) throw new ArgumentException($"A video key is {KeyLength} bytes.", nameof(key));
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return stream.Length < 64 ? null : Check(stream, key, stream.Length, scrambled: key.Any(value => value != 0));
    }

    /// <summary>A quick look at a few of the entries a candidate decides: each must lie between its neighbours.</summary>
    private static bool Rises(int unknown, uint frames, long size, Func<long, uint> entry)
    {
        for (long at = unknown, looked = 0; at <= frames && looked < 12; at += 4, looked++)
        {
            long value = entry(at) & ~1u;
            long before = at > 0 ? entry(at - 1) & ~1u : 0;
            var after = at < frames ? entry(at + 1) & ~1u : size + 1;
            if (value <= before || value >= after) return false;
        }
        return true;
    }

    /// <summary>
    /// Reads the file as a Bink video under a key and returns its header when everything fits; null otherwise.
    /// </summary>
    private static VideoKey? Check(FileStream stream, byte[] key, long size, bool scrambled)
    {
        var header = Read(stream, key, 0, 48);
        var bink2 = header.AsSpan(0, 3).SequenceEqual("KB2"u8);
        if (!bink2 && !header.AsSpan(0, 3).SequenceEqual("BIK"u8)) return null;
        var revision = (char)header[3];
        if (!char.IsAsciiLetterLower(revision)) return null;
        uint Field(int at) => BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(at));
        var frames = Field(8);
        if (Field(4) != size - 8 || frames is 0 or > MaxFrames || Field(16) != frames) return null;
        var width = Field(20);
        var height = Field(24);
        var rate = Field(28);
        var rateBase = Field(32);
        var tracks = Field(40);
        if (width is 0 or > 16384 || height is 0 or > 16384 || rate == 0 || rateBase == 0 || tracks > MaxAudioTracks) return null;
        var framesPerSecond = (double)rate / rateBase;
        if (framesPerSecond is < 1 or > 480) return null;

        foreach (var headerLength in new[] { 48, 44 })
        {
            var start = headerLength + 12 * (int)tracks;
            var indexLength = 4L * (frames + 1);
            if (start + indexLength > size) continue;
            var index = Read(stream, key, start, (int)indexLength);
            if ((BinaryPrimitives.ReadUInt32LittleEndian(index) & ~1u) != start + indexLength) continue;
            long previous = 0, largest = 0;
            var rises = true;
            for (var frame = 0; frame <= frames && rises; frame++)
            {
                long offset = BinaryPrimitives.ReadUInt32LittleEndian(index.AsSpan(4 * frame)) & ~1u;
                rises = offset > previous && offset <= size;
                if (frame > 0) largest = Math.Max(largest, offset - previous);
                previous = offset;
            }
            if (!rises || previous != size || Field(12) != largest) continue;
            return new VideoKey(key, bink2 ? "Bink 2" : "Bink 1", revision, (int)frames, (int)width, (int)height, rate, rateBase, (int)tracks, scrambled);
        }
        return null;
    }

    private static byte[] Read(FileStream stream, byte[] key, long offset, int count)
    {
        var data = new byte[count];
        stream.Position = offset;
        stream.ReadExactly(data);
        LoginVideoCipher.Apply(data, key, offset);
        return data;
    }
}
