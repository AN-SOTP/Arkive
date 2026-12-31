using System.Security.Cryptography;
using System.Text.Json;
using Arkive.Core.GameData;
using Arkive.Core.Skills;

namespace Arkive.Core.Mods;

public sealed class NightmareWarningArchive
{
    private const string LegacyOriginal = "01046372317714FB67AC0C44B85D0756CB17E7E6BAD396BDB2870D9E1369DCD4";
    // Steam build 27780391 repacked the same action data. Keep each exact original
    // separate so a restore always uses the backup for the installed build.
    private static readonly string[] Originals =
    [
        LegacyOriginal,
        "4043C163D3E0CD89A9ACC5B43BDBA341E2551ED9987B9244ED8C3376C9008070",
        "A8603E44331B9C3E0A6186A3A89D785551043AF1AAE0E5B59707CE6FC3AC1907",
    ];
    private static bool Known(string? hash) => Array.IndexOf(Originals, hash) >= 0;
    private static readonly string[] Actions = ["MN_BOIM_01", "MN_CNBG_00", "MN_CNBZ_00", "MN_CNGP_00", "MN_CNGT_00", "MN_CNPE_00", "MN_CNPT_00"];
    private const string Folder = "/EFGame_Extra/ClientData/XmlData/Action/";
    private static readonly SemaphoreSlim Writing = new(1, 1);
    private sealed record State(string Archive, string Applied, DateTime OriginalTime)
    {
        // Older deployments only supported one client, so their state has no source field.
        public string Original { get; init; } = LegacyOriginal;
    }

    private readonly string _statePath;
    private readonly string _folder;
    private readonly IModDeploymentProcessGuard _guard;
    public string ArchivePath { get; }

    internal NightmareWarningArchive(string packages, string root, IModDeploymentProcessGuard guard)
    {
        ArchivePath = Path.GetFullPath(Path.Combine(packages, "..", "..", "data3.lpk"));
        _folder = Path.Combine(root, "backups", "nightmare-warnings");
        _statePath = Path.Combine(_folder, "state.json");
        _guard = guard;
    }

    internal static bool Supports(NightmareWarningRecipe recipe) =>
        Known(recipe.SourceSha256) && recipe.Actions != null && recipe.Actions.SequenceEqual(Actions);

    private string Backup(string hash) => Known(hash) ? Path.Combine(_folder, hash + ".lpk")
        : throw new InvalidDataException("Unknown data3.lpk source version.");

    private State? Read(bool writing = false) =>
        ArchiveCommit.Read<State>(ArchivePath, _statePath, writing, new(), state => state.Applied);

    public bool Installed() => Installed(Read());

    private bool Installed(State? state) => state != null && ArchivePath.Equals(state.Archive, StringComparison.OrdinalIgnoreCase)
        && File.Exists(ArchivePath) && ArchiveCommit.Matches(ArchivePath, state.Applied);

    internal ArkiveModPackagePlan? Plan(ArkiveModLibraryEntry? mod)
    {
        var state = Read();
        if (mod == null && state == null) return null;
        var installed = Installed(state);
        if (mod == null && !installed) return null;
        var original = mod?.Manifest.NightmareWarnings?.SourceSha256 ?? state!.Original;
        var problem = !File.Exists(ArchivePath) ? "The game's data3.lpk is missing."
            : !Known(original) || (installed ? state!.Original != original : !ArchiveCommit.Matches(ArchivePath, original))
                ? "This version of data3.lpk does not match the original required by the mod."
            : installed && (!File.Exists(Backup(original)) || !ArchiveCommit.Matches(Backup(original), original)) ? "The original data3.lpk backup is missing or changed."
            : null;
        var action = problem != null ? ArkiveModPackageAction.Blocked
            : mod == null ? ArkiveModPackageAction.Restore
            : installed ? ArkiveModPackageAction.None : ArkiveModPackageAction.Rebuild;
        return new(ArkiveModApplyService.WarningPackageName, "Action archive", ArchivePath, null, action, false, null,
            mod == null ? [] : [new(mod.ModId, mod.Manifest.Name, mod.Priority, "Action archive", null, "data3.lpk", false)],
            [], problem ?? (mod == null ? "Restore the verified original data3.lpk." : "Apply the mod's action changes to data3.lpk."))
        { ContentFingerprint = ArchivePath + ":" + (installed ? state!.Applied : original) };
    }

