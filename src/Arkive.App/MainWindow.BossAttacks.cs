using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using Arkive.Core.BossAttacks;
using Arkive.Core.Skills;
using Arkive.Core.Viewer;
using Microsoft.Web.WebView2.Core;

namespace Arkive.App;

/// <summary>
/// Boss Attacks (Early Preview): a page that lists the bosses in the game's data and shows their attacks with a
/// timeline of what happens when and where (see <see cref="BossAttackGameData"/> and Viewer/boss-attacks.js). Its 2D
/// map needs only the game's data. Its 3D view is the model viewer's page in a frame of the same page: Arkive
/// prepares the boss's model and the attack's animations and effects as it does for the Asset Viewer's skill preview,
/// and hands them to that frame through the page.
/// </summary>
public partial class MainWindow
{
    private const string BossAttacksViewerHost = "viewer.arkive.local";
    private const string BossAttacksSceneHost = "scenes.arkive.local";

    private static readonly JsonSerializerOptions BossAttackJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    // The model viewer's own messages are written as its window writes them.
    private static readonly JsonSerializerOptions BossViewerJson = new(JsonSerializerDefaults.Web);

    private bool _bossAttacksStarted;
    private bool _bossAttacksReady;
    private Task<BossAttackGameData>? _bossAttackData;
    private string? _bossAttackDataRoot;

    // The 3D view's frame: whether its page is up, the load it is working on, and what it shows.
    private TaskCompletionSource _bossViewerReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource _bossViewerLoaded = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CancellationTokenSource? _bossViewLoading;
    private string? _bossViewerModel;
    private string? _bossViewerSkillScene;
    private ParticleEditorAssets? _bossParticleAssets;
    private bool _drawingNativeFrame;
    private NativePlayback? _bossPlayback;
    private NativeSceneSource? _bossScene;
    private int _playbackSession;

    private void StopBossPlayback(bool switchingAttack = false)
    {
        _playbackSession = 0;
        if (switchingAttack) _bossPlayback?.SwitchAttack();
        else _bossPlayback?.Dispose();
        _bossPlayback = null;
    }

    private readonly Dictionary<string, ModelViewerRequest> _bossModels = new(StringComparer.OrdinalIgnoreCase);

    private void ResetBossModels()
    {
        ResetAttackAudio();
        ClearBossArena();
        StopBossPlayback();
        _bossViewLoading?.Cancel();
        _bossModels.Clear();
        _bossParticleAssets = null;
        _bossScene?.Dispose();
        _bossScene = null;
        _bossViewerModel = null;
    }

    private async Task StartBossAttacksAsync()
    {
        if (_bossAttacksStarted) return;
        _bossAttacksStarted = true;
        try
        {
            var folder = Path.Combine(_projectRoot, "cache", "webview2");
            Directory.CreateDirectory(folder);
            var environment = await CoreWebView2Environment.CreateAsync(null, folder);
            await BossAttacksBrowser.EnsureCoreWebView2Async(environment);
            var core = BossAttacksBrowser.CoreWebView2;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.SetVirtualHostNameToFolderMapping(BossAttacksViewerHost, Path.Combine(AppContext.BaseDirectory, "Viewer"),
                CoreWebView2HostResourceAccessKind.DenyCors);
            // The 3D view reads the model's files and the effects' textures as the Asset Viewer does.
            if (_umodelBridge is not null)
            {
                var scenes = ModelViewerService().Cache.RootDirectory;
                Directory.CreateDirectory(scenes);
                core.SetVirtualHostNameToFolderMapping(BossAttacksSceneHost, scenes, CoreWebView2HostResourceAccessKind.Allow);
                Directory.CreateDirectory(ParticleTextureRoot);
                core.SetVirtualHostNameToFolderMapping("particles.arkive.local", ParticleTextureRoot, CoreWebView2HostResourceAccessKind.Allow);
            }
            ViewerTheme.Connect(this, core);
            core.WebMessageReceived += (_, args) =>
            {
                if (Uri.TryCreate(args.Source, UriKind.Absolute, out var source) && source.Scheme == "https" &&
                    source.Host == BossAttacksViewerHost && source.AbsolutePath == "/boss-attacks.html")
                    _ = OnBossAttacksMessageAsync(args.WebMessageAsJson);
            };
            core.NewWindowRequested += (_, args) => args.Handled = true;
            BossAttacksBrowser.Visibility = Visibility.Visible;
            BossAttacksMessage.Visibility = Visibility.Collapsed;
            var page = new FileInfo(Path.Combine(AppContext.BaseDirectory, "Viewer", "boss-attacks.js"));
            core.Navigate($"https://{BossAttacksViewerHost}/boss-attacks.html?v={(page.Exists ? page.LastWriteTimeUtc.Ticks : 0)}");
        }
        catch (Exception exception) when (exception is WebView2RuntimeNotFoundException or System.Runtime.InteropServices.COMException or
                                              IOException or UnauthorizedAccessException)
        {
            _bossAttacksStarted = false;
            BossAttacksBrowser.Visibility = Visibility.Collapsed;
            BossAttacksMessage.Visibility = Visibility.Visible;
            BossAttacksMessage.Text = exception is WebView2RuntimeNotFoundException
                ? "Boss Attacks needs the Microsoft Edge WebView2 Runtime, which is not installed."
                : $"Boss Attacks could not start: {exception.Message}";
            Log($"Boss Attacks could not start WebView2: {exception}");
        }
    }

