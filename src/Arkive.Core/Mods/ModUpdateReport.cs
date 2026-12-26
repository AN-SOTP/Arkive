using System.Text.Json;
using static Arkive.Core.Mods.ArkiveModApplyService;
using static Arkive.Core.Mods.ArkiveModPackageAction;

namespace Arkive.Core.Mods;

public sealed record ModRebaseTarget(string ModId, string Package);

/// <summary>The last checked findings are a reminder, never permission to write. Only a new check can authorise repair.</summary>
public sealed record ModUpdateIssue(string ModId, string FileSha256, string Package, string Component,
    string Reason, bool NeedsRebase, bool Blocked)
{
    // A rebuild can involve many contributors. Don't tell an already-installed
    // contributor to reapply just because a different winner in that file changed.
    public bool Affects(ArkiveModStatus status) => status.Mod.Enabled && (Blocked || NeedsRebase || Package switch
    {
        GameDataPackageName => status.GameData is { Winning: > 0, InGame: false },
        LooksPackageName => status.Looks is { Winning: > 0, InGame: false },
        WarningPackageName => status.Mod.Manifest.NightmareWarnings != null && !status.WarningsInstalled,
        _ => status.Assets.Any(a => a.Outcome == ArkiveModAssetOutcome.Winning &&
            (a.Setup != ArkiveModSetupState.Ready || a.InGame != true) &&
            ArkiveModFileService.NormalizePhysicalPackageName(a.Asset.Target.PhysicalPackageName)
                .Equals(Package, StringComparison.OrdinalIgnoreCase))
    });
}

public sealed record ModUpdateReport(string? GameDirectory, IReadOnlyList<ModUpdateIssue> Issues)
{
    public string? GameBuild { get; init; }
    public string? Selection { get; init; }
    public IReadOnlyList<string> Repairable { get; init; } = [];
    private static string SelectionOf(ArkiveModLibraryManifest library) =>
        string.Join("|", library.Mods.Where(m => m.Enabled).OrderBy(m => m.ModId, StringComparer.Ordinal)
            .Select(m => $"{m.ModId}:{m.Priority}:{m.FileSha256}"));

    public bool Matches(ArkiveModLibraryManifest library) =>
        string.Equals(library.GamePackagesDirectory, GameDirectory, StringComparison.OrdinalIgnoreCase) &&
        Selection == SelectionOf(library) && GameBuild == Discovery.GameBuildStamp.Read(GameDirectory);

    public static ModUpdateReport From(ArkiveModLibraryManifest library, ArkiveModApplyPlan plan)
    {
        var issues = new List<ModUpdateIssue>();
        foreach (var package in plan.Packages.Where(p => p.Action is Blocked or Rebuild or Install))
        {
            var names = package.Contributors.Select(c => c.ModId).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase);
            foreach (var id in names)
            {
                if (library.Find(id) is not { Enabled: true } mod) continue;
                var name = package.PhysicalPackageName;
                var component = name switch
                {
                    GameDataPackageName => "Game tables (data2.lpk)",
                    LooksPackageName => "Item looks / material assignments (data4.lpk)",
                    WarningPackageName => "Actions (data3.lpk)",
                    _ => package.PackageAlias ?? name
                };
                issues.Add(new(id, mod.FileSha256, name, component, package.Reason,
                    plan.RebaseTargets.Contains(new(id, name)), package.Action == Blocked));
            }
        }
        foreach (var mod in library.Mods.Where(m => m.Enabled && plan.UnavailableMods.Contains(m.ModId)))
            issues.Add(new(mod.ModId, mod.FileSha256, mod.FileName, "Mod file", "Missing, unreadable or changed .arkive file.", false, true));
        return new(library.GamePackagesDirectory, issues)
        {
            GameBuild = Discovery.GameBuildStamp.Read(library.GamePackagesDirectory),
            Selection = SelectionOf(library),
            Repairable = CompatibleRepairs(plan).Packages.Select(p => p.PhysicalPackageName).ToArray()
        };
    }

    public IEnumerable<ModUpdateIssue> Current(ArkiveModLibraryManifest library)
    {
        if (Issues.Count == 0 || !Matches(library)) yield break;
        foreach (var issue in Issues)
            if (library.Find(issue.ModId) is { Enabled: true } mod && mod.FileSha256 == issue.FileSha256)
                yield return issue;
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(this));
            File.Move(temp, path, true);
        }
        finally { File.Delete(temp); }
    }

    public static ModUpdateReport? Load(string path)
    {
        if (!File.Exists(path)) return null;
        var report = JsonSerializer.Deserialize<ModUpdateReport>(File.ReadAllBytes(path));
        if (report?.Issues == null || report.Issues.Any(i => i == null || string.IsNullOrWhiteSpace(i.ModId) ||
            string.IsNullOrWhiteSpace(i.Package))) throw new InvalidDataException("Incomplete update report.");
        return report;
    }
}

public sealed partial class ArkiveModApplyService
{
    /// <summary>Keep the full selection and conflict resolution. Only independent, reviewed writes may run.
    /// A blocked or draft-bearing file also holds back pending writes sharing its winning mods, transitively.</summary>
    public static ArkiveModApplyPlan CompatibleRepairs(ArkiveModApplyPlan full)
    {
        var held = new HashSet<string>(full.UnavailableMods, StringComparer.OrdinalIgnoreCase);
        held.UnionWith(full.ModsNeedingClientUpdate);
        held.UnionWith(full.Resolution.BlockingTies.SelectMany(t => t.Tied.Select(c => c.ModId)));
        var pending = full.Packages.Where(p => p.Action != None).ToArray();
        var skip = pending.Where(p => p.Action is Blocked or Restore ||
            p.Contributors.Count == 0 || p.Contributors.Any(c => c.IsDraft || c.ModId == null) ||
            (full.RebuildUnavailable && p.Action == Rebuild &&
             p.PhysicalPackageName is not (LooksPackageName or GameDataPackageName or WarningPackageName))).ToHashSet();
        bool more;
        do
        {
            foreach (var file in skip)
                held.UnionWith(file.Contributors.Select(c => c.ModId).OfType<string>());
            more = false;
            foreach (var file in pending)
                if (file.Contributors.Any(c => c.ModId != null && held.Contains(c.ModId)))
                    more |= skip.Add(file);
        } while (more);

        var safe = pending.Where(p => !skip.Contains(p)).ToArray();
        var notes = new List<string>();
        if (skip.Count != 0)
            notes.Add($"Left for review: {skip.Count:N0} file(s). Blocked or linked changes, drafts and removals are not repaired automatically.");
        notes.AddRange(full.BlockingProblems.Take(3));
        return new(full.Resolution, safe, [], notes);
    }

    public async Task<ArkiveModApplyResult> RepairAsync(string reviewedFingerprint,
        IProgress<ArkiveModApplyProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reviewedFingerprint);
        if (_context.GameProcessGuard.FindBlockingProcesses().Count != 0)
            Refuse("APL034", "Close Lost Ark and its launcher before repairing mods.");
        return await ApplyCoreAsync(reviewedFingerprint, progress, cancellationToken, null, repair: true).ConfigureAwait(false);
    }
}
