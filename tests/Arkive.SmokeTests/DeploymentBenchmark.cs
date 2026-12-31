using Arkive.Core.Diagnostics;
using static Arkive.SmokeTests.ArkiveModTestFixture;

namespace Arkive.SmokeTests;

// Opt-in only. Never accepts a game or library path.
internal static class DeploymentBenchmark
{
    public static void Run(bool large)
    {
        var root = Path.Combine(fixtureDirectory, "deployment-bench");
        var first = CreateMaterialClient(root, out _);
        var dir = Path.GetDirectoryName(first)!;
        var player = CreateEnvironment(Path.Combine(root, "player"));
        var files = new List<string>();
        var second = new List<string>();
        for (var i = 0; i < 12; i++)
        {
            var file = Path.Combine(dir, $"material-instance-{i}.upk");
            WriteMaterialInstancePackage(file);
            files.Add(file);
            foreach (var b in new[] { false, true })
            {
                var mod = AuthorMaterialMod(root, file, $"Face {i} {b}", b ? .8f : .6f, null);
                var entry = player.Library.ImportAsync(mod).GetAwaiter().GetResult().Entry;
                player.Library.SetPriorityAsync(entry.ModId, b ? 2 : 1).GetAwaiter().GetResult();
                player.Library.SetEnabledAsync(entry.ModId, !b).GetAwaiter().GetResult();
                if (b) second.Add(entry.ModId);
            }
        }
        var apply = CreateApplyService(player, dir);
        foreach (var mode in new[] { "A", "B", "A", "B", "A" })
        {
            foreach (var id in second) player.Library.SetEnabledAsync(id, mode == "B").GetAwaiter().GetResult();
            var result = apply.ApplyAsync().GetAwaiter().GetResult();
            Assert(result.Succeeded, string.Join("; ", result.Packages.Where(p => !p.Succeeded).Select(p => p.Message)));
            Assert(files.All(f => ReadMaterial(f).ScalarParameters.Single().Value == (mode == "B" ? .8f : .6f)),
                "Wrong material after profile change.");
            Assert(!apply.PlanAsync().GetAwaiter().GetResult().HasChanges, "Pending changes after commit");
            Console.WriteLine($"Apply {mode}: {result.Duration.TotalMilliseconds:F0} ms; rebuilt={result.RebuiltPackageCount}");
            Console.WriteLine("  " + string.Join("; ", result.Timings));
        }
        Console.WriteLine($"Workspace bytes: {Directory.EnumerateFiles(player.Root, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length)}");
        var launch = Path.Combine(root, "startup");
        var options = large
            ? new LaunchFixtureOptions(MeshEdits: 180, Textures: 250, Effects: 1100, Materials: 400, Packages: 180,
                BuildsPerPackage: 0, Mods: 100, EnabledShare: .62)
            : new LaunchFixtureOptions(MeshEdits: 100, Textures: 50, Effects: 140,
                Materials: 50, Packages: 40, BuildsPerPackage: 0, Mods: 20);
        var fixture = LaunchFixture.CreateAsync(launch, options).GetAwaiter().GetResult();
        Console.WriteLine($"Startup: {fixture.Mods} mods, {fixture.EnabledEdits} enabled edits, " +
            $"{fixture.DisabledEdits} disabled, {fixture.UnboundEdits} unbound");
        foreach (var name in new[] { "first", "warm1", "warm2", "warm3" })
        {
            var output = Path.Combine(root, name + ".json");
            // Reverse the first two views in separate processes to distinguish shared initialization from mesh work.
            var views = name switch
            {
                "warm2" => " --open-view packages --open-view mesh",
                "warm3" => " --open-view mesh --open-view materials --open-view packages --open-view mod-sets --open-view mod-dependencies",
                _ => "",
            };
            var run = HiddenDesktop.Run(LaunchSmokeTests.AppExecutable()!,
                $"--measure-startup \"{output}\" --data-root \"{launch}\" --save-caches --wait-background{views}",
                TimeSpan.FromMinutes(2));
            Assert(!run.TimedOut && run.VisibleWindows.Count == 0 && run.ExitCode == 0, $"startup failed ({run.ExitCode})");
            var report = LaunchMeasurementReport.Read(output);
            Console.WriteLine($"{name} full hashes: {report.FilesHashed} files, {report.BytesHashed} bytes");
            if (name == "first")
            {
                using var cache = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(Path.Combine(launch, "cache", "file-hashes.json")));
                Console.WriteLine($"  distinct files in saved hash cache: {cache.RootElement.GetArrayLength()}");
            }
            foreach (var m in report.Moments!)
                Console.WriteLine($"{name} {m.Id} {m.StartupSeconds:F3}s {m.FileOperations} ops {m.BytesRead} bytes");
            if (name != "warm1")
                foreach (var step in report.Steps.Where(s => !s.Skipped))
                    Console.WriteLine($"  {step.Id}: {step.Seconds:F3}s (longest UI block {step.UiLongestBlockSeconds:F3}s; " +
                        $"read {step.BytesRead / 1048576d:F1} MiB; {step.FileOperations} file operations)");
        }
    }
}
