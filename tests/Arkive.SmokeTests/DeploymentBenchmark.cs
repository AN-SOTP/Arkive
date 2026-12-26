using Arkive.Core.Diagnostics;
using static Arkive.SmokeTests.ArkiveModTestFixture;

namespace Arkive.SmokeTests;

// Opt-in only. Never accepts a game or library path.
internal static class DeploymentBenchmark
{
    public static void Run()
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
        }
        Console.WriteLine($"Workspace bytes: {Directory.EnumerateFiles(player.Root, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length)}");
        var launch = Path.Combine(root, "startup");
        LaunchFixture.CreateAsync(launch, new LaunchFixtureOptions(MeshEdits: 100, Textures: 50, Effects: 140,
            Materials: 50, Packages: 40, BuildsPerPackage: 0, Mods: 20)).GetAwaiter().GetResult();
        foreach (var name in new[] { "first", "warm1", "warm2", "warm3" })
        {
            var output = Path.Combine(root, name + ".json");
            var run = HiddenDesktop.Run(LaunchSmokeTests.AppExecutable()!,
                $"--measure-startup \"{output}\" --data-root \"{launch}\" --save-caches --wait-background",
                TimeSpan.FromMinutes(2));
            Assert(!run.TimedOut && run.VisibleWindows.Count == 0 && run.ExitCode == 0, $"startup failed ({run.ExitCode})");
            var report = LaunchMeasurementReport.Read(output);
            foreach (var m in report.Moments!)
                Console.WriteLine($"{name} {m.Id} {m.StartupSeconds:F3}s {m.FileOperations} ops {m.BytesRead} bytes");
        }
    }
}
