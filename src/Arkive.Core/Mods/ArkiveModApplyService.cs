using System.Diagnostics;
using System.Text.Json;
using Arkive.Core.GameData;
using Arkive.Core.Interface;
using Arkive.Core.Materials;
using Arkive.Core.Meshes;
using Arkive.Core.Outfits;
using Arkive.Core.StaticMeshes;

namespace Arkive.Core.Mods;

public enum ArkiveModPackageAction
{
    None,
    Install,
    Rebuild,
    Restore,
    Blocked,
}

public sealed record ArkiveModPackageContributor(
    string? ModId,
    string ModName,
    int Priority,
    string AssetName,
    UnifiedPackageAssetKind? Kind,
    string ObjectName,
    bool IsDraft);

public sealed record ArkiveModPendingSetup(
    string ModId,
    string ModName,
    ArkiveModFileAsset Asset,
    ArkiveModAssetBinding? ReplacesBinding,
    string Reason);

public sealed record ArkiveModPackagePlan(
    string PhysicalPackageName,
    string PackageAlias,
    string? SourcePackagePath,
    string? PackageProjectId,
    ArkiveModPackageAction Action,
    bool RestoreFirst,
    string? ActiveBundleManifestPath,
    IReadOnlyList<ArkiveModPackageContributor> Contributors,
    IReadOnlyList<ArkiveModPendingSetup> Setups,
    string Reason)
{
    // Display metadata from the resolved targets. It does not participate in the reviewed fingerprint.
    [System.Text.Json.Serialization.JsonIgnore]
    public int? TargetEntryCount { get; init; }

    public string ContentFingerprint { get; init; } = string.Empty;
    // A verified repair also binds the review to the current file, not only the intended edits.
    internal string? Original { get; init; }
    internal string? PreviousHash { get; init; }
    internal string? VerifiedSource { get; init; }

    public string Describe => Action switch
    {
        ArkiveModPackageAction.Rebuild when PhysicalPackageName == ArkiveModApplyService.GameDataPackageName => "Write the table changes",
        ArkiveModPackageAction.Restore when PhysicalPackageName == ArkiveModApplyService.GameDataPackageName => "Put back the game's tables",
        ArkiveModPackageAction.Rebuild when PhysicalPackageName == ArkiveModApplyService.LooksPackageName => "Write the item look changes",
        ArkiveModPackageAction.Restore when PhysicalPackageName == ArkiveModApplyService.LooksPackageName => "Put back the game's item looks",
        ArkiveModPackageAction.Rebuild when PhysicalPackageName == ArkiveModApplyService.WarningPackageName => "Apply changes to data3.lpk",
        ArkiveModPackageAction.Restore when PhysicalPackageName == ArkiveModApplyService.WarningPackageName => "Restore the original data3.lpk",
        ArkiveModPackageAction.None => "Up to date",
        ArkiveModPackageAction.Install => "Install existing verified build",
        ArkiveModPackageAction.Rebuild => RestoreFirst ? "Prepare from backup, then replace" : "Prepare and install",
        ArkiveModPackageAction.Restore => "Restore the original package",
        _ => "Blocked",
    };
}

