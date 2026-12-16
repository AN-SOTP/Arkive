using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Arkive.Core.Audio;

public sealed record MusicTags(string Title, string Album, string Event, string Version);

/// <summary>Stream a bounded number of passes into a sibling temporary file. Publish only a finished render.</summary>
public static class MusicExport
{
    public static void Save(string path, MusicTimeline music, MusicTags tags, double fadeSeconds, bool includeTail,
        bool overwrite, CancellationToken token)
    {
        var flac = Path.GetExtension(path).Equals(".flac", StringComparison.OrdinalIgnoreCase);
        if (!flac && !Path.GetExtension(path).Equals(".wav", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Choose a .wav or .flac filename.");
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var length = checked(music.Frames + (includeTail ? music.TailFrames : 0));
            var fade = checked((int)(fadeSeconds * music.Rate));
            using (var output = new BinaryWriter(new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)))
            {
                if (flac) Flac.Header(output, music, length, tags);
                else WaveHeader(output, music, length, tags);
                var buffer = new short[4096 * music.Channels];
                using var digest = IncrementalHash.CreateHash(HashAlgorithmName.MD5); // FLAC STREAMINFO
                int frame = 0;
                for (int start = 0; start < length;)
                {
                    token.ThrowIfCancellationRequested();
                    var count = Math.Min(length - start, 4096);
                    var samples = buffer.AsSpan(0, count * music.Channels);
                    music.Render(start, samples, fade, includeTail);
                    var bytes = MemoryMarshal.AsBytes(samples);
                    if (flac)
                    {
                        digest.AppendData(bytes);
                        Flac.Frame(output, samples, music.Channels, frame++);
                    }
                    else output.Write(bytes);
                    start += count;
                }
                if (flac)
                {
                    output.Seek(26, SeekOrigin.Begin);
                    output.Write(digest.GetHashAndReset());
                }
            }
            token.ThrowIfCancellationRequested();
            File.Move(temporary, path, overwrite);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private static void WaveHeader(BinaryWriter file, MusicTimeline music, int frames, MusicTags tags)
    {
        using var info = new MemoryStream();
        using var list = new BinaryWriter(info);
        list.Write("INFO"u8);
        foreach (var (id, value) in new[] { ("INAM", tags.Title), ("IPRD", tags.Album),
                     ("ICMT", tags.Event + " · " + tags.Version), ("ISFT", "Arkive") })
        {
            var text = Encoding.UTF8.GetBytes(value + "\0");
            list.Write(Encoding.ASCII.GetBytes(id));
            list.Write(text.Length);
            list.Write(text);
            if ((text.Length & 1) != 0) list.Write((byte)0);
        }
        var bytes = checked((uint)((long)frames * music.Channels * 2));
        file.Write("RIFF"u8);
        file.Write(checked((uint)(44 + info.Length + bytes)));
        file.Write("WAVEfmt "u8);
        file.Write(16);
        file.Write((short)1);
        file.Write((short)music.Channels);
        file.Write(music.Rate);
        file.Write(music.Rate * music.Channels * 2);
        file.Write((short)(music.Channels * 2));
        file.Write((short)16);
        file.Write("LIST"u8);
        file.Write((int)info.Length);
        file.Write(info.ToArray());
        file.Write("data"u8);
        file.Write(bytes);
    }

    // Fixed-block, independent-channel FLAC. First-order prediction with one Rice partition per
    // subframe. No external encoder, resampling or quantisation step is needed for 16-bit previews.
    private static class Flac
    {
        public static void Header(BinaryWriter file, MusicTimeline music, int frames, MusicTags tags)
        {
            file.Write("fLaC"u8);
            file.Write(new byte[] { 0, 0, 0, 34, 16, 0, 16, 0, 0, 0, 0, 0, 0, 0 });
            var format = ((ulong)music.Rate << 44) | ((ulong)(music.Channels - 1) << 41) | (15UL << 36) | (uint)frames;
            file.Write(BinaryPrimitives.ReverseEndianness(format));
            file.Write(new byte[16]);
            using var data = new MemoryStream();
            using var metadata = new BinaryWriter(data);
            void Text(string value)
            {
                var bytes = Encoding.UTF8.GetBytes(value);
                metadata.Write(bytes.Length);
                metadata.Write(bytes);
            }
            Text("Arkive");
            metadata.Write(4);
            Text("TITLE=" + tags.Title);
            Text("ALBUM=" + tags.Album);
            Text("COMMENT=" + tags.Event);
            Text("VERSION=" + tags.Version);
            file.Write(BinaryPrimitives.ReverseEndianness(0x84000000u | (uint)data.Length));
            file.Write(data.ToArray());
        }

        public static void Frame(BinaryWriter file, ReadOnlySpan<short> samples, int channels, int number)
        {
            int count = samples.Length / channels;
            using var frame = new MemoryStream();
            frame.Write([0xff, 0xf8, 0x70, (byte)(((channels - 1) << 4) | 8)]);
            // FLAC frame numbers use the UTF-8 integer coding even for non-Unicode values.
            int extra = number switch { < 128 => 0, < 2048 => 1, < 65536 => 2, _ => 3 };
            frame.WriteByte(extra == 0 ? (byte)number : (byte)((0xff << (7 - extra)) | (number >> (6 * extra))));
            for (var i = extra - 1; i >= 0; i--) frame.WriteByte((byte)(128 | ((number >> (6 * i)) & 63)));
            frame.WriteByte((byte)((count - 1) >> 8));
            frame.WriteByte((byte)(count - 1));
            frame.WriteByte((byte)Crc(frame.GetBuffer().AsSpan(0, (int)frame.Length), 8, 0x07));
            var bits = new Bits(frame);
            for (int c = 0; c < channels; c++)
            {
                int first = samples[c];
                long sum = 0;
                for (var i = c + channels; i < samples.Length; i += channels)
                    sum += Math.Abs(samples[i] - samples[i - channels]);
                if (sum == 0)
                {
                    bits.Put(0, 8); // constant
                    bits.Put(first & 65535, 16);
                    continue;
                }
                int rice = Math.Min(14, BitOperations.Log2((uint)(sum / (count - 1) + 1)));
                bits.Put(18, 8); // fixed predictor, order one
                bits.Put(first & 65535, 16);
                bits.Put(rice, 10); // method 00, partition order 0000, Rice parameter
                for (var i = c + channels; i < samples.Length; i += channels)
                {
                    int delta = samples[i] - samples[i - channels];
                    int folded = (delta << 1) ^ (delta >> 31);
                    bits.Zeros(folded >> rice);
                    bits.Put((1 << rice) | (folded & ((1 << rice) - 1)), rice + 1);
                }
            }
            bits.Align();
            var data = frame.GetBuffer().AsSpan(0, (int)frame.Length);
            file.Write(data);
            file.Write(BinaryPrimitives.ReverseEndianness((ushort)Crc(data, 16, 0x8005)));
        }

        private static int Crc(ReadOnlySpan<byte> bytes, int width, int polynomial)
        {
            int value = 0;
            foreach (var b in bytes)
            {
                value ^= b << (width - 8);
                for (int i = 0; i < 8; i++)
                    value = (value << 1) ^ ((value & (1 << (width - 1))) == 0 ? 0 : polynomial);
            }
            return value;
        }

        private sealed class Bits(Stream stream)
        {
            private int _pending, _length;
            public void Zeros(int n)
            {
                while (n > 16) { Put(0, 16); n -= 16; }
                Put(0, n);
            }

            public void Put(int value, int length)
            {
                _pending = (_pending << length) | value;
                _length += length;
                while (_length >= 8)
                {
                    _length -= 8;
                    stream.WriteByte((byte)(_pending >> _length));
                }
            }

            public void Align() => Zeros((8 - _length) % 8);
        }
    }
}
