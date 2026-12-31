using System.IO;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Arkive.Core.Particles;
using Arkive.Core.Textures;
using Arkive.Core.Viewer.Shaders;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace Arkive.App;

internal enum NativeOutput { Live, Transparent, Albedo, Surface, Lit, Effects, Focus }

public sealed record NativeParticleResult(byte[]? Png, string Summary, int Groups, int LitPixels, bool Composed = false,
    bool? ArenaFloor = null, double ReadbackMs = 0);

public sealed partial class NativeParticleRenderer : IDisposable
{
    internal static long ParticleBudget(ulong available) =>
        (long)Math.Clamp(available / 32, 64UL << 20, 192UL << 20);

    internal static int ParticleScale(int width, int height, long remaining)
    {
        int scale = 1;
        while ((long)Math.Max(1, width / scale) * Math.Max(1, height / scale) > remaining)
        {
            if (scale >= 8 || Math.Max(width, height) / scale <= 64) return 0;
            scale *= 2;
        }
        return scale;
    }

    internal static void Warmup(bool arena = false)
    {
        _ = Pass.SceneWarmup.Value;
        _ = Pass.OcclusionWarmup.Value;
        _ = NativeSceneCompositor.Warmup.Value;
        if (arena)
        {
            _ = Pass.ArenaWarmup.Value;
            _ = Pass.ProjectionWarmup.Value;
        }
    }

    private readonly Pass _pass;
    private readonly DriverType _driver;

    public static NativeParticleResult Render(NativeParticleFrame frame, ParticleEditorAssets assets,
        ShaderCacheIndex index, string textureRoot, CancellationToken token, bool software = false)
    {
        using var session = new NativeParticleRenderer(index, textureRoot, software);
        return session.Draw(frame, assets, token);
    }

    public NativeParticleRenderer(ShaderCacheIndex? index, string textureRoot, bool software = false, NativeSceneSource? scene = null,
        NativeArena? arena = null)
    {
        var root = Path.GetFullPath(textureRoot);
        var driver = software ? DriverType.Warp : DriverType.Hardware;
        var levels = new[] { FeatureLevel.Level_11_0 };
        if (D3D11.D3D11CreateDevice(IntPtr.Zero, driver, DeviceCreationFlags.None, levels,
                out var device, out _, out var context).Failure)
        {
            driver = DriverType.Warp;
            D3D11.D3D11CreateDevice(IntPtr.Zero, driver, DeviceCreationFlags.None, levels,
                out device, out _, out context).CheckError();
        }
        _driver = driver;
        _pass = new Pass(device, context, index, root, scene, arena);
    }

    public void Dispose() => _pass.Dispose();

    internal bool Matches(ShaderCacheIndex? index, string root, NativeArena? arena) => _pass.Matches(index, root, arena);
    internal void BeginSession(ParticleEditorAssets assets, NativeParticleFrame frame, CancellationToken token) =>
        _pass.BeginSession(assets, frame, token);
    internal short?[]? Surface => _pass.HeightField?.Samples;
    internal CascadeCollision? Walls => _pass.HeightField?.Walls;

    public NativeParticleResult Draw(NativeParticleFrame frame, ParticleEditorAssets assets,
        CancellationToken token, Span<byte> output = default)
        => Submit(frame, assets, token, output, -1);

    internal void Wait(int slot, bool upload, CancellationToken token) => _pass.Wait(slot, upload, token);
    internal void Copy(int slot, Span<byte> output) => _pass.Copy(slot, output);

    internal NativeParticleResult Submit(NativeParticleFrame frame, ParticleEditorAssets assets,
        CancellationToken token, Span<byte> output, int slot)
    {
        if (!float.IsFinite(frame.Aspect) || frame.Aspect is < 0.1f or > 10 || frame.Groups.Length > 1024 ||
            frame.Width < 1 || frame.Height < 1 ||
            (frame.Baking ? frame.Width > 2048 || frame.Width != frame.Height || frame.Scene == null ||
                frame.Groups.Length != 0 || output.Length < frame.Width * frame.Height * 5 :
                frame.Width > NativeParticleFrame.MaxWidth || frame.Height > NativeParticleFrame.MaxHeight) ||
            frame.Depth != null && frame.Depth.Length != frame.Width * frame.Height * 4 ||
            frame.Colour != null && frame.Colour.Length != frame.Width * frame.Height * 4)
            throw new InvalidDataException("Invalid native frame size.");
        if (!output.IsEmpty && (frame.Scene == null && (frame.Colour == null || frame.Depth == null) ||
            output.Length < frame.Width * frame.Height * 4))
            throw new InvalidDataException("Missing scene inputs or output.");
        if (slot < 0)
            foreach (var mesh in frame.Meshes) mesh.Validate();
        return _pass.Draw(frame, assets, _driver, token, output, slot);
    }

