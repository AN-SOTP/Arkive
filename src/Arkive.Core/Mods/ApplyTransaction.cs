using System.Security.Cryptography;
using System.Text.Json;
using Arkive.Core.GameData;

namespace Arkive.Core.Mods;

// Single writer per library. Only the short live commit is journalled; building and validating are offline.
// Persist relative identifiers, never instructions to write arbitrary paths from a journal.
internal sealed class ApplyTransaction : IDisposable
{
    private sealed record Original(string Kind, string Id, string? Hash, DateTime Written, string[] Allowed);
    private sealed record Journal(string Packages, Original[] Files, Guid Session);
    private readonly ArkiveModApplyContext context;
    private readonly FileStream gate;
    private readonly string directory;
    private readonly List<Original> originals = [];
    private readonly List<(string Path, string Archive, string Receipt, string? State, string Hash)> archives = [];
    private readonly string packages;
    private Guid session = Guid.NewGuid();
    internal Dictionary<string, ModDeploymentInspection> Replacements { get; } = new();
    private bool armed;
    private string JournalPath => Path.Combine(directory, "pending.json");
    internal static string Root(ArkiveModApplyContext c) => Path.Combine(Path.GetFullPath(c.InstallationStateRoot), ".apply");
    internal static bool Pending(ArkiveModApplyContext c) => File.Exists(Path.Combine(Root(c), "pending.json"));

