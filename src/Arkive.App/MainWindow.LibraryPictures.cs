using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Arkive.Core.Assets;
using Arkive.Core.Viewer;

namespace Arkive.App;

public partial class MainWindow
{
    private readonly HashSet<ContentControl> _libraryImages = [];
    private readonly Dictionary<string, LibraryPicture> _pictures = [];
    private readonly Queue<string> _pictureOrder = [];
    private long _pictureBytes;
    private LibraryArtwork? _libraryArtwork;
    private readonly SemaphoreSlim _pictureWorker = new(1, 1);
    private CancellationTokenSource? _pictureRequest;
    private readonly DispatcherTimer _pictureTimer = new(DispatcherPriority.Background)
        { Interval = TimeSpan.FromMilliseconds(100) };

    private void LibraryImage_Loaded(object sender, RoutedEventArgs e)
    {
        var image = (ContentControl)sender;
        _libraryImages.Add(image);
        UpdateImage(image);
    }

    private void LibraryImage_Unloaded(object sender, RoutedEventArgs e)
    {
        var image = (ContentControl)sender;
        _libraryImages.Remove(image);
        image.Content = null;
        image.Tag = null;
    }

    private void LibraryImage_Changed(object sender, DependencyPropertyChangedEventArgs e)
    {
        var image = (ContentControl)sender;
        if (_libraryImages.Contains(image)) UpdateImage(image);
    }

    private static string PictureKey(object row) => row switch
    {
        LibraryAssetRow asset => asset.Identity,
        LibraryLook look => look.Key,
        _ => ""
    };

    private void UpdateImage(ContentControl target)
    {
        var key = PictureKey(target.DataContext);
        target.Tag = key;
        SetPicture(target, _pictures.GetValueOrDefault(key));
        if (key.Length > 0 && target.Content is null) SchedulePictures();
    }

