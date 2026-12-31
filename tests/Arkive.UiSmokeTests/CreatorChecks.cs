using System.IO;
using System.Text.Json;
using System.Windows;
using Arkive.App;
using Arkive.Core.Archives;
using Arkive.Core.Assets;
using Arkive.Core.Discovery;
using Arkive.Core.External;
using Arkive.Core.Proportions;
using Arkive.Core.Viewer;

internal static class CreatorChecks
{
    // Opt in with an installed client and existing index. Never change live models or caches.
    public static async Task VerifyAsync(string root, string packages, string libraryIndex, string toolPath, string output)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var token = limit.Token;
        Directory.CreateDirectory(output);
        var tool = new UmodelBridge(toolPath);
        var index = new PackageIndexStore(libraryIndex);
        var paths = await index.PackageFilesByAliasAsync(packages, null, token) ?? throw new InvalidDataException("No index");
        var provider = ChunkProtectionProviderFactory.CreateWesternGlobal();
        var reader = new AssetCatalogReader(protectionProvider: provider);
        var stages = new CharacterCreatorStages(index, reader, provider);
        var service = new ModelViewerSceneService(tool, new ModelViewerCache(Path.Combine(root, "viewer")), protectionProvider: provider)
        {
            CreatorStages = stages
        };
        ModelViewerRequest Find(string alias, string name)
        {
            var file = paths[alias];
            var entry = reader.Read(file).Assets.Single(a => a.ClassName == "skeletalmesh" && a.ObjectName == name);
            return new(file, alias, packages, entry.ExportIndex - 1, entry.SerialOffset, entry.SerialSize, entry.ClassName, entry.ObjectName);
        }
        var face = Find("pc_wr_f_face", "pc_wr_f_00_face_sk");
        var high = service.DetailPartner(face) ?? throw new InvalidDataException("Missing paired head");
        var hair = Find("pc_wr_f_46_hair", "pc_wr_f_46_hair_sk");
        var npc = Find("mn_cnbg_00", "mn_cnbg_00_sk");
        if (service.DetailPartner(high)?.ObjectName != face.ObjectName || service.DetailPartner(npc) != null ||
            await stages.ForModelAsync(packages, npc.ObjectName, token) != null)
            throw new InvalidDataException("Ambiguous or unrelated detail partner");
        foreach (var family in new[] { "wr", "wr_f", "dl", "dk", "gn", "gn_f", "ft", "ft_m", "mg", "sp", "sp_m" })
        {
            var stage = await stages.ForModelAsync(packages, $"pc_{family}_00_face_sk", token);
            if (stage is not { Lights.Length: > 0, OcclusionPower: > 0 } ||
                stage.Lights.Any(l => (l.Channels & 6) == 0 || l.Radius <= 0 || l.Brightness <= 0))
                throw new InvalidDataException($"Missing dynamic lights or matching volume for {family}");
            Console.WriteLine($"PASS {stage.ClassTag}, {stage.Lights.Length} lights, power {stage.OcclusionPower}");
        }

        ModelViewerWindow Window() => new(service, tool, Path.Combine(root, "browser"), "Dark", _ => null, Console.WriteLine)
        {
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -10000, Top = -10000,
            Width = 1210, Height = 900, ShowInTaskbar = false, ShowActivated = false
        };

        async Task Ready(ModelViewerWindow viewer, string name, string lighting)
        {
            string condition = $"window.arkiveViewer?.state?.scene?.object?.objectName === '{name}' && " +
                $"document.getElementById('lightSelect').value === '{lighting}' && document.getElementById('loading').hidden && " +
                "document.getElementById('nativeScene')?.hidden === false";
            for (int n = 0; n < 300; n++)
            {
                if (viewer.Browser.CoreWebView2 is { } page && await page.ExecuteScriptAsync(condition) == "true")
                {
                    await Task.Delay(350, token);
                    return;
                }
                await Task.Delay(100, token);
            }
            var state = await viewer.Browser.CoreWebView2.ExecuteScriptAsync(
                "[window.arkiveViewer?.state?.scene?.object?.objectName,document.getElementById('loading')?.textContent," +
                "document.getElementById('lightSelect')?.value,document.getElementById('skillNative')?.title]");
            throw new InvalidDataException($"No native frame for {name} in {lighting}, current status {state}");
        }

        async Task Capture(ModelViewerWindow viewer, string label)
        {
            var encoded = await viewer.Browser.CoreWebView2.ExecuteScriptAsync(
                "document.getElementById('nativeScene').toDataURL('image/png')");
            var bytes = Convert.FromBase64String(JsonSerializer.Deserialize<string>(encoded)!.Split(',')[1]);
            if (bytes.Length < 8192) throw new InvalidDataException("Empty preview");
            await File.WriteAllBytesAsync(Path.Combine(output, label + ".png"), bytes, token);
        }
        var model = Window();
        try
        {
            model.Show();
            await model.ShowObjectAsync(face);
            await Ready(model, face.ObjectName, "creator");
            await Capture(model, "standard");
            var page = model.Browser.CoreWebView2;
            await page.ExecuteScriptAsync("document.getElementById('meshDetail').click()");
            await Ready(model, high.ObjectName, "creator");
            await Capture(model, "high");
            await page.ExecuteScriptAsync("document.getElementById('meshDetail').click()");
            await Ready(model, face.ObjectName, "creator");
            await page.ExecuteScriptAsync("document.getElementById('lightSelect').value='headlight';" +
                "document.getElementById('lightSelect').dispatchEvent(new Event('change'))");
            await Ready(model, face.ObjectName, "headlight");
            await model.ShowObjectAsync(npc);
            await Ready(model, npc.ObjectName, "studio");
            if (await page.ExecuteScriptAsync("document.getElementById('meshDetail').hidden && " +
                "document.querySelector('#lightSelect option[value=creator]') === null") != "true")
                throw new InvalidDataException("A player-only control leaked to the NPC");
            await model.ShowObjectAsync(hair);
            await Ready(model, hair.ObjectName, "headlight");
            await page.ExecuteScriptAsync("document.querySelector('[data-preset=creator]').click()");
            await Ready(model, hair.ObjectName, "creator");
            await Capture(model, "hair");
        }
        finally { model.Close(); }
        var portrait = Window();
        try
        {
            var parts = new[] { await service.PrepareAsync(high, null, token), await service.PrepareAsync(hair, null, token) };
            var scene = BodyProportionSceneCombiner.Combine(parts, service.Cache.RootDirectory);
            portrait.Show();
            await portrait.ShowSavedModAsync("Creator preview", high, scene.SceneJson, token);
            await Ready(portrait, high.ObjectName, "creator");
            await Capture(portrait, "portrait");
        }
        finally { portrait.Close(); }
        Console.WriteLine("PASS player lighting, mesh detail, saved lighting, NPC isolation and combined preview");
    }
}