    internal ApplyTransaction(ArkiveModApplyContext context, string packages, bool recover = false)
    {
        this.context = context;
        this.packages = Path.GetFullPath(packages);
        directory = Root(context);
        Directory.CreateDirectory(directory);
        Guard(directory);
        gate = new FileStream(Path.Combine(directory, "writer.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        if (!recover && Pending(context))
        {
            gate.Dispose();
            throw new InvalidOperationException("An interrupted Apply needs recovery. Open Mods → Recover before making changes.");
        }
    }

    private static void Guard(string path)
    {
        for (var current = path; current != null; current = Path.GetDirectoryName(current))
            if ((Directory.Exists(current) || File.Exists(current)) && File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException($"Unexpected link in deployment path: {current}");
    }

    private string Resolve(string kind, string id)
    {
        if (string.IsNullOrWhiteSpace(id) || id is "." or ".." || id != id.Trim() ||
            id.EndsWith('.') || id.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || id.Contains('/') || id.Contains('\\'))
            throw new InvalidDataException("Invalid recovery identifier.");
        const string set = ArkiveModApplyService.UtilitySetId;
        string Data(string name) => Path.Combine(context.GameDataRoot ?? throw new InvalidDataException("Missing data root."), name, "state.json");
        var path = kind switch
        {
            "package" when id.EndsWith(".upk", StringComparison.OrdinalIgnoreCase) => Path.Combine(packages, id),
            "receipt" => Path.Combine(context.InstallationStateRoot, id, ArkiveModDeploymentService.ReceiptFileName),
            "set" when id == set => Path.Combine(context.InstallationStateRoot, "sets", "utility-" + set, ArkiveModSetService.ReceiptFileName),
            "manifest" when id == set => Path.Combine(context.ModSets.RootDirectory, "_quick-actions", set, ArkiveModSetWorkspace.ManifestFileName),
            "archive" when id is "data2.lpk" or "data3.lpk" or "data4.lpk" => Path.Combine(packages, "..", "..", id),
            "state" or "pending" => (id switch
            {
                "data2.lpk" => Data("game-data"),
                "data4.lpk" => Data("outfit-looks"),
                "data3.lpk" => Data(Path.Combine("backups", "nightmare-warnings")),
                _ => throw new InvalidDataException("Unknown archive.")
            }) + (kind == "pending" ? ".pending" : ""),
            _ => throw new InvalidDataException("Unknown recovery entry.")
        };
        path = Path.GetFullPath(path);
        Guard(path);
        return path;
    }

    private static string Hash(string path)
    {
        using var file = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(file));
    }

    private void CheckClosed()
    {
        if (context.Deployment.FindBlockingProcesses().Count != 0 ||
            (originals.Any(o => o.Kind == "archive") && context.GameProcessGuard.FindBlockingProcesses().Count != 0))
            throw new IOException("Close the game before applying or recovering changes.");
    }

    private string CopyPath(int index) => Path.Combine(directory, $"{index}.before");
    private string ReadyPath(string archive) => archive + $".arkive-{session:N}.ready";

    internal static void CheckSpace(long available, long required)
    {
        if (available - required < 64L * 1024 * 1024)
            throw new IOException($"Not enough space for recovery. Free at least {Math.Ceiling((required - available) / 1048576d) + 64:N0} MiB on the Arkive data drive and try again.");
    }

    private void Capture(string kind, string id, string? expected = null, params string[] allowed)
    {
        if (originals.Any(x => x.Kind == kind && x.Id.Equals(id, StringComparison.OrdinalIgnoreCase))) return;
        var path = Resolve(kind, id);
        var copy = CopyPath(originals.Count);
        Guard(copy);
        File.Delete(copy);
        string? hash = null;
        var written = File.GetLastWriteTimeUtc(path);
        if (File.Exists(path))
        {
            using (var input = File.OpenRead(path))
            using (var output = new FileStream(copy, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                if (kind is "archive" or "package")
                    CheckSpace(new DriveInfo(Path.GetPathRoot(copy)!).AvailableFreeSpace, input.Length);
                input.CopyTo(output);
                output.Flush(true);
            }
            hash = Hash(copy);
        }
        if (expected != null && !expected.Equals(hash, StringComparison.OrdinalIgnoreCase))
            throw new IOException($"{id} changed during preparation. Review again.");
        originals.Add(new(kind, id, hash, written, allowed));
    }

    internal void Stage(string staged, string archive, string receipt, string? state, string expected)
    {
        var name = Path.GetFileName(archive);
        if (!ArkiveModEditSnapshot.SamePath(Resolve("archive", name), archive) ||
            !ArkiveModEditSnapshot.SamePath(Resolve("state", name), receipt))
            throw new InvalidDataException("Unexpected archive location.");
        var hash = Hash(staged);
        Capture("archive", name, expected, hash);
        Capture("state", name);
        Capture("pending", name);
        var path = ReadyPath(archive);
        Guard(path);
        File.Move(staged, path);
        archives.Add((path, archive, receipt, state, hash));
    }

    internal async Task ArmAsync(ArkiveModPackagePlan[] changing, IReadOnlyList<GuidedTexturePackageEntry> builds, CancellationToken token)
    {
        CheckClosed();
        var byName = builds.ToDictionary(p => Path.GetFileName(p.Manifest.SourcePackagePath), StringComparer.OrdinalIgnoreCase);
        foreach (var plan in changing)
        {
            token.ThrowIfCancellationRequested();
            if (!ArkiveModEditSnapshot.SamePath(Resolve("package", plan.PhysicalPackageName), plan.SourcePackagePath!))
                throw new InvalidDataException("Unexpected package location.");
            var clean = plan.ContentFingerprint.Split(':')[0];
            var allowed = new List<string> { clean };
            if (plan.ActiveBundleManifestPath != null)
                Capture("receipt", (await ArkiveModBundleService.LoadBundleAsync(plan.ActiveBundleManifestPath, token).ConfigureAwait(false)).ModId);
            if (byName.TryGetValue(plan.PhysicalPackageName, out var build))
            {
                var revision = build.Manifest.Revisions.Single(r => r.RevisionId == build.Manifest.LatestRevisionId);
                var bundle = await ArkiveModBundleService.LoadBundleAsync(revision.ModBundleManifestPath, token).ConfigureAwait(false);
                if (!bundle.RequiredSourcePackageSha256.Equals(clean, StringComparison.OrdinalIgnoreCase) ||
                    !Hash(revision.PayloadPath).Equals(bundle.PayloadSha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Prepared package does not match the plan.");
                allowed.Add(bundle.PayloadSha256);
                Capture("receipt", bundle.ModId);
                if (plan.RestoreFirst && plan.ActiveBundleManifestPath is { } active &&
                    !bundle.PayloadSha256.Equals(plan.PreviousHash, StringComparison.OrdinalIgnoreCase))
                {
                    var prior = await context.Deployment.InspectForRecoveryAsync(context.DeploymentRequest(active), token)
                        .ConfigureAwait(false);
                    if (!prior.CanRestore || !prior.BackupVerified || prior.Receipt == null ||
                        !prior.Bundle.PayloadSha256.Equals(plan.PreviousHash, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("Previously installed build no longer matches its backup or receipt.");
                    Replacements.Add(build.Manifest.PackageProjectId, prior);
                }
            }
            Capture("package", plan.PhysicalPackageName, plan.PreviousHash!, allowed.ToArray());
        }
        if (builds.Count != 0)
        {
            Capture("set", ArkiveModApplyService.UtilitySetId);
            Capture("manifest", ArkiveModApplyService.UtilitySetId);
        }
        if (originals.Count == 0) return;
        token.ThrowIfCancellationRequested();
        var temp = JournalPath + ".new";
        File.Delete(temp);
        using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(output, new Journal(packages, originals.ToArray(), session));
            output.Flush(true);
        }
        File.Move(temp, JournalPath);
        armed = true;
    }

    internal void PublishArchives(CancellationToken token)
    {
        foreach (var item in archives)
        {
            token.ThrowIfCancellationRequested();
            CheckClosed();
            var old = originals.Single(x => x.Kind == "archive" && x.Id == Path.GetFileName(item.Archive));
            if (Hash(item.Archive) != old.Hash || Hash(item.Path) != item.Hash)
                throw new IOException($"{old.Id} changed before commit.");
            if (item.State == null)
            {
                File.Move(item.Path, item.Archive, true);
                File.Delete(item.Receipt);
            }
            else ArchiveCommit.Replace(item.Path, item.Archive, item.Receipt, item.State);
            if (Hash(item.Archive) != item.Hash) throw new IOException("Archive verification failed.");
        }
    }

    internal void Complete()
    {
        if (armed) File.Delete(JournalPath);
        armed = false;
    }

    internal void Recover()
    {
        if (!Pending(context)) return;
        Guard(JournalPath);
        var record = JsonSerializer.Deserialize<Journal>(File.ReadAllBytes(JournalPath)) ?? throw new InvalidDataException("Missing journal.");
        if (!ArkiveModEditSnapshot.SamePath(record.Packages, packages)) throw new IOException("Select the original game directory first.");
        if (record.Session == Guid.Empty || record.Files is not { Length: > 0 } ||
            record.Files.Any(f => f == null || f.Allowed == null))
            throw new InvalidDataException("Invalid Apply recovery journal. Recovery files were kept.");
        session = record.Session;
        originals.Clear();
        originals.AddRange(record.Files);
        RollBack();
    }

    private void RollBack()
    {
        CheckClosed();
        var todo = new List<(Original Item, string Path, string Copy, string? Current)>();
        for (var i = 0; i < originals.Count; i++)
        {
            var item = originals[i];
            var path = Resolve(item.Kind, item.Id);
            var copy = CopyPath(i);
            Guard(copy);
            var current = File.Exists(path) ? Hash(path) : null;
            if (item.Kind is "archive" or "package" &&
                (item.Hash == null || current == null || current != item.Hash && !item.Allowed.Contains(current, StringComparer.OrdinalIgnoreCase)))
                throw new IOException($"Recovery stopped. {item.Id} no longer matches this Apply. Original saved in {directory}.");
            if (current == item.Hash) continue;
            if (item.Hash != null && Hash(copy) != item.Hash) throw new IOException($"Recovery copy damaged: {item.Id}.");
            todo.Add((item, path, copy, current));
        }
        foreach (var (item, path, copy, current) in todo.OrderBy(f => f.Item.Kind is "package" or "archive" ? 0 : 1))
        {
            if (item.Hash == null) { File.Delete(path); continue; }
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + ".recover-" + Guid.NewGuid().ToString("N");
            try
            {
                File.Copy(copy, temp);
                File.SetLastWriteTimeUtc(temp, item.Written);
                if (Hash(temp) != item.Hash || (File.Exists(path) ? Hash(path) : null) != current)
                    throw new IOException($"Recovery interrupted: {item.Id} changed.");
                File.Move(temp, path, true);
                if (Hash(path) != item.Hash) throw new IOException($"Recovery could not verify {item.Id}.");
            }
            finally { File.Delete(temp); }
        }
        foreach (var item in originals.Where(x => x.Kind == "archive"))
        {
            var stage = ReadyPath(Resolve(item.Kind, item.Id));
            Guard(stage);
            if (File.Exists(stage) && item.Allowed.Contains(Hash(stage))) TryRemove(stage);
        }
        File.Delete(JournalPath);
        armed = false;
    }

    public void Dispose()
    {
        try
        {
            if (armed) RollBack();
            foreach (var item in archives) TryRemove(item.Path);
            if (!Pending(context))
                foreach (var file in Directory.EnumerateFiles(directory, "*.before"))
                    if (int.TryParse(Path.GetFileNameWithoutExtension(file), out _)) TryRemove(file);
        }
        finally { gate.Dispose(); }
    }

    private static void TryRemove(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