    private void SetPicture(ContentControl target, LibraryPicture? picture)
    {
        target.Content = picture;
        if (target == LibraryInspectorImage)
            LibraryEnlarge.Visibility = picture?.Image is not null ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SchedulePictures()
    {
        _pictureTimer.Stop();
        if (LibraryWorkspace.IsVisible && _librarySearchCancellation is null) _pictureTimer.Start();
    }

    private void StopPictures()
    {
        _pictureTimer.Stop();
        _pictureRequest?.Cancel();
    }

    private void ResetPictures()
    {
        StopPictures();
        _libraryArtwork = null;
        _pictures.Clear();
        _pictureOrder.Clear();
        _pictureBytes = 0;
        foreach (var image in _libraryImages) SetPicture(image, null);
        SchedulePictures();
    }

    private void SaveLibraryStill(ModelViewerRequest request, byte[] bytes)
    {
        using var stream = new MemoryStream(bytes);
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.StreamSource = stream;
        image.EndInit();
        image.Freeze();
        var key = $"{request.PackagePath}|{request.ExportIndex}|{request.ClassName}|{request.ObjectName}";
        SavePicture(key, new(image, "Cached render"));
    }

    private void SavePicture(string key, LibraryPicture picture)
    {
        static long Size(LibraryPicture p) => p.Image is { } img ? (long)img.PixelWidth * img.PixelHeight * 4 : 0;
        if (_pictures.TryGetValue(key, out var old))
        {
            if (old.Source == "Cached render" && picture.Source != old.Source) return;
            _pictureBytes -= Size(old);
        }
        else _pictureOrder.Enqueue(key);
        _pictures[key] = picture;
        _pictureBytes += Size(picture);
        while (_pictureBytes > 32 * 1024 * 1024 || _pictures.Count > 2048)
        {
            var expired = _pictureOrder.Dequeue();
            _pictureBytes -= Size(_pictures[expired]);
            _pictures.Remove(expired);
        }

        foreach (var target in _libraryImages)
            if (target.Tag is string current && current == key)
                SetPicture(target, picture);
    }

    private bool InLibraryViewport(ContentControl target)
    {
        if (!target.IsVisible || target.Content is not null || target.ActualHeight <= 0) return false;
        if (target == LibraryInspectorImage) return true;
        var parent = LibraryInspector.IsAncestorOf(target) ? (FrameworkElement)LibraryInspector :
            LibraryTiles.IsVisible ? LibraryGallery : LibraryGrid;
        if (!parent.IsAncestorOf(target)) return false;
        var top = target.TranslatePoint(new Point(), parent).Y;
        return top < parent.ActualHeight && top + target.ActualHeight > 0;
    }

    private async void LoadPictures(object? sender, EventArgs e)
    {
        _pictureTimer.Stop();
        if (!LibraryWorkspace.IsVisible || _libraryRootPath is not { } root) return;
        var pending = _libraryImages.Where(InLibraryViewport)
            .OrderByDescending(c => c == LibraryInspectorImage)
            .Select(c => c.DataContext).Where(r => r is LibraryAssetRow or LibraryLook)
            .DistinctBy(PictureKey).ToArray();
        if (pending.Length == 0)
        {
            _pictureRequest?.Cancel();
            return;
        }

        var art = _libraryArtwork ??= new(root, _projectRoot, _libraryScratchPath, _catalogReader,
            _textureReconnaissanceService, _nativeTextureExportService, message => Dispatcher.InvokeAsync(() => Log(message)));
        _pictureRequest?.Cancel();
        using var request = new CancellationTokenSource();
        _pictureRequest = request;
        var token = request.Token;
        try
        {
            await Task.Run(async () =>
            {
                await _pictureWorker.WaitAsync(token);
                try
                {
                    await LoadArtworkAsync(art, pending, token);
                }
                finally { _pictureWorker.Release(); }
            }, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Log($"Library artwork: {ex.Message}");
            if (!token.IsCancellationRequested)
                foreach (var item in pending)
                    if (!_pictures.ContainsKey(PictureKey(item))) SavePicture(PictureKey(item), new(null, "Type only"));
        }
        finally { if (_pictureRequest == request) _pictureRequest = null; }
    }

    private async Task LoadArtworkAsync(LibraryArtwork art, object[] pending, CancellationToken token)
    {
        var rows = pending.OfType<LibraryAssetRow>().ToArray();
        var gear = rows.Where(LibraryArtwork.IsItem).ToArray();
        async Task Publish(string key, LibraryPicture picture)
        {
            await Dispatcher.InvokeAsync(() =>
            {
                if (!token.IsCancellationRequested) SavePicture(key, picture);
            }, DispatcherPriority.Background, token);
        }
        foreach (var row in rows.Where(r => r.Kind != AssetKind.Texture && !LibraryArtwork.IsItem(r)))
            await Publish(row.Identity, new(null, "Type only"));

        if (gear.Length > 0)
        {
            await art.PrepareAsync(token);
            await Dispatcher.InvokeAsync(UpdateAppearances, DispatcherPriority.Background, token);
        }
        var looks = gear.Select(row => (Row: row, Looks: art.Looks(row))).ToArray();
        foreach (var item in looks.Where(x => x.Looks.Length == 0))
            await Publish(item.Row.Identity, new(null, "Type only"));

        var icons = pending.OfType<LibraryLook>().Concat(looks.SelectMany(x => x.Looks.Take(1))).DistinctBy(x => x.Key);
        foreach (var icon in icons.OrderBy(x => art.Sheet(x.Key, token)))
        {
            token.ThrowIfCancellationRequested();
            var picture = await art.ReadIconAsync(icon.Key, token);
            await Publish(icon.Key, picture);
            foreach (var item in looks.Where(x => x.Looks.FirstOrDefault()?.Key == icon.Key))
                await Publish(item.Row.Identity, item.Looks.Length == 1 ? picture :
                    picture with { Source = $"{item.Looks.Length} appearances" });
        }

        foreach (var row in rows.Where(r => r.Kind == AssetKind.Texture).OrderBy(r => r.SourcePath))
        {
            token.ThrowIfCancellationRequested();
            LibraryPicture picture;
            try { picture = await art.ReadTextureAsync(row, token); }
            catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
            {
                picture = new(null, "On demand", ex.Message);
            }
            await Publish(row.Identity, picture);
        }
    }
}
