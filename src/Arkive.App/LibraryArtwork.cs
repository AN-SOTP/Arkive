using System.IO;
using System.Windows.Media.Imaging;
using Arkive.Core.Assets;
using Arkive.Core.Discovery;
using Arkive.Core.GameData;
using Arkive.Core.Inspection;
using Arkive.Core.LoginScreens;
using Arkive.Core.Mods;
using Arkive.Core.Textures;

namespace Arkive.App;

public partial class MainWindow
{
    private sealed record LibraryPicture(BitmapSource? Image, string Source, string? Reason = null);
    private sealed record LibraryLook(string Name, long Id, string Key);

    private sealed class LibraryArtwork(string root, string data, string? scratch, AssetCatalogReader catalog,
        TextureReconnaissanceService inspector, NativeTextureExportService? textures, Action<string> log)
    {
        private GameIconAtlas? _atlas;
        private GameIconAtlas Atlas => _atlas ??= new(root, catalog, inspector, textures, log, smallIcons: true);
        public void ReleaseSheet() => _atlas = null;
        private IReadOnlyDictionary<long, LibraryItemIcon>? _items;
        private string? _package;
        private (long Length, long Time) _stamp;
        private string? _hash;

        public static bool IsItem(LibraryAssetRow row) => row.Kind == AssetKind.SkeletalMesh &&
            row.GameMetadata.Any(item => IsExact(row, item));

        private static bool IsExact(LibraryAssetRow row, GameAssetAssociation item) =>
            item.EntityType == "Item" && item.Relation == GameAssetAssociationRelation.LookFileReference &&
            item.AssetReference.Equals($"{row.PackageAlias}.{row.ObjectName}", StringComparison.OrdinalIgnoreCase);

        public LibraryLook[] Looks(LibraryAssetRow row)
        {
            if (_items is not { } items || row.Kind != AssetKind.SkeletalMesh) return [];
            var looks = new List<LibraryLook>();
            foreach (var item in row.GameMetadata)
                if (IsExact(row, item) && items.TryGetValue(item.EntityId, out var icon) &&
                    string.Equals(icon.Model, item.SourceAssetReference, StringComparison.OrdinalIgnoreCase))
                    looks.Add(new(item.DisplayName, item.EntityId, icon.Key));
            return looks.DistinctBy(x => x.Id).ToArray();
        }

        public async Task PrepareAsync(CancellationToken token)
        {
            if (_items is not null) return;
            if (LoginScreenService.EfGameFromPackages(root) is not { } game) { _items = new Dictionary<long, LibraryItemIcon>(); return; }
            var cache = Path.Combine(data, "cache", "library-artwork");
            try
            {
                var archive = new GameDataArchive(game, data, new LostArkProcessGuard());
                _items = await LibraryItemIcon.LoadAsync(archive, cache, scratch ?? cache, token);
            }
            catch (Exception e) when (e is not (OperationCanceledException or OutOfMemoryException))
            {
                log($"Inventory artwork unavailable: {e.Message}");
                _items = new Dictionary<long, LibraryItemIcon>();
            }
        }

        public string? Sheet(string key, CancellationToken token) =>
            Atlas.Icons(token).GetValueOrDefault(key)?.Sheet;

        public async Task<LibraryPicture> ReadIconAsync(string key, CancellationToken token) =>
            await Atlas.ReadAsync(key, token) is { } picture
                ? new(picture, "Item icon")
                : new(null, "Type only", "No matching inventory artwork is available.");

        public async Task<LibraryPicture> ReadTextureAsync(LibraryAssetRow row, CancellationToken token)
        {
            if (textures is null || row.SerialSize is <= 0 or > 4 * 1024 * 1024 ||
                !row.ClassName.Equals("Texture2D", StringComparison.OrdinalIgnoreCase))
                return new(null, "On demand", "Use Preview to inspect this texture.");
            var file = new FileInfo(row.SourcePath);
            var stamp = (file.Length, file.LastWriteTimeUtc.Ticks);
            if (_package != row.SourcePath || _stamp != stamp) _hash = null;
            var report = await inspector.InspectAsync(new(row.SourcePath, row.PackageAlias, row.ExportIndex,
                AssetKind.Texture, row.ClassName, row.ObjectName, row.SerialOffset, row.SerialSize, KnownPackageSha256: _hash), token);

            _package = row.SourcePath;
            _stamp = stamp;
            _hash = report.PackageSha256;
            if (report.NativeExportIndex != row.ExportIndex + 1 ||
                report.MipCandidates.FirstOrDefault()?.Mips.Any(m => m.Width is > 0 and <= 256 && m.Height is > 0 and <= 256) != true)
                return new(null, "On demand", "No verified preview mip.");
            var image = await textures.DecodePreviewAsync(report, 256, token, opaque: false);
            file.Refresh();
            if (stamp != (file.Length, file.LastWriteTimeUtc.Ticks)) throw new IOException("Texture changed during preview.");
            return new(TextureViewerWindow.ToBitmap(image), "Texture");
        }
    }
}