    private sealed partial class Pass(ID3D11Device device, ID3D11DeviceContext context, ShaderCacheIndex? index, string root,
        NativeSceneSource? source, NativeArena? arena) : IDisposable
    {
        private readonly Dictionary<(string Path, bool Srgb), ID3D11ShaderResourceView> _textures = [];
        private readonly Dictionary<(string Map, string Pixel, string Factory, string? Vertex), (byte[] Vertex, byte[] Pixel, DxbcStageParameter[] Inputs)?> _programs = [];
        private NativeSceneCompositor? _compositor;
        private sealed record Pipeline(ID3D11VertexShader VS, ID3D11PixelShader PS, ID3D11InputLayout Layout,
            IReadOnlyDictionary<uint, uint[]> SamplerSlots);
        private readonly Dictionary<(byte[] Vertex, byte[] Pixel, bool InstanceStream), Pipeline> _pipelines = [];
        // Buffer copies immediately into mapped GPU memory; nothing retains these between draws.
        private readonly Vector4[] _instanceScratch = new Vector4[NativeParticleGroup.InstanceVectors];
        private readonly Vector4[] _meshScratch = new Vector4[NativeParticleGroup.ConstantVectors];
        private readonly Dictionary<SamplerDescription, ID3D11SamplerState> _samplers = [];
        private readonly Dictionary<string, ID3D11BlendState> _blends = [];
        internal static readonly Lazy<Task> SceneWarmup = NativeShaders.Warmup(SceneShader,
            "Shade", "ShadeLayer", "Quad", "Overlay", "Paint");
        internal static readonly Lazy<Task> ArenaWarmup = NativeShaders.Warmup(ZoneSource,
            "ZonePS", "ZoneVS", "GroundVS", "GroundPS", "SkyVS", "SkyPS", "ShadowPS");
        internal static readonly Lazy<Task> ProjectionWarmup = NativeShaders.Warmup(ProjectionSource,
            "WarningVS", "WarningPS", "ProjectFx");
        private long _verticesLeft, _submittedLeft, _texelsLeft = ParticleBudget(0);
        private bool _modelBudgetSet;
        private int _reducedTextures;

        private long TextureAllowance()
        {
            try
            {
                using var dxgi = device.QueryInterface<IDXGIDevice>();
                using var adapter = dxgi.GetAdapter();
                using var budget = adapter.QueryInterfaceOrNull<IDXGIAdapter3>();
                if (budget != null)
                {
                    var memory = budget.QueryVideoMemoryInfo(0, MemorySegmentGroup.Local);
                    if (memory.Budget > memory.CurrentUsage)
                        return ParticleBudget(memory.Budget - memory.CurrentUsage);
                }
            }
            catch (SharpGen.Runtime.SharpGenException) { }
            return ParticleBudget(0);
        }
        private int _drawsLeft;
        private sealed record ParticleGeometry(ID3D11Buffer Vertices, ID3D11Buffer? Indices);
        private readonly Dictionary<(NativeParticleMesh Mesh, DxbcStageParameter[] Layout), ParticleGeometry> _frameMeshes = [];

        private void ReleaseFrameMeshes(NativeParticleMesh[]? retained = null)
        {
            foreach (var (key, geometry) in _frameMeshes)
            {
                if (retained != null && Array.IndexOf(retained, key.Mesh) >= 0) continue;
                geometry.Vertices.Dispose();
                geometry.Indices?.Dispose();
                _frameMeshes.Remove(key);
            }
        }

        private ID3D11Texture2D? _target, _depth, _colour, _sampled;
        private ID3D11RenderTargetView? _view;
        private ID3D11RenderTargetView? _offsetView;
        private ID3D11ShaderResourceView? _offsets;
        private ID3D11RenderTargetView? _transmissionView;
        private ID3D11ShaderResourceView? _transmission;
        private bool _modulated;
        private ID3D11DepthStencilView? _depthView;
        private ID3D11RasterizerState? _raster, _front, _mirrored;
        private ID3D11DepthStencilState? _depthState;
        private uint _width, _height;
        private const Format Hdr = Format.R16G16B16A16_Float;

        public bool Matches(ShaderCacheIndex? shaders, string folder, NativeArena? requested) =>
            ReferenceEquals(arena, requested) && index == shaders && _programs.Count < 512 &&
            root.Equals(Path.GetFullPath(folder), StringComparison.OrdinalIgnoreCase);

        public void BeginSession(ParticleEditorAssets assets, NativeParticleFrame frame, CancellationToken token)
        {
            foreach (var key in _textures.Keys.ToArray())
            {
                if (key.Path.StartsWith("model:", StringComparison.Ordinal) || ParticleShaderPlanner.IsSceneTexture(key.Path)) continue;
                _textures[key].Dispose();
                _textures.Remove(key);
            }
            _texelsLeft = TextureAllowance();
            if (!_modelBudgetSet)
            {
                _modelTexelsLeft = Math.Max(_modelTexelsLeft, _texelsLeft * 2);
                _modelBudgetSet = true;
            }
            _reducedTextures = 0;
            var scene = frame.Scene;
            if (arena == null && frame.Shaders.Length == 0) return;
            var pending = new HashSet<(string Path, bool Srgb)>();
            foreach (var (nameHint, factoryHint) in frame.Shaders)
            {
                bool distortion = factoryHint.StartsWith("distort:", StringComparison.Ordinal);
                string factory = distortion ? factoryHint[8..] : factoryHint;
                if (assets.Textures.GetValueOrDefault(nameHint)?.Shader is not { } material ||
                    (distortion ? material.DistortionFactories : material.Factories)?.GetValueOrDefault(factory) is not { } id ||
                    !material.Shaders.TryGetValue(id, out var shader)) continue;
                foreach (var (name, path) in shader.Samplers)
                {
                    if (pending.Count >= 256) break;
                    if (ParticleShaderPlanner.IsSceneTexture(path)) continue;
                    var info = shader.Sampling?.GetValueOrDefault(name);
                    pending.Add((path, info != null && TexturePropertyProbe.SamplesSrgb(info)));
                }
                if (pending.Count >= 256) break;
            }
            var keys = pending.ToArray();
            var images = new ImageData?[keys.Length];
            long remaining = 24 * 1024 * 1024;
            var options = new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = token };
            var decode = Task.Run(() => Parallel.For(0, keys.Length, options, i =>
            {
                if (Volatile.Read(ref remaining) <= 0) return;
                try { images[i] = Decode(keys[i].Path, false, ref remaining, 2048); }
                catch (Exception e) when (e is IOException or NotSupportedException or ArgumentException or FormatException) { }
            }), token);
            try
            {
                void Prepare()
                {
                    if (arena != null && _arenaLayout == null) UploadArena(arena, token);
                    PrepareShaders(frame, assets, token);
                }
                if (scene is { Streams.Length: > 0 })
                {
                    try { PrepareTextures(scene, token, Prepare); }
                    catch (Exception e) when (e is not OperationCanceledException)
                    {
                        throw new NativeSceneException(e.Message, e);
                    }
                }
                else Prepare();
            }
            finally { decode.GetAwaiter().GetResult(); }
            for (int i = 0; i < images.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                if (images[i] is not { } image || _textures.ContainsKey(keys[i])) continue;
                int size = image.Width * image.Height;
                if (size > _texelsLeft) continue;
                UploadTexture(keys[i], image);
                _texelsLeft -= size;
            }
        }

        private void ReleaseTargets()
        {
            ReleaseSceneTargets();
            if (_textures.Remove((ParticleShaderPlanner.SceneDepth, false), out var depth)) depth.Dispose();
            if (_textures.Remove((ParticleShaderPlanner.SceneColour, false), out var colour)) colour.Dispose();
            _depthView?.Dispose();
            _view?.Dispose();
            _offsetView?.Dispose();
            _offsets?.Dispose();
            _offsetView = null;
            _offsets = null;
            _transmissionView?.Dispose();
            _transmission?.Dispose();
            _transmissionView = null;
            _transmission = null;
            _target?.Dispose();
            _colour?.Dispose();
            _sampled?.Dispose();
            _depth?.Dispose();
        }

