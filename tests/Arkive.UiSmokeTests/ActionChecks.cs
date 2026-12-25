using System.IO;
using System.Text.Json;
using System.Windows;
using Arkive.App;
using Arkive.Core.Archives;
using Arkive.Core.Discovery;
using Arkive.Core.External;
using Arkive.Core.Packages;
using Arkive.Core.Skills;
using Arkive.Core.Viewer;

internal static class ActionChecks
{
    // Opt-in: use installed packages and an existing library index. Write only viewer caches and the requested still.
    public static async Task Run(string root, string packages, string data, string output, string classFile, int id, int frame)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var token = limit.Token;
        var tool = new UmodelBridge(UmodelLocator.FindExecutable() ?? throw new FileNotFoundException("UModel"));
        var cache = Path.Combine(data, "cache");
        var protection = ChunkProtectionProviderFactory.CreateWesternGlobal();
        var scenes = new ModelViewerSceneService(tool, new ModelViewerCache(Path.Combine(cache, "model-viewer")), protectionProvider: protection);
        var animations = new ModelViewerAnimationService(tool, Path.Combine(scenes.Cache.RootDirectory, "animations"));
        var index = new PackageIndexStore(Path.Combine(cache, "library-index"));
        var db = GameAssetMetadataIndex.Load(Path.Combine(data, "staging", "lpk", "data2-fixed", "arkive-asset-metadata.json"));
        var reader = new UpkPackageReader();
        var assets = new ParticleAssetFinder(index, () => packages, () => db, tool, reader, protection,
            t => scenes.ShaderIndexAsync(packages, null, t), Path.Combine(cache, "particle-textures"), Console.WriteLine);
        var skills = new SkillPreviewService(index, () => packages, () => db, reader, protection,
            animations, scenes, scenes.Cache.RootDirectory, assets, Console.WriteLine);
        var catalogue = await Task.Run(() => AnimationCatalogue.Load(packages, classFile, null, token));
        var row = catalogue.Rows.First(r => r.Action.Data.Id == id && MotionPath.For(r, catalogue.Rows).Count > 0);
        var path = MotionPath.For(row, catalogue.Rows)[0];
        Console.WriteLine($"{path.Label} {path.Order}");
        var (request, pieces) = await Task.Run(() => MainWindow.PrepareMotionBodyAsync(scenes, catalogue.Look, packages, token));
        var playback = await skills.PrepareAsync(request, classFile, id, 0, null, (_, _) => {}, token,
            fullAction: new(row.Action, path, catalogue.Look, pieces));
        var sets = new Dictionary<MotionSet, ModelViewerAnimationSet>();
        foreach (var source in path.Parts.Select(p => p.Clip.Set).Distinct())
            sets[source] = await animations.PrepareAsync(source.Path, source.Info.Name, skills: true, cancellationToken: token);
        var rest = await animations.PrepareRestPoseAsync(sets.First().Value, request.PackagePath, request.ObjectName, token);
        using var full = new ActionPreview(path, sets, rest, token);
        var viewer = new ModelViewerWindow(scenes, tool, Path.Combine(root, "web"), "Dark", _ => null, Console.WriteLine)
        {
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -10000, Top = -10000,
            Width = 1180, Height = 890, ShowInTaskbar = false, ShowActivated = false, RememberViewSettings = false,
            ParticleAssetRoot = assets.CacheRoot, Animations = (_, _) => Task.FromResult<ModelViewerAnimationOffer?>(full.Offer),
        };
        try
        {
            viewer.Show();
            await viewer.ShowSavedModAsync("Action test", request, playback.SceneJson!, token, true, playback);
            var browser = viewer.Browser.CoreWebView2;
            async Task Wait(string condition)
            {
                for (int i = 0; i < 180; i++)
                {
                    if (await browser.ExecuteScriptAsync(condition) == "true") return;
                    await Task.Delay(100, token);
                }
                throw new InvalidDataException(condition + ": " + await browser.ExecuteScriptAsync(
                    "[document.getElementById('animationStatus').textContent,window.arkiveSkills.ui.progress,document.getElementById('skillNative').title,document.getElementById('statusbar').textContent]"));
            }
            await Wait("window.arkiveSkills.player.playing && !document.getElementById('motionFrame').hidden && window.arkiveSkills.player.time>0");
            async Task Seek(int value)
            {
                await browser.ExecuteScriptAsync($"(()=>{{let f=document.getElementById('motionFrame');f.value={value};f.dispatchEvent(new Event('input'))}})()");
                var seconds = value / full.Offer.Set.Animations.Single().Rate;
                await Wait(FormattableString.Invariant($"Math.abs(window.arkiveSkills.player.time - {seconds})<.001"));
            }
            const string stats = "(()=>{const p=window.arkiveSkills.player; return [p.time,p.weapons.map(w=>[w.socket,w.root.visible,w.root.parent.name]),p.effects.length,p.stages.map(s=>s.notifies.length)]})()";
            await Seek(frame);
            await Wait("window.arkiveSkills.player.weapons.length === window.arkiveSkills.player.data.weapons.filter(w=>w.part).length");
            await Wait("window.arkiveSkills.player.effects.length>0 && window.arkiveSkills.player.weapons.some(w=>w.root.visible)");
            await Task.Delay(600, token);
            Console.WriteLine(await browser.ExecuteScriptAsync(stats));
            await Wait("document.getElementById('nativeScene')?.hidden === false");
            var image = await browser.ExecuteScriptAsync("document.getElementById('nativeScene').toDataURL('image/jpeg',.94)");
            await File.WriteAllBytesAsync(output, Convert.FromBase64String(JsonSerializer.Deserialize<string>(image)!.Split(',')[1]), token);
            await browser.ExecuteScriptAsync("document.getElementById('actionWeapons').click()");
            await Wait("window.arkiveSkills.player.effects.length>0 && window.arkiveSkills.player.weapons.every(w=>!w.root.visible)");
            await browser.ExecuteScriptAsync("document.getElementById('actionVfx').click()");
            await Seek(frame / 2);
            await Wait("window.arkiveSkills.player.effects.length===0");
            await browser.ExecuteScriptAsync("document.getElementById('actionWeapons').click();document.getElementById('actionVfx').click()");
            await Seek(frame);
            await Wait("window.arkiveSkills.player.effects.length>0 && window.arkiveSkills.player.weapons.some(w=>w.root.visible)");
            Console.WriteLine(await browser.ExecuteScriptAsync(stats));
        }
        finally { viewer.Close(); }
    }
}