    /// <summary>The game data the page reads, opened once per game folder (null when no game folder is chosen).</summary>
    private Task<BossAttackGameData>? BossAttackData()
    {
        if (_libraryRootPath is not { Length: > 0 } root) return null;
        if (_bossAttackData is not null && string.Equals(_bossAttackDataRoot, root, StringComparison.OrdinalIgnoreCase) && !_bossAttackData.IsFaulted)
            return _bossAttackData;
        _bossAttackDataRoot = root;
        var cache = Path.Combine(_projectRoot, "cache", "boss-attacks");
        return _bossAttackData = Task.Run(() => BossAttackGameData.Open(root, cache));
    }

    private void PostBossAttacks(object message)
    {
        if (_bossAttacksReady && BossAttacksBrowser.CoreWebView2 is { } core)
            core.PostWebMessageAsJson(JsonSerializer.Serialize(message, BossAttackJson));
    }

    // A message for the model viewer's page in the 3D view's frame, already written as JSON.
    private void PostBossViewer(string messageJson)
    {
        if (_bossAttacksReady && BossAttacksBrowser.CoreWebView2 is { } core)
            core.PostWebMessageAsJson($"{{\"type\":\"viewer\",\"message\":{messageJson}}}");
    }

    private async Task OnBossAttacksMessageAsync(string json)
    {
        string? type = null;
        var request = 0;
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            type = root.GetProperty("type").GetString();
            switch (type)
            {
                case "ready":
                    ResetAttackAudio();
                    ClearBossArena();
                    _bossAttacksReady = true;
                    // A page that has just loaded has no 3D view yet: whatever an earlier one showed is gone.
                    StopBossPlayback();
                    _bossScene?.Dispose();
                    _bossScene = null;
                    _bossViewLoading?.Cancel();
                    _bossViewerReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    _bossViewerModel = null;
                    _bossViewerSkillScene = null;
                    await SendBossesAsync();
                    break;
                case "attacks":
                {
                    _bossViewLoading?.Cancel();
                    ClearBossArena();
                    var file = root.GetProperty("actionFile").GetString() ?? string.Empty;
                    if (BossAttackData() is not { } loading) return;
                    var data = await loading;
                    var (set, payload) = await Task.Run(() =>
                    {
                        var catalogue = BossAttackSet.Of(data.Catalogue(file));
                        var message = new { type = "attacks", actionFile = file, attacks = catalogue.Attacks, projectiles = catalogue.Projectiles };
                        return (catalogue, JsonSerializer.Serialize(message, BossAttackJson));
                    });
                    if (_bossAttacksReady) BossAttacksBrowser.CoreWebView2?.PostWebMessageAsJson(payload);
                    Log($"Boss Attacks: {file} has {set.Attacks.Count} attack(s) and {set.Projectiles.Count} projectile(s).");
                    break;
                }
                case "viewer":
                    // The frame's page: "ready" once it is up, "loaded" each time it has put a scene on screen.
                    switch (root.GetProperty("message").GetProperty("type").GetString())
                    {
                        case "ready": _bossViewerReady.TrySetResult(); break;
                        case "loaded": _bossViewerLoaded.TrySetResult(); break;
                    }
                    break;
                case "arena":
                    await SetBossArenaAsync(root);
                    break;
                case "lighting":
                {
                    var set = await FindViewerEnvironmentsAsync(CancellationToken.None);
                    var folder = set == null ? string.Empty : ModelViewerService().Cache.RootDirectory;
                    PostBossViewer(JsonSerializer.Serialize(ModelViewerWindow.EnvironmentMessage(folder, set), BossViewerJson));
                    break;
                }
                case "nativeStart":
                case "nativeDraw":
                case "nativeStop":
                {
                    int session = root.GetProperty("session").GetInt32();
                    if (session <= 0 || type != "nativeStart" && session != _playbackSession) return;
                    try
                    {
                        if (type == "nativeStop")
                            StopBossPlayback(root.TryGetProperty("switchingAttack", out var switching) && switching.ValueKind == JsonValueKind.True);
                        else if (type == "nativeDraw")
                        {
                            if (_bossPlayback is { } playback) await playback.DrawAsync(root.GetProperty("size").GetInt32());
                        }
                        else
                        {
                            StopBossPlayback();
                            _playbackSession = session;
                            if (_bossParticleAssets is not { } liveAssets || _libraryRootPath is not { } liveRoot)
                                throw new InvalidDataException("No 3D attack is ready.");
                            var loading = _bossViewLoading?.Token ?? CancellationToken.None;
                            var liveIndex = await ModelViewerService().ShaderIndexAsync(liveRoot, null, loading)
                                ?? throw new InvalidDataException("No game shader cache available.");
                            if (session != _playbackSession || loading.IsCancellationRequested) return;
                            var scene = _bossScene;
                            var cascade = await Task.Run(() => new NativeCascade(liveAssets, scene), loading);
                            if (session != _playbackSession || loading.IsCancellationRequested || scene != _bossScene) return;
                            _bossPlayback = new NativePlayback(BossAttacksBrowser.CoreWebView2, liveAssets, liveIndex,
                                ParticleTextureRoot, session, scene, _bossArena, cascade);
                        }
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        if (session != _playbackSession) return;
                        StopBossPlayback();
                        Log($"D3D11 playback: {ex}");
                        PostBossAttacks(new { type = "nativeResult", session, error = ex.Message });
                    }
                    break;
                }
                case "nativeFrame":
                    request = root.GetProperty("request").GetInt32();
                    if (_drawingNativeFrame) return;
                    _drawingNativeFrame = true;
                    try
                    {
                        if (_bossParticleAssets is not { } assets || _libraryRootPath is not { } packages || json.Length > 24_000_000)
                            throw new InvalidDataException("This frame is unavailable or too large.");
                        var token = _bossViewLoading?.Token ?? CancellationToken.None;
                        var index = await ModelViewerService().ShaderIndexAsync(packages, null, token)
                            ?? throw new InvalidDataException("The game shader cache is unavailable.");
                        var snapshot = root.GetProperty("snapshot");
                        var result = await Task.Run(() => NativeParticleRenderer.Render(
                            snapshot.Deserialize<NativeParticleFrame>(BossViewerJson)!, assets, index, ParticleTextureRoot, token), token);
                        token.ThrowIfCancellationRequested();
                        PostBossAttacks(new { type, request, png = result.Png, text = result.Summary });
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        Log($"D3D11 effect snapshot: {ex}");
                        PostBossAttacks(new { type, request, text = ex.Message });
                    }
                    finally { _drawingNativeFrame = false; }
                    break;
                case "attackAudio":
                    await AttackAudioAsync(root);
                    break;
                case "view3d":
                    ResetAttackAudio();
                    request = root.GetProperty("request").GetInt32();
                    var steps = root.GetProperty("steps").EnumerateArray().ToArray();
                    await ShowBossAttackIn3DAsync(request, root.GetProperty("actionFile").GetString() ?? string.Empty,
                        root.GetProperty("model").GetString() ?? string.Empty, root.GetProperty("skill").GetInt32(),
                        steps.Select(step => step.GetProperty("stage").GetInt32()).ToArray(),
                        steps.Select(step => step.GetProperty("duration").GetSingle()).ToArray(),
                        root.TryGetProperty("overlay", out var overlay) && overlay.ValueKind == JsonValueKind.Object
                            ? overlay.Deserialize<SkillPreviewService.RelatedAction>(BossViewerJson) : null);
                    break;
            }
        }
        catch (OperationCanceledException)
        {
            // A newer request for the 3D view replaced this one.
        }
        // The page's requests run unawaited: whatever goes wrong is logged and shown on the page, never lost.
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Log($"Boss Attacks {type} failed: {exception}");
            if (type == "view3d") PostBossAttacks(new { type = "view3dStatus", request, text = $"The 3D view could not be prepared: {exception.Message}", progress = (double?)null, done = true });
            else PostBossAttacks(new { type = "error", message = $"The game data could not be read: {exception.Message}" });
        }
    }

    private async Task SendBossesAsync()
    {
        if (BossAttackData() is not { } loading)
        {
            PostBossAttacks(new { type = "status", text = "Choose the game's Packages folder in the Asset Library first: Boss Attacks reads the game's data from there." });
            return;
        }
        PostBossAttacks(new { type = "status", text = "Reading the game's bosses (the first time takes a little while)…" });
        var data = await loading;
        var bosses = await Task.Run(() => data.Bosses());
        PostBossAttacks(new { type = "bosses", bosses, theme = _effectiveAppearanceTheme });
        Log($"Boss Attacks: {bosses.Count} boss action file(s) listed.");
    }

    /// <summary>
    /// Loads a boss's model (once per boss) and one attack along the page's path into the 3D view's frame: each stage
    /// plays for as long as the page's path gives it, so the two views keep the same time.
    /// </summary>
    private async Task ShowBossAttackIn3DAsync(int request, string actionFile, string model, int skill,
        IReadOnlyList<int> stages, IReadOnlyList<float> seconds, SkillPreviewService.RelatedAction? overlay)
    {
        NativeParticleRenderer.Warmup();
        // What the 3D view is doing, with a bar: of unknown length without a fraction, none once it has stopped.
        void Status(string text, double? progress = null, bool done = false) =>
            PostBossAttacks(new { type = "view3dStatus", request, text, progress, done });
        if (_libraryRootPath is not { Length: > 0 } root || _umodelBridge is null)
        {
            Status("The 3D view needs the game's Packages folder and UModel. Check Library setup, then select 3D view again.", done: true);
            return;
        }
        StopBossPlayback(switchingAttack: true);
        _bossViewLoading?.Cancel();
        var loading = _bossViewLoading = new CancellationTokenSource();
        var token = loading.Token;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var steps = new List<string>();
        void Step(string name) { steps.Add($"{name} {watch.Elapsed.TotalSeconds:0.0}s"); watch.Restart(); }
        if (!_bossModels.TryGetValue(model, out var viewerRequest))
        {
            Status("Reading the boss's appearance…");
            var assets = ParticleAssets();
            var files = assets.PackageFilesAsync(token);
            var look = await Task.Run(() => CharacterLooks.ForLook(root, model, token), token);
            Step("appearance");
            if (!files.IsCompleted) Status("Locating game packages…");
            await files;
            Step("packages");
            Status("Loading the boss's mesh…");
            var located = look?.DefaultMesh is { } mesh ? await assets.FindObjectAsync(mesh.Object, "skeletalmesh", mesh.Package, token) : null;
            Step("mesh");
            token.ThrowIfCancellationRequested();
            viewerRequest = located is null || look?.DefaultMesh is not { } found ? null
                : new ModelViewerRequest(located.PackagePath, found.Package, root, located.Entry.ExportIndex, located.Entry.SerialOffset,
                    located.Entry.SerialSize, located.Entry.ClassName, located.Entry.ObjectName);
            if (viewerRequest is not null)
            {
                Status("Loading the boss's materials…");
                viewerRequest = await SkillPreview().ApplyNpcMaterialsAsync(viewerRequest, look!, token);
                Step("materials");
                token.ThrowIfCancellationRequested();
                _bossModels[model] = viewerRequest;
            }
        }
        if (viewerRequest is null)
        {
            Status($"Could not find the boss's model ({model}). Check the Packages folder and rebuild the Asset Library index, then select 3D view again.", done: true);
            return;
        }
        if (!_bossViewerReady.Task.IsCompleted) Status("Starting the 3D viewer…");
        try { await _bossViewerReady.Task.WaitAsync(TimeSpan.FromSeconds(45), token); }
        catch (TimeoutException)
        {
            throw new TimeoutException("The 3D viewer did not start in time. Select 3D view again to retry.");
        }
        Step("viewer");
        var playback = await SkillPreview().PrepareAsync(viewerRequest, actionFile, skill, 0, null,
            (text, fraction) => Dispatcher.InvokeAsync(() => { if (!token.IsCancellationRequested) Status(text, fraction); }),
            token, stages, seconds, model, overlay);
        token.ThrowIfCancellationRequested();
        Step("skill");
        var sameModel = string.Equals(_bossViewerModel, model, StringComparison.OrdinalIgnoreCase);
        if (playback.SceneJson is { } skillScene && (!sameModel || skillScene != _bossViewerSkillScene))
        {
            Status("Loading the 3D scene…");
            await LoadBossSceneAsync(skillScene, $"https://{BossAttacksSceneHost}/", skillScene: true, keepView: sameModel, token);
            _bossViewerModel = model;
            _bossViewerSkillScene = skillScene;
            Step("look scene");
        }
        else if (playback.SceneJson is null && (!sameModel || _bossViewerSkillScene is not null))
        {
            Status($"Preparing {viewerRequest.ObjectName} (the first time for a boss can take a minute or two)…");
            var progress = new Progress<ModelViewerProgress>(update => { if (!token.IsCancellationRequested) Status($"{update.Stage}: {update.Detail}…"); });
            var scene = await Task.Run(() => ModelViewerService().PrepareAsync(viewerRequest, progress, token), token);
            token.ThrowIfCancellationRequested();
            var baseUrl = $"https://{BossAttacksSceneHost}/{Uri.EscapeDataString(Path.GetFileName(scene.Directory))}/";
            var json = await Task.Run(() => JsonSerializer.Serialize(scene.Scene, ModelViewerSceneService.JsonOptions), token);
            token.ThrowIfCancellationRequested();
            await LoadBossSceneAsync(json, baseUrl, skillScene: false, keepView: sameModel, token);
            _bossViewerModel = model;
            _bossViewerSkillScene = null;
            Step("model");
        }
        var message = await Task.Run(() => JsonSerializer.Serialize(playback.Message, BossViewerJson), token);
        token.ThrowIfCancellationRequested();
        _bossParticleAssets = playback.Assets;
        PostBossViewer(message);
        _attackAudioRequest = request;
        _attackSounds = playback.Sounds;
        PostBossAttacks(new { type = "view3dReady", request, sounds = playback.Sounds });
        // How long each part took and what Arkive holds in memory, so a slow or heavy session can be read from the log.
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        Log($"Boss Attacks: 3D view shows {actionFile} skill {skill} on {viewerRequest.PackageAlias}.{viewerRequest.ObjectName}, stages {string.Join(",", stages)}; " +
            $"{string.Join(", ", steps)}; managed {GC.GetTotalMemory(false) / (1024 * 1024):N0} MB, working set {process.WorkingSet64 / (1024 * 1024):N0} MB.");
        if (GC.GetTotalMemory(false) > 1024L * 1024 * 1024)
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, blocking: false, compacting: false);
    }

    // Hands the frame a scene and waits until it is on screen.
    private async Task LoadBossSceneAsync(string sceneJson, string baseUrl, bool skillScene, bool keepView, CancellationToken token)
    {
        _bossViewerLoaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var theme = _effectiveAppearanceTheme.Equals("Light", StringComparison.OrdinalIgnoreCase) ? "light" : "dark";
        PostBossViewer($"{{\"type\":\"load\",\"theme\":\"{theme}\",\"keepView\":{(keepView ? "true" : "false")}," +
                       $"\"skillScene\":{(skillScene ? "true" : "false")},\"hasEdits\":false,\"remember\":false," +
                       $"\"baseUrl\":{JsonSerializer.Serialize(baseUrl)},\"scene\":{sceneJson}}}");
        await _bossViewerLoaded.Task.WaitAsync(TimeSpan.FromMinutes(5), token);
        var folder = ModelViewerService().Cache.RootDirectory;
        _bossScene?.Dispose();
        _bossScene = new NativeSceneSource(sceneJson, skillScene ? folder :
            Path.Combine(folder, Uri.UnescapeDataString(new Uri(baseUrl).AbsolutePath.Trim('/'))));
    }

    private async Task<BossActor?> FindBossActorAsync(long npc, CancellationToken token)
    {
        if (BossAttackData() is not { } loading) return null;
        var data = await loading.WaitAsync(token);
        return await Task.Run(() => data.Actor(npc, token), token);
    }

    /// <summary>
    /// A monster skill as Boss Attacks reads it, for the skill preview's hit areas and a path's stage ends; null when it
    /// can't be read, which only leaves the areas out.
    /// </summary>
    private async Task<BossAttack?> FindBossAttackAsync(string actionFile, int skill, CancellationToken cancellationToken)
    {
        if (BossAttackData() is not { } loading) return null;
        try
        {
            var data = await loading.WaitAsync(cancellationToken);
            return await Task.Run(() => data.Attacks(actionFile, cancellationToken).FirstOrDefault(attack => attack.Id == skill), cancellationToken);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or
                                              Microsoft.Data.Sqlite.SqliteException)
        {
            Log($"Skill preview: hit areas of {actionFile} skill {skill} could not be read: {exception.Message}");
            return null;
        }
    }
}
