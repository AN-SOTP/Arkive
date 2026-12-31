using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Arkive.Core.Particles;
using Arkive.Core.Viewer.Shaders;
using Microsoft.Web.WebView2.Core;
using Vortice.Direct3D11;

namespace Arkive.App;

public sealed class NativePlayback : IDisposable
{
    private const int Capacity = 32 * 1024 * 1024;
    private readonly NativeSceneSource? _scene;
    private readonly NativeArena? _arena;
    private readonly CoreWebView2 _page;
    private readonly CoreWebView2SharedBuffer _shared;
    private readonly ParticleEditorAssets _assets;
    private readonly NativeCascade _cascade;
    private readonly NativeArenaParticles? _ambient;
    private readonly ShaderCacheIndex? _index;
    private readonly string _textureRoot;
    private readonly CancellationTokenSource _stop = new();
    private NativeParticleRenderer? _renderer;
    private byte[] _input = [], _depth = [], _colour = [];
    private NativeParticleMesh[] _meshes = [];
    private readonly Lock _context = new();
    private Task _submitted = Task.CompletedTask, _presented = Task.CompletedTask;
    private int _inFlight, _nextSlot;
    private bool _reusable;
    private bool _switchingAttack;
    private bool _newSession = true;
    private bool _sentSurface;
    private sealed record Pending(NativeParticleResult Result, int Particles, int Bytes, bool Empty, float[]? Focus = null, bool Upload = false);

    public int Session { get; }

    public NativePlayback(CoreWebView2 page, ParticleEditorAssets assets, ShaderCacheIndex? index, string textureRoot, int session,
        NativeSceneSource? scene = null, NativeArena? arena = null)
        : this(page, assets, index, textureRoot, session, scene, arena, new NativeCascade(assets, scene)) { }

    internal NativePlayback(CoreWebView2 page, ParticleEditorAssets assets, ShaderCacheIndex? index, string textureRoot, int session,
        NativeSceneSource? scene, NativeArena? arena, NativeCascade cascade)
    {
        _scene = scene;
        _arena = arena;
        _cascade = cascade;
        if (arena?.Effects is { } effects)
        {
            _ambient = new NativeArenaParticles(effects);
            var textures = new Dictionary<string, ParticleEditorTexture>(assets.Textures, StringComparer.OrdinalIgnoreCase);
            foreach (var item in effects.Textures) textures.TryAdd(item.Key, item.Value);
            assets = assets with { Textures = textures };
        }
        (_page, _assets, _index, _textureRoot, Session) = (page, assets, index, textureRoot, session);
        _shared = page.Environment.CreateSharedBuffer(2 * Capacity);
        try
        {
            page.PostSharedBufferToScript(_shared, CoreWebView2SharedBufferAccess.ReadWrite,
                JsonSerializer.Serialize(new { type = "nativeLive", session, slotBytes = Capacity, programs = _cascade.Offers }));
            _renderer = scene?.Take(index, textureRoot, arena);
        }
        catch { _shared.Dispose(); throw; }
    }

    private Pending Render(IntPtr address, int size, int slot)
    {
        if (size is <= 0 or > Capacity) throw new InvalidDataException("Invalid native frame length.");
        if (_input.Length < size) _input = new byte[Math.Min(Capacity, size + 512 * 1024)];
        Marshal.Copy(address, _input, 0, size);
        var frame = new NativeFrameReader(_input.AsSpan(0, size)).Read(ref _depth, ref _colour, _meshes);
        _meshes = frame.Meshes;
        _stop.Token.ThrowIfCancellationRequested();
        int bytes = checked(frame.Width * frame.Height * (frame.Baking ? 5 : 4));
        if (bytes > Capacity) throw new InvalidDataException("Invalid frame output size.");
        var sessionStart = _newSession ? Stopwatch.GetTimestamp() : 0;
        _renderer ??= new NativeParticleRenderer(_index, _textureRoot, scene: _scene, arena: _arena);
        if (_newSession)
        {
            var initial = _ambient == null ? frame : frame with { Shaders = [.. frame.Shaders, .. _ambient.Shaders] };
            _renderer.BeginSession(_assets, initial, _stop.Token);
            _newSession = false;
        }
        var start = Stopwatch.GetTimestamp();
        if (!frame.Baking) frame = _cascade.Resolve(frame, _renderer.Surface, _stop.Token, _renderer.Walls);
        if (frame.Output == NativeOutput.Focus)
            return new(new(null, "Particle focus", 0, 0, true), _cascade.Particles, 0, false, Focus(frame));
        if (frame.Output == NativeOutput.Live && frame.Scene != null && _ambient != null)
            frame = _ambient.AddTo(frame, _stop.Token);
        var resolved = Stopwatch.GetTimestamp();
        bool empty = frame.Groups.Length == 0 && frame.Scene == null;
        var output = new MappedSubresource(address).AsSpan(bytes);
        var result = _renderer.Submit(frame, _assets, _stop.Token, output, slot);
        var drawn = Stopwatch.GetTimestamp();
        if (sessionStart != 0)
            result = result with { Summary = $"{result.Summary} · setup {Stopwatch.GetElapsedTime(sessionStart, start).TotalMilliseconds:F1} ms" };
        if (_ambient is { Draws: > 0 } && frame.Output == NativeOutput.Live)
            result = result with { Summary = $"{result.Summary} · {_ambient.Draws} arena emitters" };
        if (_cascade.Active > 0)
            result = result with { Summary = $"{result.Summary} · C# {_cascade.Active} emitters / {_cascade.Particles} particles" +
                $" · sim {Stopwatch.GetElapsedTime(start, resolved).TotalMilliseconds:F2} ms" };
        var draw = Stopwatch.GetElapsedTime(resolved, drawn).TotalMilliseconds - Math.Max(result.ReadbackMs, 0);
        return new(result with { Summary = $"{result.Summary} · draw {draw:F2} ms" }, _cascade.Particles, bytes, empty,
            Upload: frame.Scene?.Streams.Length > 0);
    }

