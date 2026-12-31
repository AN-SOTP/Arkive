using System.IO;
using System.Text.Json;
using Arkive.Core.Particles;
using Arkive.Core.Viewer;
using Microsoft.Web.WebView2.Core;

namespace Arkive.App;

internal sealed class NativeEffectHost : IDisposable
{
    private NativePlayback? _playback;
    private ParticleEditorAssets? _assets;
    private string? _root;
    private NativeSceneSource? _scene;
    private NativeArena? _arena;

    public bool HasCreatorLighting => _scene?.Creator != null;
    public bool Available => _root != null && _assets != null && (_scene != null || _assets.Systems?.Count > 0);

    public void Prepare(ParticleEditorAssets? assets, string? root)
    {
        Dispose();
        _assets = assets;
        _root = root;
    }

    public void PrepareScene(NativeSceneSource scene, ParticleEditorAssets? assets, string? root, NativeArena? arena = null)
    {
        NativeParticleRenderer.Warmup(arena != null);
        Prepare(assets ?? new(new Dictionary<string, ParticleEditorTexture>(), new Dictionary<string, string>()),
            root ?? scene.Directory);
        _scene = scene;
        _arena = arena;
    }

    public async Task PrepareModelAsync(ModelViewerSceneService service, ModelViewerRequest request, string json,
        string directory, CancellationToken token, string? particleRoot = null, NativeArena? arena = null)
    {
        var root = request.PackageSearchRoot ?? Path.GetDirectoryName(request.PackagePath);
        var index = await service.ShaderIndexAsync(root, null, token);
        var player = arena == null && NativeSceneSource.IsPlayerModel(request);
        var creator = player && root != null && service.CreatorStages is { } stages
            ? await stages.ForModelAsync(root, request.ObjectName, token) : null;
        token.ThrowIfCancellationRequested();
        PrepareScene(new(json, directory) { PlayerCloseup = player, Creator = creator },
            new(new Dictionary<string, ParticleEditorTexture>(),
            new Dictionary<string, string>()) { ShaderIndex = index }, particleRoot, arena);
    }

    public void SetEffects(ParticleEditorAssets? assets)
    {
        _playback?.SwitchAttack();
        _playback = null;
        _assets = assets ?? new(new Dictionary<string, ParticleEditorTexture>(), new Dictionary<string, string>())
            { ShaderIndex = _assets?.ShaderIndex };
    }

    public bool Handle(CoreWebView2? page, JsonElement message, ParticleEffectRecipe? recipe = null)
    {
        if (page == null || !message.TryGetProperty("type", out var type) ||
            type.GetString() is not ("nativeStart" or "nativeDraw" or "nativeStop") ||
            !message.TryGetProperty("session", out var id) || !id.TryGetInt32(out int session)) return false;
        _ = HandleAsync(page, message.Clone(), session, recipe);
        return true;
    }

    private async Task HandleAsync(CoreWebView2 page, JsonElement message, int session, ParticleEffectRecipe? recipe)
    {
        try
        {
            if (message.GetProperty("type").GetString() == "nativeStart")
            {
                _playback?.Dispose();
                _playback = null;
                if (!Available) throw new InvalidDataException("No game shaders available for this preview.");
                var assets = _assets!;
                if (recipe is { IsUnchanged: false })
                    assets = assets with { Systems = assets.Systems!.ToDictionary(p => p.Key, p => ParticleEffects.ForPreview(p.Value, recipe)) };
                _playback = new NativePlayback(page, assets, assets.ShaderIndex, _root!, session, _scene, _arena);
            }
            else if (_playback?.Session == session)
            {
                if (message.GetProperty("type").GetString() == "nativeDraw")
                    await _playback.DrawAsync(message.GetProperty("size").GetInt32());
                else
                {
                    _playback.Dispose();
                    _playback = null;
                }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (_assets == null || _playback != null && _playback.Session != session) return;
            _playback?.Dispose();
            _playback = null;
            page.PostWebMessageAsJson(JsonSerializer.Serialize(new { type = "nativeResult", session, error = ex.Message }));
        }
    }

    public void Dispose()
    {
        _playback?.Dispose();
        _playback = null;
        _assets = null;
        _scene?.Dispose();
        _scene = null;
        _arena = null;
    }
}
