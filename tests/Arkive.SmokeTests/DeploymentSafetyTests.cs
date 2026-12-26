using static Arkive.SmokeTests.ArkiveModTestFixture;

namespace Arkive.SmokeTests;

internal static class DeploymentSafetyTests
{
    internal static IReadOnlyList<SmokeTestCase> Cases { get; } =
    [
        new("deployment rolls back packages and archives and stops on outside changes", Rollback),
        new("deployment storage respects protection, age, budgets and hard links", Storage),
        new("deployment storage scans batches, reports partial results and cancels", ScanBatches),
        new("deployment verifies repeated profile switches, reuse and damaged alternate", Reuse),
        new("deployment rollback after a live restore preserves prior files and receipts", CancelAfterRestore),
        new("deployment reuses only verified originals for skeletal meshes", MeshCache),
    ];

    private sealed class Interrupt(string path, string clean) : IProgress<ArkiveModApplyProgress>
    {
        public bool Hit { get; private set; }
        public void Report(ArkiveModApplyProgress progress)
        {
            if (progress.Stage != ArkiveModApplyStage.Installing) return;
            Hit = Sha(path) == clean;
            throw new OperationCanceledException();
        }
    }

    private static void CancelAfterRestore()
    {
        var root = Path.Combine(fixtureDirectory, "cancel-after-restore");
        var a = CreateMaterialClient(root, out var clean);
        var b = Path.Combine(Path.GetDirectoryName(a)!, "second.upk");
        WriteMaterialInstancePackage(b);
        var env = CreateEnvironment(Path.Combine(root, "player"));
        var service = CreateApplyService(env, Path.GetDirectoryName(a)!);
        var first = env.Library.ImportAsync(AuthorMaterialMod(root, a, "first", .6f, null)).Result.Entry;
        var second = env.Library.ImportAsync(AuthorMaterialMod(root, b, "second", .8f, null)).Result.Entry;
        env.Library.SetEnabledAsync(first.ModId, true).Wait();
        Assert(service.ApplyAsync().Result.Succeeded, "initial Apply failed");
        var before = (Sha(a), Sha(b));
        env.Library.SetEnabledAsync(first.ModId, false).Wait();
        env.Library.SetEnabledAsync(second.ModId, true).Wait();
        var interrupt = new Interrupt(a, clean);
        try { service.ApplyAsync(progress: interrupt).GetAwaiter().GetResult(); }
        catch (OperationCanceledException) { }
        Assert(interrupt.Hit && !service.RecoveryPending && before == (Sha(a), Sha(b)), "partial commit survived cancellation");
        Assert(service.ApplyAsync().Result.Succeeded && Sha(a) == clean && Sha(b) != before.Item2, "failed to retry");
    }

