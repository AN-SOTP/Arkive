using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using Arkive.Core.Archives;
using Arkive.Core.Assets;
using Arkive.Core.Particles;
using Arkive.Core.Skills;
using Microsoft.Web.WebView2.Core;

namespace Arkive.App;

/// <summary>Which particle system the editor shows: a package (its clean copy) and the system in it.</summary>
public sealed record ParticleEditorRequest(string PackagePath, string PackageAlias, string SystemObjectName, string? SystemObjectPath);

/// <summary>A texture the preview can draw for one of the effect's materials, and the material's blend mode.</summary>
/// <param name="Tint">The material's colour, which multiplies the particles' own.</param>
/// <param name="Shader">The material's own compiled effect shaders, when the game's shader cache has them.</param>
public sealed record ParticleEditorTexture(string? RelativePath, string Blend, float[]? Tint = null,
    IReadOnlyDictionary<string, float>? Scalars = null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public Arkive.Core.Particles.ParticleShaderSet? Shader { get; init; }
}

/// <summary>What the preview draws the effect with: textures by material, and mesh files (glTF) by mesh name, all relative to the texture folder.</summary>
public sealed record ParticleEditorAssets(
    IReadOnlyDictionary<string, ParticleEditorTexture> Textures,
    IReadOnlyDictionary<string, string> Meshes)
{
    [System.Text.Json.Serialization.JsonIgnore]
    internal IReadOnlyDictionary<string, ParticleEffectModel>? Systems { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    internal IReadOnlyDictionary<string, ParticleVectorField>? Fields { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    internal IReadOnlyDictionary<string, IReadOnlyList<Arkive.Core.Skills.SkillEffectParameter>[]>? Inputs { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    internal Arkive.Core.Viewer.Shaders.ShaderCacheIndex? ShaderIndex { get; init; }
}

/// <summary>
/// Arkive's particle effect window: plays the effect live from the game's own settings and shows every change to
/// its colour, brightness, opacity, size, lifetime, spawn rate and speed as it is made. With a save action (an effect
/// in a mod being edited) Save changes writes the settings into the effect's working copy; without one it previews.
/// </summary>
public partial class ParticleEditorWindow : Window
{
    private const string ViewerHost = "viewer.arkive.local";
    private const string TextureHost = "particles.arkive.local";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly ParticleEditorRequest _request;
    private readonly string _webViewDataFolder;
    private readonly string _textureRoot;
    private readonly string _theme;
    private readonly IChunkProtectionProvider _protectionProvider;
    private readonly Func<ParticleEffectRecipe, Task<string>>? _save;
    private readonly Func<ParticleEffectModel, CancellationToken, Task<ParticleEditorAssets>>? _assets;
    private readonly Action<string> _log;
    private readonly CancellationTokenSource _closing = new();
    private readonly TaskCompletionSource _pageReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private ParticleEffectRecipe _saved;
    private readonly NativeEffectHost _native = new();

    public ParticleEditorWindow(
        ParticleEditorRequest request,
        ParticleEffectRecipe recipe,
        string webViewDataFolder,
        string textureRoot,
        string effectiveTheme,
        IChunkProtectionProvider protectionProvider,
        Func<ParticleEffectRecipe, Task<string>>? save,
        Func<ParticleEffectModel, CancellationToken, Task<ParticleEditorAssets>>? assets,
        Action<string> log)
    {
        _request = request;
        _webViewDataFolder = webViewDataFolder;
        _textureRoot = textureRoot;
        _theme = effectiveTheme.Equals("Light", StringComparison.OrdinalIgnoreCase) ? "light" : "dark";
        _protectionProvider = protectionProvider;
        _save = save;
        _assets = assets;
        _log = log;
        _saved = recipe;
        Recipe = recipe;
        InitializeComponent();
        Title = $"Arkive particle effect · {request.SystemObjectName}";
        SaveButton.Visibility = save is null ? Visibility.Collapsed : Visibility.Visible;
        SourceInitialized += (_, _) => AppearanceManager.ApplyWindowChrome(this, effectiveTheme);
        Loaded += async (_, _) => await StartAsync();
        Closed += (_, _) =>
        {
            _closing.Cancel();
            _native.Dispose();
            // Ends the editor's browser processes, which otherwise live until Arkive closes.
            Browser.Dispose();
        };
    }

    /// <summary>The page's browser; null before it has started and once the window has closed.</summary>
    private CoreWebView2? PageBrowser => _closing.IsCancellationRequested ? null : Browser.CoreWebView2;

    /// <summary>The settings shown in the window.</summary>
    public ParticleEffectRecipe Recipe { get; private set; }

    private void Status(string text) => StatusText.Text = text;

    private void Post(object message)
    {
        PageBrowser?.PostWebMessageAsJson(JsonSerializer.Serialize(message, Json));
    }

    /// <summary>Each game package's file by its alias, for modules the effect shares with effects in other packages.</summary>
    public IReadOnlyDictionary<string, string>? PackageFiles { get; init; }
    public string? PackagesRoot { get; init; }
    private ParticleEditorAssets? _trailAssets;
    private ParticleEffectModel? _trailModel;
    private sealed record Recording(string Label, ParticleTrailSample[] Samples);
    private Recording[]? _tracks;
    private bool _readingTrack;

    private async Task StartAsync()
    {
        if (!await InitializeBrowserAsync()) return;
        try
        {
            var token = _closing.Token;
            var model = await Task.Run(() => ParticleEffectModels.Build(_request.PackagePath, _request.PackageAlias,
                _request.SystemObjectName, _request.SystemObjectPath, _protectionProvider,
                PackageFiles is null ? null : alias => PackageFiles.GetValueOrDefault(alias)), token);
            await _pageReady.Task.WaitAsync(token);
            Post(new { type = "load", nativeHandshake = true, theme = _theme, model, recipe = Recipe });
            Status(_save is null
                ? "Preview only. To keep changes, add the effect to a mod in Edit mods and open it with Edit effect."
                : "Change the settings on the left; Save changes writes them into this mod's working copy.");
            _log($"Particle editor opened: system={_request.SystemObjectName}, package={_request.PackageAlias}, emitters={model.Emitters.Count}.");
            if (_assets is not null && model.Emitters.Any(emitter => emitter.Material is not null || emitter.Mesh is not null))
            {
                var assets = await _assets(model, token);
                if (token.IsCancellationRequested) return;
                _native.PrepareScene(new("{\"materials\":[]}", _textureRoot),
                    assets with { Systems = new Dictionary<string, ParticleEffectModel> { [model.System] = model } }, _textureRoot);
                Post(AssetsMessage(assets));
                Post(new { type = "nativeReady", available = _native.Available });
                if (PackageFiles != null && !string.IsNullOrWhiteSpace(PackagesRoot) &&
                    model.Emitters.Any(e => e.Enabled && e.Modules.Any(m => m.Class == "particlemoduletypedataanimtrail")))
                {
                    _trailAssets = assets;
                    _trailModel = model;
                    Post(new { type = "trailAvailable" });
                }
            }
            else Post(new { type = "nativeReady", available = false });
        }
        catch (OperationCanceledException) when (_closing.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or
                                              Arkive.Core.External.UmodelBridgeException)
        {
            _log($"Particle editor could not load {_request.SystemObjectName}: {exception}");
            Post(new { type = "nativeReady", available = false });
            Post(new { type = "error", text = $"Arkive could not read {_request.SystemObjectName}: {exception.Message}" });
            Status($"The effect could not be read: {exception.Message}");
        }
    }

    /// <summary>The preview's "textures" message: texture and mesh URLs on the texture host.</summary>
    internal static object AssetsMessage(ParticleEditorAssets assets) => new
    {
        type = "textures",
        items = assets.Textures.ToDictionary(pair => pair.Key, pair => new
        {
            url = pair.Value.RelativePath is null ? null : TextureUrl(pair.Value.RelativePath),
            blend = pair.Value.Blend,
            tint = pair.Value.Tint,
            scalars = pair.Value.Scalars,
            shader = pair.Value.Shader is not { } shader ? null : new
            {
                materialMap = shader.MaterialMap,
                exactVariant = shader.ExactVariant,
                blendMode = shader.BlendMode,
                twoSided = shader.TwoSided,
                factories = shader.Factories,
                distortionFactories = shader.DistortionFactories,
                shaders = shader.Shaders.ToDictionary(item => item.Key, item => new
                {
                    declarations = item.Value.Declarations,
                    function = item.Value.Function,
                    constantBuffers = item.Value.ConstantBuffers,
                    sampling = item.Value.Sampling,
                    samplers = item.Value.Samplers.ToDictionary(sampler => sampler.Key,
                        sampler => ParticleShaderPlanner.IsSceneTexture(sampler.Value) ? sampler.Value : TextureUrl(sampler.Value)),
                    inputs = item.Value.Inputs.Select(input => new { register = input.Register, semantic = input.Semantic, index = input.Index }),
                    timeRates = item.Value.TimeRates,
                    animations = item.Value.Animations,
                    firstParameter = item.Value.FirstParameterRegister,
                    zeroOffset = item.Value.ZeroOffset == true,
                    meshDynamicRegister = item.Value.MeshDynamicRegister,
                }),
            },
        }),
        // The helpers the translated shaders call (sRGB decoding and the like).
        prelude = Arkive.Core.Viewer.RecipeGlslCompiler.Prelude,
        meshes = assets.Meshes.ToDictionary(pair => pair.Key, pair => TextureUrl(pair.Value)),
    };

    internal static string TextureUrl(string relativePath) =>
        $"https://{TextureHost}/" + string.Join('/', relativePath.Split('\\', '/').Select(Uri.EscapeDataString));

    private async Task<bool> InitializeBrowserAsync()
    {
        try
        {
            Directory.CreateDirectory(_webViewDataFolder);
            Directory.CreateDirectory(_textureRoot);
            var environment = await CoreWebView2Environment.CreateAsync(null, _webViewDataFolder);
            if (_closing.IsCancellationRequested) return false;
            await Browser.EnsureCoreWebView2Async(environment);
            if (PageBrowser is not { } core) return false;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsZoomControlEnabled = false;
            core.SetVirtualHostNameToFolderMapping(ViewerHost, Path.Combine(AppContext.BaseDirectory, "Viewer"),
                CoreWebView2HostResourceAccessKind.DenyCors);
            core.SetVirtualHostNameToFolderMapping(TextureHost, _textureRoot, CoreWebView2HostResourceAccessKind.Allow);
            ViewerTheme.Connect(this, core);
            core.WebMessageReceived += OnWebMessage;
            core.NewWindowRequested += (_, args) => args.Handled = true;
            core.Navigate($"https://{ViewerHost}/particles.html");
            return true;
        }
        catch (Exception exception) when (_closing.IsCancellationRequested && exception is ObjectDisposedException
                                              or InvalidOperationException or COMException or OperationCanceledException)
        {
            // The window closed while its browser was starting.
            return false;
        }
        catch (Exception exception) when (exception is WebView2RuntimeNotFoundException or COMException or IOException
                                              or UnauthorizedAccessException)
        {
            _log($"Particle editor could not start WebView2: {exception}");
            UnavailableText.Text = exception is WebView2RuntimeNotFoundException
                ? "The particle editor needs the Microsoft Edge WebView2 Runtime, which is part of Windows 10 and 11 but appears to be missing here."
                : $"WebView2 could not start: {exception.Message}";
            UnavailablePanel.Visibility = Visibility.Visible;
            return false;
        }
    }

    private Recording[] ReadTracks(string root, IReadOnlyDictionary<string, string> packages, ParticleEffectModel model, CancellationToken token)
    {
        SkillTrailBinding[] bindings = [];
        try
        {
            if (SkillEffectNameSidecar.FindArchive(root) is { } archive)
                bindings = SkillTrailIndex.ForSystem(SkillTrailIndex.Read(archive, packages.Keys, token), model.PackageAlias, model.System);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            _log($"Particle editor: could not read skill references: {ex.Message}");
        }
        var reader = new AssetCatalogReader(protectionProvider: _protectionProvider);
        var recordings = new List<Recording>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        AssetCatalog? catalog = null;
        string? last = null;
        foreach (var binding in bindings)
        {
            token.ThrowIfCancellationRequested();
            int split = binding.Track.IndexOf('.');
            if (split < 1 || !packages.TryGetValue(binding.Track[..split], out var path)) continue;
            var name = binding.Track[(split + 1)..];
            try
            {
                if (last != path || catalog == null) catalog = reader.Read(path);
                last = path;
                if (ParticleEffectModels.ReadTrail(catalog, name, _protectionProvider) is { Length: >= 2 and <= 4096 } samples)
                {
                    seen.Add(binding.Track);
                    recordings.Add(new($"{binding.Actor} · {binding.SkillId} · {name}", samples));
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                _log($"Particle editor: could not read {binding.Track}: {ex.Message}");
            }
        }
        foreach (var (alias, path) in packages.Where(p => p.Key.EndsWith("_animnotify_trails", StringComparison.OrdinalIgnoreCase))
                     .OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                foreach (var (name, samples) in ParticleEffectModels.MatchingTrails(reader.Read(path), model.PackageAlias,
                             model.System, _protectionProvider, token))
                    if (seen.Add(alias + "." + name))
                        recordings.Add(new($"Animation · {alias[..^"_animnotify_trails".Length]} · {name}", samples));
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                _log($"Particle editor: could not read trail package {alias}: {ex.Message}");
            }
        }
        return recordings.ToArray();
    }

    private async Task PreviewTrailAsync(int index)
    {
        if (_readingTrack || _trailAssets == null || _trailModel == null || PackageFiles == null || PackagesRoot == null) return;
        _readingTrack = true;
        var token = _closing.Token;
        try
        {
            if (index < 0)
            {
                _tracks ??= await Task.Run(() => ReadTracks(PackagesRoot, PackageFiles, _trailModel, token), token);
                Post(new { type = "trailChoices", choices = _tracks.Select(b => b.Label) });
                return;
            }
            if (_tracks == null || index >= _tracks.Length) return;
            var samples = _tracks[index].Samples;
            var system = _trailModel with { Emitters = _trailModel.Emitters.Select(e => e with { TrailSamples = samples }).ToArray() };
            _native.SetEffects(_trailAssets with { Systems = new Dictionary<string, ParticleEffectModel> { [system.System] = system } });
            Post(new { type = "trailLoaded", index });
            Post(new { type = "nativeReady", available = _native.Available });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            Post(new { type = "trailError", text = ex.Message });
        }
        finally { _readingTrack = false; }
    }

    private void OnWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        using var document = JsonDocument.Parse(args.WebMessageAsJson);
        var root = document.RootElement;
        if (_native.Handle(PageBrowser, root, Recipe)) return;
        switch (root.TryGetProperty("type", out var type) ? type.GetString() : null)
        {
            case "previewTrail":
                if (root.TryGetProperty("index", out var value) && value.ValueKind == JsonValueKind.Number &&
                    value.TryGetInt32(out var selected)) _ = PreviewTrailAsync(selected);
                break;
            case "ready":
                _pageReady.TrySetResult();
                break;
            case "recipe":
                if (root.GetProperty("recipe").Deserialize<ParticleEffectRecipe>(Json) is { IsValid: true } recipe)
                {
                    Recipe = recipe;
                    SaveButton.IsEnabled = _save is not null && recipe != _saved;
                }
                break;
        }
    }

    private async void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        if (_save is null) return;
        SaveButton.IsEnabled = false;
        var recipe = Recipe;
        Status("Writing the settings into the effect's working copy…");
        try
        {
            Status(await _save(recipe));
            _saved = recipe;
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or InvalidOperationException or
                                              UnauthorizedAccessException or ArgumentException)
        {
            Status($"The changes were not saved: {exception.Message}");
            SaveButton.IsEnabled = true;
            _log($"Particle editor save failed: {exception}");
        }
    }
}