    internal async Task WriteAsync(bool restore, string fingerprint, CancellationToken token)
    {
        await Writing.WaitAsync(token).ConfigureAwait(false);
        var staged = ArchivePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Ready();
            var state = Read(writing: true);
            var expected = restore ? state?.Applied : Originals.FirstOrDefault(hash => fingerprint == ArchivePath + ":" + hash);
            if (expected == null || (restore && !Installed(state)) || fingerprint != ArchivePath + ":" + expected || !ArchiveCommit.Matches(ArchivePath, expected))
                throw new InvalidDataException("data3.lpk changed after review. Check the plan again.");
            var original = restore ? state!.Original : expected;
            var backup = Backup(original);
            if (restore)
            {
                File.Copy(backup, staged);
                if (!ArchiveCommit.Matches(staged, original)) throw new InvalidDataException("Backup hash mismatch.");
                File.SetLastWriteTimeUtc(staged, state!.OriginalTime);
                if (!ArchiveCommit.Matches(ArchivePath, expected)) throw new InvalidDataException("data3.lpk changed during restore.");
                Ready();
                ArchiveCommit.Restore(staged, ArchivePath, _statePath, expected);
                return;
            }
            var originalTime = File.GetLastWriteTimeUtc(ArchivePath);
            Directory.CreateDirectory(_folder);
            if (!File.Exists(backup)) File.Copy(ArchivePath, backup);
            if (!ArchiveCommit.Matches(backup, original)) throw new InvalidDataException("Backup hash mismatch.");
            var changes = Changes(backup, token);
            LostArkDataArchive.Rewrite(backup, changes, staged, token);
            using (var stream = File.OpenRead(staged))
            {
                var entries = LostArkDataArchive.ReadEntries(stream, token);
                foreach (var (path, bytes) in changes)
                    if (!LostArkDataArchive.Read(stream, entries.Single(e => e.Path == path)).AsSpan().SequenceEqual(bytes))
                        throw new InvalidDataException($"Readback failed for {path}.");
            }
            string applied;
            using (var stream = File.OpenRead(staged)) applied = Convert.ToHexString(SHA256.HashData(stream));
            if (!ArchiveCommit.Matches(ArchivePath, original)) throw new InvalidDataException("data3.lpk changed while staging.");
            Ready();
            ArchiveCommit.Replace(staged, ArchivePath, _statePath, JsonSerializer.Serialize(new State(ArchivePath, applied, originalTime) { Original = original }), original);
        }
        finally
        {
            Writing.Release();
            File.Delete(staged);
        }

        void Ready()
        {
            token.ThrowIfCancellationRequested();
            if (_guard.FindBlockingProcesses().Count > 0) throw new InvalidOperationException("Close Lost Ark first.");
        }
    }

    private static Dictionary<string, byte[]> Changes(string original, CancellationToken token)
    {
        using var stream = File.OpenRead(original);
        var entries = LostArkDataArchive.ReadEntries(stream, token);
        var changes = new Dictionary<string, byte[]>();
        foreach (var action in Actions)
        {
            token.ThrowIfCancellationRequested();
            var entry = entries.Single(e => e.Path == Folder + action + ".loa");
            var bytes = LostArkDataArchive.Read(stream, entry);
            var result = NightmareWarnings.Build(bytes);
            if (result.AsSpan().SequenceEqual(bytes)) throw new InvalidDataException($"No matching warnings in {action}.");
            changes.Add(entry.Path, result);
        }
        return changes;
    }
}