    private static void MeshCache()
    {
        var root = Path.Combine(fixtureDirectory, "mesh-reuse");
        var package = CreateMaterialClient(root, out var hash);
        var glb = Path.Combine(root, "original.glb");
        var recon = Path.Combine(root, "inspection.json");
        File.WriteAllText(recon, "{}");
        File.WriteAllText(glb, "original");
        var path = Path.Combine(root, SkeletalMeshEditableWorkspaceStore.ManifestFileName);
        File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(new
        {
            SchemaVersion = SkeletalMeshEditableExportService.CurrentSchemaVersion,
            ExportId = "source", ObjectName = "body", SourcePackagePath = package,
            SourcePackageSha256 = hash, NativeExportIndex = 12, ReconnaissanceJsonPath = recon,
            GlbRelativePath = Path.GetFileName(glb), GlbSha256 = Sha(glb), GlbBytes = new FileInfo(glb).Length
        }));
        bool Found(string sha, int index) => ArkiveModMaterializationService.FindOriginalAsync(
            root, package, sha, index, "body", default).GetAwaiter().GetResult() != null;
        Assert(Found(hash, 12) && !Found(hash, 13) && !Found(Sha(glb), 12), "wrong mesh identity");
        File.WriteAllText(glb, "modified");
        Assert(!Found(hash, 12), "a same-length damaged source was reused");
    }

    private static void Rollback()
    {
        var root = Path.Combine(fixtureDirectory, "interrupt");
        var file = CreateMaterialClient(root, out _);
        var packages = Path.GetDirectoryName(file)!;
        var env = CreateEnvironment(Path.Combine(root, "player"));
        var ctx = Context(env, packages) with { GameDataRoot = env.Root, GameProcessGuard = new SyntheticModDeploymentProcessGuard() };
        var ef = Path.GetFullPath(Path.Combine(packages, "..", ".."));
        var original = File.ReadAllBytes(file);
        var stamp = File.GetLastWriteTimeUtc(file);
        var old = Sha(file);
        var other = Path.Combine(root, "alternate");
        File.WriteAllText(other, "replacement");
        var plan = new ArkiveModPackagePlan(Path.GetFileName(file), "test", file, null, ArkiveModPackageAction.Restore, false, null, [], [], "")
            { PreviousHash = old, ContentFingerprint = Sha(other) + ":" };
        void Simulate(bool external)
        {
            using var tx = new ApplyTransaction(ctx, packages);
            foreach (var (name, folder) in new[] { ("data2.lpk", "game-data"), ("data3.lpk", "backups/nightmare-warnings"), ("data4.lpk", "outfit-looks") })
            {
                var archive = Path.Combine(ef, name);
                File.WriteAllText(archive, name);
                var state = Path.Combine(env.Root, folder, "state.json");
                Directory.CreateDirectory(Path.GetDirectoryName(state)!);
                File.WriteAllText(state, "previous");
                File.Copy(other, archive + ".stage");
                tx.Stage(archive + ".stage", archive, state, "updated", Sha(archive));
                Assert(File.ReadAllText(archive) == name, "staging published an archive early");
            }
            tx.ArmAsync([plan], [], default).GetAwaiter().GetResult();
            File.Copy(other, file, true);
            tx.PublishArchives(default);
            Assert(File.ReadAllText(Path.Combine(ef, "data2.lpk")) == "replacement", "archived write missing");
            if (external) File.WriteAllText(file, "patch");
        }
        Simulate(false);
        Assert(File.ReadAllBytes(file).SequenceEqual(original) && File.GetLastWriteTimeUtc(file) == stamp, "rollback changed package");
        Assert(File.ReadAllText(Path.Combine(env.Root, "game-data", "state.json")) == "previous", "lost receipt");
        try { Simulate(true); throw new InvalidOperationException("unexpected overwrite"); }
        catch (IOException) { }
        Assert(ApplyTransaction.Pending(ctx) && File.ReadAllText(file) == "patch", "recovery overwrote patch");
        var service = new ArkiveModApplyService(ctx, CreateMaterializer(env), Composer());
        File.Copy(other, file, true);
        service.RecoverAsync().GetAwaiter().GetResult();
        Assert(!service.RecoveryPending && Sha(file) == old, "recovery failed");
        foreach (var name in new[] { "data2.lpk", "data3.lpk", "data4.lpk" })
            Assert(File.ReadAllText(Path.Combine(ef, name)) == name, "lost original archive");
    }

    private static void ScanBatches()
    {
        var root = Path.Combine(fixtureDirectory, "storage-batches");
        var category = Path.Combine(root, "staging", "패키지");
        Directory.CreateDirectory(category);
        File.WriteAllBytes(Path.Combine(root, "single"), [1, 2, 3]);
        for (int i = 0; i < 320; i++)
        {
            var folder = Directory.CreateDirectory(Path.Combine(category, $"directory-{i:D3}"));
            File.WriteAllBytes(Path.Combine(folder.FullName, "nested"), [0, 0]);
            File.WriteAllBytes(Path.Combine(category, $"sample-{i:D3}"), [1]);
        }
        var progress = new List<long>();
        var scan = StorageInventory.Scan(root, report: (partial, _) => progress.Add(partial.Total));
        Assert(progress is [3, ..] && progress.SequenceEqual(progress.Order()) &&
            scan.Total == 963 && scan.Skipped == 0 && scan.Folders.Length == 2 &&
            scan.Folders[0].Files == 640 && scan.Folders[0].Location == category, "bad directory batch totals");
        using var stop = new CancellationTokenSource();
        try
        {
            StorageInventory.Scan(root, stop.Token, (_, _) => stop.Cancel());
            throw new InvalidOperationException("storage ignored cancellation");
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }

    private static void Storage()
    {
        try { ApplyTransaction.CheckSpace(1024, 2048); throw new InvalidOperationException("unsafe rollback capacity"); }
        catch (IOException) { }
        ApplyTransaction.CheckSpace(128L << 20, 32L << 20);
        var root = Path.Combine(fixtureDirectory, "inventory");
        string Add(string rel, int days)
        {
            var path = Path.Combine(root, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, new byte[1024 * 64]);
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-days));
            return path;
        }
        var old = Add("cache/model-viewer/old", 48);
        var active = Add("cache/model-viewer/new", 0);
        var reused = Add("cache/model-viewer/reopened", 10);
        var disposable = Add("cache/model-viewer/budget", 5);
        var protectedFiles = new[] { Add("backups/original", 90), Add("mods/asset.arkive", 90), Add("staging/drafts/edit", 90) };
        var linked = OperatingSystem.IsWindows() && Link(Path.Combine(root, "backups/alias"), protectedFiles[0], IntPtr.Zero);
        var before = StorageInventory.Scan(root);
        Assert(before.Total == 7 * 65536 && before.SharedBytes == (linked ? 65536 : 0), "storage double counted");
        var caches = new ArkiveCacheCleanup(root) { BudgetBytes = 65536 };
        var plan = caches.Plan();
        Assert(plan.Items.Count == 3, "budget includes active files");
        ArkiveCacheCleanup.MarkUsed(reused);
        var removed = caches.Remove(plan);
        var after = StorageInventory.Scan(root);
        Assert(removed.Count == 2 && !File.Exists(old) && !File.Exists(disposable) &&
            File.Exists(active) && File.Exists(reused) && protectedFiles.All(File.Exists) && after.Total == 5 * 65536, "unsafe trim");
        Console.WriteLine($"Storage: {before.Total} -> {after.Total}, counted once: {after.SharedBytes}");
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern bool Link(string name, string existing, IntPtr security);

    private static void Reuse()
    {
        var root = Path.Combine(fixtureDirectory, "reuse");
        var file = CreateMaterialClient(root, out _);
        var env = CreateEnvironment(Path.Combine(root, "player"));
        var service = CreateApplyService(env, Path.GetDirectoryName(file)!);
        var a = env.Library.ImportAsync(AuthorMaterialMod(root, file, "one", .6f, null)).Result.Entry;
        var b = env.Library.ImportAsync(AuthorMaterialMod(root, file, "two", .8f, null)).Result.Entry;
        env.Library.SetEnabledAsync(a.ModId, true).Wait();
        env.Library.SetPriorityAsync(b.ModId, 10).Wait();
        void Switch(bool alt, int expected)
        {
            env.Library.SetEnabledAsync(b.ModId, alt).Wait();
            var result = service.ApplyAsync().GetAwaiter().GetResult();
            Assert(result.Succeeded && result.RebuiltPackageCount == expected &&
                ReadMaterial(file).ScalarParameters.Single().Value == (alt ? .8f : .6f), "wrong profile or reuse count");
        }
        Switch(false, 1);
        Switch(true, 1);
        Switch(false, 0);
        var alternate = env.Packages.LoadAsync().Result.Single().Manifest.Revisions.Last();
        File.WriteAllText(alternate.PayloadPath, "bad payload");
        Switch(true, 1);
    }
}