        private void BeginScene(NativeParticleFrame frame, uint width, uint height, CancellationToken token,
            ParticleEditorAssets assets, HashSet<NativeParticleGroup> solids)
        {
            var hdrScene = frame.Scene != null;
            if (_width != width || _height != height || hdrScene != _hdrScene)
            {
                ReleaseTargets();
                _hdrScene = hdrScene;
                _target = device.CreateTexture2D(Hdr, width, height, mipLevels: 1, bindFlags: BindFlags.RenderTarget | BindFlags.ShaderResource);
                _view = device.CreateRenderTargetView(_target);
                _depth = device.CreateTexture2D(Format.D32_Float, width, height, mipLevels: 1, bindFlags: BindFlags.DepthStencil);
                _depthView = device.CreateDepthStencilView(_depth);
                _sampled = device.CreateTexture2D(Format.R32_Float, width, height, mipLevels: 1, bindFlags: BindFlags.ShaderResource);
                _colour = device.CreateTexture2D(hdrScene ? Hdr : Format.R8G8B8A8_UNorm_SRgb, width, height,
                    mipLevels: 1, bindFlags: BindFlags.ShaderResource | BindFlags.RenderTarget);
                _textures[(ParticleShaderPlanner.SceneDepth, false)] = device.CreateShaderResourceView(_sampled);
                _textures[(ParticleShaderPlanner.SceneColour, false)] = device.CreateShaderResourceView(_colour);
                (_width, _height) = (width, height);
            }
            if (frame.Depth != null)
            {
                context.UpdateSubresource(frame.Depth, _sampled!, 0, width * 4);
                context.CopyResource(_depth!, _sampled!);
            }
            if (frame.Colour != null) context.UpdateSubresource(frame.Colour, _colour!, 0, width * 4);
            if (frame.Scene != null)
            {
                try { DrawScene(frame, frame.Scene, assets, solids, token); }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    context.ClearState();
                    throw new NativeSceneException(e.Message, e);
                }
            }
            _raster ??= device.CreateRasterizerState(RasterizerDescription.CullNone);
            context.RSSetViewport(0, 0, width, height);
            context.OMSetDepthStencilState(_depthState ??= device.CreateDepthStencilState(DepthStencilDescription.DepthRead));
            context.OMSetRenderTargets(_view!, frame.Depth == null && frame.Scene == null ? null : _depthView);
            context.ClearRenderTargetView(_view!, new Color4(0, 0, 0, 0));
        }

        public void Wait(int slot, bool upload, CancellationToken token) => _compositor!.Wait(slot, upload, token);
        public void Copy(int slot, Span<byte> output) => _compositor!.Copy(slot, output);

        public NativeParticleResult Draw(NativeParticleFrame frame, ParticleEditorAssets assets, DriverType driver, CancellationToken token,
            Span<byte> output, int slot)
        {
            context.ClearState();
            _verticesLeft = 1_000_000;
            _submittedLeft = 12_000_000;
            ReleaseFrameMeshes(!output.IsEmpty ? frame.Meshes : null);
            _modulated = false;
            _drawsLeft = 4096;
            var width = (uint)frame.Width;
            var height = (uint)frame.Height;
            var solids = new HashSet<NativeParticleGroup>(ReferenceEqualityComparer.Instance);
            BeginScene(frame, width, height, token, assets, solids);
            if (frame.Baking) return Bake(frame, output, token);
            context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
            var camera = Buffer(frame.ViewConstants(), BindFlags.ConstantBuffer, 1);
            var worldView = frame.ViewConstants(true);
            var worldCamera = Buffer(worldView, BindFlags.ConstantBuffer, 16);
            var eye = new Vector3(worldView[4].X, worldView[4].Y, worldView[4].Z);
            var world = NativeParticleFrame.Matrix(frame.View) * Matrix4x4.CreateScale(100);
            var drawn = solids.Count;
            var offsets = 0;
            var unsupportedOffsets = 0;
            var skipped = new Dictionary<string, int>();
            if (frame.Omitted > 0) skipped["unsupported or over budget"] = frame.Omitted;
            var bindings = new ParticleBindings();
            float? plane = null;
            Vector4? fan = null, decalDepth = null;
            var terrain = _floorDepth != null && _floorFound;
            int projections = 0;
            foreach (var group in frame.Groups)
            {
                if (solids.Contains(group)) continue;
                token.ThrowIfCancellationRequested();
                if (terrain || group.Fan != null || plane != null)
                {
                    // Keep the original blend order; only adjacent coplanar draws can share a projection.
                    var next = (terrain || group.Fan != null) && !group.Factory.StartsWith("distort:", StringComparison.Ordinal)
                        && group.GroundPlane(_platformHeight) is float ground &&
                        assets.Textures.GetValueOrDefault(group.Material)?.Shader?.BlendMode.ToLowerInvariant()
                            is "blend_translucent" or "blend_additive" or "blend_alphacomposite"
                        ? ground : (float?)null;
                    if (plane is float y && (next == null || Math.Abs(next.Value - y) > .005f || group.Fan != fan || group.DecalDepth != decalDepth))
                    {
                        ProjectGroundEffects(y, fan, decalDepth, terrain, bindings);
                        plane = null;
                    }
                    if (plane == null && next != null && projections < 16)
                    {
                        BeginGroundEffects(terrain);
                        fan = group.Fan;
                        decalDepth = group.DecalDepth;
                        plane = next;
                        projections++;
                    }
                }
                if (group.Factory.StartsWith("distort:", StringComparison.Ordinal))
                {
                    if (output.IsEmpty) continue;
                    if (_offsetView == null)
                    {
                        using var tex = device.CreateTexture2D(Hdr, width, height, mipLevels: 1,
                            bindFlags: BindFlags.RenderTarget | BindFlags.ShaderResource);
                        _offsetView = device.CreateRenderTargetView(tex);
                        _offsets = device.CreateShaderResourceView(tex);
                    }
                    if (offsets + unsupportedOffsets == 0) context.ClearRenderTargetView(_offsetView, new Color4(0, 0, 0, 0));
                    context.OMSetRenderTargets(_offsetView, _depthView);
                    var offset = group with { Factory = group.Factory[8..] };
                    if (DrawGroup(offset, frame, assets, world, camera, worldCamera, eye, true, bindings) == null) offsets++;
                    else unsupportedOffsets++;
                    context.OMSetRenderTargets(_view!, _depthView);
                    continue;
                }
                var reason = DrawGroup(group, frame, assets, world, camera, worldCamera, eye, bindings: bindings);
                if (reason == null) drawn++;
                else skipped[reason] = skipped.GetValueOrDefault(reason) + 1;
            }
            if (plane is float pending) ProjectGroundEffects(pending, fan, decalDepth, terrain, bindings);
            var summary = $"{frame.Time:0.00}s · {driver} · {drawn} emitter draws";
            if (projections != 0) summary += $" · ground layers: {projections}";
            if (frame.Scene is { } scene) summary += $" · native scene · {scene.Lights.Length / 8} lights";
            if (_mapView != null) summary += " · map";
            else if (_hdrScene && arena != null) summary += _intactPlatform ? " · arena (intact platform)" :
                _floorFound ? " · arena" : " · arena (no static floor at spawn)";
            if (_hdrScene && _mapLightCount > 0) summary += $" · {_mapLightCount} map lights";
            if (_hdrScene && _shadowMap != null) summary += _staticShadow == null ? " · contact shadows" : " · sun shadows";
            if (solids.Count > 0) summary += $" · {solids.Count} lit mesh emitters";
            if (offsets > 0) summary += $" · {offsets} distortion draws";
            if (unsupportedOffsets > 0) summary += $" · {unsupportedOffsets} unsupported distortion draws";
            if (skipped.Count != 0) summary += " · skipped: " + string.Join(", ", skipped.Select(x => $"{x.Value} {x.Key}"));
            if (_reducedTextures > 0) summary += $" · {_reducedTextures} reduced textures";
            if (drawn + offsets == 0 && frame.Scene == null) return new(null, summary + ". Try a different time or emitter.", 0, 0);
            context.ClearState();
            if (!output.IsEmpty && frame.Output != NativeOutput.Effects)
            {
                if (skipped.Count != 0) return new(null, summary, drawn, 0);
                _compositor ??= new NativeSceneCompositor(device, context);
                ID3D11Buffer? adjustments = null;
                bool bloom = true;
                if (arena == null && frame.Scene is { Lighting: { Channel: 0, Grade: { } grade } } && (_flags & 7) == 0)
                {
                    adjustments = Buffer(new[] { new Vector4(MathF.Pow(2, grade.X), grade.Y, grade.Z, 1) }, BindFlags.ConstantBuffer, 41);
                    bloom = grade.Z > 0;
                }
                if (arena != null && _mapView?.Environment != -1 && frame.Scene != null)
                    bloom = (_mapEnvironment ?? arena.Lighting).PostProcess.BloomScale > 0;
                var readback = _compositor.Draw(_target!, _textures[(ParticleShaderPlanner.SceneColour, false)], width, height, output,
                    offsets > 0 ? _offsets : null, frame.Scene == null || _mapView?.Environment == -1 ? null : _zoneGrade, _zoneLut,
                    _modulated ? _transmission : null, _hdrScene && arena != null ? (_mapEnvironment ?? arena.Lighting).PostProcess.BloomKernelSize : 0,
                    slot, frame.Output == NativeOutput.Live,
                    frame.Scene is { Lighting.Channel: 0 } && arena == null && (_flags & 7) == 0, frame.Resolve2x, adjustments, bloom,
                    frame.Scene is { Lighting.Channel: 0 } && !LegacyMaterials && (_flags & 15) == 0 ? index : null,
                    opaqueBackdrop: frame.Scene == null && frame.Output == NativeOutput.Live);
                return new(null, summary, drawn, 0, true, _hdrScene && arena != null ? _floorFound : null, readback);
            }
            using var staging = device.CreateTexture2D(Hdr, width, height, mipLevels: 1,
                bindFlags: BindFlags.None, usage: ResourceUsage.Staging, cpuAccessFlags: CpuAccessFlags.Read);
            context.CopyResource(staging, _target!);
            var mapped = context.Map(staging, 0, MapMode.Read);
            try
            {
                var png = Readback(mapped, (int)width, (int)height, out var lit, output);
                if (frame.Output == NativeOutput.Effects) return new(null, summary, drawn, lit, true);
                return new(png, summary + (lit == 0 ? " · no visible colour" : ""), drawn, lit);
            }
            finally { context.Unmap(staging, 0); }
        }

        private (byte[] Vertex, byte[] Pixel, DxbcStageParameter[] Inputs)? Program(ParticleShaderSet material, string pixel, string factory, bool distortion)
        {
            var selected = (distortion ? material.DistortionVertices : material.VertexPrograms)?.GetValueOrDefault(factory);
            var key = (material.MaterialMap, pixel, factory, selected);
            if (_programs.TryGetValue(key, out var match)) return match;
            if (index == null) return null;
            foreach (var map in index.FindMapsByName(material.MaterialMap))
            {
                if ((distortion ? map.DistortionPixels : map.VertexFactoryPixelShaders)?.GetValueOrDefault(factory) != pixel ||
                    (distortion ? map.DistortionVertices : map.VertexFactoryVertexShaders)?.GetValueOrDefault(factory) is not { } vertex ||
                    selected != null && vertex != selected) continue;
                var vs = index.ReadShader(vertex, map.CacheIndex);
                var ps = index.ReadShader(pixel, map.CacheIndex);
                if (vs != null && ps != null && DxbcStageSignature.Read(vs, true) is { } outputs &&
                    DxbcStageSignature.Read(ps, false) is { } inputs && DxbcStageSignature.Covers(outputs, inputs) &&
                    DxbcStageSignature.Read(vs, false) is { } layout)
                    return _programs[key] = (vs, ps, layout);
            }
            return _programs[key] = null;
        }

        private void PrepareShaders(NativeParticleFrame frame, ParticleEditorAssets assets, CancellationToken token)
        {
            foreach (var (name, hint) in frame.Shaders)
            {
                token.ThrowIfCancellationRequested();
                if (_programs.Count >= 512) break;
                bool distortion = hint.StartsWith("distort:", StringComparison.Ordinal);
                string factory = distortion ? hint[8..] : hint;
                if (assets.Textures.GetValueOrDefault(name)?.Shader is not { } material ||
                    (distortion ? material.DistortionFactories : material.Factories)?.GetValueOrDefault(factory) is not { } id ||
                    !material.Shaders.ContainsKey(id)) continue;
                try
                {
                    if (Program(material, id, factory, distortion) is { } pair)
                        PipelineFor(pair, factory == "fparticleinstancedmeshvertexfactory");
                }
                catch (Exception e) when (e is IOException or InvalidDataException or ArgumentException or SharpGen.Runtime.SharpGenException)
                {
                    // Optional warm-up must not disable playback for a variant that never appears.
                }
            }
        }

        private Pipeline PipelineFor((byte[] Vertex, byte[] Pixel, DxbcStageParameter[] Inputs) pair, bool instanceStream)
        {
            var key = (pair.Vertex, pair.Pixel, instanceStream);
            if (_pipelines.TryGetValue(key, out var pipeline)) return pipeline;
            var slots = DxbcGlslTranslator.SamplerSlots(DxbcDisassembler.Disassemble(pair.Pixel));
            var layout = device.CreateInputLayout(pair.Inputs.Select((p, i) =>
            {
                var slot = instanceStream ? NativeParticleGroup.InstanceSlot(p) : -1;
                return slot < 0
                    ? new InputElementDescription(p.Name, (uint)p.Index, Format.R32G32B32A32_Float, (uint)i * 16, 0)
                    : new InputElementDescription(p.Name, (uint)p.Index, Format.R32G32B32A32_Float, (uint)slot * 16,
                        1, InputClassification.PerInstanceData, 1);
            }).ToArray(), pair.Vertex);
            ID3D11VertexShader? vs = null;
            try
            {
                vs = device.CreateVertexShader(pair.Vertex);
                return _pipelines[key] = new(vs, device.CreatePixelShader(pair.Pixel), layout, slots);
            }
            catch
            {
                vs?.Dispose();
                layout.Dispose();
                throw;
            }
        }

        private ID3D11BlendState BlendFor(string mode)
        {
            if (_blends.TryGetValue(mode, out var blend)) return blend;
            var description = mode.ToLowerInvariant() switch
            {
                "distortion" => new BlendDescription(Blend.One, Blend.One, Blend.One, Blend.One),
                "blend_additive" => new BlendDescription(Blend.One, Blend.One, Blend.Zero, Blend.One),
                "blend_modulate" => new BlendDescription(Blend.DestinationColor, Blend.Zero, Blend.Zero, Blend.One),
                "blend_modulateandadd" => new BlendDescription(Blend.DestinationColor, Blend.One, Blend.Zero, Blend.One),
                "blend_alphacomposite" => BlendDescription.AlphaBlend,
                "blend_opaque" or "blend_masked" => BlendDescription.Opaque,
                _ => new BlendDescription(Blend.SourceAlpha, Blend.InverseSourceAlpha, Blend.One, Blend.InverseSourceAlpha)
            };
            return _blends[mode] = device.CreateBlendState(description);
        }

        private sealed class ParticleBindings
        {
            public ParticleShader? Shader;
            public Pipeline? Program;
            public ID3D11Buffer? Camera;
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private string? DrawGroup(NativeParticleGroup g, NativeParticleFrame frame, ParticleEditorAssets assets,
            Matrix4x4 world, ID3D11Buffer camera, ID3D11Buffer worldCamera, Vector3 eye = default, bool distortion = false,
            ParticleBindings? bindings = null)
        {
            if (assets.Textures.GetValueOrDefault(g.Material)?.Shader is not { } material ||
                (distortion ? material.DistortionFactories : material.Factories)?.GetValueOrDefault(g.Factory) is not { } id ||
                !material.Shaders.TryGetValue(id, out var shader))
                return "unbound";
            bool modulate = !distortion && (material.BlendMode.Equals("blend_modulate", StringComparison.OrdinalIgnoreCase)
                || material.BlendMode.Equals("blend_modulateandadd", StringComparison.OrdinalIgnoreCase));
            if (modulate && frame.Scene == null && frame.Colour == null) return "scene modulation";
            var scene = shader.Samplers.Values.Any(ParticleShaderPlanner.IsSceneTexture);
            if (scene && frame.Scene == null && (frame.Depth == null || frame.Colour == null && shader.Samplers.Values.Contains(ParticleShaderPlanner.SceneColour))) return "scene input";
            if (Program(material, id, g.Factory, distortion) is not { } pair) return $"shader ({g.Material}, {g.Factory})";
            if (!g.Supported(pair.Inputs)) return $"layout ({g.Material}, {g.Factory}, {g.Count}, {string.Join(",", pair.Inputs.Select(p => p.Name + p.Index))})";
            var inputs = pair.Inputs;
            var mesh = g.Mesh ? frame.Meshes.ElementAtOrDefault(g.MeshIndex) : null;
            if (g.Mesh && (mesh == null || !mesh.Valid)) return "mesh";
            int draws = g.Mesh || g.Decal ? g.Count : 1;
            var count = mesh == null ? 6 : mesh.Indices.Length > 0 ? mesh.Indices.Length : mesh.VertexCount;
            var total = g.Ribbon ? g.RibbonVertexCount() : (long)g.Count * count;
            ParticleGeometry? geometry = null;
            bool reuseMesh = g.Mesh && !g.MeshAtlas;
            if (reuseMesh) _frameMeshes.TryGetValue((mesh!, inputs), out geometry);
            var upload = reuseMesh ? geometry == null ? mesh!.VertexCount : 0 : total;
            var passes = modulate ? 2 : 1;
            if (count is < 3 or > 120000) return $"mesh size ({count})";
            if (upload > _verticesLeft) return "vertex upload limit";
            if (total * passes > _submittedLeft) return "triangle submission limit";
            if (draws * passes > _drawsLeft) return "draw limit";
            _verticesLeft -= upload;
            _submittedLeft -= total * passes;
            _drawsLeft -= draws * passes;
            bool projectScene = scene && shader.ConstantBuffers.GetValueOrDefault("ark_cb1")?.Length == 16;
            bool worldSpace = projectScene && !g.Mesh && !g.Ribbon && !g.Decal && g.Planar;
            if (worldSpace)
            {
                world = NativeParticleFrame.UnrealAxes * Matrix4x4.CreateScale(100);
                camera = worldCamera;
            }
            var transform = NativeParticleFrame.Matrix(g.Matrix) * world;
            var cull = mesh != null && !material.TwoSided;
            if (!cull) context.RSSetState(_raster);
            var pipeline = PipelineFor(pair, g.InstanceStream);
            if (bindings == null || !ReferenceEquals(bindings.Shader, shader) ||
                !ReferenceEquals(bindings.Program, pipeline) || !ReferenceEquals(bindings.Camera, camera))
            {
                if (bindings != null) bindings.Shader = null;
                context.VSSetConstantBuffer(1, camera);
                context.IASetInputLayout(pipeline.Layout);
                context.VSSetShader(pipeline.VS);
                context.PSSetShader(pipeline.PS);
                if (BindParticleInputs(frame, shader, pipeline, camera, scene, projectScene) is { } error) return error;
                if (bindings != null) (bindings.Shader, bindings.Program, bindings.Camera) = (shader, pipeline, camera);
            }
            else if (g.Constants.Length == 0) context.PSUnsetConstantBuffers(0, 1);
            if (!g.LocalMesh && !g.Decal)
                context.VSSetConstantBuffer(0, ParticleConstants(g, transform, distortion));
            context.OMSetBlendState(BlendFor(distortion ? "distortion" : material.BlendMode));
            if (shader.ConstantBuffers.TryGetValue("ark_cb0", out var expected) && expected.Length != g.Constants.Length)
                return "parameters";
            var submitted = false;
            bool streamed = mesh == null && !g.Decal;
            var determinant = cull ? transform.GetDeterminant() : 0;
            var perInstanceColour = !streamed && shader.FirstParameterRegister >= 2 && g.Constants.Length >= 8;
            var dynamicRegister = !streamed && shader.MeshDynamicRegister is int r && r >= 0 && r < g.Constants.Length / 4 ? r : -1;
            var scratch = g.InstanceStream ? _instanceScratch : _meshScratch;
            for (var i = 0; i < draws; i++)
            {
                Vector4[] drawConstants = [];
                var data = mesh != null ? g.MeshVertices(mesh, transform, inputs, i, out drawConstants, geometry == null, scratch) :
                    g.Decal ? g.DecalVertices(transform, inputs, i, out drawConstants) : [];
                if (!streamed && data.Length == 0 && (geometry == null || drawConstants.Length == 0)) continue;
                if (reuseMesh && geometry == null)
                {
                    var vertices = device.CreateBuffer<Vector4>(data, BindFlags.VertexBuffer);
                    try
                    {
                        var indices = mesh!.Indices.Length > 0 ? device.CreateBuffer<int>(mesh.Indices, BindFlags.IndexBuffer) : null;
                        _frameMeshes[(mesh!, inputs)] = geometry = new(vertices, indices);
                    }
                    catch { vertices.Dispose(); throw; }
                }
                if (cull)
                {
                    var at = i * NativeParticleGroup.Stride + 12;
                    var scale = g.Instances[at] * g.Instances[at + 1] * g.Instances[at + 2];
                    // Mesh triangles come from glTF, with counter-clockwise front faces.
                    var mirrored = scale * determinant * (camera == worldCamera ? -1 : 1) < 0;
                    context.RSSetState(mirrored
                        ? _mirrored ??= device.CreateRasterizerState(RasterizerDescription.CullBack)
                        : _front ??= device.CreateRasterizerState(RasterizerDescription.CullFront));
                }
                // Keep the per-particle draw order, pixel parameters and mirrored culling.
                // Only the instance stream changes; geometry is shared across emitters.
                if (g.InstanceStream)
                    context.IASetVertexBuffer(1, Buffer(drawConstants, BindFlags.VertexBuffer, 1), NativeParticleGroup.InstanceVectors * 16);
                else if (drawConstants.Length != 0)
                    context.VSSetConstantBuffer(0, Buffer(drawConstants, BindFlags.ConstantBuffer));
                if (g.Constants.Length > 0 && (!submitted || perInstanceColour || dynamicRegister >= 0))
                {
                    if (perInstanceColour)
                        Array.Copy(g.Instances, i * 20 + 4, g.Constants, 4, 4);
                    if (dynamicRegister >= 0)
                        Array.Copy(g.Instances, i * 20 + 8, g.Constants, dynamicRegister * 4, 4);
                    context.PSSetConstantBuffer(0, Buffer(g.Constants, BindFlags.ConstantBuffer, 2));
                }
                // Slot zero and the index buffer stay bound throughout a shared mesh group.
                if (!submitted || geometry == null)
                {
                    var vb = streamed ? ParticleBuffer(g, transform, inputs, worldSpace ? eye : Vector3.Zero, (int)total,
                        !distortion && scene && shader.Samplers.Values.Contains(ParticleShaderPlanner.SceneColour),
                        !distortion && material.BlendMode.Equals("blend_additive", StringComparison.OrdinalIgnoreCase)) :
                        geometry?.Vertices ?? Buffer(data, BindFlags.VertexBuffer);
                    context.IASetVertexBuffer(0, vb, (uint)inputs.Length * 16);
                    if (geometry?.Indices is { } ib) context.IASetIndexBuffer(ib, Format.R32_UInt, 0);
                }
                void Submit()
                {
                    if (g.InstanceStream)
                    {
                        if (geometry?.Indices != null) context.DrawIndexedInstanced((uint)count, 1, 0, 0, 0);
                        else context.DrawInstanced((uint)count, 1, 0, 0);
                    }
                    else if (geometry?.Indices != null) context.DrawIndexed((uint)count, 0, 0);
                    else context.Draw((uint)(streamed ? total : geometry == null ? data.Length / inputs.Length : count), 0);
                }
                Submit();
                if (modulate)
                {
                    // The first draw filters earlier particles. The background needs the same RGB
                    // product, independent of the scalar coverage accumulated by translucent draws.
                    if (_transmissionView == null)
                    {
                        using var tex = device.CreateTexture2D(Hdr, _width, _height, mipLevels: 1,
                            bindFlags: BindFlags.RenderTarget | BindFlags.ShaderResource);
                        _transmissionView = device.CreateRenderTargetView(tex);
                        _transmission = device.CreateShaderResourceView(tex);
                    }
                    if (!_modulated) context.ClearRenderTargetView(_transmissionView, new Color4(1, 1, 1, 1));
                    _modulated = true;
                    var depth = frame.Depth == null && frame.Scene == null ? null : _depthView;
                    context.OMSetRenderTargets(_transmissionView, depth);
                    Submit();
                    context.OMSetRenderTargets(_view!, depth);
                }
                submitted = true;
            }
            return submitted ? null : "degenerate geometry";
        }

        private readonly Dictionary<TextureDefault, ID3D11ShaderResourceView> _defaults = [];

        private void BindDefaults(IReadOnlyDictionary<int, TextureDefault>? defaults, IReadOnlyDictionary<uint, uint[]> slots)
        {
            if (defaults == null) return;
            foreach (var (index, value) in defaults)
            {
                if (value == TextureDefault.Transparent || !slots.TryGetValue((uint)index, out var registers)) continue;
                if (!_defaults.TryGetValue(value, out var view))
                {
                    Vector4 pixel = value switch
                    {
                        TextureDefault.FlatNormal => new(.5f, .5f, 1, 1),
                        TextureDefault.Black => Vector4.UnitW,
                        TextureDefault.White => Vector4.One,
                        TextureDefault.NeutralBrdf => new(0, 1, 0, 1),
                        _ => throw new InvalidDataException("Invalid shader texture default.")
                    };
                    using var image = device.CreateTexture2D(Format.R32G32B32A32_Float, 1, 1, mipLevels: 1, bindFlags: BindFlags.ShaderResource);
                    context.UpdateSubresource(new[] { pixel }, image, 0, 16);
                    _defaults[value] = view = Keep(device.CreateShaderResourceView(image));
                }
                _filtered ??= Keep(device.CreateSamplerState(SamplerDescription.LinearClamp));
                foreach (var register in registers) context.PSSetSampler(register, _filtered);
                context.PSSetShaderResource((uint)index, view);
            }
        }

        private string? BindParticleInputs(NativeParticleFrame frame, ParticleShader shader, Pipeline pipeline,
            ID3D11Buffer camera, bool scene, bool projectScene)
        {
            context.PSUnsetShaderResources(0, 16);
            context.PSUnsetSamplers(0, 16);
            context.PSUnsetConstantBuffers(0, 14);
            BindDefaults(shader.Defaults, pipeline.SamplerSlots);
            foreach (var (name, path) in shader.Samplers)
            {
                if (!uint.TryParse(name.AsSpan(6), out var slot) || slot >= 16) return "sampler";
                var info = shader.Sampling?.GetValueOrDefault(name);
                if (Texture(path, info != null && TexturePropertyProbe.SamplesSrgb(info)) is not { } texture)
                    return $"texture ({Path.GetFileName(path)})";
                var desc = SamplerDescription.LinearWrap;
                desc.AddressU = Address(info?.AddressX);
                desc.AddressV = Address(info?.AddressY);
                if (path == ParticleShaderPlanner.SceneDepth) desc = SamplerDescription.PointClamp;
                else if (path == ParticleShaderPlanner.SceneColour) desc = SamplerDescription.LinearClamp;
                if (!_samplers.TryGetValue(desc, out var sampler)) _samplers[desc] = sampler = device.CreateSamplerState(desc);
                if (pipeline.SamplerSlots.TryGetValue(slot, out var registers))
                    foreach (var register in registers) context.PSSetSampler(register, sampler);
                context.PSSetShaderResource(slot, texture);
            }
            foreach (var (name, values) in shader.ConstantBuffers)
            {
                if (name == "ark_cb0" || !uint.TryParse(name.AsSpan(6), out var slot) || slot >= 14) continue;
                // Some factories pass the unprojected position in TEXCOORD5. Their pixel shader projects
                // it with the same view constants as the vertex shader before sampling the scene.
                if (projectScene && slot == 1)
                {
                    context.PSSetConstantBuffer(1, camera);
                    continue;
                }
                var buffer = Buffer(scene && slot == 2 ? frame.SceneConstants(values) : values, BindFlags.ConstantBuffer, 2 + slot);
                context.PSSetConstantBuffer(slot, buffer);
            }
            return null;
        }

        private readonly Dictionary<(int Alignment, bool Ribbon, bool Distortion), ID3D11Buffer> _spriteConstants = [];

        private ID3D11Buffer ParticleConstants(NativeParticleGroup group, Matrix4x4 transform, bool distortion)
        {
            if (group.Mesh || group.Alignment >= 2 || group.Factory.Contains("offsetcenter", StringComparison.Ordinal) ||
                group.Factory == "fparticleinstancedmeshvertexfactory")
                return Buffer(group.VertexConstants(transform, distortion), BindFlags.ConstantBuffer);
            var key = (group.Alignment, group.Ribbon, distortion);
            if (!_spriteConstants.TryGetValue(key, out var buffer))
                _spriteConstants[key] = buffer = device.CreateBuffer<Vector4>(group.VertexConstants(transform, distortion), BindFlags.ConstantBuffer);
            return buffer;
        }

        private readonly Dictionary<(BindFlags Flags, uint Slot, uint Size), ID3D11Buffer> _buffers = [];

        private ID3D11Buffer DynamicBuffer(uint length, BindFlags flags, uint slot, out uint size)
        {
            if (flags == BindFlags.ConstantBuffer && (length > 65536 || length % 16 != 0 || length == 0))
                throw new InvalidDataException("Invalid shader constant buffer size.");
            size = BitOperations.RoundUpToPowerOf2(length);
            var key = (flags, slot, size);
            if (!_buffers.TryGetValue(key, out var buffer))
                _buffers[key] = buffer = device.CreateBuffer(new BufferDescription(size, flags, ResourceUsage.Dynamic, CpuAccessFlags.Write));
            return buffer;
        }

        private ID3D11Buffer ParticleBuffer(NativeParticleGroup group, Matrix4x4 transform, DxbcStageParameter[] inputs,
            Vector3 eye, int vertexCount, bool sceneColour, bool additive)
        {
            int length = checked(vertexCount * inputs.Length * 16);
            var buffer = DynamicBuffer((uint)length, BindFlags.VertexBuffer, 0, out _);
            var mapped = context.Map(buffer, 0, MapMode.WriteDiscard);
            try
            {
                var vertices = MemoryMarshal.Cast<byte, Vector4>(mapped.AsSpan(length));
                if (group.Ribbon) group.WriteRibbon(transform, inputs, vertices);
                else group.WriteSprites(transform, inputs, eye, vertices, sceneColour, additive);
            }
            finally { context.Unmap(buffer, 0); }
            return buffer;
        }

        private ID3D11Buffer Buffer<T>(T[] data, BindFlags flags, uint slot = 0) where T : unmanaged
        {
            var bytes = MemoryMarshal.AsBytes(data.AsSpan());
            var buffer = DynamicBuffer((uint)bytes.Length, flags, slot, out var size);
            var mapped = context.Map(buffer, 0, MapMode.WriteDiscard);
            try
            {
                var destination = mapped.AsSpan((int)size);
                bytes.CopyTo(destination);
                if (flags != BindFlags.VertexBuffer) destination[bytes.Length..].Clear();
            }
            finally { context.Unmap(buffer, 0); }
            return buffer;
        }

        private static TextureAddressMode Address(string? mode) => mode?.ToLowerInvariant() switch
        {
            "ta_clamp" => TextureAddressMode.Clamp,
            "ta_mirror" => TextureAddressMode.Mirror,
            _ => TextureAddressMode.Wrap
        };

        private long _modelTexelsLeft = 160 * 1024 * 1024;
        private sealed record ImageData(int Width, int Height, byte[] Pixels)
        {
            public DdsBlockTexture? Chain { get; init; }
            public int FirstMip { get; init; }
        }

        private ID3D11ShaderResourceView? Texture(string relative, bool srgb, bool model = false)
        {
            var key = (model ? "model:" + relative : relative, srgb);
            if (_textures.TryGetValue(key, out var srv)) return srv;
            var data = Decode(relative, model);
            return data == null ? null : UploadTexture(key, data);
        }

        private ImageData? Decode(string relative, bool model, int maxDimension = 8192)
            => Decode(relative, model, ref (model ? ref _modelTexelsLeft : ref _texelsLeft), maxDimension, !model);

        private ImageData? Decode(string relative, bool model, ref long budget, int maxDimension, bool allowReduction = false)
        {
            var folder = model ? source!.Directory : root;
            var path = Path.GetFullPath(relative, folder);
            if (!path.StartsWith(Path.TrimEndingDirectorySeparator(folder) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                || !path.EndsWith(".png", StringComparison.OrdinalIgnoreCase) || !File.Exists(path)) return null;
            if (!model && relative.StartsWith("image-", StringComparison.Ordinal) && ParticleChain(path) is { } dds &&
                ParticleMip(dds, maxDimension, Volatile.Read(ref budget), allowReduction) is >= 0 and var first)
            {
                var top = dds.Mips[first];
                if (Interlocked.Add(ref budget, -(long)top.Width * top.Height) < 0)
                {
                    Interlocked.Add(ref budget, (long)top.Width * top.Height);
                    return null;
                }
                if (first > 0) _reducedTextures++;
                return new(top.Width, top.Height, []) { Chain = dds, FirstMip = first };
            }
            using var stream = File.OpenRead(path);
            BitmapSource decoded = BitmapFrame.Create(stream, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnDemand);
            int w = decoded.PixelWidth, h = decoded.PixelHeight;
            if (w < 1 || w > maxDimension || h < 1 || h > maxDimension) return null;
            if (allowReduction && (long)w * h > budget)
            {
                int scale = ParticleScale(w, h, budget);
                if (scale == 0) return null;
                decoded = new TransformedBitmap(decoded, new ScaleTransform(1d / scale, 1d / scale));
                w = decoded.PixelWidth;
                h = decoded.PixelHeight;
                _reducedTextures++;
            }
            if (Interlocked.Add(ref budget, -(long)w * h) < 0)
            {
                Interlocked.Add(ref budget, (long)w * h);
                return null;
            }
            var bgra = new FormatConvertedBitmap(decoded, PixelFormats.Bgra32, null, 0);
            var pixels = GC.AllocateUninitializedArray<byte>(w * h * 4);
            bgra.CopyPixels(pixels, w * 4, 0);
            return new(w, h, pixels);
        }

        private ID3D11ShaderResourceView UploadTexture((string Path, bool Srgb) key, ImageData image)
        {
            if (image.Chain is { } dds) return _textures[key] = UploadMipChain(dds, key.Srgb, image.FirstMip);
            var (w, h, pixels) = image;
            var format = key.Srgb ? Format.B8G8R8A8_UNorm_SRgb : Format.B8G8R8A8_UNorm;
            using var texture = device.CreateTexture2D(format, (uint)w, (uint)h, mipLevels: 0,
                bindFlags: BindFlags.ShaderResource | BindFlags.RenderTarget, miscFlags: ResourceOptionFlags.GenerateMips);
            context.UpdateSubresource(pixels, texture, 0, (uint)w * 4);
            var srv = device.CreateShaderResourceView(texture);
            context.GenerateMips(srv);
            return _textures[key] = srv;
        }

        private static byte[] Readback(MappedSubresource map, int width, int height, out int lit, Span<byte> rgba = default)
        {
            var pixels = new byte[width * height * 4];
            var row = new short[width * 4];
            lit = 0;
            var transfer = new byte[65536];
            for (var i = 0; i < transfer.Length; i++)
            {
                var x = (float)BitConverter.UInt16BitsToHalf((ushort)i);
                if (!float.IsFinite(x) || x < 0) continue;
                x /= 1 + x;
                var encoded = x <= 0.0031308f ? 12.92f * x : 1.055f * MathF.Pow(x, 1 / 2.4f) - 0.055f;
                transfer[i] = (byte)Math.Clamp(MathF.Round(255 * encoded), 0, 255);
            }
            for (var y = 0; y < height; y++)
            {
                Marshal.Copy(map.DataPointer + checked((int)map.RowPitch * y), row, 0, row.Length);
                for (var x = 0; x < row.Length; x += 4)
                {
                    var at = y * row.Length + x;
                    for (var c = 0; c < 3; c++) pixels[at + c] = transfer[(ushort)row[x + 2 - c]];
                    if ((pixels[at] | pixels[at + 1] | pixels[at + 2]) != 0) lit++;
                }
            }
            if (!rgba.IsEmpty)
            {
                for (int i = 0; i < pixels.Length; i += 4)
                {
                    rgba[i] = pixels[i + 2];
                    rgba[i + 1] = pixels[i + 1];
                    rgba[i + 2] = pixels[i];
                    rgba[i + 3] = 255;
                }
                return [];
            }
            var image = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr32, null, pixels, width * 4);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(image));
            using var output = new MemoryStream();
            encoder.Save(output);
            return output.ToArray();
        }

        public void Dispose()
        {
            context.ClearState();
            ReleaseFrameMeshes();
            foreach (var resource in _sceneResources) resource.Dispose();
            foreach (var resource in _geometry) resource.Dispose();
            ReleaseTargets();
            _raster?.Dispose();
            _front?.Dispose();
            _mirrored?.Dispose();
            _depthState?.Dispose();
            _environment?.Dispose();
            _sky?.Dispose();
            foreach (var srv in _textures.Values) srv.Dispose();
            foreach (var buffer in _buffers.Values) buffer.Dispose();
            foreach (var buffer in _spriteConstants.Values) buffer.Dispose();
            foreach (var sampler in _samplers.Values) sampler.Dispose();
            foreach (var blend in _blends.Values) blend.Dispose();
            foreach (var (vs, ps, layout, _) in _pipelines.Values) { vs.Dispose(); ps.Dispose(); layout.Dispose(); }
            _compositor?.Dispose();
            context.Dispose();
            device.Dispose();
        }
    }
}