public sealed record ArkiveModApplyPlan(
    ArkiveModResolution Resolution,
    IReadOnlyList<ArkiveModPackagePlan> Packages,
    IReadOnlyList<string> BlockingProblems,
    IReadOnlyList<string> Warnings)
{
    /// <summary>Enabled mods with an asset the game has changed since the mod was made: they need an update for this game version.</summary>
    public IReadOnlySet<string> ModsNeedingClientUpdate { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<ModRebaseTarget> RebaseTargets { get; init; } = [];
    public IReadOnlySet<string> UnavailableMods { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    public bool RebuildUnavailable { get; init; }

    public bool HasChanges => Packages.Any(package => package.Action is not ArkiveModPackageAction.None);

    public bool CanApply => BlockingProblems.Count == 0;

    public string Fingerprint => string.Join("|", Packages
        .OrderBy(package => package.PhysicalPackageName, StringComparer.OrdinalIgnoreCase)
        .Select(package =>
            $"{package.PhysicalPackageName.ToUpperInvariant()}:{package.Action}:{package.RestoreFirst}:{package.VerifiedSource}{package.ContentFingerprint}:" +
            string.Join(",", package.Contributors.Select(item => $"{item.ModId}/{item.ObjectName}".ToUpperInvariant())
                .Order(StringComparer.Ordinal)) + ":" +
            string.Join(",", package.Setups.Select(item => item.Asset.AssetId.ToUpperInvariant()).Order(StringComparer.Ordinal))));

    public string Summary
    {
        get
        {
            if (!CanApply) return BlockingProblems[0];
            var changed = Packages.Where(package => package.Action != ArkiveModPackageAction.None).ToArray();
            if (changed.Length == 0) return "Every enabled mod is already in game. Nothing needs to change.";
            var rebuild = changed.Count(package => package.Action == ArkiveModPackageAction.Rebuild);
            var install = changed.Count(package => package.Action == ArkiveModPackageAction.Install);
            var restore = changed.Count(package => package.Action == ArkiveModPackageAction.Restore);
            var setup = changed.Sum(package => package.Setups.Count);
            return $"{changed.Length:N0} package(s) change: {rebuild:N0} rebuild, {install:N0} install, " +
                   $"{restore:N0} restore; {setup:N0} mod asset(s) will be set up from .arkive files.";
        }
    }
}

public enum ArkiveModApplyStage { Checking, Restoring, Setup, Priorities, Rebuilding, Installing, Tables, Looks, Warnings, Finishing }

public sealed record ArkiveModApplyProgress(int Step, int TotalSteps, string Package, string Message)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public ArkiveModApplyStage Stage { get; init; }
}

public sealed record ArkiveModPackageOutcome(
    string PhysicalPackageName,
    ArkiveModPackageAction Action,
    bool Succeeded,
    string Message,
    string? RevisionId = null)
{
    // Never infer verification from a successful intermediate step or the wording of a message.
    [System.Text.Json.Serialization.JsonIgnore]
    public bool Finalised { get; init; } = true;
    [System.Text.Json.Serialization.JsonIgnore]
    public bool Verified { get; init; }
}

public sealed record ArkiveModApplyResult(
    ArkiveModApplyPlan Plan,
    IReadOnlyList<ArkiveModPackageOutcome> Packages,
    int SetUpAssetCount,
    int RebuiltPackageCount,
    int InstalledPackageCount,
    int RestoredPackageCount,
    TimeSpan Duration)
{
    public bool Succeeded => Packages.All(package => package.Succeeded && package.Finalised);

    /// <summary>Where the time went, one line per step, for the log.</summary>
    public IReadOnlyList<string> Timings { get; init; } = [];

    /// <summary>Full details of errors met during this Apply, including ones a retry got past, for the log.</summary>
    public IReadOnlyList<string> ErrorDetails { get; init; } = [];
}

public sealed record ArkiveModAssetUpdateOutcome(
    string AssetId,
    string DisplayName,
    bool Succeeded,
    bool Changed,
    string Message);

public enum ArkiveModSetupState
{
    NotSetUp,
    Ready,
    EditMissing,
}

public sealed record ArkiveModAssetStatus(
    ArkiveModFileAsset Asset,
    ArkiveModAssetOutcome Outcome,
    ArkiveModAssetContender? Competitor,
    ArkiveModAssetBinding? Binding,
    ArkiveModLocalEdit? Edit,
    ArkiveModSetupState Setup,
    bool ModifiedLocally,
    bool? InGame);

public sealed record ArkiveModStatus(
    ArkiveModLibraryEntry Mod,
    bool FileMissing,
    IReadOnlyList<ArkiveModAssetStatus> Assets)
{
    /// <summary>How the mod's game table changes stand, for a mod that has them.</summary>
    public ArkiveModGameDataStatus? GameData { get; init; }

    /// <summary>How the mod's item look changes stand, for a mod that has them.</summary>
    public ArkiveModGameDataStatus? Looks { get; init; }

    public bool WarningsInstalled { get; init; }

    public int WinningCount => Assets.Count(asset => asset.Outcome == ArkiveModAssetOutcome.Winning) + (GameData?.Winning ?? 0) +
        (Looks?.Winning ?? 0) + (Mod.Enabled && Mod.Manifest.NightmareWarnings != null ? 1 : 0);

    public int OverriddenCount => Assets.Count(asset => asset.Outcome == ArkiveModAssetOutcome.Overridden) + (GameData?.Overridden ?? 0) +
                                  (Looks?.Overridden ?? 0);

    public int TiedCount => Assets.Count(asset => asset.Outcome == ArkiveModAssetOutcome.Tied) + (GameData?.Tied ?? 0) + (Looks?.Tied ?? 0);

    public bool ModifiedLocally => Assets.Any(asset => asset.ModifiedLocally);

    /// <summary>A game package this mod targets was changed outside this Arkive (see FindOutsideChangesAsync).</summary>
    public bool OutsideChange { get; init; }

    private IEnumerable<ArkiveModAssetStatus> Winners =>
        Assets.Where(asset => asset.Outcome == ArkiveModAssetOutcome.Winning);

    // Count only the winning components. A losing priority or a no-op is not a missing install.
    public int InstalledCount => Winners.Count(asset => asset.Setup == ArkiveModSetupState.Ready && asset.InGame == true)
        + (GameData?.Installed ?? 0) + (Looks?.Installed ?? 0) + (Mod.Enabled && WarningsInstalled ? 1 : 0);

    public bool PartiallyApplied => Mod.Enabled && InstalledCount < WinningCount &&
        (GameData?.Installed > 0 || Looks?.Installed > 0 || WarningsInstalled ||
         Winners.Any(asset => asset.InGame == true && asset.Edit is { } edit && !ArkiveModApplyService.ChangesNothing(edit)));

    public string MissingComponents
    {
        get
        {
            var missing = Winners.Where(a => a.Setup != ArkiveModSetupState.Ready || a.InGame != true)
                .GroupBy(a => a.Asset.Kind).Select(g => $"{g.Count():N0} × {g.Key}").ToList();
            if (GameData is { } data && data.Winning > data.Installed)
                missing.Add($"game tables (data2.lpk): {data.Winning - data.Installed:N0}");
            if (Mod.Manifest.NightmareWarnings != null && !WarningsInstalled) missing.Add("actions (data3.lpk)");
            if (Looks is { } looks && looks.Winning > looks.Installed)
                missing.Add($"item looks (data4.lpk): {looks.Winning - looks.Installed:N0}");
            return string.Join(", ", missing);
        }
    }

    public bool InGame => !FileMissing && Mod.Enabled && TiedCount == 0 && WinningCount > 0 &&
                          Winners.All(asset => asset.Setup == ArkiveModSetupState.Ready && asset.InGame == true) &&
                          (GameData is not { Winning: > 0 } data || data.InGame) &&
                          (Looks is not { Winning: > 0 } looks || looks.InGame) &&
                          (Mod.Manifest.NightmareWarnings == null || WarningsInstalled);

    /// <summary>
    /// Something this mod changes is in the game files now, enabled or not: a disabled mod stays in until Apply changes
    /// puts its packages back. Assets that change nothing do not count.
    /// </summary>
    public bool StillInGame => Assets.Any(asset => asset.InGame == true && asset.Edit is { } edit &&
                                                   !ArkiveModApplyService.ChangesNothing(edit)) ||
                               GameData?.Installed > 0 || Looks?.Installed > 0 || WarningsInstalled;

    public string State
    {
        get
        {
            if (FileMissing) return "File missing";
            if (!Mod.Enabled) return StillInGame ? "Disabled · still in game until Apply" : "Disabled";
            if (TiedCount > 0) return "Conflict needs a choice";
            if (WinningCount == 0) return "Fully overridden";
            if (ModifiedLocally) return "Unsaved edits";
            if (OutsideChange && !InGame) return "Game file changed outside Arkive";
            if (PartiallyApplied) return "Partially applied";
            if (Winners.Any(asset => asset.Setup != ArkiveModSetupState.Ready)) return "Ready to apply";
            return InGame ? OverriddenCount > 0 ? "Applied · partially overridden" : "Applied" : "Ready to apply";
        }
    }

    public string ConflictSummary => TiedCount > 0
        ? $"{TiedCount:N0} tied"
        : OverriddenCount > 0
            ? $"{OverriddenCount:N0} overridden"
            : Assets.Any(asset => asset.Competitor is not null)
                ? "Wins all conflicts"
                : "None";
}

public sealed record ArkiveModApplyContext(
    ArkiveModLibrary Library,
    ArkiveModEditWorkspaces Edits,
    GuidedTexturePackageWorkspace Packages,
    ArkiveModSetWorkspace ModSets,
    ArkiveModDeploymentService Deployment,
    string BackupRootDirectory,
    string InstallationStateRoot)
{
    /// <summary>Arkive's data folder. With it, Game Data mods are applied to the data2.lpk of the library's game folder.</summary>
    public string? GameDataRoot { get; init; }

    public IModDeploymentProcessGuard GameProcessGuard { get; init; } = new LostArkProcessGuard();

    /// <summary>Game Data mods for the game whose Packages folder the library names; null until that folder is known.</summary>
    public GameDataModService? GameDataFor(ArkiveModLibraryManifest library)
    {
        if (GameDataRoot is null || library.GamePackagesDirectory is not { } packages) return null;
        var efGame = Path.GetFullPath(Path.Combine(packages, "..", ".."));
        return File.Exists(Path.Combine(efGame, "data2.lpk"))
            ? new GameDataModService(new GameDataArchive(efGame, GameDataRoot, GameProcessGuard))
            : null;
    }

    /// <summary>Item look changes for the game whose Packages folder the library names; null until that folder is known.</summary>
    public OutfitLookModService? LooksFor(ArkiveModLibraryManifest library)
    {
        if (GameDataRoot is null || library.GamePackagesDirectory is not { } packages) return null;
        var efGame = Path.GetFullPath(Path.Combine(packages, "..", ".."));
        return File.Exists(Path.Combine(efGame, "data4.lpk"))
            ? new OutfitLookModService(new OutfitLookArchive(efGame, GameDataRoot, GameProcessGuard))
            : null;
    }

    public NightmareWarningArchive? WarningsFor(ArkiveModLibraryManifest library) =>
        GameDataRoot != null && library.GamePackagesDirectory is { } packages
            ? new NightmareWarningArchive(packages, GameDataRoot, GameProcessGuard) : null;

    public ArkiveModDeploymentRequest DeploymentRequest(string bundleManifestPath) => new(
        bundleManifestPath, Path.GetFullPath(BackupRootDirectory), Path.GetFullPath(InstallationStateRoot));

    public async Task<IReadOnlyList<GuidedTexturePackageEntry>> AdditionalDeploymentsAsync(
        IEnumerable<GuidedTexturePackageEntry> projects, IEnumerable<string> listed, string? gameDirectory,
        CancellationToken cancellationToken = default)
    {
        if (gameDirectory is null) return [];
        var names = listed.Select(Path.GetFileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var active = new List<GuidedTexturePackageEntry>();
        foreach (var project in projects)
        {
            var path = project.Manifest.SourcePackagePath;
            var name = Path.GetFileName(path);
            if (names.Contains(name) || !ArkiveModEditSnapshot.SamePath(path, Path.Combine(gameDirectory, name))) continue;
            if (await FindActiveDeploymentAsync(project, cancellationToken, reuseKnownHashes: true).ConfigureAwait(false) is null)
                continue;
            names.Add(name);
            active.Add(project);
        }
        return active;
    }

    public async Task<(GuidedTexturePackageRevision Revision, ModDeploymentInspection Inspection)?> FindActiveDeploymentAsync(
        GuidedTexturePackageEntry package,
        CancellationToken cancellationToken = default,
        bool reuseKnownHashes = false)
    {
        ArgumentNullException.ThrowIfNull(package);
        foreach (var revision in package.Manifest.Revisions
                     .Where(revision => File.Exists(revision.ModBundleManifestPath))
                     .OrderByDescending(revision => revision.CreatedAt))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string modId;
            try
            {
                modId = (await ArkiveModBundleService.LoadBundleAsync(revision.ModBundleManifestPath, cancellationToken)
                    .ConfigureAwait(false)).ModId;
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or JsonException or
                                                  NotSupportedException or UnauthorizedAccessException)
            {
                continue;
            }
            var receiptPath = Path.Combine(Path.GetFullPath(InstallationStateRoot), modId,
                ArkiveModDeploymentService.ReceiptFileName);
            if (!File.Exists(receiptPath)) continue;
            var receipt = await ArkiveModDeploymentService.LoadReceiptAsync(receiptPath, cancellationToken)
                .ConfigureAwait(false);
            if (!receipt.GameFilesModified &&
                receipt.State is not (ModInstallationState.Installed or ModInstallationState.Prepared)) continue;
            var inspection = await Deployment.InspectForDeletionIdentityAsync(
                DeploymentRequest(revision.ModBundleManifestPath) with { ReuseKnownHashes = reuseKnownHashes },
                cancellationToken).ConfigureAwait(false);
            if (inspection.HasActiveDeployment) return (revision, inspection);
        }
        return null;
    }
}

public sealed partial class ArkiveModApplyService
{
    // Package rebuilds with textures that run at once in Apply. Crunch already uses every core, so a few at a time is
    // enough; each build holds a few copies of its package in memory.
    private static readonly int TextureRebuildParallelism = Math.Clamp(Environment.ProcessorCount / 4, 1, 4);

    // Package rebuilds of any kind that run at once. Mesh, material, effect and movie builds use about one core each
    // (an 8-core PC sat at a third of its CPU with four at a time), so more of them run side by side.
    private static readonly int RebuildParallelism = ApplyParallelism(Math.Clamp(Environment.ProcessorCount / 2, 1, 8));

    // Packages whose assets are set up from .arkive files at once. Each package's own assets are still set up one
    // after another; different packages only read their own game package and write their own new working folders.
    // Setting up a mesh uses about one core, so one at a time left an 8-core PC at a seventh of its CPU.
    private static readonly int SetUpParallelism = ApplyParallelism(Math.Clamp(Environment.ProcessorCount / 2, 1, 8));

    // ARKIVE_APPLY_PARALLELISM=N caps both of the above, for timing Apply or for a PC short of memory.
    private static int ApplyParallelism(int fallback) =>
        int.TryParse(Environment.GetEnvironmentVariable("ARKIVE_APPLY_PARALLELISM"), out var cap) && cap > 0
            ? Math.Min(cap, 16)
            : fallback;

    public const string UtilitySetId = "apply-arkive-mods";
    private readonly ArkiveModApplyContext _context;
    private readonly ArkiveModMaterializationService _materializer;
    private readonly UnifiedPackageComposerService? _composer;
    private readonly string _rebuildUnavailable;

    /// <param name="composerUnavailableReason">Why <paramref name="composer"/> is null, shown when a rebuild is needed.</param>
    public ArkiveModApplyService(
        ArkiveModApplyContext context,
        ArkiveModMaterializationService materializer,
        UnifiedPackageComposerService? composer,
        string? composerUnavailableReason = null)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _materializer = materializer ?? throw new ArgumentNullException(nameof(materializer));
        _composer = composer;
        _rebuildUnavailable = "Package rebuilding is unavailable in this session: " +
            (composerUnavailableReason ?? "UModel or the texture pipeline is missing").TrimEnd('.') + ".";
    }

    public static async Task<IReadOnlyList<ArkiveModStatus>> DescribeAsync(
        ArkiveModLibrary library,
        ArkiveModLibraryManifest manifest,
        ArkiveModEditSnapshot snapshot,
        IReadOnlyDictionary<string, GuidedTexturePackageRevision?>? activeRevisionsByPhysicalName = null,
        CancellationToken cancellationToken = default,
        IReadOnlyCollection<string>? outsideChangedPackages = null,
        GameDataTarget? installedGameData = null,
        IReadOnlyList<OutfitLookEdit>? installedLooks = null,
        bool warningsInstalled = false,
        IReadOnlyDictionary<string, ArkiveModStatus>? previousSelection = null)
    {
        ArgumentNullException.ThrowIfNull(library);
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(snapshot);
        var resolution = ArkiveModConflictResolver.Resolve(manifest.Mods);
        var gameData = GameDataResolution.Resolve(manifest.Mods);
        var looks = OutfitLookResolution.Resolve(manifest.Mods);
        var statuses = new ArkiveModStatus[manifest.Mods.Count];
        // A full snapshot can require thousands of independent file reads. Limit concurrent reads
        // and keep each mod's results in manifest order. Indexed statuses are mostly in memory.
        if (snapshot.FromIndex || statuses.Length <= 1)
        {
            for (var i = 0; i < statuses.Length; i++)
                await DescribeModAsync(i, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await Parallel.ForEachAsync(Enumerable.Range(0, statuses.Length),
                new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cancellationToken },
                DescribeModAsync).ConfigureAwait(false);
        }
        return statuses;

        async ValueTask DescribeModAsync(int position, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var mod = manifest.Mods[position];
            // Only the Mods selection path supplies this cache. Reuse verified per-file facts
            // when both the binding and snapshot entry are identical; always recompute winners.
            var previous = previousSelection?.GetValueOrDefault(mod.ModId);
            var bindings = new Dictionary<string, ArkiveModAssetBinding>(mod.Bindings.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var item in mod.Bindings)
                bindings.TryAdd(item.AssetId, item); // BindingFor uses the first match.
            var revisions = new Dictionary<GuidedTexturePackageRevision, HashSet<string>>(ReferenceEqualityComparer.Instance);
            var assets = new List<ArkiveModAssetStatus>(mod.Manifest.Assets.Count);
            foreach (var asset in mod.Manifest.Assets)
            {
                token.ThrowIfCancellationRequested();
                bindings.TryGetValue(asset.AssetId, out var binding);
                var edit = binding is null ? null : snapshot.Find(binding.EditId);
                var setup = binding is null
                    ? ArkiveModSetupState.NotSetUp
                    : edit is null ? ArkiveModSetupState.EditMissing : ArkiveModSetupState.Ready;
                var modified = false;
                bool? inGame = null;
                if (previous != null && assets.Count < previous.Assets.Count &&
                    previous.Assets[assets.Count] is var old && ReferenceEquals(asset, old.Asset) &&
                    ReferenceEquals(edit, old.Edit) && ReferenceEquals(binding, old.Binding))
                {
                    modified = old.ModifiedLocally;
                    inGame = old.InGame;
                }
                else if (edit is not null)
                {
                    var (portable, built) = await ArkiveModAuthoringService.StatusHashesAsync(
                        edit, activeRevisionsByPhysicalName is not null, token).ConfigureAwait(false);
                    modified = ArkiveModAuthoringService.IsModified(portable, binding!);
                    if (activeRevisionsByPhysicalName is not null)
                    {
                        activeRevisionsByPhysicalName.TryGetValue(
                            ArkiveModFileService.PhysicalPackageKey(asset.Target.PhysicalPackageName), out var active);
                        inGame = ChangesNothing(edit) || active is not null && built is not null &&
                                 ContentOf(active).Contains(ContentKey(edit.EditId, built));
                    }
                }
                assets.Add(new ArkiveModAssetStatus(
                    asset, resolution.OutcomeFor(mod.ModId, asset.AssetId),
                    resolution.StrongestCompetitor(mod.ModId, asset.AssetId), binding, edit, setup, modified, inGame));
            }
            statuses[position] = new ArkiveModStatus(mod, !File.Exists(library.GetModFilePath(mod)), assets)
            {
                OutsideChange = outsideChangedPackages is not null && mod.Manifest.Assets.Any(asset =>
                    outsideChangedPackages.Contains(ArkiveModFileService.NormalizePhysicalPackageName(asset.Target.PhysicalPackageName),
                        StringComparer.OrdinalIgnoreCase)),
                GameData = mod.Manifest.GameData is null ? null
                    : gameData.StatusFor(mod.ModId, installedGameData ?? GameDataTarget.GameOwn),
                Looks = mod.Manifest.Looks is null ? null : looks.StatusFor(mod.ModId, installedLooks ?? []),
                WarningsInstalled = mod.Manifest.NightmareWarnings != null && warningsInstalled,
            };

            HashSet<string> ContentOf(GuidedTexturePackageRevision revision)
            {
                if (!revisions.TryGetValue(revision, out var content))
                    revisions.Add(revision, content = RevisionContent(revision));
                return content;
            }
        }
    }

    public async Task<ArkiveModApplyPlan> CheckUpdateAsync(CancellationToken cancellationToken = default)
    {
        using var verification = ArkiveModEditSnapshot.VerifyFiles();
        return await PlanAsync(null, null, cancellationToken, verify: true).ConfigureAwait(false);
    }

    public Task<ArkiveModApplyPlan> PlanAsync(CancellationToken cancellationToken = default) =>
        PlanAsync(null, null, cancellationToken);

    /// <summary>The plan for working files the caller has just read (<paramref name="snapshot"/>), so they are not read twice.</summary>
    public Task<ArkiveModApplyPlan> PlanAsync(ArkiveModEditSnapshot snapshot, CancellationToken cancellationToken = default) =>
        PlanAsync(null, snapshot, cancellationToken);

    /// <summary>
    /// The plan, also looking at <paramref name="alsoPackages"/>: packages a mod just taken out of the library changed
    /// (the Tweaks tab replaces its mod on every install). The plan otherwise only sees packages some mod names, so one
    /// only the removed mod changed would never be restored.
    /// </summary>
    public Task<ArkiveModApplyPlan> PlanAsync(IReadOnlyCollection<string> alsoPackages, CancellationToken cancellationToken = default) =>
        PlanAsync(null, null, cancellationToken, alsoPackages);

    public Task<ArkiveModApplyPlan> PreviewModAsync(string modId, CancellationToken cancellationToken = default) =>
        PlanAsync(modId, null, cancellationToken);

    private async Task<ArkiveModApplyPlan> PlanAsync(
        string? previewModId, ArkiveModEditSnapshot? knownSnapshot, CancellationToken cancellationToken,
        IReadOnlyCollection<string>? alsoPackages = null, bool verify = false)
    {
        var library = await _context.Library.LoadAsync(cancellationToken).ConfigureAwait(false);
        if (previewModId is not null)
        {
            if (library.Find(previewModId) is null) Refuse("APL021", "The mod is missing from the library.");
            library = library with
            { Mods = library.Mods.Select(mod => mod.ModId == previewModId ? mod with { Enabled = true } : mod).ToArray() };
        }
        // The plan decides what Apply writes, so it never works from the working-file index.
        var snapshot = knownSnapshot is { FromIndex: false }
            ? knownSnapshot
            : await ArkiveModEditSnapshot.LoadAsync(_context.Edits, cancellationToken).ConfigureAwait(false);
        var packages = await _context.Packages.LoadAsync(cancellationToken).ConfigureAwait(false);
        var resolution = ArkiveModConflictResolver.Resolve(library.Mods);
        var problems = new List<string>();
        var warnings = new List<string>();
        var needClientUpdate = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var targets = new List<ModRebaseTarget>();
        var unavailable = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var tie in resolution.BlockingTies)
            problems.Add(
                $"{tie.ObjectName} ({tie.PackageAlias}) is replaced by {string.Join(" and ", tie.Tied.Select(item => item.ModName))} " +
                $"at the same priority {tie.Tied[0].Priority}. Give one of them a higher priority.");
        foreach (var mod in library.Mods.Where(mod => mod.Enabled))
        {
            var path = _context.Library.GetModFilePath(mod);
            try
            {
                if (!File.Exists(path))
                    problems.Add($"{mod.Manifest.Name} is enabled but its .arkive file is missing from the mods folder.");
                else if (verify && !mod.FileSha256.Equals(
                             await ArkiveModEditSnapshot.HashFileCachedAsync(path, cancellationToken).ConfigureAwait(false),
                             StringComparison.OrdinalIgnoreCase))
                    problems.Add($"{mod.Manifest.Name}: the .arkive file changed. Refresh the library before applying.");
                else continue;
            }
            catch (Exception e) when (verify && IsOperational(e))
            {
                problems.Add($"{mod.Manifest.Name}: the .arkive file could not be verified. {e.Message}");
            }
            unavailable.Add(mod.ModId);
        }

        var gameDirectory = library.GamePackagesDirectory;
        var physicalNames = library.Mods
            .SelectMany(mod => mod.Manifest.Assets.Select(asset => asset.Target.PhysicalPackageName))
            .Concat(alsoPackages ?? [])
            .Select(name => ArkiveModFileService.NormalizePhysicalPackageName(name))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        // A newer mod version can drop the last reference to an installed package.
        foreach (var package in await _context.AdditionalDeploymentsAsync(packages, physicalNames, gameDirectory, cancellationToken)
                     .ConfigureAwait(false))
            physicalNames.Add(Path.GetFileName(package.Manifest.SourcePackagePath));
        var grouped = resolution.Targets.Where(t => t.Winner != null).ToLookup(t => t.Key.PhysicalPackageName);
        var byFile = packages.ToLookup(p => Path.GetFileName(p.Manifest.SourcePackagePath), StringComparer.OrdinalIgnoreCase);
        var aliases = library.Mods.SelectMany(m => m.Manifest.Assets).ToLookup(a =>
            ArkiveModFileService.NormalizePhysicalPackageName(a.Target.PhysicalPackageName), StringComparer.OrdinalIgnoreCase);
        var plans = new List<ArkiveModPackagePlan>(physicalNames.Count);
        foreach (var physical in physicalNames.Order(StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var key = ArkiveModFileService.PhysicalPackageKey(physical);
            var winners = grouped[key]
                .Select(target => (Mod: library.Find(target.Winner!.ModId)!, target.Winner.Asset))
                .ToArray();
            var project = FindPackageProject(physical, gameDirectory, byFile[physical].ToArray());
            var alias = project?.Manifest.PackageAlias ?? aliases[physical].FirstOrDefault()?.Target.PackageAlias;
            // A package only the caller named, which Arkive never set up: there is nothing of Arkive's to take out.
            if (alias is null) continue;
            var packagePath = project?.Manifest.SourcePackagePath ??
                              (gameDirectory is null
                                  ? winners.Select(item => item.Mod.BindingFor(item.Asset.AssetId)?.SourcePackagePath)
                                      .FirstOrDefault(path => path is not null)
                                  : Path.Combine(gameDirectory, physical));
            if (packagePath is null || !File.Exists(packagePath))
            {
                if (winners.Length == 0) continue;
                var message = packagePath is null
                    ? $"{physical} ({alias}) has not been located yet. Choose Lost Ark's EFGame\\ReleasePC\\Packages folder."
                    : $"{physical} ({alias}) was not found at {packagePath}.";
                problems.Add(message);
                plans.Add(new ArkiveModPackagePlan(physical, alias, packagePath, project?.Manifest.PackageProjectId,
                    ArkiveModPackageAction.Blocked, false, null, Contributors(winners, []), [], message));
                continue;
            }
            packagePath = Path.GetFullPath(packagePath);
            var tie = resolution.BlockingTies.FirstOrDefault(target => target.Key.PhysicalPackageName == key);
            if (tie is not null)
            {
                plans.Add(new ArkiveModPackagePlan(physical, alias, packagePath, project?.Manifest.PackageProjectId,
                    ArkiveModPackageAction.Blocked, false, null, Contributors(winners, []), [],
                    $"{tie.ObjectName} is tied between {string.Join(" and ", tie.Tied.Select(item => item.ModName))}."));
                continue;
            }

            try
            {
                // Routine previews reuse unchanged stamps. Explicit audits force a fresh read per file.
                var active = project is null
                    ? null
                    : await _context.FindActiveDeploymentAsync(project, cancellationToken, reuseKnownHashes: true)
                        .ConfigureAwait(false);
                var cleanPath = active is null ? packagePath : active.Value.Inspection.BackupPath;
                if (verify && active is { Inspection.BackupVerified: false })
                    throw new InvalidDataException("Original backup missing or changed. Review before repairing.");
                var cleanHash = active is null
                    ? await ArkiveModEditSnapshot.HashFileCachedAsync(packagePath, cancellationToken).ConfigureAwait(false)
                    : active.Value.Inspection.Bundle.RequiredSourcePackageSha256.ToUpperInvariant();

                var packageProblems = new List<string>();
                var setups = new List<ArkiveModPendingSetup>();
                var desired = new HashSet<string>(StringComparer.Ordinal);
                var contentKnown = true;
                var unchanged = 0;
                foreach (var (mod, asset) in winners)
                {
                    var binding = mod.BindingFor(asset.AssetId);
                    var local = binding is null ? null : snapshot.Find(binding.EditId);
                    if (binding is null || local is null)
                    {
                        setups.Add(new ArkiveModPendingSetup(mod.ModId, mod.Manifest.Name, asset, binding,
                            binding is null ? "Not set up on this computer yet." : "Its local working copy is missing."));
                        continue;
                    }
                    if (await ArkiveModAuthoringService.IsModifiedAsync(local, binding, cancellationToken)
                            .ConfigureAwait(false))
                    {
                        packageProblems.Add($"{mod.Manifest.Name}: {asset.DisplayName} has unsaved edits. Save the mod before applying.");
                        continue;
                    }
                    if (!ArkiveModEditSnapshot.SamePath(local.SourcePackagePath, packagePath) &&
                        !ArkiveModEditSnapshot.SamePath(local.SourcePackagePath, Path.Combine(_context.BackupRootDirectory, cleanHash, physical)))
                    {
                        setups.Add(new ArkiveModPendingSetup(mod.ModId, mod.Manifest.Name, asset, binding,
                            "The editing workspace used a clean backup; it will be prepared against the restored game package."));
                        continue;
                    }
                    var localSource = await ArkiveModEditSnapshot.GetSourcePackageSha256Async(local, cancellationToken)
                        .ConfigureAwait(false);
                    if (localSource is null || !localSource.Equals(cleanHash, StringComparison.OrdinalIgnoreCase))
                    {
                        if (await ArkiveModAuthoringService.IsModifiedAsync(local, binding, cancellationToken)
                                .ConfigureAwait(false))
                        {
                            packageProblems.Add(
                                $"{mod.Manifest.Name}: {asset.DisplayName} has local changes made for an older client. " +
                                "Save them to the .arkive file first, then apply again.");
                            continue;
                        }
                        var check = await _materializer.CheckTargetAsync(asset, cleanPath, cleanHash, cancellationToken)
                            .ConfigureAwait(false);
                        if (check.State == ArkiveModTargetState.Exact)
                            setups.Add(new ArkiveModPendingSetup(mod.ModId, mod.Manifest.Name, asset, binding,
                                "The client was updated but this asset is unchanged; it will be set up again automatically."));
                        else
                        {
                            if (check.State == ArkiveModTargetState.Changed)
                            {
                                needClientUpdate.Add(mod.ModId);
                                targets.Add(new(mod.ModId, physical));
                            }
                            packageProblems.Add(
                                $"{mod.Manifest.Name}: {asset.DisplayName} — {check.Message}" +
                                (check.State == ArkiveModTargetState.Changed
                                    ? " Select the mod and choose 'Update for this game version'."
                                    : string.Empty));
                        }
                        continue;
                    }
                    if (ChangesNothing(local))
                    {
                        unchanged++;
                        continue;
                    }
                    var content = await ArkiveModEditSnapshot.GetBuildContentSha256Async(local, cancellationToken)
                        .ConfigureAwait(false);
                    if (content is null) contentKnown = false;
                    else desired.Add(ContentKey(local.EditId, content));
                }

                var winnerKeys = winners.Select(item => ArkiveModTargetKey.From(item.Asset)).ToHashSet();
                var drafts = snapshot.DraftsFor(packagePath, library);
                foreach (var draft in drafts)
                {
                    if (winnerKeys.Contains(draft.TargetKey))
                    {
                        var winner = winners.First(item => ArkiveModTargetKey.From(item.Asset) == draft.TargetKey);
                        packageProblems.Add(
                            $"The checked draft '{draft.DisplayName}' and mod '{winner.Mod.Manifest.Name}' both replace " +
                            $"{draft.ObjectName}. Uncheck the draft or add it to a mod.");
                        continue;
                    }
                    if (ChangesNothing(draft))
                    {
                        unchanged++;
                        continue;
                    }
                    var content = await ArkiveModEditSnapshot.GetBuildContentSha256Async(draft, cancellationToken)
                        .ConfigureAwait(false);
                    if (content is null) contentKnown = false;
                    else desired.Add(ContentKey(draft.EditId, content));
                }
                foreach (var duplicate in drafts.GroupBy(draft => draft.TargetKey).Where(group => group.Count() > 1))
                    packageProblems.Add(
                        $"More than one checked draft replaces {duplicate.First().ObjectName} in {physical}. Keep one.");
                if (drafts.Count > 0)
                    warnings.Add($"{physical} also includes {drafts.Count:N0} checked draft edit(s) that belong to no mod.");

                // Mods set up from their .arkive files must start from the clean package they were made for. A package
                // this Arkive never changed but whose target objects differ was changed elsewhere; building on it would
                // keep those changes and later back them up as the "original".
                if (active is null || verify)
                {
                    foreach (var setup in setups.Where(setup =>
                                 verify || !setup.Asset.Target.SourcePackageSha256.Equals(cleanHash, StringComparison.OrdinalIgnoreCase)))
                    {
                        var check = await _materializer.CheckTargetAsync(setup.Asset, cleanPath, cleanHash, cancellationToken)
                            .ConfigureAwait(false);
                        if (check.State == ArkiveModTargetState.Exact) continue;
                        packageProblems.Add(OutsideChangeMessage(physical, alias, setup.ModName, setup.Asset.Target.ObjectName));
                    }
                }

                var contributors = Contributors(winners, drafts);
                if (packageProblems.Count > 0)
                {
                    problems.AddRange(packageProblems);
                    plans.Add(new ArkiveModPackagePlan(physical, alias, packagePath, project?.Manifest.PackageProjectId,
                        ArkiveModPackageAction.Blocked, false, active?.Revision.ModBundleManifestPath, contributors, setups,
                        packageProblems[0]));
                    continue;
                }

                ArkiveModPackageAction action;
                string reason;
                var restoreFirst = false;
                if (winners.Length + drafts.Count == unchanged && setups.Count == 0)
                {
                    action = active is null ? ArkiveModPackageAction.None : ArkiveModPackageAction.Restore;
                    reason = unchanged > 0
                        ? active is null
                            ? "The enabled mods leave every asset in this package as the game has it."
                            : "The enabled mods leave every asset here as the game has it; the original package will be restored."
                        : active is null
                            ? "No enabled mod replaces assets in this package."
                            : "No enabled mod replaces assets here any more; the original package will be restored.";
                }
                else if (setups.Count > 0 || !contentKnown)
                {
                    action = ArkiveModPackageAction.Rebuild;
                    restoreFirst = active is not null;
                    reason = setups.Count > 0
                        ? $"{setups.Count:N0} mod asset(s) must be set up from their .arkive file."
                        : "A checked asset has no verified build content yet.";
                }
                else if (active is not null)
                {
                    var activeMatches = RevisionContent(active.Value.Revision).SetEquals(desired) &&
                                        active.Value.Revision.SourcePackageSha256.Equals(
                                            cleanHash, StringComparison.OrdinalIgnoreCase);
                    action = activeMatches ? ArkiveModPackageAction.None : ArkiveModPackageAction.Rebuild;
                    restoreFirst = !activeMatches;
                    reason = activeMatches
                        ? "The installed package already contains exactly these mod assets."
                        : "The installed package differs from the enabled mods and priorities.";
                }
                else
                {
                    var latest = Latest(project);
                    var reusable = latest is not null && File.Exists(latest.ModBundleManifestPath) &&
                                   File.Exists(latest.PayloadPath) &&
                                   !latest.PreviewOnly &&
                                   (!latest.ContainsVariableSizeMeshReplacements || latest.VariableSizeDeploymentApproved) &&
                                   latest.SourcePackageSha256.Equals(cleanHash, StringComparison.OrdinalIgnoreCase) &&
                                   RevisionContent(latest).SetEquals(desired);
                    action = reusable ? ArkiveModPackageAction.Install : ArkiveModPackageAction.Rebuild;
                    reason = reusable
                        ? "The latest verified build already matches; it only needs to be installed."
                        : "The package must be rebuilt from the clean client with the winning mod assets.";
                }
                plans.Add(new ArkiveModPackagePlan(physical, alias, packagePath, project?.Manifest.PackageProjectId,
                    action, restoreFirst, active?.Revision.ModBundleManifestPath, contributors, setups, reason)
                {
                    Original = cleanPath,
                    PreviousHash = active?.Revision.PayloadSha256 ?? cleanHash,
                    VerifiedSource = verify ? await ArkiveModEditSnapshot.HashFileCachedAsync(packagePath, cancellationToken).ConfigureAwait(false) : null,
                    ContentFingerprint = cleanHash + ":" + string.Join(",", desired.Order(StringComparer.Ordinal)) + ":" +
                        string.Join(",", setups.Select(setup => ArkiveModFileService.ComputeContentSha256(setup.Asset))
                            .Order(StringComparer.Ordinal)),
                });
            }
            catch (Exception e) when (verify && IsOperational(e))
            {
                var reason = $"{alias}: verification failed. {e.Message}";
                problems.Add(reason);
                plans.Add(new(physical, alias, packagePath, project?.Manifest.PackageProjectId,
                    ArkiveModPackageAction.Blocked, false, null, Contributors(winners, []), [], reason));
            }
        }

        if (plans.Any(plan => plan.Action == ArkiveModPackageAction.Rebuild) && _composer is null)
            problems.Add(_rebuildUnavailable);
        async Task Archive(string name, Func<ArkiveModLibraryEntry, bool> uses, Func<HashSet<string>, Task<ArkiveModPackagePlan?>> inspect)
        {
            var changed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            ArkiveModPackagePlan? package;
            try
            {
                package = await inspect(changed).ConfigureAwait(false);
                if (verify && package is { Action: ArkiveModPackageAction.Rebuild, SourcePackagePath: { } path })
                    package = package with
                    {
                        VerifiedSource = await ArkiveModEditSnapshot.HashFileCachedAsync(path, cancellationToken).ConfigureAwait(false)
                    };
            }
            catch (Exception e) when (verify && IsOperational(e))
            {
                var reason = $"{name}: verification failed. {e.Message}";
                problems.Add(reason);
                package = new(name, name, null, null, ArkiveModPackageAction.Blocked, false, null, [], [], reason);
            }
            if (package == null) return;
            // When validation failed before resolution there are no winner IDs to attribute.
            if (package.Action == ArkiveModPackageAction.Blocked && package.Contributors.Count == 0)
                package = package with { Contributors = library.Mods.Where(m => m.Enabled && uses(m))
                    .Select(m => new ArkiveModPackageContributor(m.ModId, m.Manifest.Name, m.Priority, name, null, name, false)).ToArray() };
            plans.Add(package);
            needClientUpdate.UnionWith(changed);
            targets.AddRange(changed.Select(id => new ModRebaseTarget(id, name)));
        }
        await Archive(GameDataPackageName, m => m.Manifest.GameData != null,
            changed => PlanGameDataAsync(library, problems, changed, cancellationToken)).ConfigureAwait(false);
        await Archive(LooksPackageName, m => m.Manifest.Looks != null,
            changed => Task.FromResult(PlanLooks(library, problems, changed, cancellationToken))).ConfigureAwait(false);
        var warningMods = library.Mods.Where(m => m.Enabled && m.Manifest.NightmareWarnings != null).ToArray();
        await Archive(WarningPackageName, m => m.Manifest.NightmareWarnings != null, _ =>
        {
            var archive = _context.WarningsFor(library);
            var problem = warningMods.Length > 1 ? "Enable only one mod that changes data3.lpk at a time."
                : warningMods.Any(m => !NightmareWarningArchive.Supports(m.Manifest.NightmareWarnings!)) ? "Unsupported data3.lpk changes."
                : archive == null && warningMods.Length > 0 ? "Choose the game's Packages folder before modifying data3.lpk." : null;
            var warningPlan = problem == null ? archive?.Plan(warningMods.FirstOrDefault()) :
                new ArkiveModPackagePlan(WarningPackageName, "Action archive", null, null, ArkiveModPackageAction.Blocked, false, null, [], [], problem);
            if (warningPlan?.Action == ArkiveModPackageAction.Blocked) problems.Add(warningPlan.Reason);
            return Task.FromResult(warningPlan);
        }).ConfigureAwait(false);
        return new ArkiveModApplyPlan(resolution, plans, problems.Distinct().ToArray(), warnings)
        {
            ModsNeedingClientUpdate = needClientUpdate,
            RebaseTargets = targets.Distinct().ToArray(),
            UnavailableMods = unavailable,
            RebuildUnavailable = _composer is null,
        };
    }

    /// <summary>The name the plan gives the game's table archive, beside the packages it changes.</summary>
    public const string GameDataPackageName = "data2.lpk";
    public const string WarningPackageName = "data3.lpk";

    // data2.lpk joins the plan as one more "package" whenever a mod changes game tables or Arkive's changes are installed.
    private async Task<ArkiveModPackagePlan?> PlanGameDataAsync(
        ArkiveModLibraryManifest library, List<string> problems, HashSet<string> needClientUpdate, CancellationToken cancellationToken)
    {
        var wanted = library.Mods.Any(mod => mod.Enabled && mod.Manifest.GameData is not null);
        if (_context.GameDataFor(library) is not { } service)
        {
            if (!wanted) return null;
            const string message = "Mods change game tables, but Lost Ark's EFGame folder (the one holding data2.lpk) is not known yet. Choose the game's Packages folder.";
            problems.Add(message);
            return new ArkiveModPackagePlan(GameDataPackageName, "Game tables", null, null, ArkiveModPackageAction.Blocked, false, null, [], [], message);
        }
        if (!wanted && service.Archive.Current().Edits.Count == 0) return null;
        if (ArkiveModEditSnapshot.VerifyingFiles && service.Archive.LoadState() is { } state &&
            state.Entries.Any(entry => !File.Exists(entry.BackupPath)))
            throw new InvalidDataException("An original database backup is missing. Review the game files before repairing.");
        var plan = await service.PlanAsync(library.Mods, cancellationToken).ConfigureAwait(false);
        problems.AddRange(plan.Problems);
        needClientUpdate.UnionWith(plan.ModsNeedingUpdate);
        var contributors = plan.Resolution.Cells
            .SelectMany(cell => cell.Tied ? new[] { cell.Winner }.Concat(cell.Others.Where(o => o.Mod.Priority == cell.Winner.Mod.Priority)) : [cell.Winner])
            .GroupBy(cell => cell.Mod.ModId, StringComparer.OrdinalIgnoreCase)
            .Select(group => new ArkiveModPackageContributor(group.First().Mod.ModId, group.First().Mod.Manifest.Name,
                group.First().Mod.Priority, "Game tables", null,
                group.Count() == 1 ? $"{group.First().Edit.Table}.{group.First().Edit.Column}" : $"{group.Count():N0} table cells",
                false))
            .ToArray();
        var action = plan.Problems.Count > 0 ? ArkiveModPackageAction.Blocked
            : !plan.Changes ? ArkiveModPackageAction.None
            : plan.Restores ? ArkiveModPackageAction.Restore
            : ArkiveModPackageAction.Rebuild;
        var reason = action switch
        {
            ArkiveModPackageAction.Blocked => plan.Problems[0],
            ArkiveModPackageAction.None => plan.Target.Edits.Count == 0
                ? "No enabled mod changes game tables."
                : "data2.lpk already holds exactly these table changes.",
            ArkiveModPackageAction.Restore => "No enabled mod changes game tables any more; the game's own tables will be put back.",
            _ => $"{plan.Target.Edits.Count:N0} table cell(s) will be written into data2.lpk from the game's own tables.",
        };
        return new ArkiveModPackagePlan(GameDataPackageName, "Game tables", service.Archive.ArchivePath, null, action, false, null,
            contributors, [], reason)
        {
            TargetEntryCount = plan.Target.Edits.Count,
            ContentFingerprint = string.Join(",", plan.Target.Edits.Select(edit => edit.CellKey + "=" + GameDataValues.Describe(edit.Value))),
        };
    }

    /// <summary>The name the plan gives the game's item look archive, beside the packages it changes.</summary>
    public const string LooksPackageName = "data4.lpk";

    // data4.lpk joins the plan like data2.lpk, whenever a mod changes item looks or Arkive's changes are installed.
    private ArkiveModPackagePlan? PlanLooks(
        ArkiveModLibraryManifest library, List<string> problems, HashSet<string> needClientUpdate, CancellationToken cancellationToken)
    {
        var wanted = library.Mods.Any(mod => mod.Enabled && mod.Manifest.Looks is not null);
        if (_context.LooksFor(library) is not { } service)
        {
            if (!wanted) return null;
            const string message = "Mods change item looks, but Lost Ark's EFGame folder (the one holding data4.lpk) is not known yet. Choose the game's Packages folder.";
            problems.Add(message);
            return new ArkiveModPackagePlan(LooksPackageName, "Item looks", null, null, ArkiveModPackageAction.Blocked, false, null, [], [], message);
        }
        if (!wanted && service.Archive.Current().Count == 0) return null;
        if (ArkiveModEditSnapshot.VerifyingFiles && service.Archive.LoadState() is { } state &&
            (!File.Exists(state.BackupPath) || !ArkiveModEditSnapshot.HashFileCachedAsync(state.BackupPath, cancellationToken)
                .GetAwaiter().GetResult().Equals(state.OriginalSha256, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("The original item look backup is missing or changed. Review the game files before repairing.");
        var plan = service.Plan(library.Mods, cancellationToken);
        problems.AddRange(plan.Problems);
        needClientUpdate.UnionWith(plan.ModsNeedingUpdate);
        var contributors = plan.Resolution.Looks
            .SelectMany(look => look.Tied ? new[] { look.Winner }.Concat(look.Others.Where(o => o.Mod.Priority == look.Winner.Mod.Priority)) : [look.Winner])
            .GroupBy(look => look.Mod.ModId, StringComparer.OrdinalIgnoreCase)
            .Select(group => new ArkiveModPackageContributor(group.First().Mod.ModId, group.First().Mod.Manifest.Name,
                group.First().Mod.Priority, "Item looks", null, $"{group.Count():N0} item look(s)", false))
            .ToArray();
        var action = plan.Problems.Count > 0 ? ArkiveModPackageAction.Blocked
            : !plan.Changes ? ArkiveModPackageAction.None
            : plan.Restores ? ArkiveModPackageAction.Restore
            : ArkiveModPackageAction.Rebuild;
        var reason = action switch
        {
            ArkiveModPackageAction.Blocked => plan.Problems[0],
            ArkiveModPackageAction.None => plan.Target.Count == 0
                ? "No enabled mod changes item looks."
                : "data4.lpk already holds exactly these item look changes.",
            ArkiveModPackageAction.Restore => "No enabled mod changes item looks any more; the game's own looks will be put back.",
            _ => $"{plan.Resolution.Looks.Count:N0} item look(s) will be written into data4.lpk from the game's own looks.",
        };
        return new ArkiveModPackagePlan(LooksPackageName, "Item looks", service.Archive.ArchivePath, null, action, false, null,
            contributors, [], reason)
        {
            TargetEntryCount = plan.Resolution.Looks.Count,
            ContentFingerprint = string.Join(",", plan.Target.OrderBy(edit => edit.Key, StringComparer.Ordinal)
                .Select(edit => $"{edit.Key}={edit.Material}|{edit.DyeMaterial}")),
        };
    }

    public bool RecoveryPending => ApplyTransaction.Pending(_context);

    public async Task RecoverAsync(CancellationToken cancellationToken = default)
    {
        var library = await _context.Library.LoadAsync(cancellationToken).ConfigureAwait(false);
        using var tx = new ApplyTransaction(_context, library.GamePackagesDirectory ??
            throw new InvalidOperationException("Choose the original game folder before recovering."), recover: true);
        tx.Recover();
    }

    public Task<ArkiveModApplyResult> ApplyAsync(
        string? expectedPlanFingerprint = null,
        IProgress<ArkiveModApplyProgress>? progress = null,
        CancellationToken cancellationToken = default,
        IReadOnlyCollection<string>? alsoPackages = null) =>
        ApplyCoreAsync(expectedPlanFingerprint, progress, cancellationToken, alsoPackages, repair: false);

    private async Task<ArkiveModApplyResult> ApplyCoreAsync(string? expectedPlanFingerprint,
        IProgress<ArkiveModApplyProgress>? progress, CancellationToken cancellationToken,
        IReadOnlyCollection<string>? alsoPackages, bool repair)
    {
        var watch = Stopwatch.StartNew();
        var timings = new ArkiveModApplyTimings();
        var errorDetails = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var timingScope = timings.Begin();
        // Each mesh's GLBs are read several times while its package rebuilds; reuse identical reads within this Apply.
        using var glbReads = SkeletalMeshGlbReadCache.Begin(RebuildParallelism * 4);
        ArkiveModApplyPlan plan;
        using (timings.Start("plan"))
            plan = repair ? CompatibleRepairs(await CheckUpdateAsync(cancellationToken).ConfigureAwait(false))
                : await PlanAsync(null, null, cancellationToken, alsoPackages).ConfigureAwait(false);
        if (expectedPlanFingerprint is not null &&
            !expectedPlanFingerprint.Equals(plan.Fingerprint, StringComparison.Ordinal))
            Refuse("APL001", "The mod library or game files changed since the plan was reviewed. Review it again.");
        if (!plan.CanApply) Refuse("APL002", plan.Summary);
        if (repair && !plan.HasChanges) Refuse("APL002", "No compatible repairs remain. Check again.");
        var outcomes = new Dictionary<string, ArkiveModPackageOutcome>(StringComparer.OrdinalIgnoreCase);
        var tables = plan.Packages.FirstOrDefault(package => package.PhysicalPackageName == GameDataPackageName &&
                                                             package.Action != ArkiveModPackageAction.None);
        var looks = plan.Packages.FirstOrDefault(package => package.PhysicalPackageName == LooksPackageName &&
                                                            package.Action != ArkiveModPackageAction.None);
        var warnings = plan.Packages.FirstOrDefault(package => package.PhysicalPackageName == WarningPackageName &&
                                                               package.Action != ArkiveModPackageAction.None);
        var changing = plan.Packages.Where(package => package.Action != ArkiveModPackageAction.None && package != tables && package != looks && package != warnings)
            .ToArray();
        var totalSteps = Math.Max(1,
            changing.Count(package => package.RestoreFirst || package.Action == ArkiveModPackageAction.Restore) +
            changing.Sum(package => package.Setups.Count) +
            changing.Count(package => package.Action == ArkiveModPackageAction.Rebuild) + (tables is null ? 0 : 1) + (looks is null ? 0 : 1) +
            (warnings is null ? 0 : 1) + 3);
        var step = 0;
        void Report(ArkiveModApplyStage stage, string package, string message) =>
            progress?.Report(new ArkiveModApplyProgress(Interlocked.Increment(ref step), totalSteps, package, message) { Stage = stage });

        var restored = 0;
        var library = await _context.Library.LoadAsync(cancellationToken).ConfigureAwait(false);
        using var tx = new ApplyTransaction(_context, library.GamePackagesDirectory ??
            Path.GetDirectoryName(changing.FirstOrDefault()?.SourcePackagePath) ?? _context.InstallationStateRoot);
        var setUp = 0;
        var setUps = new SetUpBatch();
        var phase = timings.Start("set-up-from-arkive");
        try
        {
            // Packages are set up a few at a time, each package's assets in order. A failed asset stops only its own
            // package, as before; every working copy made is bound to its mod in the finally block below. Some
            // working folders are named after the package alias and object (material and static mesh
            // reconnaissance), so packages that share an alias are set up one after another in the same worker.
            var setUpPackages = changing.Where(package => package.Setups.Count > 0 &&
                                                          !outcomes.ContainsKey(package.PhysicalPackageName)).ToArray();
            var sameAlias = setUpPackages.GroupBy(package => package.PackageAlias, StringComparer.OrdinalIgnoreCase)
                .Select(group => group.ToArray()).ToArray();
            var failures = new System.Collections.Concurrent.ConcurrentBag<ArkiveModPackageOutcome>();
            await Parallel.ForEachAsync(sameAlias,
                new ParallelOptions { MaxDegreeOfParallelism = SetUpParallelism, CancellationToken = cancellationToken },
                async (group, token) =>
                {
                    foreach (var package in group)
                    foreach (var pending in package.Setups)
                    {
                        token.ThrowIfCancellationRequested();
                        Report(ArkiveModApplyStage.Setup, package.PhysicalPackageName, $"Setting up {pending.Asset.DisplayName} from {pending.ModName}...");
                        try
                        {
                            var mod = library.Find(pending.ModId) ??
                                      throw new ArkiveModRefusalException("APL021", $"Mod {pending.ModId} is not in the library.");
                            await SetUpAssetAsync(mod, pending.Asset, package.Original!,
                                allowChangedSource: false, setUps, token).ConfigureAwait(false);
                            Interlocked.Increment(ref setUp);
                        }
                        catch (Exception exception) when (IsOperational(exception))
                        {
                            errorDetails.Enqueue($"{package.PhysicalPackageName}: setting up {pending.Asset.DisplayName} failed: {exception}");
                            failures.Add(new ArkiveModPackageOutcome(
                                package.PhysicalPackageName, package.Action, false,
                                $"{pending.ModName}: {pending.Asset.DisplayName} could not be set up: {exception.Message}"));
                            break;
                        }
                    }
                }).ConfigureAwait(false);
            foreach (var failure in failures) outcomes[failure.PhysicalPackageName] = failure;
        }
        finally
        {
            await SaveSetUpsAsync(setUps).ConfigureAwait(false);
            phase.Dispose();
        }

        Report(ArkiveModApplyStage.Priorities, "Mods", "Applying priorities to the package selections...");
        ArkiveModEditSnapshot selected;
        using (timings.Start("apply-priorities"))
            selected = (await ArkiveModSelectionService.SynchronizeWithSnapshotAsync(
                _context.Library, _context.Edits, cancellationToken).ConfigureAwait(false)).Snapshot;

        var rebuilt = 0;
        var installable = new List<GuidedTexturePackageEntry>();
        var projects = await _context.Packages.LoadAsync(cancellationToken).ConfigureAwait(false);
        // Packages are rebuilt a few at a time: each build reads only its own clean package and writes only its own
        // revision folder, and nothing is installed until every build has finished and been verified. The builds are
        // byte-identical to one-at-a-time builds; the gain is the stages that use a single core.
        var waiting = changing.Where(package => !outcomes.ContainsKey(package.PhysicalPackageName)).ToArray();
        var rebuilds = waiting.Where(package => package.Action == ArkiveModPackageAction.Rebuild).ToArray();
        var builds = new (GuidedTexturePackageEntry? Package, string? Error, Exception? Failure)[rebuilds.Length];
        // Every build reads the working files as the priorities pass just left them, so they are read once for all.
        // Builds with textures keep to their own, smaller limit: Crunch fills every core for each of them.
        using var textureBuilds = new SemaphoreSlim(Math.Min(TextureRebuildParallelism, RebuildParallelism));
        using (timings.Start("rebuild-packages"))
            await Parallel.ForEachAsync(Enumerable.Range(0, rebuilds.Length),
                new ParallelOptions { MaxDegreeOfParallelism = RebuildParallelism, CancellationToken = cancellationToken },
                async (index, token) =>
                {
                    var textured = rebuilds[index].Contributors.Any(item => item.Kind is UnifiedPackageAssetKind.Texture2D or null);
                    if (textured) await textureBuilds.WaitAsync(token).ConfigureAwait(false);
                    try
                    {
                        Report(ArkiveModApplyStage.Rebuilding, rebuilds[index].PhysicalPackageName, "Rebuilding the package from the clean client...");
                        builds[index] = await RebuildAsync(rebuilds[index], selected, projects, token).ConfigureAwait(false);
                        if (builds[index].Failure is { } failure)
                            errorDetails.Enqueue($"{rebuilds[index].PhysicalPackageName}: rebuild failed: {failure}");
                        // A file another program holds for a moment (a virus scan of a file just written, say) fails a
                        // rebuild with an access error. Nothing is installed until every rebuild is done, and a rebuild
                        // starts again from the clean client in a new folder, so one more try is safe.
                        if (builds[index].Failure is IOException or UnauthorizedAccessException)
                        {
                            await Task.Delay(TimeSpan.FromSeconds(1), token).ConfigureAwait(false);
                            progress?.Report(new ArkiveModApplyProgress(Volatile.Read(ref step), totalSteps,
                                rebuilds[index].PhysicalPackageName, "Rebuilding the package again after a file access error...")
                            { Stage = ArkiveModApplyStage.Rebuilding });
                            builds[index] = await RebuildAsync(rebuilds[index], selected, projects, token).ConfigureAwait(false);
                            errorDetails.Enqueue(builds[index].Failure is { } again
                                ? $"{rebuilds[index].PhysicalPackageName}: second rebuild also failed: {again}"
                                : $"{rebuilds[index].PhysicalPackageName}: second rebuild succeeded.");
                        }
                    }
                    finally
                    {
                        if (textured) textureBuilds.Release();
                    }
                }).ConfigureAwait(false);
        foreach (var package in waiting)
        {
            if (package.Action == ArkiveModPackageAction.Install)
            {
                installable.Add(projects.First(item => item.Manifest.PackageProjectId.Equals(
                    package.PackageProjectId, StringComparison.OrdinalIgnoreCase)));
                continue;
            }
            if (package.Action != ArkiveModPackageAction.Rebuild) continue;
            var built = builds[Array.IndexOf(rebuilds, package)];
            if (built.Error is not null)
            {
                outcomes[package.PhysicalPackageName] = new ArkiveModPackageOutcome(
                    package.PhysicalPackageName, package.Action, false, $"Rebuild failed: {built.Error}");
                continue;
            }
            if (built.Package is null)
            {
                outcomes[package.PhysicalPackageName] = new ArkiveModPackageOutcome(
                    package.PhysicalPackageName, package.Action, true,
                    "Left as the game has it: the enabled mods change nothing in this package.");
                continue;
            }
            if (!projects.Any(p => p.Manifest.PackageProjectId == built.Package.Manifest.PackageProjectId &&
                p.Manifest.Revisions.Any(r => r.RevisionId == built.Package.Manifest.LatestRevisionId))) rebuilt++;
            installable.Add(built.Package!);
            outcomes[package.PhysicalPackageName] = new ArkiveModPackageOutcome(
                package.PhysicalPackageName, package.Action, true, "Rebuilt; awaiting installation.",
                built.Package!.Manifest.LatestRevisionId) { Finalised = false };
        }

        var installed = 0;
        bool Failed() => outcomes.Values.Any(o => !o.Succeeded);
        if (!Failed())
        {
            using var prepare = Arkive.Core.GameData.ArchiveCommit.Prepare(tx);
            if (tables is not null)
            {
                using var tablesTiming = timings.Start("game-tables");
                Report(ArkiveModApplyStage.Tables, GameDataPackageName, tables.Action == ArkiveModPackageAction.Restore
                    ? "Putting back the game's own tables..."
                    : "Writing the table changes into data2.lpk...");
                try
                {
                    var service = _context.GameDataFor(library) ?? throw new ArkiveModRefusalException("APL030", "The game's data2.lpk is not known.");
                    var current = await service.PlanAsync(library.Mods, cancellationToken).ConfigureAwait(false);
                    if (current.Problems.Count > 0) Refuse("APL032", current.Problems[0]);
                    var written = await service.ApplyAsync(current, cancellationToken).ConfigureAwait(false);
                    outcomes[GameDataPackageName] = new ArkiveModPackageOutcome(GameDataPackageName, tables.Action, true,
                        tables.Action == ArkiveModPackageAction.Restore
                            ? "The game's own tables were put back."
                            : $"{written.Cells:N0} table cell(s) written and read back.");
                    if (tables.Action == ArkiveModPackageAction.Restore) restored++;
                }
                catch (Exception exception) when (IsOperational(exception))
                {
                    outcomes[GameDataPackageName] = new ArkiveModPackageOutcome(GameDataPackageName, tables.Action, false,
                        $"Could not finish data2.lpk. Review the plan before retrying: {exception.Message}");
                }
            }
            if (looks is not null)
            {
                using var looksTiming = timings.Start("item-looks");
                Report(ArkiveModApplyStage.Looks, LooksPackageName, looks.Action == ArkiveModPackageAction.Restore
                    ? "Putting back the game's own item looks..."
                    : "Writing the item look changes into data4.lpk...");
                try
                {
                    // A look names the materials of the mesh its mod installs: with a package left as it was, the game's
                    // own mesh would be drawn with the mod's materials, so the looks wait for every package to be in.
                    if (looks.Action != ArkiveModPackageAction.Restore && outcomes.Values.FirstOrDefault(outcome =>
                            !outcome.Succeeded && outcome.PhysicalPackageName != GameDataPackageName) is { } failed)
                        Refuse("APL033", $"{failed.PhysicalPackageName} was not installed.");
                    var service = _context.LooksFor(library) ?? throw new ArkiveModRefusalException("APL030", "The game's data4.lpk is not known.");
                    var current = service.Plan(library.Mods, cancellationToken);
                    if (current.Problems.Count > 0) Refuse("APL032", current.Problems[0]);
                    await service.ApplyAsync(current, cancellationToken).ConfigureAwait(false);
                    outcomes[LooksPackageName] = new ArkiveModPackageOutcome(LooksPackageName, looks.Action, true,
                        looks.Action == ArkiveModPackageAction.Restore
                            ? "The game's own item looks were put back."
                            : $"{current.Resolution.Looks.Count:N0} item look(s) written and read back.");
                    if (looks.Action == ArkiveModPackageAction.Restore) restored++;
                }
                catch (Exception exception) when (IsOperational(exception))
                {
                    outcomes[LooksPackageName] = new ArkiveModPackageOutcome(LooksPackageName, looks.Action, false,
                        $"Could not finish data4.lpk. Review the plan before retrying: {exception.Message}");
                }
            }
            if (warnings != null)
            {
                var restore = warnings.Action == ArkiveModPackageAction.Restore;
                Report(ArkiveModApplyStage.Warnings, WarningPackageName, warnings.Reason);
                try
                {
                    var archive = _context.WarningsFor(library) ?? throw new InvalidDataException("Missing game directory.");
                    await archive.WriteAsync(restore, warnings.ContentFingerprint, cancellationToken).ConfigureAwait(false);
                    outcomes[WarningPackageName] = new(WarningPackageName, warnings.Action, true,
                        restore ? "Original data3.lpk restored." : "Changes to data3.lpk written and verified.") { Verified = true };
                    if (restore) restored++;
                }
                catch (Exception exception) when (IsOperational(exception))
                {
                    outcomes[WarningPackageName] = new(WarningPackageName, warnings.Action, false, exception.Message);
                }
            }
        }
        if (!Failed())
        {
            using (timings.Start("prepare-recovery"))
                await tx.ArmAsync(changing, installable, cancellationToken).ConfigureAwait(false);
            using var restoreTiming = timings.Start("commit-packages");
            foreach (var package in changing.Where(package =>
                         package.RestoreFirst || package.Action == ArkiveModPackageAction.Restore))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (package.PackageProjectId is { } id && tx.Replacements.ContainsKey(id))
                    continue;
                Report(ArkiveModApplyStage.Restoring, package.PhysicalPackageName, "Restoring the verified original package...");
                try
                {
                    await _context.Deployment.RestoreAsync(
                            _context.DeploymentRequest(package.ActiveBundleManifestPath!), cancellationToken)
                        .ConfigureAwait(false);
                    restored++;
                    if (package.Action == ArkiveModPackageAction.Restore)
                        outcomes[package.PhysicalPackageName] = new ArkiveModPackageOutcome(
                            package.PhysicalPackageName, package.Action, true, "Original package restored.");

                }
                catch (Exception exception) when (IsOperational(exception))
                {
                    outcomes[package.PhysicalPackageName] = new ArkiveModPackageOutcome(
                        package.PhysicalPackageName, package.Action, false, $"Restore failed: {exception.Message}");
                }
            }
            if (installable.Count > 0 && !Failed())
            {
                Report(ArkiveModApplyStage.Installing, "Mods", $"Installing {installable.Count:N0} package(s) as one transaction...");
                using var installTiming = timings.Start("install");
                try
                {
                    var set = await _context.ModSets.UpsertUtilitySetAsync(
                        UtilitySetId, "Apply Arkive mods", installable, cancellationToken).ConfigureAwait(false);
                    var service = new ArkiveModSetService(_context.ModSets, _context.Packages, _context.Deployment);
                    var request = new ModSetDeploymentRequest(
                        set.ManifestPath, Path.GetFullPath(_context.BackupRootDirectory),
                        Path.GetFullPath(_context.InstallationStateRoot))
                    {
                        ReviewedBuilds = installable.ToDictionary(p => p.Manifest.PackageProjectId, p => p.Manifest.LatestRevisionId!),
                        Replacements = tx.Replacements,
                    };
                    await service.InstallAsync(request, cancellationToken).ConfigureAwait(false);
                    installed = installable.Count;
                    RecordInstallOutcomes(true, "Installed and verified.");
                }
                catch (Exception exception) when (IsOperational(exception))
                {
                    RecordInstallOutcomes(false, $"Package installation failed. Check the deployment status before retrying: {exception.Message}");
                }
            }
            if (!Failed())
            {
                tx.PublishArchives(cancellationToken);
                tx.Complete();
            }
        }
        if (Failed())
        {
            restored = installed = 0;
            foreach (var p in plan.Packages.Where(p => p.Action != ArkiveModPackageAction.None))
            {
                var reason = outcomes.GetValueOrDefault(p.PhysicalPackageName) is { Succeeded: false } failed
                    ? failed.Message + " " : "";
                outcomes[p.PhysicalPackageName] = new(p.PhysicalPackageName, p.Action, false,
                    reason + "Apply cancelled; previous game files retained.");
            }
        }
        // Priorities, install and finish are the three fixed steps; install is skipped when nothing was rebuilt.
        step = totalSteps - 1;
        Report(ArkiveModApplyStage.Finishing, "Mods", "Apply finished.");
        watch.Stop();

        void RecordInstallOutcomes(bool succeeded, string message)
        {
            foreach (var package in installable)
            {
                var physical = Path.GetFileName(package.Manifest.SourcePackagePath);
                var action = changing.First(item => item.PhysicalPackageName.Equals(
                    physical, StringComparison.OrdinalIgnoreCase)).Action;
                outcomes[physical] = new ArkiveModPackageOutcome(
                    physical, action, succeeded, message, succeeded ? package.Manifest.LatestRevisionId : null)
                { Verified = succeeded };
            }
        }
        return new ArkiveModApplyResult(
            plan,
            plan.Packages.Where(package => package.Action != ArkiveModPackageAction.None).Select(package => outcomes.GetValueOrDefault(package.PhysicalPackageName) ??
                                       new ArkiveModPackageOutcome(package.PhysicalPackageName, package.Action, true,
                                           "No final outcome reported.") { Finalised = false }).ToArray(),
            setUp, rebuilt, installed, restored, watch.Elapsed)
        {
            Timings = timings.Describe(),
            ErrorDetails = errorDetails.ToArray(),
        };
    }

    public async Task<string> ResolveCleanPackageAsync(
        string packagePath, CancellationToken cancellationToken = default)
    {
        var packages = await _context.Packages.LoadAsync(cancellationToken).ConfigureAwait(false);
        var project = packages.FirstOrDefault(package =>
            ArkiveModEditSnapshot.SamePath(package.Manifest.SourcePackagePath, packagePath));
        return await ResolveCleanSourceAsync(packagePath, project, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>One project listing for one outfit batch. Do not keep this map across Apply operations.</summary>
    public async Task<IReadOnlyDictionary<string, string>> ResolveCleanPackagesAsync(
        IEnumerable<string> packagePaths, CancellationToken cancellationToken = default)
    {
        var projects = new Dictionary<string, GuidedTexturePackageEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var package in await _context.Packages.LoadAsync(cancellationToken).ConfigureAwait(false))
            projects.TryAdd(Path.GetFullPath(package.Manifest.SourcePackagePath), package);
        var clean = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in packagePaths.Select(path => Path.GetFullPath(path)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            clean.Add(path, await ResolveCleanSourceAsync(path, projects.GetValueOrDefault(path), cancellationToken)
                .ConfigureAwait(false));
        }
        return clean;
    }

    private async Task<string> ResolveCleanSourceAsync(
        string packagePath, GuidedTexturePackageEntry? project, CancellationToken cancellationToken)
    {
        var active = project is null ? null : await _context.FindActiveDeploymentAsync(project, cancellationToken)
            .ConfigureAwait(false);
        if (active is null) return Path.GetFullPath(packagePath);
        var backup = active.Value.Inspection.BackupPath;
        if (!File.Exists(backup) || !(await ArkiveModEditSnapshot.HashFileCachedAsync(backup, cancellationToken)
                .ConfigureAwait(false)).Equals(active.Value.Inspection.Bundle.RequiredSourcePackageSha256,
                StringComparison.OrdinalIgnoreCase))
            Refuse("APL025", "The installed package has no verified clean backup. Restore or repair it before editing.");
        return backup;
    }

    public async Task PrepareModForEditingAsync(string modId, CancellationToken cancellationToken = default)
    {
        var library = await _context.Library.LoadAsync(cancellationToken).ConfigureAwait(false);
        var mod = library.Find(modId) ?? throw new ArkiveModRefusalException("APL021", "The mod is missing from the library.");
        var snapshot = await ArkiveModEditSnapshot.LoadAsync(_context.Edits, cancellationToken).ConfigureAwait(false);
        var setUps = new SetUpBatch();
        try
        {
            foreach (var asset in mod.Manifest.Assets)
            {
                var binding = mod.BindingFor(asset.AssetId);
                if (binding is not null && snapshot.Find(binding.EditId) is not null) continue;
                var packagePath = library.GamePackagesDirectory is { } gameDirectory
                    ? Path.Combine(gameDirectory, ArkiveModFileService.NormalizePhysicalPackageName(asset.Target.PhysicalPackageName))
                    : binding?.SourcePackagePath ?? throw new ArkiveModRefusalException("APL022", "Choose the Lost Ark game folder first.");
                var clean = await ResolveCleanPackageAsync(packagePath, cancellationToken).ConfigureAwait(false);
                await SetUpAssetAsync(mod, asset, clean, allowChangedSource: false, setUps, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            await SaveSetUpsAsync(setUps).ConfigureAwait(false);
        }
        await ArkiveModSelectionService.SynchronizeAsync(_context.Library, _context.Edits, cancellationToken)
            .ConfigureAwait(false);
    }

    public Task<IReadOnlyList<ArkiveModAssetUpdateOutcome>> UpdateModForCurrentClientAsync(
        string modId,
        CancellationToken cancellationToken = default) =>
        UpdateModForCurrentClientAsync(modId, null, cancellationToken);

    /// <param name="progress">Receives how many of the mod's assets are done, out of how many.</param>
    public Task<IReadOnlyList<ArkiveModAssetUpdateOutcome>> UpdateModForCurrentClientAsync(
        string modId,
        IProgress<(int Done, int Total)>? progress,
        CancellationToken cancellationToken = default,
        string? onlyPackage = null) =>
        UpdateTargetsAsync(modId, progress, cancellationToken, onlyPackage == null ? null :
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ArkiveModFileService.NormalizePhysicalPackageName(onlyPackage) });

    public Task<IReadOnlyList<ArkiveModAssetUpdateOutcome>> RebaseChangedAsync(string modId, ArkiveModApplyPlan checkedPlan,
        IProgress<(int Done, int Total)>? progress = null, CancellationToken cancellationToken = default) =>
        UpdateTargetsAsync(modId, progress, cancellationToken,
            checkedPlan.RebaseTargets.Where(t => t.ModId == modId).Select(t => t.Package).ToHashSet(StringComparer.OrdinalIgnoreCase));

    private async Task<IReadOnlyList<ArkiveModAssetUpdateOutcome>> UpdateTargetsAsync(string modId,
        IProgress<(int Done, int Total)>? progress, CancellationToken cancellationToken, IReadOnlySet<string>? targets)
    {
        var library = await _context.Library.LoadAsync(cancellationToken).ConfigureAwait(false);
        var mod = library.Find(modId) ?? throw new ArkiveModRefusalException("APL021", $"Mod {modId} is not in the library.");
        var assets = mod.Manifest.Assets;
        if (targets is not null)
        {
            assets = assets.Where(asset => targets.Contains(ArkiveModFileService.NormalizePhysicalPackageName(
                asset.Target.PhysicalPackageName))).ToArray();
            if (assets.Count == 0 && !(targets.Contains(GameDataPackageName) && mod.Manifest.GameData != null)
                && !(targets.Contains(LooksPackageName) && mod.Manifest.Looks != null))
                throw new ArkiveModRefusalException("APL022", "No matching targets to rebase. Check after game update again.");
        }
        var snapshot = await ArkiveModEditSnapshot.LoadAsync(_context.Edits, cancellationToken).ConfigureAwait(false);
        var packages = await _context.Packages.LoadAsync(cancellationToken).ConfigureAwait(false);
        var installed = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var outcomes = new List<ArkiveModAssetUpdateOutcome>();
        var setUps = new SetUpBatch();
        try
        {
            foreach (var asset in assets)
            {
                cancellationToken.ThrowIfCancellationRequested();
                progress?.Report((outcomes.Count, assets.Count));
                outcomes.Add(await UpdateAssetForCurrentClientAsync(
                    library, mod, asset, snapshot, packages, installed, setUps, cancellationToken).ConfigureAwait(false));
            }
        }
        finally
        {
            await SaveSetUpsAsync(setUps).ConfigureAwait(false);
        }
        progress?.Report((outcomes.Count, assets.Count));
        if ((targets == null || targets.Contains(GameDataPackageName)) && mod.Manifest.GameData is not null)
            outcomes.Add(await UpdateGameDataForCurrentClientAsync(modId, cancellationToken).ConfigureAwait(false));
        if ((targets == null || targets.Contains(LooksPackageName)) && mod.Manifest.Looks is not null)
            outcomes.Add(await UpdateLooksForCurrentClientAsync(modId, cancellationToken).ConfigureAwait(false));
        await ArkiveModSelectionService.SynchronizeAsync(_context.Library, _context.Edits, cancellationToken)
            .ConfigureAwait(false);
        return outcomes;
    }

    // Table changes need no working copy: the .arkive file itself takes the game's new values as its originals.
    private async Task<ArkiveModAssetUpdateOutcome> UpdateGameDataForCurrentClientAsync(string modId, CancellationToken cancellationToken)
    {
        const string assetId = "game-data";
        const string name = "Game tables";
        try
        {
            var library = await _context.Library.LoadAsync(cancellationToken).ConfigureAwait(false);
            var service = _context.GameDataFor(library) ?? throw new ArkiveModRefusalException("APL030",
                "Lost Ark's EFGame folder (the one holding data2.lpk) is not known yet.");
            var mod = library.Find(modId) ?? throw new ArkiveModRefusalException("APL021", $"Mod {modId} is not in the library.");
            var rebased = await service.RebaseAsync(mod, cancellationToken).ConfigureAwait(false);
            if (rebased.Updated + rebased.Removed == 0)
                return new ArkiveModAssetUpdateOutcome(assetId, name, true, false, "Every table change still matches this game version.");
            if (rebased.GameData is null && mod.Manifest.Assets.Count == 0)
                Refuse("APL031", "This game version no longer has any of the rows the mod changes, so there is nothing left to keep.");
            var written = await ArkiveModFileService.RewriteManifestAsync(_context.Library.GetModFilePath(mod),
                mod.Manifest with { GameData = rebased.GameData, UpdatedAt = DateTimeOffset.UtcNow }, cancellationToken).ConfigureAwait(false);
            await _context.Library.RegisterWrittenFileAsync(written, mod.Origin, mod.Enabled, mod.Priority, mod.Bindings,
                mod.AuthoredForPackageProjectId, cancellationToken).ConfigureAwait(false);
            return new ArkiveModAssetUpdateOutcome(assetId, name, true, true,
                $"{rebased.Updated:N0} cell(s) updated for this game version" +
                (rebased.Removed > 0 ? $", {rebased.Removed:N0} removed because the game no longer has them" : string.Empty) +
                ". " + string.Join(" ", rebased.Messages.Take(5)));
        }
        catch (Exception exception) when (IsOperational(exception))
        {
            return new ArkiveModAssetUpdateOutcome(assetId, name, false, false, exception.Message);
        }
    }

    // Like table changes, look changes need no working copy: the .arkive file takes the game's new looks as its originals.
    private async Task<ArkiveModAssetUpdateOutcome> UpdateLooksForCurrentClientAsync(string modId, CancellationToken cancellationToken)
    {
        const string assetId = "item-looks";
        const string name = "Item looks";
        try
        {
            var library = await _context.Library.LoadAsync(cancellationToken).ConfigureAwait(false);
            var service = _context.LooksFor(library) ?? throw new ArkiveModRefusalException("APL030",
                "Lost Ark's EFGame folder (the one holding data4.lpk) is not known yet.");
            var mod = library.Find(modId) ?? throw new ArkiveModRefusalException("APL021", $"Mod {modId} is not in the library.");
            var rebased = service.Rebase(mod, cancellationToken);
            if (rebased.Updated + rebased.Removed == 0)
                return new ArkiveModAssetUpdateOutcome(assetId, name, true, false, "Every item look change still matches this game version.");
            var written = await ArkiveModFileService.RewriteManifestAsync(_context.Library.GetModFilePath(mod),
                mod.Manifest with { Looks = rebased.Looks, UpdatedAt = DateTimeOffset.UtcNow }, cancellationToken).ConfigureAwait(false);
            await _context.Library.RegisterWrittenFileAsync(written, mod.Origin, mod.Enabled, mod.Priority, mod.Bindings,
                mod.AuthoredForPackageProjectId, cancellationToken).ConfigureAwait(false);
            return new ArkiveModAssetUpdateOutcome(assetId, name, true, true,
                $"{rebased.Updated:N0} item look(s) updated for this game version" +
                (rebased.Removed > 0 ? $", {rebased.Removed:N0} removed because the game no longer has them" : string.Empty) +
                ". " + string.Join(" ", rebased.Messages.Take(5)));
        }
        catch (Exception exception) when (IsOperational(exception))
        {
            return new ArkiveModAssetUpdateOutcome(assetId, name, false, false, exception.Message);
        }
    }

    private async Task<ArkiveModAssetUpdateOutcome> UpdateAssetForCurrentClientAsync(
        ArkiveModLibraryManifest library,
        ArkiveModLibraryEntry mod,
        ArkiveModFileAsset asset,
        ArkiveModEditSnapshot snapshot,
        IReadOnlyList<GuidedTexturePackageEntry> packages,
        Dictionary<string, bool> installed,
        SetUpBatch setUps,
        CancellationToken cancellationToken)
    {
        try
        {
            var physical = ArkiveModFileService.NormalizePhysicalPackageName(asset.Target.PhysicalPackageName);
            var gameDirectory = library.GamePackagesDirectory;
            var project = FindPackageProject(physical, gameDirectory, packages);
            var binding = mod.BindingFor(asset.AssetId);
            var packagePath = project?.Manifest.SourcePackagePath ??
                              (gameDirectory is null ? binding?.SourcePackagePath : Path.Combine(gameDirectory, physical)) ??
                              throw new ArkiveModRefusalException("APL022",
                                  "Choose Lost Ark's EFGame\\ReleasePC\\Packages folder first.");
            if (project is not null && !installed.ContainsKey(physical))
                installed[physical] = await _context.FindActiveDeploymentAsync(project, cancellationToken)
                    .ConfigureAwait(false) is not null;
            if (installed.GetValueOrDefault(physical))
                Refuse("APL023", $"{physical} has an installed Arkive package. Restore it before updating this mod.");
            var local = binding is null ? null : snapshot.Find(binding.EditId);
            var cleanHash = await ArkiveModEditSnapshot.HashFileCachedAsync(packagePath, cancellationToken)
                .ConfigureAwait(false);
            if (local is not null &&
                (await ArkiveModEditSnapshot.GetSourcePackageSha256Async(local, cancellationToken)
                    .ConfigureAwait(false))?.Equals(cleanHash, StringComparison.OrdinalIgnoreCase) == true)
                return new ArkiveModAssetUpdateOutcome(asset.AssetId, asset.DisplayName, true, false,
                    "Already set up for this client.");
            if (local is not null && binding is not null &&
                await ArkiveModAuthoringService.IsModifiedAsync(local, binding, cancellationToken).ConfigureAwait(false))
                Refuse("APL024", "It has unsaved local changes. Save them to the .arkive file first.");
            var check = await SetUpAssetAsync(mod, asset, packagePath, allowChangedSource: true, setUps, cancellationToken)
                .ConfigureAwait(false);
            return new ArkiveModAssetUpdateOutcome(asset.AssetId, asset.DisplayName, true,
                check == ArkiveModTargetState.Changed,
                check == ArkiveModTargetState.Changed
                    ? "The game changed this asset; the mod passed every native check and was re-applied to the new version. Review it in UModel before playing."
                    : "Set up for this client.");
        }
        catch (Exception exception) when (IsOperational(exception))
        {
            return new ArkiveModAssetUpdateOutcome(asset.AssetId, asset.DisplayName, false, false, exception.Message);
        }
    }

    private async Task<ArkiveModTargetState> SetUpAssetAsync(
        ArkiveModLibraryEntry mod,
        ArkiveModFileAsset asset,
        string packagePath,
        bool allowChangedSource,
        SetUpBatch setUps,
        CancellationToken cancellationToken)
    {
        var (binding, state) = await _materializer.MaterializeAsync(
            mod, asset, packagePath, allowChangedSource, cancellationToken).ConfigureAwait(false);
        setUps.Add(mod, asset, binding);
        return state;
    }

    /// <summary>
    /// Assets set up by one operation, bound to their mods in one write at the end. The library file holds every
    /// mod's manifest (tens of megabytes with large effect mods), so writing it for each asset made setting up a mod
    /// of a few hundred effects take about ten minutes.
    /// </summary>
    private sealed class SetUpBatch
    {
        public Dictionary<string, Dictionary<string, ArkiveModAssetBinding>> Bindings { get; } =
            new(StringComparer.OrdinalIgnoreCase);

        public List<ArkiveModReleasedEdit> Released { get; } = [];

        // Packages are set up side by side, so their assets are added from several threads.
        private readonly Lock _gate = new();

        public void Add(ArkiveModLibraryEntry mod, ArkiveModFileAsset asset, ArkiveModAssetBinding binding)
        {
            lock (_gate) AddUnderLock(mod, asset, binding);
        }

        private void AddUnderLock(ArkiveModLibraryEntry mod, ArkiveModFileAsset asset, ArkiveModAssetBinding binding)
        {
            if (!Bindings.TryGetValue(mod.ModId, out var bindings))
                Bindings[mod.ModId] = bindings = new Dictionary<string, ArkiveModAssetBinding>(StringComparer.OrdinalIgnoreCase);
            var previous = bindings.GetValueOrDefault(asset.AssetId) ?? mod.BindingFor(asset.AssetId);
            bindings[asset.AssetId] = binding;
            if (previous is not null && !previous.EditId.Equals(binding.EditId, StringComparison.OrdinalIgnoreCase))
                Released.Add(new ArkiveModReleasedEdit(previous.EditId, mod.Origin == ArkiveModOrigin.Imported));
        }
    }

    // Runs after a failure or cancellation too, so the working copies already made stay bound to their mods.
    private async Task SaveSetUpsAsync(SetUpBatch setUps)
    {
        foreach (var (modId, bindings) in setUps.Bindings)
            await _context.Library.UpdateBindingsAsync(modId, current => current
                    .Where(item => !bindings.ContainsKey(item.AssetId))
                    .Concat(bindings.Values).ToArray(), CancellationToken.None)
                .ConfigureAwait(false);
        await ArkiveModSelectionService.ReleaseAsync(_context.Edits, setUps.Released, CancellationToken.None)
            .ConfigureAwait(false);
    }

    private async Task<(GuidedTexturePackageEntry? Package, string? Error, Exception? Failure)> RebuildAsync(
        ArkiveModPackagePlan plan,
        ArkiveModEditSnapshot snapshot,
        IReadOnlyList<GuidedTexturePackageEntry> projects,
        CancellationToken cancellationToken)
    {
        if (_composer is null) return (null, _rebuildUnavailable, null);
        GuidedTexturePackageEntry package;
        using (ArkiveModApplyTimings.Measure("rebuild.package-project"))
            package = projects.FirstOrDefault(p => ArkiveModEditSnapshot.SamePath(p.Manifest.SourcePackagePath, plan.SourcePackagePath!))
                ?? await _context.Packages.GetOrCreateAsync(
                plan.PackageAlias, plan.PhysicalPackageName, plan.SourcePackagePath!, cancellationToken).ConfigureAwait(false);
        var backup = Path.Combine(_context.BackupRootDirectory, plan.ContentFingerprint.Split(':')[0], plan.PhysicalPackageName);
        var checkedEdits = snapshot.ForPackage(plan.SourcePackagePath!).Concat(snapshot.ForPackage(backup))
            .Where(edit => edit.Included).DistinctBy(edit => edit.EditId).ToArray();
        if (checkedEdits.Length == 0) return (null, "No checked assets remain for this package.", null);
        // A piece identical to the game's own needs no rebuild; the rest of the package is still built.
        var included = checkedEdits.Where(edit => !ChangesNothing(edit)).ToArray();
        if (included.Length == 0) return (null, null, null);
        // Reuse only builds with a complete matching input set and the same original. Mesh builds can
        // have additional package dependencies; do not reuse those without a proof of those inputs.
        if (package.Manifest.Revisions.Count > 0 &&
            included.All(e => e.Kind is not (UnifiedPackageAssetKind.SkeletalMesh or UnifiedPackageAssetKind.StaticMesh)))
        {
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var edit in included)
                if (await ArkiveModEditSnapshot.GetBuildContentSha256Async(edit, cancellationToken).ConfigureAwait(false) is { } hash)
                    keys.Add(ContentKey(edit.EditId, hash));
            foreach (var candidate in package.Manifest.Revisions.OrderByDescending(r => r.CreatedAt))
            {
                if (keys.Count != included.Length || candidate.PreviewOnly ||
                    !candidate.SourcePackageSha256.Equals(plan.ContentFingerprint.Split(':')[0], StringComparison.OrdinalIgnoreCase) ||
                    !RevisionContent(candidate).SetEquals(keys)) continue;
                try
                {
                    var check = await _context.Deployment.InspectAsync(_context.DeploymentRequest(candidate.ModBundleManifestPath),
                        cancellationToken).ConfigureAwait(false);
                    if (check.PayloadVerified && ArkiveModEditSnapshot.SamePath(check.TargetPath, plan.SourcePackagePath!) &&
                        check.Bundle.PayloadSha256.Equals(candidate.PayloadSha256, StringComparison.OrdinalIgnoreCase))
                        return (package with { Manifest = package.Manifest with { LatestRevisionId = candidate.RevisionId } }, null, null);
                }
                catch (Exception ex) when (IsOperational(ex)) { /* A stale cache entry is a miss. */ }
            }
        }
        var revisionDirectory = _context.Packages.CreateRevisionDirectory(package);
        try
        {
            var materials = new List<MaterialInstanceEditEntry>();
            foreach (var material in included.Select(edit => edit.Entry).OfType<MaterialInstanceEditEntry>())
                materials.Add(await _materializer.EnsureCandidateAsync(material, cancellationToken, plan.Original).ConfigureAwait(false));
            var displayName = !string.IsNullOrWhiteSpace(package.Manifest.DisplayName)
                ? package.Manifest.DisplayName!
                : $"{package.Manifest.PackageAlias} (Arkive mods)";
            using var steps = ArkiveModApplyTimings.Current?.BuildSteps("rebuild");
            var result = await _composer.BuildAsync(
                new UnifiedPackageCompositionRequest(
                    package,
                    included.Select(edit => edit.Entry).OfType<GuidedTextureModProjectEntry>().ToArray(),
                    included.Select(edit => edit.Entry).OfType<SkeletalMeshEditWorkspaceEntry>().ToArray(),
                    revisionDirectory, Path.GetFullPath(_context.BackupRootDirectory), displayName)
                {
                    VerifiedOriginal = plan.Original,
                    ResolveDonor = ResolveCleanPackageAsync,
                    MaterialEdits = materials,
                    StaticMeshEdits = included.Select(edit => edit.Entry).OfType<StaticMeshEditEntry>().ToArray(),
                    ParticleEdits = included.Select(edit => edit.Entry).OfType<Particles.ParticleEffectEditEntry>().ToArray(),
                    PhysicsEdits = included.Select(edit => edit.Entry).OfType<Physics.PhysicsAssetEditEntry>().ToArray(),
                    AnimationEdits = included.Select(edit => edit.Entry).OfType<AnimationEdit>().ToArray(),
                    InterfaceMovieEdits = included.Select(edit => edit.Entry).OfType<InterfaceMovieEditEntry>().ToArray(),
                },
                steps, cancellationToken).ConfigureAwait(false);
            steps?.Dispose();
            GuidedTexturePackageEntry committed;
            using (ArkiveModApplyTimings.Measure("rebuild.commit-revision"))
                committed = await _context.Packages.CommitRevisionAsync(package.ManifestPath, result.Revision, cancellationToken)
                    .ConfigureAwait(false);
            return (committed, null, null);
        }
        catch (Exception exception) when (IsOperational(exception) || exception is TimeoutException or
                                              System.ComponentModel.Win32Exception)
        {
            try { _context.Packages.DeleteFailedRevisionDirectory(revisionDirectory); }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
            return (null, exception.Message, exception);
        }
    }

    internal static string OutsideChangeMessage(string physical, string alias, string modName, string objectName) =>
        $"{physical} ({alias}) is not the game file {modName} was made for: its {objectName} differs, and this Arkive " +
        "has no record of changing it. If you installed mods with Arkive from another data folder, restore that file " +
        "with More actions → Restore from another Arkive folder…; otherwise use Steam's Verify integrity of game files. " +
        "If a game patch changed it, select the mod and choose 'Update for this game version'.";

    /// <summary>
    /// Game packages that mods in the library target, which are not the clean versions those mods were made for and
    /// which this Arkive has not installed: changed by another Arkive data folder, another tool or a game patch.
    /// Packages whose target objects are all unchanged are not reported.
    /// </summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, IReadOnlyList<string>> OutsideChangeChecks =
        new(StringComparer.OrdinalIgnoreCase);

    private static volatile bool _outsideChangesDirty;

    /// <summary>
    /// Reads the outside-change answers kept from earlier runs, so starting Arkive does not compare the same changed game
    /// files object by object again (a minute after a game update with large effect mods in the library). Each answer
    /// is keyed by the file's hash and the objects asked about, so a changed file or mod is checked afresh.
    /// </summary>
    public static void LoadOutsideChangeCache(string path)
    {
        try
        {
            if (!File.Exists(path)) return;
            var saved = JsonSerializer.Deserialize<Dictionary<string, string[]>>(File.ReadAllText(path));
            foreach (var (key, changed) in saved ?? []) OutsideChangeChecks.TryAdd(key, changed);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
        }
    }

    public static void SaveOutsideChangeCache(string path)
    {
        if (!_outsideChangesDirty) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temporary = path + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(OutsideChangeChecks.ToDictionary(pair => pair.Key, pair => pair.Value)));
            File.Move(temporary, path, overwrite: true);
            _outsideChangesDirty = false;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    public Task<IReadOnlyList<ArkiveModOutsideChange>> FindOutsideChangesAsync(CancellationToken cancellationToken = default) =>
        FindOutsideChangesAsync(null, cancellationToken);

    /// <param name="knownPackages">The package projects as the caller has just read them, or null to read them here.</param>
    /// <param name="installedByThisArkive">
    /// True for a project of <paramref name="knownPackages"/> whose build the caller has just proved in the game with a
    /// receipt this check accepts (see <see cref="ProvesInstalledByThisArkive"/>), so that build is not inspected again.
    /// </param>
    /// <param name="onUnavailable">Receives skipped package names, or null if the game folder is unavailable.</param>
    public async Task<IReadOnlyList<ArkiveModOutsideChange>> FindOutsideChangesAsync(
        IReadOnlyList<GuidedTexturePackageEntry>? knownPackages,
        CancellationToken cancellationToken = default,
        Func<GuidedTexturePackageEntry, bool>? installedByThisArkive = null,
        Action<string?>? onUnavailable = null)
    {
        var library = await _context.Library.LoadAsync(cancellationToken).ConfigureAwait(false);
        if (library.GamePackagesDirectory is not { } gameDirectory || !Directory.Exists(gameDirectory))
        {
            if (library.Mods.Any(mod => mod.Manifest.Assets.Count > 0)) onUnavailable?.Invoke(null);
            return [];
        }
        var packages = knownPackages ?? await _context.Packages.LoadAsync(cancellationToken).ConfigureAwait(false);
        var changes = new List<ArkiveModOutsideChange>();
        foreach (var group in library.Mods.SelectMany(mod => mod.Manifest.Assets)
                     .GroupBy(asset => ArkiveModFileService.NormalizePhysicalPackageName(asset.Target.PhysicalPackageName),
                         StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = Path.Combine(gameDirectory, group.Key);
            if (!File.Exists(path))
            {
                onUnavailable?.Invoke(group.Key);
                continue;
            }
            // A clean file needs no install-state check, which reads every build of its package project.
            var hash = await ArkiveModEditSnapshot.HashFileCachedAsync(path, cancellationToken).ConfigureAwait(false);
            var clean = group.Select(asset => asset.Target.SourcePackageSha256.ToUpperInvariant())
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (clean.Length == 1 && clean.Contains(hash, StringComparer.OrdinalIgnoreCase)) continue;
            var project = FindPackageProject(group.Key, gameDirectory, packages);
            if (project is not null &&
                (knownPackages is not null && installedByThisArkive?.Invoke(project) == true ||
                 await _context.FindActiveDeploymentAsync(project, cancellationToken, reuseKnownHashes: true)
                     .ConfigureAwait(false) is not null))
                continue;
            var assets = group.Where(asset => !asset.Target.SourcePackageSha256.Equals(hash, StringComparison.OrdinalIgnoreCase))
                .DistinctBy(asset => (ArkiveModTargetKey.From(asset), asset.Target.SourceExportSha256)).ToArray();
            // The same changed file is compared object by object on every refresh of the Mods list; the answer only
            // changes with the file's bytes or the objects asked about.
            var key = $"{path}|{hash}|{string.Join(",", assets.Select(asset => $"{asset.Target.ClassName}:{asset.Target.ObjectPath}:{asset.Target.ObjectName}:{asset.Target.SourceExportSha256}"))}";
            if (!OutsideChangeChecks.TryGetValue(key, out var changed))
            {
                var checks = await _materializer.CheckTargetsAsync(assets, path, hash, cancellationToken).ConfigureAwait(false);
                changed = assets.Where((_, index) => checks[index].State != ArkiveModTargetState.Exact)
                    .Select(asset => asset.Target.ObjectName).ToArray();
                OutsideChangeChecks[key] = changed;
                _outsideChangesDirty = true;
            }
            if (changed.Count > 0)
                changes.Add(new ArkiveModOutsideChange(group.Key, group.First().Target.PackageAlias, path, hash, clean, changed));
        }
        return changes;
    }

    /// <summary>
    /// Finds, in another Arkive data folder's backups, the verified originals of game packages changed outside this
    /// Arkive. Backups are kept under backups\packages\SHA-256-of-the-original\, so each candidate is matched to the
    /// clean version the mods were made for and its bytes are hashed before it is offered.
    /// </summary>
    public async Task<ArkiveModOutsideRestorePlan> PlanRestoreFromOtherFolderAsync(
        string otherDataFolder, CancellationToken cancellationToken = default)
    {
        var root = Path.GetFullPath(otherDataFolder);
        var backups = Path.Combine(root, "backups", "packages");
        if (!Directory.Exists(backups) && Path.GetFileName(root).Equals("packages", StringComparison.OrdinalIgnoreCase))
            backups = root;
        var changes = await FindOutsideChangesAsync(cancellationToken).ConfigureAwait(false);
        var items = new List<ArkiveModOutsideRestoreItem>();
        var unresolved = new List<ArkiveModOutsideChange>();
        foreach (var change in changes)
        {
            ArkiveModOutsideRestoreItem? found = null;
            foreach (var clean in change.CleanSha256s)
            {
                var candidate = Path.Combine(backups, clean, change.PhysicalPackageName);
                if (!File.Exists(candidate)) continue;
                var hash = await ArkiveModEditSnapshot.HashFileCachedAsync(candidate, cancellationToken).ConfigureAwait(false);
                if (!hash.Equals(clean, StringComparison.OrdinalIgnoreCase)) continue;
                found = new ArkiveModOutsideRestoreItem(change.PhysicalPackageName, change.PackageAlias, change.GamePath, candidate, clean);
                break;
            }
            if (found is null) unresolved.Add(change);
            else items.Add(found);
        }
        return new ArkiveModOutsideRestorePlan(root, items, unresolved);
    }

    /// <summary>
    /// Puts the planned originals back into the game folder. The game must be closed. Each replaced game file is kept
    /// in this data folder's backups\replaced-outside-arkive folder first, and each original is copied beside the game
    /// file and hashed before it replaces it.
    /// </summary>
    public async Task<ArkiveModOutsideRestoreResult> RestoreFromOtherFolderAsync(
        ArkiveModOutsideRestorePlan plan, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var blocking = _context.Deployment.FindBlockingProcesses();
        if (blocking.Count > 0)
            Refuse("APL040", $"Close {string.Join(", ", blocking)} before restoring game files.");
        var safety = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(_context.BackupRootDirectory))!,
            "replaced-outside-arkive", DateTime.Now.ToString("yyyyMMdd-HHmmss"));
        var restored = new List<ArkiveModOutsideRestoreItem>();
        foreach (var item in plan.Items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var backupHash = await ArkiveModEditSnapshot.HashFileCachedAsync(item.BackupPath, cancellationToken).ConfigureAwait(false);
            if (!backupHash.Equals(item.OriginalSha256, StringComparison.OrdinalIgnoreCase))
                Refuse("APL041", $"The backup of {item.PhysicalPackageName} changed since it was checked.");
            Directory.CreateDirectory(safety);
            File.Copy(item.GamePath, Path.Combine(safety, item.PhysicalPackageName), overwrite: true);
            var temporary = item.GamePath + ".arkive-restore.tmp";
            File.Copy(item.BackupPath, temporary, overwrite: true);
            var copied = await ArkiveModEditSnapshot.HashFileCachedAsync(temporary, cancellationToken).ConfigureAwait(false);
            if (!copied.Equals(item.OriginalSha256, StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(temporary);
                Refuse("APL042", $"Copying the original of {item.PhysicalPackageName} did not verify; the game file was not changed.");
            }
            File.Move(temporary, item.GamePath, overwrite: true);
            restored.Add(item);
        }
        return new ArkiveModOutsideRestoreResult(restored, safety);
    }

    /// <summary>
    /// Whether an install state proves what <see cref="ArkiveModApplyContext.FindActiveDeploymentAsync"/> would find for
    /// its project: a build of it in the game (its payload's bytes, which needs a receipt) whose receipt says this
    /// Arkive changed the game file. That search would accept the same build, so it need not inspect it again.
    /// </summary>
    public static bool ProvesInstalledByThisArkive(PackageDeploymentState? state) =>
        state is { IsActive: true, Inspection.Receipt: { } receipt } &&
        (receipt.GameFilesModified || receipt.State is ModInstallationState.Installed or ModInstallationState.Prepared);

    public static GuidedTexturePackageEntry? FindPackageProject(
        string physicalPackageName,
        string? gameDirectory,
        IEnumerable<GuidedTexturePackageEntry> packages)
    {
        var named = packages.Where(package => Path.GetFileName(package.Manifest.SourcePackagePath)
            .Equals(physicalPackageName, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (gameDirectory is null) return named.FirstOrDefault();
        var gamePath = Path.Combine(gameDirectory, physicalPackageName);
        return named.FirstOrDefault(package => ArkiveModEditSnapshot.SamePath(package.Manifest.SourcePackagePath, gamePath)) ??
               named.FirstOrDefault(package => !File.Exists(package.Manifest.SourcePackagePath));
    }

    /// <summary>
    /// A mesh whose check found it identical to the game's own (a piece a body-wide upscale does not reach, such as a
    /// shoulder pad). There is nothing to write for it, so it is left out of builds instead of failing its package.
    /// </summary>
    internal static bool ChangesNothing(ArkiveModLocalEdit edit) =>
        edit.Entry is ArkiveModIndexedEdit { ChangesNothing: true } ||
        edit.Entry is SkeletalMeshEditWorkspaceEntry mesh &&
        mesh.Manifest.Preflight?.Readiness == SkeletalMeshEditReadiness.ReadyNoChanges ||
        edit.Entry is InterfaceMovieEditEntry movie && InterfaceMovieEditWorkspaceStore.IsUnchanged(movie) ||
        edit.Entry is Particles.ParticleEffectEditEntry particle && particle.Document.Patches.Count == 0 ||
        edit.Entry is Physics.PhysicsAssetEditEntry physics && physics.Document.Patches.Count == 0 &&
        physics.Document.Fit.Motion?.Independent == null;

    public static HashSet<string> RevisionContent(GuidedTexturePackageRevision revision)
    {
        ArgumentNullException.ThrowIfNull(revision);
        return revision.Assets.Select(asset => ContentKey(asset.ProjectId, asset.EditedImageSha256))
            .Concat(revision.MeshAssets.Select(asset => ContentKey(asset.EditId, asset.EditedGlbSha256)))
            .Concat(revision.StaticMeshAssets.Select(asset => ContentKey(asset.EditId, asset.EditedGlbSha256)))
            .Concat(revision.MaterialAssets.Select(asset => ContentKey(asset.EditId, asset.CandidateExportSha256)))
            .Concat(revision.ParticleAssets.Select(asset => ContentKey(asset.EditId, asset.ContentSha256)))
            .Concat(revision.PhysicsAssets.Select(asset => ContentKey(asset.EditId, asset.ContentSha256)))
            .Concat(revision.AnimationAssets.Select(asset => ContentKey(asset.EditId, asset.ContentSha256)))
            .Concat(revision.InterfaceMovieAssets.Select(asset => ContentKey(asset.EditId, asset.EditedMovieSha256)))
            .ToHashSet(StringComparer.Ordinal);
    }

    private static string ContentKey(string editId, string sha256) => $"{editId}:{sha256}".ToUpperInvariant();

    private static GuidedTexturePackageRevision? Latest(GuidedTexturePackageEntry? package) =>
        package is null
            ? null
            : package.Manifest.LatestRevisionId is null
                ? package.Manifest.Revisions.LastOrDefault()
                : package.Manifest.Revisions.FirstOrDefault(revision => revision.RevisionId.Equals(
                    package.Manifest.LatestRevisionId, StringComparison.OrdinalIgnoreCase));

    private static IReadOnlyList<ArkiveModPackageContributor> Contributors(
        IEnumerable<(ArkiveModLibraryEntry Mod, ArkiveModFileAsset Asset)> winners,
        IEnumerable<ArkiveModLocalEdit> drafts) =>
        winners.Select(item => new ArkiveModPackageContributor(
                item.Mod.ModId, item.Mod.Manifest.Name, item.Mod.Priority, item.Asset.DisplayName,
                item.Asset.Kind, item.Asset.Target.ObjectName, IsDraft: false))
            .Concat(drafts.Select(draft => new ArkiveModPackageContributor(
                null, "Local draft", 0, draft.DisplayName, draft.Kind, draft.ObjectName, IsDraft: true)))
            .OrderBy(item => item.ObjectName, StringComparer.OrdinalIgnoreCase)
            .ToArray();

    public static bool IsOperational(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or NotSupportedException or
            ArgumentException or InvalidDataException or JsonException or InvalidOperationException or
            Microsoft.Data.Sqlite.SqliteException;

    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    private static void Refuse(string code, string message) =>
        throw new ArkiveModRefusalException(code, message);
}