    private static float[] Focus(NativeParticleFrame frame)
    {
        var points = new List<Vector3>();
        Vector3 centre = default;
        var seen = new HashSet<float[]>(ReferenceEqualityComparer.Instance);
        foreach (var group in frame.Groups)
        {
            if (!seen.Add(group.Instances) || group.Factory.StartsWith("distort:", StringComparison.Ordinal)) continue;
            var matrix = NativeParticleFrame.Matrix(group.Matrix);
            for (int i = 0; i < group.Count; i++)
            {
                var point = Vector3.Transform(new Vector3(group.Instances.AsSpan(i * NativeParticleGroup.Stride, 3)), matrix) * 100;
                if (!float.IsFinite(point.LengthSquared())) continue;
                points.Add(point);
                centre += point;
            }
        }
        if (points.Count == 0) return [0, 100, 0, 250];
        centre /= points.Count;
        var distances = points.Select(p => Vector3.Distance(centre, p)).ToArray();
        Array.Sort(distances);
        return [centre.X, centre.Y, centre.Z, Math.Clamp(distances[(int)(distances.Length * .85)], 80, 3000)];
    }

    private Pending Transfer(IntPtr address, int size, int slot, TaskCompletionSource submitted)
    {
        Pending frame;
        lock (_context) frame = Render(address, size, slot);
        var result = frame.Result;
        var elapsed = result.ReadbackMs;
        if (elapsed < 0)
        {
            long start = Stopwatch.GetTimestamp();
            // The next submission may use the immediate context while this slot waits for its GPU copy.
            submitted.TrySetResult();
            _renderer!.Wait(slot, frame.Upload, _stop.Token);
            lock (_context) _renderer.Copy(slot, new MappedSubresource(address).AsSpan(frame.Bytes));
            elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }
        return frame with { Result = result with { ReadbackMs = elapsed,
            Summary = $"{result.Summary} · readback {elapsed:F2} ms" } };
    }

    public async Task DrawAsync(int size)
    {
        if (_stop.IsCancellationRequested) return;
        if (_inFlight >= 2) throw new InvalidDataException("Too many pending frames.");
        int slot = _nextSlot;
        _nextSlot ^= 1;
        _inFlight++;
        var previousSubmission = _submitted;
        var previousPresentation = _presented;
        var submitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var presented = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _submitted = submitted.Task;
        _presented = presented.Task;
        try
        {
            await previousSubmission;
            if (_stop.IsCancellationRequested) return;
            _reusable = false;
            var address = _shared.Buffer + slot * Capacity;
            var frame = await Task.Run(() => Transfer(address, size, slot, submitted), _stop.Token);
            submitted.TrySetResult();
            await previousPresentation;
            var result = frame.Result;
            _reusable = _inFlight == 1;
            if (!_stop.IsCancellationRequested)
            {
                var surface = _sentSurface ? null : _renderer?.Surface;
                _page.PostWebMessageAsJson(JsonSerializer.Serialize(new { type = "nativeResult", session = Session, slot,
                    composed = result.Composed, text = result.Summary, arenaFloor = result.ArenaFloor, surface,
                    particles = frame.Particles, empty = frame.Empty, focus = frame.Focus }));
                _sentSurface |= surface != null;
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (NativeSceneException) when (_stop.IsCancellationRequested) { }
        catch (NativeSceneException ex) when (!_stop.IsCancellationRequested)
        {
            await previousPresentation;
            if (!_stop.IsCancellationRequested)
                _page.PostWebMessageAsJson(JsonSerializer.Serialize(new { type = "nativeResult", session = Session, slot, sceneError = ex.Message }));
        }
        finally
        {
            submitted.TrySetResult();
            presented.SetResult();
            if (--_inFlight == 0 && _stop.IsCancellationRequested) Release();
        }
    }

    private void Release()
    {
        _shared.Dispose();
        if (_scene != null && _switchingAttack && _reusable && _renderer != null) _scene.Return(_renderer);
        else _renderer?.Dispose();
        _renderer = null;
        _stop.Dispose();
    }

    public void SwitchAttack()
    {
        _switchingAttack = true;
        Dispose();
    }

    public void Dispose()
    {
        if (_stop.IsCancellationRequested) return;
        _stop.Cancel();
        // The worker owns the buffer pointer until its continuation returns to the WebView thread.
        if (_inFlight == 0) Release();
    }
}
