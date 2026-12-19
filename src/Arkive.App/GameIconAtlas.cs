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

// One reader per window. Callers serialise reads off the UI thread so the last decoded sheet can be reused.
internal sealed class GameIconAtlas(string packages, AssetCatalogReader catalog,
    TextureReconnaissanceService inspector, NativeTextureExportService? textures, Action<string> log, bool smallIcons = false)
{
    private readonly Dictionary<string, AssetCatalog> _catalogs = new();
    private Dictionary<string, Sprite>? _icons;
    private readonly HashSet<string> _unavailable = [];
    internal sealed record Sprite(string Sheet, int X, int Y, int Width, int Height);

    public string? CurrentSheet => _sheet?.Name;

    public async Task<BitmapSource?> ReadAsync(string key, CancellationToken token)
    {
        if (!Icons(token).TryGetValue(key, out var sprite) || _unavailable.Contains(sprite.Sheet)) return null;
        try { return await ReadSpriteAsync(sprite, token); }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
        {
            _unavailable.Add(sprite.Sheet);
            log($"Icon sheet {sprite.Sheet} unavailable. {ex.Message}");
            return null;
        }
    }

    public Dictionary<string, Sprite> Icons(CancellationToken token)
    {
        if (_icons != null) return _icons;
        try { return _icons = ReadIcons(token); }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
        {
            log($"Icon directory unavailable. {ex.Message}");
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
            // The last word is a flag, not a string length. Reading one byte for a flagged
            // record misaligns every subsequent icon in the directory.
            var flags = reader.ReadInt32();
            if (!locale.IsEmpty || flags != 0) continue;
            if (smallIcons ? (w, h) is not ((64, 64) or (128, 128))
                : (w, h) is not ((128, 128) or (328, 238) or (248, 362) or (1460, 720))) continue;
            var id = Encoding.UTF8.GetString(name).ToLowerInvariant();
            if (id.EndsWith(".png") && (smallIcons || id.StartsWith("townmusic_") || id.StartsWith("bossmon_img_") ||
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
        if (textures == null || name.Length == 0 || !char.IsAsciiLetterLower(name[0])) return null;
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
            var pixels = await textures.DecodePreviewAsync(report, smallIcons ? 4096 : 2048, token, opaque: false);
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
}
