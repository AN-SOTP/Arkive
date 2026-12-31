using Arkive.Core.Archives;
using Arkive.Core.Assets;
using Arkive.Core.Interface;
using Arkive.Core.Inspection;
using Arkive.Core.Materials;
using Arkive.Core.Meshes;
using Arkive.Core.Packages;
using Arkive.Core.Particles;
using Arkive.Core.StaticMeshes;
using Arkive.Core.Textures;

namespace Arkive.Core.Mods;

public enum ArkiveModTargetState
{
    Exact,
    Changed,
    Missing,
    Ambiguous,
    PackageMissing,
}

public sealed record ArkiveModTargetCheck(
    ArkiveModTargetState State,
    string PackagePath,
    string? PackageSha256,
    AssetCatalogEntry? Export,
    string Message);

/// <summary>
/// <paramref name="ObjectPath"/> or <paramref name="SerialOffset"/> pick one of several same-named objects;
/// see ArkiveModObjectPath.
/// </summary>
public sealed record ArkiveModAssetSelection(
    string PackagePath, string PackageAlias, string ClassName, string ObjectName,
    string? ObjectPath = null, long? SerialOffset = null, int? ExportIndex = null);

public sealed record ArkiveModAssetProgress(string Stage, string ObjectName);

public sealed record ArkiveModMaterializationServices(
    UpkPackageReader Reader,
    IChunkProtectionProvider ProtectionProvider,
    TextureReconnaissanceService TextureReconnaissance,
    TextureReconnaissanceWorkspaceStore TextureReconnaissanceStore,
    NativeTextureExportService? NativeTextureExport,
    SkeletalMeshReconnaissanceService SkeletalMeshReconnaissance,
    SkeletalMeshReconnaissanceWorkspaceStore SkeletalMeshReconnaissanceStore,
    SkeletalMeshEditableExportService SkeletalMeshEditableExport,
    StaticMeshReconnaissanceService StaticMeshReconnaissance,
    StaticMeshReconnaissanceWorkspaceStore StaticMeshReconnaissanceStore,
    StaticMeshEditableExportService StaticMeshEditableExport,
    MaterialInstanceReconnaissanceService MaterialReconnaissance,
    MaterialInstanceWorkspaceStore MaterialReconnaissanceStore,
    MaterialInstanceEditService MaterialEdit,
    string MaterialCandidateRoot);

public sealed class ArkiveModMaterializationService
{
    private readonly ArkiveModLibrary _library;
    private readonly ArkiveModEditWorkspaces _edits;
    private readonly ArkiveModMaterializationServices _services;
    private readonly AssetCatalogReader _catalogReader;

    public ArkiveModMaterializationService(
        ArkiveModLibrary library,
        ArkiveModEditWorkspaces edits,
        ArkiveModMaterializationServices services)
    {
        _library = library ?? throw new ArgumentNullException(nameof(library));
        _edits = edits ?? throw new ArgumentNullException(nameof(edits));
        _services = services ?? throw new ArgumentNullException(nameof(services));
        _catalogReader = new AssetCatalogReader(services.Reader, services.ProtectionProvider);
    }

    public async Task<ArkiveModTargetCheck> CheckTargetAsync(
        ArkiveModFileAsset asset,
        string packagePath,
        string? knownPackageSha256 = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(asset);
        var path = Path.GetFullPath(packagePath);
        if (!File.Exists(path))
            return new ArkiveModTargetCheck(ArkiveModTargetState.PackageMissing, path, null, null,
                $"{asset.Target.PhysicalPackageName} was not found in the Lost Ark package directory.");
        var packageHash = knownPackageSha256 ??
                          await ArkiveModEditSnapshot.HashFileCachedAsync(path, cancellationToken).ConfigureAwait(false);
        var catalogue = _catalogReader.Read(path);
        var logical = new Lazy<LogicalPackageStream>(() => new LogicalPackageStream(catalogue.Summary, _services.ProtectionProvider));
        try
        {
            return CheckTarget(asset, path, packageHash, catalogue, logical, cancellationToken);
        }
        finally
        {
            if (logical.IsValueCreated) logical.Value.Dispose();
        }
    }

    /// <summary>
    /// <see cref="CheckTargetAsync"/> for several assets of one package: its catalogue is read and its bytes decoded
    /// once, instead of once per asset (a changed effect package holds hundreds of a mod's effects).
    /// </summary>
    public async Task<IReadOnlyList<ArkiveModTargetCheck>> CheckTargetsAsync(
        IReadOnlyList<ArkiveModFileAsset> assets,
        string packagePath,
        string? knownPackageSha256 = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(assets);
        var path = Path.GetFullPath(packagePath);
        if (!File.Exists(path) || assets.Count == 0)
            return await Task.WhenAll(assets.Select(asset => CheckTargetAsync(asset, path, knownPackageSha256, cancellationToken)))
                .ConfigureAwait(false);
        var packageHash = knownPackageSha256 ??
                          await ArkiveModEditSnapshot.HashFileCachedAsync(path, cancellationToken).ConfigureAwait(false);
        var catalogue = _catalogReader.Read(path);
        var logical = new Lazy<LogicalPackageStream>(() => new LogicalPackageStream(catalogue.Summary, _services.ProtectionProvider));
        try
        {
            return assets.Select(asset => CheckTarget(asset, path, packageHash, catalogue, logical, cancellationToken)).ToArray();
        }
        finally
        {
            if (logical.IsValueCreated) logical.Value.Dispose();
        }
    }

