using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Arkive.Core.Assets;
using Arkive.Core.Discovery;
using Arkive.Core.Inspection;
using Arkive.Core.LoginScreens;
using Arkive.Core.Skills;
using Arkive.Core.Textures;

namespace Arkive.App;

internal sealed record MusicPicture(BitmapSource? Background, int Position, BitmapSource? Portrait, Color Tint,
    BitmapSource? Backdrop = null);

// One reader per music library. Do not use the search index, open a package workspace,
// write previews to the installation or hold package streams between requests.
internal sealed class MusicArtworkReader(string packages, AssetCatalogReader catalog,
    TextureReconnaissanceService inspector, NativeTextureExportService? textures, Action<string> log)
{
    private readonly SemaphoreSlim _worker = new(1);
    private readonly Dictionary<string, AssetCatalog> _catalogs = new();
    private Dictionary<string, Sprite>? _icons;
    private readonly HashSet<string> _unavailable = [];
    private sealed record Sprite(string Sheet, int X, int Y, int Width, int Height);
    private readonly Dictionary<string, (BitmapSource? Image, long Stamp)> _images = new();
    private long _clock, _bytes;
    private const int CacheLimit = 48 * 1024 * 1024;

    // Serialise new decodes and drop superseded requests before doing any disk work.
    private Task<T> ReadAsync<T>(Func<Task<T>> read, CancellationToken token) => Task.Run(async () =>
    {
        await _worker.WaitAsync(token).ConfigureAwait(false);
        try
        {
            token.ThrowIfCancellationRequested();
            return await read().ConfigureAwait(false);
        }
        finally { _worker.Release(); }
    }, token);

    public Task<MusicPicture> BannerAsync(MusicArtwork art, CancellationToken token) =>
        ReadAsync(async () =>
        {
            var background = art.Panorama == null ? null : await ImageAsync(art.Panorama, token);
            int position = background == null ? art.ScenePosition : art.Position;
            // A framed panorama can expose space beside it at wide aspect ratios.
            var backdrop = background != null && double.IsFinite(art.MaxAspect) ? await ImageAsync(art.Scene, token) : null;
            background ??= await ImageAsync(art.Scene, token);
            var portrait = art.Portrait == null ? null : await ImageAsync(art.Portrait, token);
            return new MusicPicture(background, position, portrait, SampleTint(background, position), backdrop);
        }, token);

    // A few short scanlines around the focal point are enough to pick up the scene's hue.
    // Sample here on the artwork worker, never during layout or window resizing.
    private static Color SampleTint(BitmapSource? image, int position)
    {
        if (image == null || (image.Format != PixelFormats.Bgr24 && image.Format != PixelFormats.Bgr32 &&
                              image.Format != PixelFormats.Bgra32 && image.Format != PixelFormats.Pbgra32))
            return Colors.Gray;
        int stride = image.Format.BitsPerPixel / 8;
        var row = new byte[image.PixelWidth * stride];
        double red = 0, green = 0, blue = 0, total = 0;
        for (int offset = -8; offset <= 8; offset += 4)
        {
            int y = Math.Clamp(image.PixelHeight * (position + offset) / 100, 0, image.PixelHeight - 1);
            image.CopyPixels(new System.Windows.Int32Rect(0, y, image.PixelWidth, 1), row, row.Length, 0);
            for (int i = 0; i < row.Length; i += stride * 13)
            {
                int b = row[i], g = row[i + 1], r = row[i + 2];
                int chroma = Math.Max(r, Math.Max(g, b)) - Math.Min(r, Math.Min(g, b));
                double weight = 1 + chroma * chroma;
                red += r * weight;
                green += g * weight;
                blue += b * weight;
                total += weight;
            }
        }
        return Color.FromRgb((byte)(red / total), (byte)(green / total), (byte)(blue / total));
    }

    public Task<Dictionary<int, BitmapSource>> CoversAsync(IEnumerable<int> ids, CancellationToken token) =>
        ReadAsync(async () =>
        {
            var result = new Dictionary<int, BitmapSource>();
            // TownMusic numbers are interleaved across sheets. Group by the directory's
            // sheet name so a whole library needs just one decode per sheet.
            var icons = Icons(token);
            if (icons.Count == 0) return result;
            var currentSheet = _sheet?.Name;
            var covers = ids.Distinct().Select(id => (Id: id, Key: $"townmusic_{id}"))
                .OrderBy(x => icons.GetValueOrDefault(x.Key)?.Sheet != currentSheet)
                .ThenBy(x => icons.GetValueOrDefault(x.Key)?.Sheet, StringComparer.Ordinal);
            foreach (var item in covers)
            {
                token.ThrowIfCancellationRequested();
                if (await ImageAsync(item.Key, token) is { } cover) result[item.Id] = cover;
            }
            return result;
        }, token);

    private static long Size(BitmapSource? image) => image == null ? 0 : (long)image.PixelWidth * image.PixelHeight * 4;

    private async Task<BitmapSource?> ImageAsync(string key, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_images.TryGetValue(key, out var cached))
        {
            _images[key] = (cached.Image, ++_clock);
            return cached.Image;
        }
        BitmapSource? image = null;
        try
        {
            if (key.StartsWith("townmusic_") || key.StartsWith("bossmon_img_") ||
                key.StartsWith("card_") || key.StartsWith("integrateguide_bg_"))
            {
                if (Icons(token).TryGetValue(key, out var sprite) && !_unavailable.Contains(sprite.Sheet))
                {
                    try { image = await ReadSpriteAsync(sprite, token); }
                    catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
                    {
                        _unavailable.Add(sprite.Sheet);
                        log($"Music image sheet {sprite.Sheet} unavailable. {ex.Message}");
                    }
                }
            }
            else if (key is "thaemine-darkness-unleashed" or "brelshaza-classic" or "vykas" or "kayangel")
            {
                using var input = System.Windows.Application.GetResourceStream(
                    new Uri($"pack://application:,,,/Arkive.App;component/Assets/Banners/{key}.jpg"))?.Stream;
                if (input != null) image = Decode(input, 1920);
            }
            else
            {
                var name = LostArkPackageName.EncodedStem(key) + ".ipk";
                var path = Path.Combine(packages, "ExtRes", "Loading", "ZONE", name);
                if (!File.Exists(path)) path = Path.Combine(packages, "ExtRes", "SceneReplay", name);
                if (File.Exists(path)) image = ReadScene(path, token);
            }
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
        {
            // A missing atlas or a changed game format must not disable playback or the catalogue.
            log($"Music artwork {key} unavailable. {ex.Message}");
        }
        _images[key] = (image, ++_clock);
        _bytes += Size(image);
        while (_bytes > CacheLimit)
        {
            var oldest = _images.MinBy(x => x.Value.Stamp);
            _images.Remove(oldest.Key);
            _bytes -= Size(oldest.Value.Image);
        }
        return image;
    }

    private Dictionary<string, Sprite> Icons(CancellationToken token)
    {
        if (_icons != null) return _icons;
        try { return _icons = ReadIcons(token); }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
        {
            log($"Music icon directory unavailable. {ex.Message}");
            return _icons = [];
        }
    }

    private Dictionary<string, Sprite> ReadIcons(CancellationToken token)
    {
        var ef = LoginScreenService.EfGameFromPackages(packages);
        if (ef == null || textures == null) return [];
        string path = Path.Combine(ef, "data3.lpk");
        if (!File.Exists(path)) return [];
        using var stream = File.OpenRead(path);
        var file = LostArkDataArchive.ReadEntries(stream, token).SingleOrDefault(e =>
            Path.GetFileName(e.Path).Equals("IconInfo.loa", StringComparison.OrdinalIgnoreCase));
        if (file == null || file.Size > 16 * 1024 * 1024) return [];
        var data = LostArkDataArchive.Read(stream, file);
        using var reader = new BinaryReader(new MemoryStream(data, writable: false));
        if (reader.ReadSingle() != 1) throw new InvalidDataException("Unknown icon directory format.");
        reader.BaseStream.Position = 12;
        int count = reader.ReadInt32();
        if (count is < 1 or > 200_000) throw new InvalidDataException("Invalid icon count.");

        ReadOnlySpan<byte> Field()
        {
            int length = reader.ReadInt32();
            if (length < 0 || length > 1024 || length > data.Length - reader.BaseStream.Position)
                throw new InvalidDataException("Invalid icon name.");
            var bytes = data.AsSpan((int)reader.BaseStream.Position, length);
            reader.BaseStream.Position += length;
            return bytes.TrimEnd((byte)0);
        }

        var result = new Dictionary<string, Sprite>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < count; i++)
        {
            if (i % 512 == 0) token.ThrowIfCancellationRequested();
            var name = Field();
            var sheet = Field();
            int x = reader.ReadInt32(), y = reader.ReadInt32(), w = reader.ReadInt32(), h = reader.ReadInt32();
            var locale = Field();
            Field();
            Field();
            if (!locale.IsEmpty || (w, h) is not ((128, 128) or (328, 238) or (248, 362) or (1460, 720))) continue;
            var id = Encoding.UTF8.GetString(name).ToLowerInvariant();
            if (id.EndsWith(".png") && (id.StartsWith("townmusic_") || id.StartsWith("bossmon_img_") ||
                                        id.StartsWith("card_") || id.StartsWith("integrateguide_bg_")))
                result[id[..^4]] = new(Encoding.UTF8.GetString(sheet).ToLowerInvariant(), x, y, w, h);
        }
        return result;
    }

    // Copy only the requested rectangle. A 31px thumbnail must not pin an entire texture.
    private (string Name, RgbaImage Pixels)? _sheet;

    private async Task<BitmapSource?> ReadSpriteAsync(Sprite sprite, CancellationToken token)
    {
        string name = sprite.Sheet;
        if (textures == null || name.Length == 0 || name[0] is not ('t' or 'i' or 'b' or 'c')) return null;
        if (_sheet?.Name != name)
        {
            string alias = "efui_iconatlas_" + name[0];
            var path = Path.Combine(packages, LostArkPackageName.EncodedStem(alias) + ".upk");
            if (!_catalogs.TryGetValue(alias, out var entries))
                _catalogs.Add(alias, entries = catalog.Read(path));
            var entry = entries.Assets.SingleOrDefault(e => e.ClassName.Equals("Texture2D", StringComparison.OrdinalIgnoreCase)
                && e.ObjectName.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (entry == null) return null;
            var report = await inspector.InspectAsync(new TextureReconnaissanceRequest(path, alias, entry.ExportIndex - 1,
                AssetKind.Texture, entry.ClassName, entry.ObjectName, entry.SerialOffset, entry.SerialSize), token);
            var pixels = await textures.DecodePreviewAsync(report, 2048, token, opaque: false);
            _sheet = (name, pixels);
        }
        var raw = _sheet.Value.Pixels;
        var (x, y, width, height) = (sprite.X, sprite.Y, sprite.Width, sprite.Height);
        if (x < 0 || y < 0 || x > raw.Width - width || y > raw.Height - height) return null;
        var bgra = new byte[width * height * 4];
        for (int row = 0; row < height; row++)
        {
            int start = ((y + row) * raw.Width + x) * 4;
            for (int col = 0; col < width; col++)
            {
                int src = start + col * 4, dest = (row * width + col) * 4;
                bgra[dest] = raw.Pixels[src + 2];
                bgra[dest + 1] = raw.Pixels[src + 1];
                bgra[dest + 2] = raw.Pixels[src];
                bgra[dest + 3] = raw.Pixels[src + 3];
            }
        }
        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, bgra, width * 4);
        bitmap.Freeze();
        return bitmap;
    }

    // ExtRes loading pictures use a repeating 16-byte header mask with the same shared
    // component as login video. Only accept known JPEG/PNG layouts and bounded sizes.
    private static BitmapSource ReadScene(string path, CancellationToken token)
    {
        using var file = File.OpenRead(path);
        if (file.Length is < 64 or > 16 * 1024 * 1024) throw new InvalidDataException("Unexpected scene file size.");
        var bytes = new byte[(int)file.Length];
        file.ReadExactly(bytes);
        var shared = LoginVideoCipher.ReferenceKey;
        Span<byte> mask = stackalloc byte[16];
        for (int i = 0; i < mask.Length; i++) mask[i] = (byte)(bytes[i] ^ shared[i]);
        for (int i = 0; i < bytes.Length; i++) bytes[i] ^= (byte)(shared[i % shared.Length] ^ mask[i % 16]);
        var signature = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(16));
        var header = signature switch
        {
            0xffd8ffe9 => Convert.FromHexString("FFD8FFE100004578696600004D4D002A"),
            0xf7d8ffe1 => Convert.FromHexString("FFD8FFE1000045786966000049492A00"),
            0xffd9fcee => Convert.FromHexString("FFD8FFEE002141646F62650064400000"),
            0x89504c0f => Convert.FromHexString("89504E470D0A1A0A0000000D49484452"),
            _ => throw new InvalidDataException("Unrecognised loading picture.")
        };
        if (signature == 0xffd8ffe9)
        {
            header[4] = bytes[36];
            header[5] = (byte)(bytes[37] ^ (bytes[23] == 120 ? 3 : 5));
        }
        if (signature == 0xf7d8ffe1)
        {
            header[4] = (byte)(bytes[36] ^ 5);
            header[5] = bytes[37];
        }
        for (int i = 0; i < bytes.Length; i++) bytes[i] ^= header[i % 16];
        token.ThrowIfCancellationRequested();
        using var input = new MemoryStream(bytes, writable: false);
        return Decode(input);
    }

    private static BitmapSource Decode(Stream input, int maxWidth = 1600)
    {
        var frame = BitmapFrame.Create(input, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None);
        if (frame.PixelWidth is < 1 or > 4096 || frame.PixelHeight is < 1 or > 4096)
            throw new InvalidDataException("Unsupported artwork dimensions.");
        input.Position = 0;
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
        image.DecodePixelWidth = Math.Min(frame.PixelWidth, maxWidth);
        image.StreamSource = input;
        image.EndInit();
        image.Freeze();
        return image;
    }
}
