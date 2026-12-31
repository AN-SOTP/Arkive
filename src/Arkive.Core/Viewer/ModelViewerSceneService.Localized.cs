using Arkive.Core.Archives;
using Arkive.Core.Assets;
using Arkive.Core.Discovery;
using Arkive.Core.Inspection;
using Arkive.Core.Textures;

namespace Arkive.Core.Viewer;

public sealed partial class ModelViewerSceneService
{
    // A native mesh slot can point at a localized material even when the
    // external dump reports None. Keep the slot index, never match by suffix.
    private static ModelViewerRequest?[]? RegionalSlots(ModelViewerRequest mesh, AssetCatalog catalog,
        LogicalPackageStream stream, IReadOnlyList<int> references)
    {
        ModelViewerRequest?[]? slots = null;
        for (var i = 0; i < references.Count; i++)
        {
            var reference = references[i];
            if (reference <= 0 || catalog.Assets.FirstOrDefault(a => a.ExportIndex == reference) is not { } asset ||
                LocalizedAsset.Resolve(catalog, stream, asset, "MaterialInstanceConstant") is not { } target) continue;
            slots ??= new ModelViewerRequest?[references.Count];
            slots[i] = new(mesh.PackagePath, mesh.PackageAlias, mesh.PackageSearchRoot, target.ExportIndex - 1,
                target.SerialOffset, target.SerialSize, target.ClassName, target.ObjectName);
        }
        return slots;
    }

    private sealed partial class LoadedObjects
    {
        public IEnumerable<(string Material, string Parameter, AssetCatalogEntry Target, string File)> RegionalTextures(
            IEnumerable<string> materials)
        {
            foreach (var name in materials.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var file = _packageByObject.GetValueOrDefault(name) ?? _packageByObject[MeshKey];
                if (Open(file) is not { } package || !package.Catalog.Assets.Any(a =>
                    a.ClassName.Equals("LocAssetRedirector", StringComparison.OrdinalIgnoreCase))) continue;
                var local = package.Catalog.Assets.Where(a =>
                    a.ClassName.Equals("MaterialInstanceConstant", StringComparison.OrdinalIgnoreCase) &&
                    a.ObjectName.Equals(name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
                if (local is not [var instance] || instance.SerialSize is <= 0 or > 4194304 ||
                    instance.SerialOffset < 0 || instance.SerialOffset > package.Stream.Length - instance.SerialSize) continue;
                var bytes = new byte[instance.SerialSize];
                package.Stream.Position = instance.SerialOffset;
                package.Stream.ReadExactly(bytes);
                var names = package.Catalog.Names;
                if (LevelProperties.Read(bytes, names, out _) is not { } tags) continue;
                foreach (var p in tags.Structs("textureparametervalues", names))
                {
                    if (p.Text("parametername") is not { Length: > 0 } parameter || p.Object("parametervalue") is not (> 0 and var id) ||
                        package.Catalog.Assets.FirstOrDefault(a => a.ExportIndex == id) is not { } redirect ||
                        LocalizedAsset.Resolve(package.Catalog, package.Stream, redirect, "Texture2D") is not { } texture) continue;
                    yield return (name, parameter, texture, Path.Combine(_packageFolder, file));
                }
            }
        }

        public void IncludeTexture(string name, string file) => _packageByObject[name] = Path.GetFileName(file);
    }

    private async Task<Dictionary<(string, string), string>> LoadRegionalTexturesAsync(LoadedObjects objects,
        string exportRoot, Dictionary<string, string> packages, List<string> diagnostics, CancellationToken token)
    {
        var resolved = new Dictionary<(string, string), string>();
        var materials = Directory.EnumerateFiles(exportRoot, "*.props.txt", SearchOption.AllDirectories)
            .Where(f => Path.GetFileName(Path.GetDirectoryName(f))?.Equals("MaterialInstanceConstant",
                StringComparison.OrdinalIgnoreCase) == true).Select(f => Path.GetFileName(f)[..^".props.txt".Length]);
        var decoded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var (name, parameter, texture, file) in objects.RegionalTextures(materials))
            {
                token.ThrowIfCancellationRequested();
                var target = texture.ObjectName;
                if (target.Length is 0 or > 180 || target.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                    packages.TryGetValue(target, out var owner) && !Path.GetFileName(file).Equals(owner, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!decoded.Contains(target))
                {
                    var report = await new TextureReconnaissanceService(_reader, _protectionProvider).InspectAsync(
                        new TextureReconnaissanceRequest(file, Path.GetFileNameWithoutExtension(file), texture.ExportIndex - 1,
                            AssetKind.Texture, texture.ClassName, target, texture.SerialOffset, texture.SerialSize,
                            KnownPackageSha256: new string('0', 64)), token).ConfigureAwait(false);
                    var image = await new NativeTextureExportService(_reader, _protectionProvider)
                        .DecodePreviewAsync(report, 4096, token, opaque: false).ConfigureAwait(false);
                    var folder = Directory.CreateDirectory(Path.Combine(exportRoot, "regional", "Texture2D")).FullName;
                    await PngRgbaCodec.WriteAsync(Path.Combine(folder, target + ".png"), image, token).ConfigureAwait(false);
                    packages[target] = Path.GetFileName(file);
                    objects.IncludeTexture(target, file);
                    decoded.Add(target);
                }
                resolved[(name.ToLowerInvariant(), parameter.ToLowerInvariant())] = target;
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or
            NotSupportedException or ArgumentException or OverflowException)
        {
            diagnostics.Add($"A regional texture was unavailable. {ex.Message}");
        }
        return resolved;
    }
}
