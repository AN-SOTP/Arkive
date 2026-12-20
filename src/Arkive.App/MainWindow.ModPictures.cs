using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Arkive.Core.Mods;
using Arkive.Core.Textures;

namespace Arkive.App;

public partial class MainWindow
{
    private const int MaxPictureBytes = 16 * 1024 * 1024;
    private readonly SemaphoreSlim _modPictureWorkers = new(2);
    private readonly Dictionary<string, Task<LibraryPicture>> _modPictures = [];
    private readonly HashSet<Image> _modImages = [];

    private string CoverPath(string id) => Path.Combine(_arkiveModLibrary.StateDirectory, "covers",
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id.ToUpperInvariant()))) + ".png");

    private void ModImage_Loaded(object sender, RoutedEventArgs e)
    {
        var image = (Image)sender;
        if (!_modImages.Add(image)) return;
        image.DataContextChanged += ModImage_Changed;
        image.IsVisibleChanged += ModImage_Changed;
        image.Unloaded += ModImage_Unloaded;
        LoadModPicture(image);
    }

    private void ModImage_Unloaded(object sender, RoutedEventArgs e)
    {
        var image = (Image)sender;
        _modImages.Remove(image);
        image.DataContextChanged -= ModImage_Changed;
        image.IsVisibleChanged -= ModImage_Changed;
        image.Unloaded -= ModImage_Unloaded;
        ReleaseModPicture(image.DataContext);
    }

    private void ModImage_Changed(object sender, DependencyPropertyChangedEventArgs e)
    {
        ReleaseModPicture(e.OldValue);
        LoadModPicture((Image)sender);
    }

    private void ReleaseModPicture(object? item)
    {
        if (item is ModLibraryRow { Picture: not null } row && !_modImages.Any(i => i.DataContext == row))
            row.SetPicture(null);
    }

    private static string ModPictureKey(ModLibraryRow row) => row.Entry.ModId + ":" + row.Entry.FileSha256;

    private async void LoadModPicture(Image image)
    {
        if (!image.IsVisible || image.DataContext is not ModLibraryRow row || row.Picture != null) return;
        var key = ModPictureKey(row);
        bool Visible() => image.IsVisible && image.IsLoaded && image.DataContext == row;
        if (!_modPictures.TryGetValue(key, out var task))
        {
            await Task.Delay(75);
            if (!Visible()) return;
            await _modPictureWorkers.WaitAsync();
            try
            {
                if (!Visible()) return;
                if (!_modPictures.TryGetValue(key, out task))
                {
                    if (_modPictures.Count >= 100)
                        _modPictures.Remove(_modPictures.First(kv => kv.Value.IsCompleted).Key);
                    var path = CoverPath(row.Entry.ModId);
                    _modPictures.Add(key, task = Task.Run(() => ReadModPicture(row, path)));
                }
                await task;
            }
            finally { _modPictureWorkers.Release(); }
        }
        var result = await task;
        if (Visible() && _modPictures.GetValueOrDefault(key) == task) row.SetPicture(result);
    }

    private void RefreshModArtwork(string id)
    {
        foreach (var key in _modPictures.Keys.Where(k => k.StartsWith(id + ":", StringComparison.OrdinalIgnoreCase)).ToArray())
            _modPictures.Remove(key);
        foreach (var current in _modLibraryRows.Where(r => r.Entry.ModId == id)) current.SetPicture(null);
        foreach (var image in _modImages.Where(i => i.DataContext is ModLibraryRow r && r.Entry.ModId == id).ToArray())
            LoadModPicture(image);
    }

    private LibraryPicture ReadModPicture(ModLibraryRow row, string cover)
    {
        try
        {
            if (File.Exists(cover)) return new(ReadCover(cover), "Local cover");
            if (!row.Status.FileMissing)
            {
                var path = RenderPath(row.Entry);
                if (File.Exists(path))
                {
                    try { return new(ReadCover(path), "Rendered mesh"); }
                    catch (Exception ex) when (ex is not OutOfMemoryException) { /* Use the archive preview. */ }
                }
            }
            var assets = row.Entry.Manifest.Assets;
            var file = assets.SelectMany(a => a.Files)
                .Where(f => f.Bytes is > 0 and <= MaxPictureBytes &&
                    (f.Role == ArkiveModFileFormat.GlbRole || f.Role == ArkiveModFileFormat.ImageRole))
                .MinBy(f => f.Role == ArkiveModFileFormat.GlbRole ? 0 : 1);
            if (file != null && !row.Status.FileMissing)
            {
                using var input = new FileStream(row.FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var zip = new ZipArchive(input, ZipArchiveMode.Read);
                if (zip.GetEntry(file.Path) is not { } entry || entry.Length != file.Bytes) return new(null, "Type only");
                var bytes = new byte[(int)file.Bytes];
                using var stream = entry.Open();
                stream.ReadExactly(bytes);
                if (!string.Equals(Convert.ToHexString(SHA256.HashData(bytes)), file.Sha256, StringComparison.OrdinalIgnoreCase))
                    return new(null, "Type only");
                if (file.Role == ArkiveModFileFormat.GlbRole)
                    return ModMeshThumbnail.Draw(bytes) is { } shape
                        ? new(TextureViewerWindow.ToBitmap(shape), "Mesh shape · untextured") : new(null, "Type only");
                if (bytes.AsSpan().StartsWith("DDS "u8))
                {
                    var dds = DdsBlockTexture.Parse(file.Path, bytes);
                    var mip = dds.Mips.FirstOrDefault(m => Math.Max(m.Width, m.Height) <= 320) ?? dds.Mips.Last();
                    if (Math.Max(mip.Width, mip.Height) > 1024) return new(null, "Type only");
                    return new(Shrink(TextureViewerWindow.ToBitmap(dds.DecodeMip(mip.Index, editableView: true))), "Mod texture");
                }
                using var data = new MemoryStream(bytes, false);
                return new(DecodeCover(data), "Mod texture");
            }
            var colours = assets.SelectMany(a => a.Material?.Vectors ?? []).Take(6).ToArray();
            if (colours.Length > 0)
            {
                var pixels = new byte[256 * 128 * 4];
                static byte Channel(float value) => (byte)(255 * Math.Sqrt(Math.Clamp(value, 0, 1)));
                for (int p = 0; p < pixels.Length; p += 4)
                {
                    var colour = colours[p / 4 % 256 * colours.Length / 256];
                    pixels[p] = Channel(colour.Red);
                    pixels[p + 1] = Channel(colour.Green);
                    pixels[p + 2] = Channel(colour.Blue);
                    pixels[p + 3] = 255;
                }
                return new(TextureViewerWindow.ToBitmap(new(256, 128, pixels)), "Material parameters");
            }
            return new(null, "Type only");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Optional previews must never prevent a mod being managed.
            return new(null, "Type only", ex.Message);
        }
    }

    private static BitmapSource Shrink(BitmapSource source)
    {
        double scale = 320d / Math.Max(source.PixelWidth, source.PixelHeight);
        if (scale >= 1) return source;
        var scaled = new TransformedBitmap(source, new ScaleTransform(scale, scale));
        scaled.Freeze();
        return scaled;
    }

    private static BitmapSource ReadCover(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        return DecodeCover(stream);
    }

    private static BitmapSource DecodeCover(Stream stream)
    {
        if (stream.Length > MaxPictureBytes) throw new InvalidDataException("Choose an image under 16 MB.");
        var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
        if (decoder is not (PngBitmapDecoder or JpegBitmapDecoder)) throw new InvalidDataException("Choose a JPEG or PNG file.");
        var frame = decoder.Frames[0];
        if ((long)frame.PixelWidth * frame.PixelHeight > 32_000_000) throw new InvalidDataException("Choose an image under 32 megapixels.");
        stream.Position = 0;
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.StreamSource = stream;
        if (frame.PixelWidth > frame.PixelHeight) bitmap.DecodePixelWidth = Math.Min(frame.PixelWidth, 320);
        else bitmap.DecodePixelHeight = Math.Min(frame.PixelHeight, 320);
        bitmap.EndInit();
        // Copy only thumbnail pixels; BitmapImage would retain the entire source stream.
        var converted = new FormatConvertedBitmap(bitmap, PixelFormats.Bgra32, null, 0);
        int stride = converted.PixelWidth * 4;
        var pixels = new byte[stride * converted.PixelHeight];
        converted.CopyPixels(pixels, stride, 0);
        var result = BitmapSource.Create(converted.PixelWidth, converted.PixelHeight, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
        result.Freeze();
        return result;
    }

    private async void SetModCover_Click(object sender, RoutedEventArgs e)
    {
        if (ModLibraryGrid.SelectedItem is not ModLibraryRow row) return;
        var pick = new Microsoft.Win32.OpenFileDialog { Title = "Choose a local cover · not shared with the mod",
            Filter = "Images|*.png;*.jpg;*.jpeg" };
        if (pick.ShowDialog(this) == true) await ChangeCoverAsync(row, pick.FileName);
    }

    private async void RemoveModCover_Click(object sender, RoutedEventArgs e)
    {
        if (ModLibraryGrid.SelectedItem is ModLibraryRow row) await ChangeCoverAsync(row, null);
    }

    private async Task ChangeCoverAsync(ModLibraryRow row, string? source)
    {
        string id = row.Entry.ModId, path = CoverPath(id);
        try
        {
            await Task.Run(() =>
            {
                if (source == null) { File.Delete(path); return; }
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(ReadCover(source)));
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                string temp = path + "." + Guid.NewGuid().ToString("N");
                try
                {
                    using (var output = File.Create(temp)) encoder.Save(output);
                    File.Move(temp, path, true);
                }
                finally { File.Delete(temp); }
            });
            RefreshModArtwork(id);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ArkiveDialog.Show(this, ex.Message, "Mod cover", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}
