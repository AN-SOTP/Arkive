using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json;
using Arkive.App;
using Arkive.Core.BossAttacks;
using Arkive.Core.Discovery;

internal static class BossViewerChecks
{
    // Opt-in installed-client check. No library index, search routes, prepared scenes or live settings.
    internal static async Task RunAsync(MainWindow window, string root, string packages, string data, string? arena)
    {
        var metadata = Path.Combine(data, "staging", "lpk", "data2-fixed", "arkive-asset-metadata.json");
        const string shaders = "game-shader-index.json";
        var source = Path.Combine(data, "cache", "model-viewer", shaders);
        if (File.Exists(source))
            File.Copy(source, Path.Combine(Directory.CreateDirectory(Path.Combine(root, "cache", "model-viewer")).FullName, shaders));
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        // Optionally seed just the supplied Kazeros arena (not the live index) in this disposable profile.
        if (arena != null)
        {
            var folder = Path.Combine(root, "cache", "boss-arenas", new DirectoryInfo(arena).Name);
            Directory.CreateDirectory(Path.Combine(folder, "t"));
            foreach (var file in new[] { "scene.bin", "scene.json", "levels.txt" })
                File.Copy(Path.Combine(arena, file), Path.Combine(folder, file));
            foreach (var file in Directory.EnumerateFiles(Path.Combine(arena, "t")))
                File.Copy(file, Path.Combine(folder, "t", Path.GetFileName(file)));
            typeof(MainWindow).GetField("_zoneMap", flags)!.SetValue(window,
                ZoneMapSidecar.TryLoad(ZoneMapSidecar.GetDefaultPath(metadata)));
        }
        try
        {
            window.ShowInTaskbar = false;
            window.Show();
            await Task.Delay(500);
            var library = typeof(MainWindow).GetField("_libraryRootPath", flags)!;
            library.SetValue(window, packages);
            var index = await Task.Run(() => GameAssetMetadataIndex.Load(metadata));
            typeof(MainWindow).GetField("_gameMetadataIndex", flags)!.SetValue(window, index);
            window.MainTabControl.SelectedItem = window.BossAttacksTab;
            await Program.UntilAsync(() => window.BossAttacksBrowser.CoreWebView2 != null,
                () => window.BossAttacksMessage.Text);
            var page = window.BossAttacksBrowser.CoreWebView2;
            async Task Wait(string condition)
            {
                var watch = Stopwatch.StartNew();
                string? previous = null;
                while (watch.Elapsed.TotalMinutes < 2)
                {
                    if (await page.ExecuteScriptAsync(condition) == "true") return;
                    var status = await page.ExecuteScriptAsync(
                        "['status','viewStatusText','nativeStatus','arenaStatus'].map(id=>document.getElementById(id)?.textContent).join(' ')");
                    if (previous != status) Console.WriteLine(JsonSerializer.Deserialize<string>(status));
                    previous = status;
                    await Task.Delay(200);
                }
                throw new TimeoutException($"Waiting for {condition}: {previous}");
            }
            foreach (var (boss, id) in new[] { ("MN_CNCU_00", 4300002), ("MN_CNBG_00", 4306301), ("MN_KZAN_00", 4285305) })
            {
                var row = $"document.querySelector(\"#bossList [data-file='{boss}']\")";
                await Wait($"!!{row}");
                await page.ExecuteScriptAsync($"document.getElementById('view2dButton').click(); {row}.click()");
                var skill = $"document.querySelector(\"#attackList [data-id='{id}']\")";
                await Wait($"!!{skill}");
                await page.ExecuteScriptAsync($"{skill}.click()");
                if (boss == "MN_CNBG_00")
                {
                    library.SetValue(window, null);
                    await page.ExecuteScriptAsync("document.getElementById('view3dButton').click()");
                    await Wait("document.getElementById('viewStatusText').textContent.includes('Library setup')");
                    library.SetValue(window, packages);
                }
                var watch = Stopwatch.StartNew();
                await page.ExecuteScriptAsync("document.getElementById('view3dButton').click()");
                await Wait("!document.getElementById('fitAttack').disabled && document.getElementById('viewStatus').hidden && " +
                    "document.getElementById('nativeStatus').textContent.startsWith('D3D11') && " +
                    "!!document.querySelector('#view3d iframe')?.contentWindow.arkiveSkills?.player?.warm && " +
                    "document.querySelector('#view3d iframe').contentDocument.getElementById('nativeScene')?.hidden === false");
                Console.WriteLine($"PASS: {boss} {id} native skill preview, {watch.Elapsed.TotalSeconds:0.0}s");
                if (arena == null) continue;
                await page.ExecuteScriptAsync("""
                    const slider = document.getElementById('timeSlider');
                    slider.value = '0.1';
                    slider.dispatchEvent(new Event('input'));
                    document.getElementById('arenaButton').click();
                    """);
                await Wait("!document.getElementById('raidView').hidden && document.getElementById('arenaStatus').textContent.startsWith('Land of Death and Order') && " +
                    "document.getElementById('nativeStatus').textContent.startsWith('D3D11') && " +
                    "document.querySelector('#view3d iframe').contentWindow.arkiveViewer.arenaFloor != null");
                // Inject a discontinuous root sample while playback is paused. The real camera callback
                // must not jump to it, and must converge without another simulation tick.
                await page.ExecuteScriptAsync("""
                    document.getElementById('raidView').click();
                    window.probe = document.querySelector('#view3d iframe').contentWindow.arkiveViewer;
                    window.startX = probe.camera.position.x;
                    window.offset = probe.camera.position.clone().sub(probe.controls.target);
                    probe.state.model.position.x += 4;
                    window.arkiveEmbeddedHost.poseUpdated();
                    window.snapped = Math.abs(probe.camera.position.x - startX) > 0.00001;
                    """);
                Program.Check(await page.ExecuteScriptAsync("window.snapped") == "false", "Raid view snapped on a pose change");
                await Wait("Math.abs(probe.camera.position.x - startX - 4) < .001 && " +
                    "probe.camera.position.clone().sub(probe.controls.target).distanceTo(offset) < .001");
                Console.WriteLine("PASS: Land of Death and Order, paused camera follow and orbit offset");
                break;
            }
        }
        finally
        {
            window.Close();
            if (typeof(MainWindow).GetField("_bossAttackData", flags)!.GetValue(window) is Task<BossAttackGameData> { IsCompletedSuccessfully: true } loaded)
                loaded.Result.Dispose();
        }
    }
}
