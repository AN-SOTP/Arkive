using System.Reflection;
using System.IO;
using System.Text.Json;
using Arkive.Core.Archives;
using Arkive.Core.Animations;
using Arkive.Core.External;
using Arkive.Core.Proportions;
using Arkive.Core.Viewer;
using System.Windows;
using System.Windows.Controls;
using Arkive.App;
using Arkive.Core.Extraction;
using Arkive.Core.Skills;
using static Program;

internal static class AnimationChecks
{
    // Optional native still from already prepared local parts. Never re-export a library or load a mod.
    internal static async Task CaptureAsync(string root, string packages, string output, string[] parts)
    {
        var cache = Path.GetDirectoryName(Path.GetFullPath(parts[0]))!;
        var pieces = parts.Select(dir =>
        {
            string path = Path.Combine(dir, "scene.json");
            return new ModelViewerSceneResult(dir, path, JsonSerializer.Deserialize<ModelViewerScene>(
                File.ReadAllBytes(path), ModelViewerSceneService.JsonOptions)!, true);
        }).ToArray();
        var mesh = pieces[0].Scene.Object;
        var request = new ModelViewerRequest(mesh.PackagePath, mesh.PackageAlias, packages, mesh.ExportIndex, 0, 0,
            mesh.ClassName, mesh.ObjectName);
        var tool = new UmodelBridge(UmodelLocator.FindExecutable() ?? throw new FileNotFoundException("UModel"));
        var scenes = new ModelViewerSceneService(tool, new ModelViewerCache(cache),
            protectionProvider: ChunkProtectionProviderFactory.CreateWesternGlobal());
        ModelViewerAnimationOffer? offer = null;
        using var custom = Environment.GetEnvironmentVariable("ARKIVE_MOTION_IMPORT") is { } file
            ? await CustomPreview(file) : null;
        async Task<MotionPreview.Custom> CustomPreview(string path)
        {
            string Env(string key) => Environment.GetEnvironmentVariable("ARKIVE_MOTION_" + key) ?? throw new InvalidDataException(key);
            var row = AnimationCatalogue.Load(packages, Env("CLASS")).Rows.First(r => r.Name.Equals(Env("CLIP"), StringComparison.OrdinalIgnoreCase) && r.CanCompare);
            var target = row.Clip!;
            var plays = int.Parse(Environment.GetEnvironmentVariable("ARKIVE_MOTION_PLAYS") ?? "1");
            var imported = await AnimationWorkshop.ImportAsync(Env("CLEAN"), row, path, default, plays);
            var animations = new ModelViewerAnimationService(tool, Path.Combine(cache, "animations"));
            var set = await animations.PrepareAsync(Env("CLEAN"), target.Set.Info.Name, cancellationToken: default);
            var rest = await animations.PrepareRestPoseAsync(set, request.PackagePath, request.ObjectName, default);
            return new MotionPreview.Custom(set, rest, target, imported);
        }
        if (custom != null) offer = custom.Offer;
        else if (Environment.GetEnvironmentVariable("ARKIVE_ANIMATION_CACHE") is { } directory)
        {
            var set = JsonSerializer.Deserialize<ModelViewerAnimationSet>(File.ReadAllText(Path.Combine(directory, "animations.json")),
                JsonSerializerOptions.Web)! with { Directory = directory };
            var selected = set.Animations.Single(c => c.Name == "sc_surprise_1");
            offer = new(set with { Animations = [selected] }, Environment.GetEnvironmentVariable("ARKIVE_MOTION_REST")!)
                { InitialFile = selected.File };
        }
        var viewer = new ModelViewerWindow(scenes, tool, Path.Combine(root, "web"), "Dark", _ => null, Console.WriteLine)
        {
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -10000, Top = -10000,
            Width = 1180, Height = 890, ShowInTaskbar = false, ShowActivated = false, RememberViewSettings = false,
            Animations = (_, _) => Task.FromResult(offer),
        };
        try
        {
            viewer.Show();
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(1));
            var scene = BodyProportionSceneCombiner.Combine(pieces, cache).SceneJson;
            if (offer != null)
            {
                await viewer.ShowSavedModAsync("Emote test", request, scene, cts.Token, motionPreview: true);
                var browser = viewer.Browser.CoreWebView2;
                for (int i = 0; i < 100; i++)
                {
                    if (await browser.ExecuteScriptAsync("document.getElementById('animationStatus').textContent.includes('frames')") == "true") break;
                    await Task.Delay(100, cts.Token);
                }
                if (custom != null)
                {
                    var frame = int.Parse(Environment.GetEnvironmentVariable("ARKIVE_MOTION_FRAME") ?? "0");
                    Console.WriteLine(await browser.ExecuteScriptAsync($$"""
                        (() => {
                          const slider=document.getElementById('motionFrame');
                          slider.value={{frame}}; slider.dispatchEvent(new Event('input'));
                          const v=window.arkiveViewer;
                          v.backdrop=()=>[.018,.018,.021]; v.controls.update(); v.requestRender();
                          return document.getElementById('animationStatus').textContent;
                        })()
                        """));
                }
                else Console.WriteLine(await browser.ExecuteScriptAsync("""
                    (() => {
                      const slider=document.getElementById('motionFrame');
                      slider.value='34'; slider.dispatchEvent(new Event('input'));
                      const v=window.arkiveViewer;
                      let head;
                      v.state.model.traverse(o=>{ if(o.isBone && /bip001.head/i.test(o.name)) head=o; });
                      if(head) head.getWorldPosition(v.controls.target);
                      v.camera.position.copy(v.controls.target);
                      v.camera.position.x+=.52; v.camera.position.y+=.04; v.camera.position.z+=.11;
                      v.backdrop=()=>[.018,.018,.021]; v.controls.update(); v.requestRender();
                      return [!!head,document.getElementById('animationStatus').textContent];
                    })()
                    """));
                for(int i=0; i<100; i++)
                {
                    if(await browser.ExecuteScriptAsync("document.getElementById('nativeScene')?.hidden === false") == "true") break;
                    await Task.Delay(100, cts.Token);
                }
                await Task.Delay(500, cts.Token);
                var data = await browser.ExecuteScriptAsync("document.getElementById('nativeScene')?.toDataURL('image/jpeg',.95)");
                if(data == "null") throw new InvalidDataException(await browser.ExecuteScriptAsync("document.getElementById('statusbar').textContent"));
                await File.WriteAllBytesAsync(output, Convert.FromBase64String(JsonSerializer.Deserialize<string>(data)!.Split(',')[1]));
                return;
            }
            var still = await viewer.CaptureModAsync(request, scene, cts.Token);
            await File.WriteAllBytesAsync(output, still);
        }
        finally { viewer.Close(); }
    }

    internal static async Task VerifyAsync(string root)
    {
        var window = new MainWindow(root)
        {
            Width = 1100, Height = 740, Left = -5000, Top = -5000,
            ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual
        };
        try
        {
            window.Show();
            await UntilAsync(() => window.WorkspaceContent.IsEnabled && !window.BusyOverlay.IsVisible);
            WorkspaceChecks.Open(window, "Explore");
            window.WorkspacePages.Children.OfType<Button>().Single(b => b.Content as string == "Animations")
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            window.UpdateLayout();
            Check(window.AnimationsTab.IsSelected && window.MotionClass.SelectedValue as string == "BERSERKER_FEMALE",
                "Animation catalogue did not open for Slayer.");
            Check(window.MotionClass.SelectedItem.ToString() == "Slayer · Female Warrior", "Class selection leaks its internal ID.");
            var one = new AnimationSequenceInfo("First", 3, 1, 1, []);
            var two = one with { Name = "Second" };
            var set = new MotionSet("sample", "", new AnimationSetInfo("sample", 1, null, false, true, ["root"], [], [], [one, two]));
            MotionAction Action(int id, string clip, string title) => new("COMMONACTION",
                new(id, title, [new("Main", 1, 1, [new SkillActionNotify("Anim", 0, 1, null, clip, null, [])])]), new(title, "/" + title));
            MotionClip[] clips = [new(set, one), new(set, two)];
            var skill = new MotionAction("Player", new(4, "Example", [
                new("Start", 1, 1, [new SkillActionNotify("Anim", 0, 1, null, "First", null, [])]) { NextStage = 1 },
                new("End", 1, 1, [new SkillActionNotify("Anim", 0, 1, null, "Second", null, [])])]), new("Example"));
            var rows = AnimationCatalogue.Resolve([Action(1, "First", "A"), Action(2, "Second", "B"), Action(3, "Missing", "C"), skill], clips);
            typeof(MainWindow).GetField("_motions", BindingFlags.NonPublic | BindingFlags.Instance)!
                .SetValue(window, new AnimationCatalogue(new("test", null, new Dictionary<string, LookMesh>(), []), rows, clips));
            window.MotionQuery.Text = "/A";
            window.UpdateLayout();
            Check(window.MotionTable.Items.Count == 1 && window.MotionOriginal.IsEnabled &&
                window.MotionDonor.Items.Count == 1 && window.MotionCompare.IsEnabled && window.MotionSave.IsEnabled, "Compatible pair was not offered.");
            Check(window.MotionFbx.IsEnabled == AnimationWorkshop.FbxAvailable && window.MotionPlays.SelectedIndex == 0 &&
                window.MotionCustom.IsEnabled && window.MotionRetargetGlb.IsEnabled && window.MotionPlays.IsEnabled &&
                window.MotionTemplate.IsEnabled && window.MotionName.Text.Contains("Second") &&
                window.MotionRigHint.Text.Contains("3 frames"), "Missing custom authoring controls.");
            window.MotionName.Clear();
            Check(!window.MotionSave.IsEnabled && !window.MotionLibrary.IsEnabled, "Blank names allowed.");
            window.MotionName.Text = "A new emote";
            Check(window.MotionSave.IsEnabled, "Naming the mod did not unlock export.");
            window.MotionQuery.Clear();
            window.MotionCategory.SelectedItem = "Editable emotes";
            Check(window.MotionTable.Items.Count == 2, "Editable filter included unresolved actions.");
            Check(window.MotionName.Text == "A new emote", "Filtering the same target cleared the current edit.");
            window.MotionPlays.SelectedIndex = 1;
            window.MotionTable.SelectedIndex = 1;
            Check(window.MotionPlays.SelectedIndex == 0, "FBX plays leaked across target changes.");
            Check(window.MotionName.Text != "A new emote" && window.MotionName.Text.Contains("First"), "Name leaked across target changes.");
            window.MotionCategory.SelectedIndex = 0;
            window.MotionQuery.Text = "Example";
            Check(window.MotionTable.Items.Count == 2 && window.MotionVariant.Items.Count == 1 && window.MotionFull.IsEnabled &&
                window.MotionOrder.Text == "First → Second" && window.MotionTemplate.IsEnabled, "Missing skill or full preview.");
            typeof(MainWindow).GetMethod("BuildMotionMenu", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, null);
            Check(window.MotionTable.ContextMenu.Items.OfType<MenuItem>().Any(i => i.IsEnabled && Equals(i.Header, window.MotionFull.Content)),
                "Full preview missing from menu.");
            Check(window.MotionTable.ContextMenu.Items.OfType<MenuItem>().Any(i => i.IsEnabled == AnimationWorkshop.FbxAvailable &&
                Equals(i.Header, window.MotionFbx.Content)), "Missing FBX context menu.");
            Check(window.MotionTable.ContextMenu.Items.OfType<MenuItem>().Any(i => i.IsEnabled &&
                Equals(i.Header, window.MotionRetargetGlb.Content)), "Missing GLB retarget context menu.");
            window.MotionQuery.Clear();
            window.MotionLink.SelectedItem = "Unresolved";
            Check(!window.MotionFull.IsEnabled && !window.MotionFbx.IsEnabled && !window.MotionRetargetGlb.IsEnabled &&
                !window.MotionPlays.IsEnabled, "Stale full preview or retarget controls for unresolved row.");
            Check(window.MotionTable.Items.Count == 1 && !window.MotionOriginal.IsEnabled &&
                !window.MotionCompare.IsEnabled && !window.MotionSave.IsEnabled && !window.MotionCustom.IsEnabled, "Unresolved target enabled a preview or save.");
            window.MotionQuery.Text = "not found";
            Check(window.MotionTable.Items.Count == 0 && window.MotionTitle.Text == "", "Stale animation inspector.");
            Check(!window.MotionSave.IsEnabled && !window.MotionTemplate.IsEnabled && !window.MotionLibrary.IsEnabled, "Stale save controls.");
        }
        finally { window.Close(); }
    }
}