    private static ArkiveModTargetCheck CheckTarget(
        ArkiveModFileAsset asset,
        string path,
        string packageHash,
        AssetCatalog catalogue,
        Lazy<LogicalPackageStream> logical,
        CancellationToken cancellationToken)
    {
        var matches = catalogue.Assets.Where(entry =>
                entry.ObjectName.Equals(asset.Target.ObjectName, StringComparison.OrdinalIgnoreCase) &&
                ArkiveModFileService.KindMatches(asset.Kind, entry.ClassName))
            .ToArray();
        if (asset.Target.ObjectPath is { } objectPath)
            matches = ArkiveModObjectPath.Select(matches, objectPath);
        if (matches.Length == 0)
            return new ArkiveModTargetCheck(ArkiveModTargetState.Missing, path, packageHash, null,
                $"{asset.Target.ObjectName} no longer exists in {asset.Target.PhysicalPackageName}.");
        // Export indices move between client versions, so same-named exports are told apart by content.
        var identical = matches.Where(entry => logical.Value.HashRangeSha256(entry.SerialOffset, entry.SerialSize, cancellationToken)
            .Equals(asset.Target.SourceExportSha256, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (identical.Length > 1 || (identical.Length == 0 && matches.Length > 1))
            return new ArkiveModTargetCheck(ArkiveModTargetState.Ambiguous, path, packageHash, null,
                $"{matches.Length:N0} exports in {asset.Target.PhysicalPackageName} are named {asset.Target.ObjectName}.");
        var exact = identical.Length == 1;
        var export = exact ? identical[0] : matches[0];
        return new ArkiveModTargetCheck(
            exact ? ArkiveModTargetState.Exact : ArkiveModTargetState.Changed, path, packageHash, export,
            exact
                ? "The client asset is byte-identical to the one this mod was made for."
                : "The game has changed this asset since the mod was made; it needs an explicit update.");
    }

    public Task<ArkiveModLocalEdit> CreateEditableAsync(
        ArkiveModAssetSelection selection, CancellationToken cancellationToken = default) =>
        CreateEditableAsync(selection, cancellationToken, null);

    public async Task<ArkiveModLocalEdit> CreateEditableAsync(
        ArkiveModAssetSelection selection, CancellationToken cancellationToken,
        IProgress<ArkiveModAssetProgress>? progress)
    {
        ArgumentNullException.ThrowIfNull(selection);
        selection = selection with { PackagePath = Path.GetFullPath(selection.PackagePath) };
        progress?.Report(new("Reading clean package", selection.ObjectName));
        var catalogue = _catalogReader.Read(selection.PackagePath);
        var matches = catalogue.Assets.Where(asset =>
            asset.ObjectName.Equals(selection.ObjectName, StringComparison.OrdinalIgnoreCase) &&
            asset.ClassName.Equals(selection.ClassName, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches.Length > 1 && selection.ObjectPath is { } objectPath)
            matches = ArkiveModObjectPath.Select(matches, objectPath);
        if (matches.Length > 1 && selection.SerialOffset is { } offset &&
            matches.Where(asset => asset.SerialOffset == offset).ToArray() is { Length: 1 } atOffset)
            matches = atOffset;
        // Same-named objects in a package the library indexed after a mod was installed: offsets moved, export numbers did not.
        if (matches.Length > 1 && selection.ExportIndex is { } exportIndex)
            matches = matches.Where(asset => asset.ExportIndex == exportIndex).ToArray();
        if (matches.Length != 1) Refuse("AMM050", "The selected asset is missing or ambiguous in the clean package.");
        var export = matches[0];
        var hash = await ArkiveModEditSnapshot.HashFileCachedAsync(selection.PackagePath, cancellationToken)
            .ConfigureAwait(false);
        var work = _library.CreateWorkingDirectory(Guid.NewGuid().ToString("N"), "authoring", "export");
        object entry;
        UnifiedPackageAssetKind kind;
        string editId;
        string manifestPath;
        switch (selection.ClassName.ToLowerInvariant())
        {
            case "texture2d":
                progress?.Report(new("Decoding native texture", selection.ObjectName));
                if (_services.NativeTextureExport is null) Refuse("AMM010", "Native texture export is unavailable.");
                var textureReport = await _services.TextureReconnaissance.InspectAsync(
                    new TextureReconnaissanceRequest(selection.PackagePath, selection.PackageAlias,
                        export.ExportIndex - 1, AssetKind.Texture, export.ClassName, export.ObjectName,
                        export.SerialOffset, export.SerialSize, hash), cancellationToken).ConfigureAwait(false);
                var textureRecon = await _services.TextureReconnaissanceStore.SaveAsync(textureReport, cancellationToken)
                    .ConfigureAwait(false);
                var native = await _services.NativeTextureExport.ExportAsync(
                    new NativeTextureExportRequest(textureReport, work, textureRecon.JsonPath), cancellationToken)
                    .ConfigureAwait(false);
                var image = native.Manifest.EditImageRelativePath is { } imagePath
                    ? Path.Combine(native.OutputDirectory, imagePath) : native.DdsPath;
                var texture = await _edits.Textures.CreateAsync(export.ObjectName, selection.PackageAlias,
                    Path.GetFileName(selection.PackagePath), selection.PackagePath, export.ClassName, export.ObjectName,
                    native.Manifest.SourceExportIndex, native.Manifest.PixelFormat, native.Manifest.Width,
                    native.Manifest.Height, native.ManifestPath, image, TextureImportAlphaPolicy.PreserveOriginal,
                    cancellationToken).ConfigureAwait(false);
                entry = texture;
                kind = UnifiedPackageAssetKind.Texture2D;
                editId = texture.Manifest.ProjectId;
                manifestPath = texture.ManifestPath;
                break;
            case "skeletalmesh":
                progress?.Report(new("Verifying native mesh", selection.ObjectName));
                var meshReport = await _services.SkeletalMeshReconnaissance.InspectAsync(
                    new SkeletalMeshReconnaissanceRequest(selection.PackagePath, selection.PackageAlias,
                        export.ExportIndex - 1, AssetKind.SkeletalMesh, export.ClassName, export.ObjectName,
                        export.SerialOffset, export.SerialSize, hash)
                    {
                        PackageSearchRoot = await GameFolderForCopyAsync(selection.PackagePath, cancellationToken).ConfigureAwait(false),
                    }, cancellationToken).ConfigureAwait(false);
                if (meshReport.Readiness != SkeletalMeshReadiness.NoOpReady)
                    Refuse("AMM020", FirstError(meshReport.Issues.Select(issue => (issue.Severity, issue.Message))));
                var meshRecon = await _services.SkeletalMeshReconnaissanceStore.SaveAsync(meshReport, cancellationToken)
                    .ConfigureAwait(false);
                progress?.Report(new("Exporting editable GLB", selection.ObjectName));
                var meshExport = await _services.SkeletalMeshEditableExport.ExportAsync(
                    new SkeletalMeshEditableExportRequest(meshReport, meshRecon.JsonPath,
                        Path.Combine(meshRecon.DirectoryPath, "editable-glb", Guid.NewGuid().ToString("N"))),
                    cancellationToken).ConfigureAwait(false);
                var source = new SkeletalMeshEditableWorkspaceEntry(meshExport.OutputDirectory, meshExport.ManifestPath,
                    meshExport.GlbPath, meshExport.Manifest, true, true, true);
                progress?.Report(new("Validating the working mesh and animation safety", selection.ObjectName));
                var mesh = await _edits.SkeletalMeshEdits.RegisterAsync(source, meshExport.GlbPath,
                    export.ObjectName, cancellationToken).ConfigureAwait(false);
                entry = mesh.Entry;
                kind = UnifiedPackageAssetKind.SkeletalMesh;
                editId = mesh.Entry.Manifest.EditId;
                manifestPath = mesh.Entry.ManifestPath;
                break;
            case "staticmesh":
                progress?.Report(new("Verifying and exporting static mesh", selection.ObjectName));
                var staticReport = await _services.StaticMeshReconnaissance.InspectAsync(
                    new StaticMeshReconnaissanceRequest(selection.PackagePath, selection.PackageAlias,
                        export.ExportIndex - 1, AssetKind.StaticMesh, export.ClassName, export.ObjectName,
                        export.SerialOffset, export.SerialSize, hash), cancellationToken).ConfigureAwait(false);
                if (staticReport.Readiness != StaticMeshReadiness.Editable)
                    Refuse("AMM030", FirstError(staticReport.Issues.Select(issue => (issue.Severity, issue.Message))));
                var staticRecon = await _services.StaticMeshReconnaissanceStore.SaveAsync(staticReport,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                var staticExport = await _services.StaticMeshEditableExport.ExportAsync(
                    new StaticMeshEditableExportRequest(staticReport, staticRecon.JsonPath,
                        Path.Combine(staticRecon.DirectoryPath, "editable-glb", Guid.NewGuid().ToString("N"))),
                    cancellationToken).ConfigureAwait(false);
                var staticMesh = await _edits.StaticMeshEdits.RegisterAsync(staticExport.ManifestPath,
                    staticExport.GlbPath, export.ObjectName, cancellationToken).ConfigureAwait(false);
                entry = staticMesh;
                kind = UnifiedPackageAssetKind.StaticMesh;
                editId = staticMesh.Manifest.EditId;
                manifestPath = staticMesh.ManifestPath;
                break;
            case "materialinstanceconstant":
                progress?.Report(new("Preparing material parameters", selection.ObjectName));
                var materialReport = await _services.MaterialReconnaissance.InspectAsync(
                    new MaterialInstanceReconnaissanceRequest(selection.PackagePath, selection.PackageAlias,
                        export.ExportIndex - 1, AssetKind.Material, export.ClassName, export.ObjectName,
                        export.SerialOffset, export.SerialSize, hash), cancellationToken).ConfigureAwait(false);
                var materialRecon = await _services.MaterialReconnaissanceStore.SaveAsync(materialReport, cancellationToken)
                    .ConfigureAwait(false);
                var material = await _services.MaterialEdit.CreateEditAsync(materialRecon.JsonPath,
                    _edits.MaterialEdits.RootDirectory, export.ObjectName, cancellationToken).ConfigureAwait(false);
                entry = material;
                kind = UnifiedPackageAssetKind.MaterialInstanceConstant;
                editId = material.Document.EditId;
                manifestPath = material.DocumentPath;
                break;
            case "particlesystem":
                progress?.Report(new("Reading the particle effect's colours", selection.ObjectName));
                var particleReport = ParticleEffects.Inspect(selection.PackagePath, hash, export.ObjectName, export.ObjectPath,
                    _services.ProtectionProvider, cancellationToken);
                if (particleReport.Tables.Count == 0)
                    Refuse("AMM060", $"{export.ObjectName} has no settings Arkive can change (its look comes only from its materials).");
                var particle = await _edits.ParticleEdits.CreateAsync(particleReport, selection.PackageAlias, export.ObjectName,
                    ParticleEffectRecipe.Unchanged, cancellationToken).ConfigureAwait(false);
                entry = particle;
                kind = UnifiedPackageAssetKind.ParticleSystem;
                editId = particle.Document.EditId;
                manifestPath = particle.DocumentPath;
                break;
            case "efswfmovie":
                progress?.Report(new("Copying the interface movie", selection.ObjectName));
                var movies = _edits.InterfaceMovies ?? throw new ArkiveModRefusalException("AMM051", "This asset type cannot be edited.");
                var movie = await movies.CreateAsync(selection.PackagePath, selection.PackageAlias, hash, export,
                    export.ObjectName, cancellationToken: cancellationToken).ConfigureAwait(false);
                entry = movie;
                kind = UnifiedPackageAssetKind.InterfaceMovie;
                editId = movie.Manifest.EditId;
                manifestPath = movie.ManifestPath;
                break;
            default:
                throw new ArkiveModRefusalException("AMM051", "This asset type cannot be edited.");
        }
        ArkiveModObjectPath.Write(manifestPath, ArkiveModObjectPath.IfAmbiguous(catalogue.Assets, export));
        var local = new ArkiveModLocalEdit(kind, editId, manifestPath, export.ObjectName,
            selection.PackagePath, export.ObjectName, false, entry);
        // A completed working copy must stay excluded even if cancellation arrives at this checkpoint.
        await ArkiveModSelectionService.SetIncludedAsync(_edits, local, false, CancellationToken.None).ConfigureAwait(false);
        return local;
    }

    public async Task<(ArkiveModAssetBinding Binding, ArkiveModTargetState State)> MaterializeAsync(
        ArkiveModLibraryEntry mod,
        ArkiveModFileAsset asset,
        string packagePath,
        bool allowChangedSource,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(mod);
        ArgumentNullException.ThrowIfNull(asset);
        var arkivePath = _library.GetModFilePath(mod);
        if (!File.Exists(arkivePath))
            Refuse("AMM001", $"{mod.Manifest.Name}'s .arkive file is missing.");
        ArkiveModTargetCheck check;
        using (ArkiveModApplyTimings.Measure("setup.check-target"))
            check = await CheckTargetAsync(asset, packagePath, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        if (check.State is not (ArkiveModTargetState.Exact or ArkiveModTargetState.Changed))
            Refuse("AMM002", $"{asset.DisplayName}: {check.Message}");
        if (check.State == ArkiveModTargetState.Changed && !allowChangedSource)
            Refuse("AMM003",
                $"{asset.DisplayName}: {check.Message} Use 'Update for this game version' to revalidate it.");
        var work = _library.CreateWorkingDirectory(mod.ModId, asset.AssetId, asset.Kind.ToString().ToLowerInvariant());
        string editId;
        string manifestPath;
        try
        {
            IReadOnlyDictionary<string, string> files;
            using (ArkiveModApplyTimings.Measure("setup.extract-from-arkive"))
                files = await ArkiveModFileService.ExtractAssetFilesAsync(
                    arkivePath, asset, Path.Combine(work, "source"), cancellationToken).ConfigureAwait(false);
            using var kindTiming = ArkiveModApplyTimings.Measure($"setup.{asset.Kind}");
            (editId, manifestPath) = asset.Kind switch
            {
                UnifiedPackageAssetKind.Texture2D => await MaterializeTextureAsync(
                    asset, check, files, work, cancellationToken).ConfigureAwait(false),
                UnifiedPackageAssetKind.SkeletalMesh => await MaterializeSkeletalMeshAsync(
                    asset, check, files, cancellationToken).ConfigureAwait(false),
                UnifiedPackageAssetKind.StaticMesh => await MaterializeStaticMeshAsync(
                    asset, check, files, cancellationToken).ConfigureAwait(false),
                UnifiedPackageAssetKind.MaterialInstanceConstant => await MaterializeMaterialAsync(
                    asset, check, cancellationToken).ConfigureAwait(false),
                UnifiedPackageAssetKind.ParticleSystem => await MaterializeParticleAsync(
                    asset, check, cancellationToken).ConfigureAwait(false),
                UnifiedPackageAssetKind.PhysicsAsset => await MaterializePhysicsAsync(
                    asset, check, cancellationToken).ConfigureAwait(false),
                UnifiedPackageAssetKind.Animation => await AnimationEdit.CreateAsync(
                    _edits, asset, check, cancellationToken).ConfigureAwait(false),
                UnifiedPackageAssetKind.InterfaceMovie => await MaterializeInterfaceMovieAsync(
                    asset, check, files, cancellationToken).ConfigureAwait(false),
                _ => throw new ArkiveModRefusalException("AMM004", $"{asset.Kind} is not supported."),
            };
        }
        catch
        {
            TryDeleteDirectory(work);
            throw;
        }
        ArkiveModObjectPath.Write(manifestPath, asset.Target.ObjectPath);
        TryDeleteDirectory(Path.Combine(work, "source"));
        TryDeleteDirectory(Path.Combine(work, "import-check"));
        if (!Directory.EnumerateFileSystemEntries(work).Any()) TryDeleteDirectory(work);
        return (new ArkiveModAssetBinding(
            asset.AssetId, asset.Kind, editId, check.PackagePath, ArkiveModFileService.ComputeContentSha256(asset)),
            check.State);
    }

    private async Task<(string EditId, string ManifestPath)> MaterializeInterfaceMovieAsync(
        ArkiveModFileAsset asset,
        ArkiveModTargetCheck check,
        IReadOnlyDictionary<string, string> files,
        CancellationToken cancellationToken)
    {
        var movies = _edits.InterfaceMovies ??
                     throw new ArkiveModRefusalException("AMM004", $"{asset.Kind} is not supported.");
        var movie = await movies.CreateAsync(check.PackagePath, asset.Target.PackageAlias, check.PackageSha256!,
            check.Export!, asset.DisplayName, files[ArkiveModFileFormat.MovieRole], cancellationToken).ConfigureAwait(false);
        try
        {
            await InterfaceMovieEditWorkspaceStore.ReadEditedMovieAsync(movie, cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidDataException exception)
        {
            await movies.DeleteAsync(movie, CancellationToken.None).ConfigureAwait(false);
            Refuse("AMM060", exception.Message);
        }
        movie = await movies.SetIncludedAsync(movie, false, cancellationToken).ConfigureAwait(false);
        return (movie.Manifest.EditId, movie.ManifestPath);
    }

    private async Task<(string EditId, string ManifestPath)> MaterializeTextureAsync(
        ArkiveModFileAsset asset,
        ArkiveModTargetCheck check,
        IReadOnlyDictionary<string, string> files,
        string work,
        CancellationToken cancellationToken)
    {
        if (_services.NativeTextureExport is null)
            Refuse("AMM010", "Native texture export is unavailable, so texture mods cannot be set up on this computer.");
        var export = check.Export!;
        var texture = asset.Texture!;
        var report = await _services.TextureReconnaissance.InspectAsync(
            new TextureReconnaissanceRequest(
                check.PackagePath, asset.Target.PackageAlias, export.ExportIndex - 1, AssetKind.Texture,
                export.ClassName, export.ObjectName, export.SerialOffset, export.SerialSize, check.PackageSha256),
            cancellationToken).ConfigureAwait(false);
        var recon = await _services.TextureReconnaissanceStore.SaveAsync(report, cancellationToken).ConfigureAwait(false);
        var native = await _services.NativeTextureExport.ExportAsync(
            new NativeTextureExportRequest(report, Path.Combine(work, "native"), recon.JsonPath),
            cancellationToken).ConfigureAwait(false);
        if (native.Manifest.Width != texture.Width || native.Manifest.Height != texture.Height ||
            !native.Manifest.PixelFormat.Equals(texture.PixelFormat, StringComparison.OrdinalIgnoreCase))
            Refuse("AMM011",
                $"{asset.DisplayName} was made for a {texture.PixelFormat} {texture.Width}x{texture.Height} texture, " +
                $"but this client's {export.ObjectName} is {native.Manifest.PixelFormat} " +
                $"{native.Manifest.Width}x{native.Manifest.Height}. The mod author must update it.");
        var image = files[ArkiveModFileFormat.ImageRole];
        _ = await new TextureImportCandidateService().CreateAsync(
            new TextureImportCandidateRequest(native.ManifestPath, image, Path.Combine(work, "import-check"),
                texture.AlphaPolicy),
            cancellationToken).ConfigureAwait(false);
        var project = await _edits.Textures.CreateAsync(
            asset.DisplayName, asset.Target.PackageAlias, Path.GetFileName(check.PackagePath), check.PackagePath,
            export.ClassName, export.ObjectName, native.Manifest.SourceExportIndex, native.Manifest.PixelFormat,
            native.Manifest.Width, native.Manifest.Height, native.ManifestPath, image, texture.AlphaPolicy,
            cancellationToken).ConfigureAwait(false);
        await _edits.Textures.SetIncludedAsync(project.ManifestPath, false, cancellationToken).ConfigureAwait(false);
        return (project.Manifest.ProjectId, project.ManifestPath);
    }

    /// <summary>
    /// The game's Packages folder when <paramref name="packagePath"/> is a copy kept elsewhere (a clean backup of a
    /// package a mod is installed in), so UModel can still find the packages the mesh's materials live in.
    /// </summary>
    private async Task<string?> GameFolderForCopyAsync(string packagePath, CancellationToken cancellationToken)
    {
        var game = (await _library.LoadAsync(cancellationToken).ConfigureAwait(false)).GamePackagesDirectory;
        return game is not null && Directory.Exists(game) &&
               !Path.GetFullPath(game).TrimEnd(Path.DirectorySeparatorChar)
                   .Equals(Path.GetDirectoryName(Path.GetFullPath(packagePath)), StringComparison.OrdinalIgnoreCase)
            ? game
            : null;
    }

    private async Task<(string EditId, string ManifestPath)> MaterializeSkeletalMeshAsync(
        ArkiveModFileAsset asset,
        ArkiveModTargetCheck check,
        IReadOnlyDictionary<string, string> files,
        CancellationToken cancellationToken)
    {
        var export = check.Export!;
        var folder = _services.SkeletalMeshReconnaissanceStore.PackageDirectory(asset.Target.PackageAlias);
        var source = await FindOriginalAsync(folder, check.PackagePath, check.PackageSha256!,
            export.ExportIndex, export.ObjectName, cancellationToken).ConfigureAwait(false);
        if (source == null)
            source = await ExportOriginalAsync(asset.Target.PackageAlias, asset.DisplayName, check, cancellationToken).ConfigureAwait(false);
        using var timing = ArkiveModApplyTimings.Measure("setup.mesh-register-preflight");
        var registration = await _edits.SkeletalMeshEdits.RegisterAsync(
            source, files[ArkiveModFileFormat.GlbRole], asset.DisplayName, cancellationToken).ConfigureAwait(false);
        if (registration.Preflight.Readiness == SkeletalMeshEditReadiness.Refused ||
            registration.Preflight.ErrorCount != 0)
        {
            await _edits.SkeletalMeshEdits.DeleteAsync(registration.Entry, cancellationToken).ConfigureAwait(false);
            Refuse("AMM021",
                $"{asset.DisplayName} failed SkeletalMesh preflight on this client: " +
                FirstError(registration.Preflight.Issues.Select(issue => (issue.Severity.ToString(), issue.Message))));
        }
        var entry = registration.Entry;
        if (Meshes.SwimwearRig.IsRoute(asset.Mesh?.ImportRoute))
        {
            if (registration.Preflight.Readiness != SkeletalMeshEditReadiness.ReadyForTopologyCompilation)
                Refuse("AMM064", "Donor motion needs a topology replacement.");
            entry = entry with { Manifest = entry.Manifest with { SwimwearMotion = true,
                SwimwearCustom = asset.Mesh!.ImportRoute == Meshes.SwimwearRig.CustomRoute } };
        }
        if (Meshes.OutfitHelperRig.IsRoute(asset.Mesh?.ImportRoute))
        {
            if (registration.Preflight.Readiness != SkeletalMeshEditReadiness.ReadyForTopologyCompilation)
                Refuse("AMM064", "Experimental helper bones need a topology replacement.");
            entry = entry with { Manifest = entry.Manifest with { OutfitHelpers = true,
                AnatomicalHelpers = asset.Mesh!.ImportRoute == Meshes.OutfitHelperRig.AnatomicalRoute,
                MotionProbes = asset.Mesh!.ImportRoute == Meshes.OutfitHelperRig.ProbeRoute,
                ControlledProbes = asset.Mesh.ImportRoute == Meshes.OutfitHelperRig.ControlledRoute,
                StrongOutfitHelpers = asset.Mesh!.ImportRoute == Meshes.OutfitHelperRig.StrongRoute } };
        }
        await _edits.SkeletalMeshEdits.SetIncludedAsync(entry, false, cancellationToken).ConfigureAwait(false);
        return (registration.Entry.Manifest.EditId, registration.Entry.ManifestPath);
    }

    /// <summary>For generated edits, obtain the verified original without registering a disposable copy of it.</summary>
    public async Task<SkeletalMeshEditableWorkspaceEntry> UpscaleSourceAsync(
        string path, string alias, string name, CancellationToken cancellationToken)
    {
        path = Path.GetFullPath(path);
        var matches = _catalogReader.Read(path).Assets.Where(a =>
            a.ClassName.Equals("skeletalmesh", StringComparison.OrdinalIgnoreCase) &&
            a.ObjectName.Equals(name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (matches.Length != 1) Refuse("AMM050", "The selected mesh is missing or ambiguous in the clean package.");
        var export = matches[0];
        var hash = await ArkiveModEditSnapshot.HashFileCachedAsync(path, cancellationToken).ConfigureAwait(false);
        var original = await FindOriginalAsync(_services.SkeletalMeshReconnaissanceStore.PackageDirectory(alias),
            path, hash, export.ExportIndex, export.ObjectName, cancellationToken).ConfigureAwait(false);
        if (original is not null && original.Manifest.PackageAlias.Equals(alias, StringComparison.OrdinalIgnoreCase))
            return original;
        return await ExportOriginalAsync(alias, name,
            new ArkiveModTargetCheck(ArkiveModTargetState.Exact, path, hash, export, ""), cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<SkeletalMeshEditableWorkspaceEntry> ExportOriginalAsync(
        string alias, string displayName, ArkiveModTargetCheck check, CancellationToken cancellationToken)
    {
        var export = check.Export!;
        var timing = ArkiveModApplyTimings.Measure("setup.mesh-recon");
        var report = await _services.SkeletalMeshReconnaissance.InspectAsync(
            new SkeletalMeshReconnaissanceRequest(
                check.PackagePath, alias, export.ExportIndex - 1, AssetKind.SkeletalMesh,
                export.ClassName, export.ObjectName, export.SerialOffset, export.SerialSize, check.PackageSha256)
            {
                PackageSearchRoot = await GameFolderForCopyAsync(check.PackagePath, cancellationToken).ConfigureAwait(false),
            },
            cancellationToken).ConfigureAwait(false);
        timing.Dispose();
        if (report.Readiness != SkeletalMeshReadiness.NoOpReady)
            Refuse("AMM020", $"{displayName}: {FirstError(report.Issues.Select(issue => (issue.Severity, issue.Message)))}");
        timing = ArkiveModApplyTimings.Measure("setup.mesh-recon-save");
        var recon = await _services.SkeletalMeshReconnaissanceStore.SaveAsync(report, cancellationToken)
            .ConfigureAwait(false);
        timing.Dispose();
        timing = ArkiveModApplyTimings.Measure("setup.mesh-editable-export");
        var editable = await _services.SkeletalMeshEditableExport.ExportAsync(
            new SkeletalMeshEditableExportRequest(
                report, recon.JsonPath,
                Path.Combine(recon.DirectoryPath, "editable-glb", $"{DateTime.UtcNow:yyyyMMdd-HHmmssfff}-{Guid.NewGuid():N}")),
            cancellationToken).ConfigureAwait(false);
        timing.Dispose();
        var source = new SkeletalMeshEditableWorkspaceEntry(
            editable.OutputDirectory, editable.ManifestPath, editable.GlbPath, editable.Manifest,
            GlbExists: true, GlbLengthMatches: true, IsCurrentSchema: true);
        return source;
    }

    internal static async Task<SkeletalMeshEditableWorkspaceEntry?> FindOriginalAsync(
        string folder, string package, string hash, int index, string name, CancellationToken token)
    {
        if (!Directory.Exists(folder)) return null;
        var entries = await new SkeletalMeshEditableWorkspaceStore(folder).LoadAsync(token).ConfigureAwait(false);
        foreach (var item in entries.Entries)
        {
            var source = item.Manifest;
            if (!item.IsCurrentSchema || !item.GlbExists || !item.GlbLengthMatches || source.GlbInspectionErrors != 0 ||
                string.IsNullOrWhiteSpace(source.SourcePackagePath) ||
                source.NativeExportIndex != index || source.ObjectName != name ||
                !string.Equals(source.SourcePackageSha256, hash, StringComparison.OrdinalIgnoreCase) ||
                !ArkiveModEditSnapshot.SamePath(source.SourcePackagePath, package) ||
                !File.Exists(source.ReconnaissanceJsonPath)) continue;
            try
            {
                await using var file = File.OpenRead(item.GlbPath);
                var bytes = await System.Security.Cryptography.SHA256.HashDataAsync(file, token).ConfigureAwait(false);
                if (Convert.ToHexString(bytes).Equals(source.GlbSha256, StringComparison.OrdinalIgnoreCase)) return item;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return null;
    }

    private async Task<(string EditId, string ManifestPath)> MaterializeStaticMeshAsync(
        ArkiveModFileAsset asset,
        ArkiveModTargetCheck check,
        IReadOnlyDictionary<string, string> files,
        CancellationToken cancellationToken)
    {
        var export = check.Export!;
        var report = await _services.StaticMeshReconnaissance.InspectAsync(
            new StaticMeshReconnaissanceRequest(
                check.PackagePath, asset.Target.PackageAlias, export.ExportIndex - 1, AssetKind.StaticMesh,
                export.ClassName, export.ObjectName, export.SerialOffset, export.SerialSize, check.PackageSha256),
            cancellationToken).ConfigureAwait(false);
        if (report.Readiness != StaticMeshReadiness.Editable)
            Refuse("AMM030", $"{asset.DisplayName}: {FirstError(report.Issues.Select(issue => (issue.Severity, issue.Message)))}");
        var recon = await _services.StaticMeshReconnaissanceStore.SaveAsync(report, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        var editable = await _services.StaticMeshEditableExport.ExportAsync(
            new StaticMeshEditableExportRequest(
                report, recon.JsonPath,
                Path.Combine(recon.DirectoryPath, "editable-glb", $"{DateTime.UtcNow:yyyyMMdd-HHmmssfff}-{Guid.NewGuid():N}")),
            cancellationToken).ConfigureAwait(false);
        var registered = await _edits.StaticMeshEdits.RegisterAsync(
            editable.ManifestPath, files[ArkiveModFileFormat.GlbRole], asset.DisplayName, cancellationToken)
            .ConfigureAwait(false);
        if (registered.Manifest.Preflight.Readiness == StaticMeshEditReadiness.Refused)
        {
            await _edits.StaticMeshEdits.DeleteAsync(registered, cancellationToken).ConfigureAwait(false);
            Refuse("AMM031",
                $"{asset.DisplayName} failed StaticMesh preflight on this client: " +
                string.Join(" | ", registered.Manifest.Preflight.Issues.Take(3)));
        }
        await _edits.StaticMeshEdits.SetIncludedAsync(registered, false, cancellationToken).ConfigureAwait(false);
        return (registered.Manifest.EditId, registered.ManifestPath);
    }

    private async Task<(string EditId, string ManifestPath)> MaterializeMaterialAsync(
        ArkiveModFileAsset asset,
        ArkiveModTargetCheck check,
        CancellationToken cancellationToken)
    {
        var export = check.Export!;
        var data = asset.Material!;
        var report = await _services.MaterialReconnaissance.InspectAsync(
            new MaterialInstanceReconnaissanceRequest(
                check.PackagePath, asset.Target.PackageAlias, export.ExportIndex - 1, AssetKind.Material,
                export.ClassName, export.ObjectName, export.SerialOffset, export.SerialSize, check.PackageSha256),
            cancellationToken).ConfigureAwait(false);
        if (report.Readiness != MaterialInstanceReadiness.Editable || report.NativeExportIndex is null)
            Refuse("AMM040", $"{asset.DisplayName}: {FirstError(report.Issues.Select(issue => (issue.Severity, issue.Message)))}");
        var recon = await _services.MaterialReconnaissanceStore.SaveAsync(report, cancellationToken).ConfigureAwait(false);
        var created = await _services.MaterialEdit.CreateEditAsync(
            recon.JsonPath, _edits.MaterialEdits.RootDirectory, asset.DisplayName, cancellationToken).ConfigureAwait(false);
        try
        {
            var document = OverlayChangedMaterialValues(created.Document, data, report, asset.DisplayName);
            var saved = await _edits.MaterialEdits.SaveAsync(
                created with { Document = document with { IncludedInPackageBuild = false } }, cancellationToken)
                .ConfigureAwait(false);
            var candidate = await _services.MaterialEdit.BuildCandidateAsync(
                saved.DocumentPath, _services.MaterialCandidateRoot, cancellationToken).ConfigureAwait(false);
            if (candidate.Manifest.ChangedByteCount <= 0)
                Refuse("AMM041", $"{asset.DisplayName} makes no change to this client's {export.ObjectName}.");
            await _edits.MaterialEdits.RecordCandidateAsync(saved, candidate, cancellationToken).ConfigureAwait(false);
            return (saved.Document.EditId, saved.DocumentPath);
        }
        catch
        {
            await _edits.MaterialEdits.DeleteAsync(created, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// A particle effect from a mod: its patches as they are when the effect is byte-identical to the one the mod was
    /// made for, otherwise its tint applied again to this client's effect.
    /// </summary>
    private async Task<(string EditId, string ManifestPath)> MaterializeParticleAsync(
        ArkiveModFileAsset asset,
        ArkiveModTargetCheck check,
        CancellationToken cancellationToken)
    {
        var export = check.Export!;
        var data = asset.Particle!;
        var report = ParticleEffects.Inspect(check.PackagePath, check.PackageSha256!, export.ObjectName, export.ObjectPath,
            _services.ProtectionProvider, cancellationToken);
        var created = await _edits.ParticleEdits.CreateAsync(report, asset.Target.PackageAlias, asset.DisplayName, data.Recipe,
            cancellationToken).ConfigureAwait(false);
        try
        {
            var patches = created.Document.Patches;
            if (check.State == ArkiveModTargetState.Exact)
            {
                var tables = report.Tables.ToDictionary(table => (table.Export.ObjectPath.ToUpperInvariant(), table.ValueOffset));
                if (data.Patches.Any(patch => !tables.TryGetValue((patch.ObjectPath.ToUpperInvariant(), patch.ValueOffset), out var table) ||
                                              !table.Values.Select(BitConverter.SingleToInt32Bits).SequenceEqual(patch.Original.Select(BitConverter.SingleToInt32Bits))))
                    Refuse("AMM061", $"{asset.DisplayName}'s values do not match this client's {export.ObjectName}.");
                patches = data.Patches.Select(patch =>
                {
                    var table = tables[(patch.ObjectPath.ToUpperInvariant(), patch.ValueOffset)];
                    return patch with
                    {
                        ObjectPath = table.Export.ObjectPath, ClassName = table.Export.ClassName, ExportIndex = table.Export.ExportIndex,
                        SerialOffset = table.Export.SerialOffset, SerialSize = table.Export.SerialSize, SourceExportSha256 = table.ExportSha256,
                    };
                }).ToArray();
            }
            if (patches.Count == 0)
                Refuse("AMM062", $"{asset.DisplayName} makes no change to this client's {export.ObjectName}.");
            var saved = await _edits.ParticleEdits.SaveAsync(created with
            {
                Document = created.Document with { Patches = patches, IncludedInPackageBuild = false },
            }, cancellationToken).ConfigureAwait(false);
            return (saved.Document.EditId, saved.DocumentPath);
        }
        catch
        {
            await _edits.ParticleEdits.DeleteAsync(created, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// A physics asset from a mod: its body shape changes written into this client's asset, found again by bone, so a
    /// game update that moves the asset's bytes keeps the matched shapes.
    /// </summary>
    private async Task<(string EditId, string ManifestPath)> MaterializePhysicsAsync(
        ArkiveModFileAsset asset,
        ArkiveModTargetCheck check,
        CancellationToken cancellationToken)
    {
        var export = check.Export!;
        var data = asset.Physics!;
        var report = data.Fit.Motion is { } motion
            ? motion.Inspect(check.PackagePath, check.PackageSha256!, export.ObjectName, _services.ProtectionProvider, cancellationToken)
            : Physics.PhysicsAssets.Inspect(check.PackagePath, check.PackageSha256!, export.ObjectName, export.ObjectPath,
                _services.ProtectionProvider, cancellationToken);
        if (data.Fit.Motion != null && (report.Asset.ExportIndex != export.ExportIndex ||
            report.PackageSha256 != asset.Target.SourcePackageSha256 ||
            ParticleEffects.ContentSha256(Physics.PhysicsAssets.Patches(report, data.Fit)) != ParticleEffects.ContentSha256(data.Patches)))
            Refuse("AMM063", "Native outfit controllers changed. Regenerate this test mod from the current package.");
        var created = await _edits.PhysicsEdits.CreateAsync(report, asset.Target.PackageAlias, asset.DisplayName, data.Fit,
            cancellationToken).ConfigureAwait(false);
        try
        {
            if (created.Document.Patches.Count == 0 && data.Fit.Motion?.Independent == null)
                Refuse("AMM063", $"{asset.DisplayName} makes no change to this client's {export.ObjectName}.");
            return (created.Document.EditId, created.DocumentPath);
        }
        catch
        {
            await _edits.PhysicsEdits.DeleteAsync(created, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    private MaterialInstanceEditDocument OverlayChangedMaterialValues(
        MaterialInstanceEditDocument document,
        ArkiveModMaterialData data,
        MaterialInstanceReconnaissanceReport report,
        string displayName)
    {
        var scalars = document.Scalars.ToDictionary(item => item.Name, StringComparer.OrdinalIgnoreCase);
        foreach (var scalar in data.Scalars.Where(item => item.Changed))
        {
            if (!scalars.TryGetValue(scalar.Name, out var current))
                Refuse("AMM042", $"{displayName} changes scalar '{scalar.Name}', which this client's material no longer has.");
            scalars[scalar.Name] = current with { Value = scalar.Value };
        }
        var vectors = document.Vectors.ToDictionary(item => item.Name, StringComparer.OrdinalIgnoreCase);
        foreach (var vector in data.Vectors.Where(item => item.Changed))
        {
            if (!vectors.TryGetValue(vector.Name, out var current))
                Refuse("AMM043", $"{displayName} changes vector '{vector.Name}', which this client's material no longer has.");
            vectors[vector.Name] = current with
            {
                Red = vector.Red,
                Green = vector.Green,
                Blue = vector.Blue,
                Alpha = vector.Alpha,
            };
        }
        var catalog = _services.MaterialEdit.GetReferenceCatalog(report);
        var textures = document.Textures.ToDictionary(item => item.Name, StringComparer.OrdinalIgnoreCase);
        foreach (var reference in data.Textures.Where(item => item.Changed))
        {
            if (!textures.TryGetValue(reference.Name, out var current))
                Refuse("AMM044", $"{displayName} changes texture parameter '{reference.Name}', which this client's material no longer has.");
            var option = catalog.TextureTargets.FirstOrDefault(item =>
                             item.StableIdentity.Equals(reference.TargetIdentity, StringComparison.OrdinalIgnoreCase)) ??
                         throw new ArkiveModRefusalException("AMM045",
                             $"{displayName}'s texture '{reference.Name}' points to {reference.TargetResolvedObject}, which this client's package does not reference.");
            textures[reference.Name] = current with
            {
                ObjectReference = option.ObjectReference,
                ResolvedObject = option.ResolvedObject,
                TargetIdentity = option.StableIdentity,
            };
        }
        var parent = document.Parent;
        if (data.Parent is { Changed: true } parentReference)
        {
            if (parent is null)
                Refuse("AMM046", $"{displayName} changes the parent material, which this client's material does not expose.");
            var option = catalog.ParentTargets.FirstOrDefault(item =>
                             item.StableIdentity.Equals(parentReference.TargetIdentity, StringComparison.OrdinalIgnoreCase)) ??
                         throw new ArkiveModRefusalException("AMM047",
                             $"{displayName}'s parent material {parentReference.TargetResolvedObject} is not referenced by this client's package.");
            parent = parent with
            {
                ObjectReference = option.ObjectReference,
                ResolvedObject = option.ResolvedObject,
                TargetIdentity = option.StableIdentity,
            };
        }
        return document with
        {
            Scalars = document.Scalars.Select(item => scalars[item.Name]).ToArray(),
            Vectors = document.Vectors.Select(item => vectors[item.Name]).ToArray(),
            Textures = document.Textures.Select(item => textures[item.Name]).ToArray(),
            Parent = parent,
        };
    }

    public async Task<MaterialInstanceEditEntry> EnsureCandidateAsync(
        MaterialInstanceEditEntry material,
        CancellationToken cancellationToken = default, string? verifiedOriginal = null)
    {
        if (!string.IsNullOrWhiteSpace(material.Document.LatestCandidateManifestPath) &&
            File.Exists(material.Document.LatestCandidateManifestPath))
            return material;
        var candidate = await _services.MaterialEdit.BuildCandidateFromAsync(
            material.DocumentPath, _services.MaterialCandidateRoot, verifiedOriginal, cancellationToken).ConfigureAwait(false);
        return await _edits.MaterialEdits.RecordCandidateAsync(material, candidate, cancellationToken)
            .ConfigureAwait(false);
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static string FirstError(IEnumerable<(string Severity, string Message)> issues) =>
        issues.FirstOrDefault(issue => issue.Severity.Equals("Error", StringComparison.OrdinalIgnoreCase)).Message ??
        "Arkive could not prove a safe native layout for this asset.";

    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    private static void Refuse(string code, string message) =>
        throw new ArkiveModRefusalException(code, message);
}
