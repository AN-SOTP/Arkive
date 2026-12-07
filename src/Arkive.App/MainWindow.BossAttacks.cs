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
/// Boss Attacks (Early Preview): a page that lists the bosses in the game's data and draws their attacks from above,
/// with a timeline of what happens when and where (see <see cref="BossAttackGameData"/> and Viewer/boss-attacks.js).
/// "Show in 3D" opens the boss's model in the model viewer and plays the attack with its areas on the ground.
/// </summary>
public partial class MainWindow
{
    private const string BossAttacksViewerHost = "viewer.arkive.local";

    private static readonly JsonSerializerOptions BossAttackJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    private bool _bossAttacksStarted;
    private bool _bossAttacksReady;
    private Task<BossAttackGameData>? _bossAttackData;
    private string? _bossAttackDataRoot;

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

    private async Task OnBossAttacksMessageAsync(string json)
    {
        string? type = null;
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            type = root.GetProperty("type").GetString();
            switch (type)
            {
                case "ready":
                    _bossAttacksReady = true;
                    await SendBossesAsync();
                    break;
                case "attacks":
                {
                    var file = root.GetProperty("actionFile").GetString() ?? string.Empty;
                    if (BossAttackData() is not { } loading) return;
                    var data = await loading;
                    var attacks = await Task.Run(() => data.Attacks(file));
                    PostBossAttacks(new { type = "attacks", actionFile = file, attacks });
                    Log($"Boss Attacks: {file} has {attacks.Count} attack(s).");
                    break;
                }
                case "show3d":
                    await ShowBossAttackIn3DAsync(root.GetProperty("actionFile").GetString() ?? string.Empty,
                        root.GetProperty("model").GetString() ?? string.Empty, root.GetProperty("skill").GetInt32(),
                        root.GetProperty("stages").EnumerateArray().Select(item => item.GetInt32()).ToArray());
                    break;
            }
        }
        // The page's requests run unawaited: whatever goes wrong is logged and shown on the page, never lost.
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Log($"Boss Attacks {type} failed: {exception}");
            PostBossAttacks(new { type = "error", message = $"The game data could not be read: {exception.Message}" });
        }
    }

    private async Task SendBossesAsync()
    {
        if (BossAttackData() is not { } loading)
        {
            PostBossAttacks(new { type = "status", text = "Choose the game's Packages folder in the Asset Library first: Boss Attacks reads the game's data from there." });
            return;
        }
        PostBossAttacks(new { type = "status", text = "Reading the game's bosses (the first time copies two tables out of the game's data)…" });
        var data = await loading;
        var bosses = await Task.Run(() => data.Bosses());
        PostBossAttacks(new { type = "bosses", bosses, theme = _effectiveAppearanceTheme });
        Log($"Boss Attacks: {bosses.Count} boss action file(s) listed.");
    }

    /// <summary>
    /// Opens the boss's model in the model viewer and plays one attack along the stages the page's path took, with the
    /// attack's areas drawn on the ground.
    /// </summary>
    private async Task ShowBossAttackIn3DAsync(string actionFile, string model, int skill, IReadOnlyList<int> stages)
    {
        if (_libraryRootPath is not { Length: > 0 } root || _umodelBridge is null)
        {
            PostBossAttacks(new { type = "status", text = "The 3D view needs the game's Packages folder and its index in the Asset Library." });
            return;
        }
        PostBossAttacks(new { type = "status", text = "Finding the boss's model for the 3D view…" });
        var look = await Task.Run(() => CharacterLooks.ForLook(root, model));
        if (look?.DefaultMesh is not { } mesh)
        {
            PostBossAttacks(new { type = "status", text = $"The game has no model look named {model}." });
            return;
        }
        var located = await ParticleAssets().FindObjectAsync(mesh.Object, "skeletalmesh", mesh.Package, CancellationToken.None);
        if (located is null)
        {
            PostBossAttacks(new { type = "status", text = $"{mesh.Package}.{mesh.Object} is not in the Asset Library's index; index the game first." });
            return;
        }
        var request = new ModelViewerRequest(located.PackagePath, mesh.Package, root, located.Entry.ExportIndex, located.Entry.SerialOffset,
            located.Entry.SerialSize, located.Entry.ClassName, located.Entry.ObjectName);
        // The viewer offers the model's skills once the scene is ready, well after this returns; it starts this one then.
        if (OpenModelViewer(request, edits: null) && _modelViewerWindow is { } window) window.StartSkill = new ModelViewerSkillStart(actionFile, skill, stages);
        PostBossAttacks(new { type = "status", text = $"Opened {mesh.Object} in the 3D viewer: the attack plays there once its animations and effects are ready." });
        Log($"Boss Attacks: showing {actionFile} skill {skill} in 3D on {mesh.Package}.{mesh.Object}, stages {string.Join(",", stages)}.");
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
