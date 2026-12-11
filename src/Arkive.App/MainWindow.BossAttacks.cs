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
    private readonly Dictionary<string, ModelViewerRequest> _bossModels = new(StringComparer.OrdinalIgnoreCase);

    private void ResetBossModels()
    {
        _bossViewLoading?.Cancel();
        _bossModels.Clear();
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
            core.WebMessageReceived += (_, args) => _ = OnBossAttacksMessageAsync(args.WebMessageAsJson);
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

    // The page's own names for Arkive's colours: the theme's surfaces and text, and the accent, hover and selection
    // colours the chosen header sets.
    private static readonly (string Name, string Brush)[] BossAttackColours =
    [
        ("bg", "AppBackgroundBrush"), ("panel", "SurfaceBrush"), ("panel2", "SurfaceAltBrush"),
        ("control", "ControlBackgroundBrush"), ("control-hover", "ControlHoverBrush"), ("control-pressed", "ControlPressedBrush"),
        ("line", "BorderBrush"), ("line-strong", "BorderStrongBrush"),
        ("text", "TextPrimaryBrush"), ("muted", "TextSecondaryBrush"),
        ("accent", "AccentBrush"), ("accent-hover", "AccentHoverBrush"), ("accent-pressed", "AccentPressedBrush"),
        ("accent-text", "AccentTextBrush"), ("sel", "SelectionBrush"), ("sel-text", "SelectionTextBrush"),
    ];

    /// <summary>
    /// Hands the page Arkive's colours as they are now, so its buttons, highlights and selections look like the rest
    /// of the window; sent when the page loads and again whenever the theme or the header changes.
    /// </summary>
    private void PostBossAttacksTheme()
    {
        var colours = new Dictionary<string, string>();
        foreach (var (name, key) in BossAttackColours)
        {
            if (Application.Current.TryFindResource(key) is not System.Windows.Media.SolidColorBrush { Color: var colour }) continue;
            colours[name] = colour.A == 255
                ? $"#{colour.R:x2}{colour.G:x2}{colour.B:x2}"
                : FormattableString.Invariant($"rgba({colour.R}, {colour.G}, {colour.B}, {colour.A / 255.0:0.###})");
        }
        var light = _effectiveAppearanceTheme.Equals("Light", StringComparison.OrdinalIgnoreCase);
        PostBossAttacks(new { type = "theme", theme = light ? "light" : "dark", colours });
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
                    _bossAttacksReady = true;
                    // A page that has just loaded has no 3D view yet: whatever an earlier one showed is gone.
                    _bossViewLoading?.Cancel();
                    _bossViewerReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    _bossViewerModel = null;
                    _bossViewerSkillScene = null;
                    PostBossAttacksTheme();
                    await SendBossesAsync();
                    break;
                case "attacks":
                {
                    var file = root.GetProperty("actionFile").GetString() ?? string.Empty;
                    if (BossAttackData() is not { } loading) return;
                    var data = await loading;
                    var set = await Task.Run(() => BossAttackSet.Of(data.Attacks(file)));
                    PostBossAttacks(new { type = "attacks", actionFile = file, attacks = set.Attacks, projectiles = set.Projectiles });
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
                case "view3d":
                    request = root.GetProperty("request").GetInt32();
                    var steps = root.GetProperty("steps").EnumerateArray().ToArray();
                    await ShowBossAttackIn3DAsync(request, root.GetProperty("actionFile").GetString() ?? string.Empty,
                        root.GetProperty("model").GetString() ?? string.Empty, root.GetProperty("skill").GetInt32(),
                        steps.Select(step => step.GetProperty("stage").GetInt32()).ToArray(),
                        steps.Select(step => step.GetProperty("duration").GetSingle()).ToArray());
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
        IReadOnlyList<int> stages, IReadOnlyList<float> seconds)
    {
        // What the 3D view is doing, with a bar: of unknown length without a fraction, none once it has stopped.
        void Status(string text, double? progress = null, bool done = false) =>
            PostBossAttacks(new { type = "view3dStatus", request, text, progress, done });
        if (_libraryRootPath is not { Length: > 0 } root || _umodelBridge is null)
        {
            Status("The 3D view needs the game's Packages folder, its index in the Asset Library and UModel.", done: true);
            return;
        }
        _bossViewLoading?.Cancel();
        var loading = _bossViewLoading = new CancellationTokenSource();
        var token = loading.Token;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var steps = new List<string>();
        void Step(string name) { steps.Add($"{name} {watch.Elapsed.TotalSeconds:0.0}s"); watch.Restart(); }
        Status("Finding the boss's model…");
        if (!_bossModels.TryGetValue(model, out var viewerRequest))
        {
            var look = await Task.Run(() => CharacterLooks.ForLook(root, model, token), token);
            var located = look?.DefaultMesh is { } mesh ? await ParticleAssets().FindObjectAsync(mesh.Object, "skeletalmesh", mesh.Package, token) : null;
            token.ThrowIfCancellationRequested();
            viewerRequest = located is null || look?.DefaultMesh is not { } found ? null
                : new ModelViewerRequest(located.PackagePath, found.Package, root, located.Entry.ExportIndex, located.Entry.SerialOffset,
                    located.Entry.SerialSize, located.Entry.ClassName, located.Entry.ObjectName);
            if (viewerRequest is not null) _bossModels[model] = viewerRequest;
        }
        if (viewerRequest is null)
        {
            Status($"The boss's model ({model}) is not in the Asset Library's index.", done: true);
            return;
        }
        await _bossViewerReady.Task.WaitAsync(token);
        Step("find");
        if (!string.Equals(_bossViewerModel, model, StringComparison.OrdinalIgnoreCase))
        {
            Status($"Preparing {viewerRequest.ObjectName} (the first time for a boss can take a minute or two)…");
            var progress = new Progress<ModelViewerProgress>(update => { if (!token.IsCancellationRequested) Status($"{update.Stage}: {update.Detail}…"); });
            var scene = await Task.Run(() => ModelViewerService().PrepareAsync(viewerRequest, progress, token), token);
            token.ThrowIfCancellationRequested();
            var baseUrl = $"https://{BossAttacksSceneHost}/{Uri.EscapeDataString(Path.GetFileName(scene.Directory))}/";
            await LoadBossSceneAsync(JsonSerializer.Serialize(scene.Scene, ModelViewerSceneService.JsonOptions), baseUrl, skillScene: false, token);
            _bossViewerModel = model;
            _bossViewerSkillScene = null;
            Step("model");
        }
        var playback = await SkillPreview().PrepareAsync(viewerRequest, actionFile, skill, 0, null,
            (text, fraction) => Dispatcher.InvokeAsync(() => { if (!token.IsCancellationRequested) Status(text, fraction); }),
            token, stages, seconds);
        token.ThrowIfCancellationRequested();
        Step("skill");
        // The boss with its weapon and the parts its look adds replaces the bare mesh while attacks play.
        if (playback.SceneJson is { } skillScene && skillScene != _bossViewerSkillScene)
        {
            await LoadBossSceneAsync(skillScene, $"https://{BossAttacksSceneHost}/", skillScene: true, token);
            _bossViewerSkillScene = skillScene;
            Step("look scene");
        }
        PostBossViewer(JsonSerializer.Serialize(playback.Message, BossViewerJson));
        PostBossAttacks(new { type = "view3dReady", request });
        // How long each part took and what Arkive holds in memory, so a slow or heavy session can be read from the log.
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        Log($"Boss Attacks: 3D view shows {actionFile} skill {skill} on {viewerRequest.PackageAlias}.{viewerRequest.ObjectName}, stages {string.Join(",", stages)}; " +
            $"{string.Join(", ", steps)}; managed {GC.GetTotalMemory(false) / (1024 * 1024):N0} MB, working set {process.WorkingSet64 / (1024 * 1024):N0} MB.");
        // Preparing an attack leaves a few hundred megabytes of garbage that the server collector is in no hurry to
        // free: collecting now keeps Arkive's memory level while attacks are browsed, instead of climbing by gigabytes.
        _ = Task.Run(() => GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: false));
    }

    // Hands the frame a scene and waits until it is on screen.
    private async Task LoadBossSceneAsync(string sceneJson, string baseUrl, bool skillScene, CancellationToken token)
    {
        _bossViewerLoaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var theme = _effectiveAppearanceTheme.Equals("Light", StringComparison.OrdinalIgnoreCase) ? "light" : "dark";
        PostBossViewer($"{{\"type\":\"load\",\"theme\":\"{theme}\",\"keepView\":{(skillScene ? "true" : "false")}," +
                       $"\"skillScene\":{(skillScene ? "true" : "false")},\"hasEdits\":false,\"remember\":false," +
                       $"\"baseUrl\":{JsonSerializer.Serialize(baseUrl)},\"scene\":{sceneJson}}}");
        await _bossViewerLoaded.Task.WaitAsync(TimeSpan.FromMinutes(5), token);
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
