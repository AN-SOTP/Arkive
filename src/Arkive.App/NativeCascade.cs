using System.IO;
using System.Numerics;
using System.Runtime.CompilerServices;
using Arkive.Core.Particles;

namespace Arkive.App;

internal sealed record NativeEmitterRequest(int Id, int Seed, int Tick, int Stop, float Ground, Matrix4x4 Anchor,
    int Generation, Matrix4x4[]? History);

internal sealed partial class NativeCascade
{
    private sealed class Playback(CascadeProgram plan, int seed)
    {
        public readonly CascadeEmitter Emitter = new(plan, seed);
        public float[] Instances = [];
        public Vector2[]? UvSizes;
        public int Seen;
        public int WorkIndex;
        public NativeParticleGroup? Mesh;
        public int Packed;
        public float Depth;
    }

    private readonly List<CascadeProgram> _plans = [];
    private readonly Dictionary<(int Id, int Seed, int Generation), Playback> _active = [];
    private readonly List<(NativeEmitterRequest Request, Playback State)> _work = [];
    private (float Depth, int Index)[] _order = [];
    private int _frame;
    public Dictionary<string, Dictionary<string, object>> Offers { get; } = new();
    public int Active => _active.Count;
    public int Particles { get; private set; }

    public NativeCascade(ParticleEditorAssets assets, NativeSceneSource? scene = null)
    {
        if (assets.Systems == null) return;
        _scene = scene;
        int remaining = 64;
        foreach (var (key, system) in assets.Systems)
        {
            var ids = Programs(system, null, assets.Fields);
            if (remaining > 0 && assets.Inputs?.GetValueOrDefault(key) is { } sets)
            {
                var seen = new HashSet<string>();
                var variants = new List<object>();
                foreach (var set in sets)
                {
                    if (set.Count > 32) continue;
                    var values = new Dictionary<string, float[]>();
                    foreach (var p in set)
                        values[p.Name.ToLowerInvariant()] = p.IsVector ? [p.X, p.Y, p.Z] : [p.Value];
                    if (!seen.Add(System.Text.Json.JsonSerializer.Serialize(values))) continue;
                    variants.Add(new { values, programs = Programs(system, values, assets.Fields) });
                    if (--remaining == 0 || variants.Count >= 16) break;
                }
                if (variants.Count != 0) ids["variants"] = variants;
            }
            if (ids.Count > 0) Offers[key] = ids;
        }
    }

    private Dictionary<string, object> Programs(ParticleEffectModel system, Dictionary<string, float[]>? values,
        IReadOnlyDictionary<string, ParticleVectorField>? fields)
    {
        var ids = new Dictionary<string, object>();
        foreach (var (index, plan) in CascadeProgram.CompileSystem(system, values, fields,
            resolveByEmitterOrder: true, allowMissingLocations: true, waitForTrail: true))
        {
            var parent = plan.Parent;
            _plans.Add(plan);
            ids[index.ToString(System.Globalization.CultureInfo.InvariantCulture)] = new { id = _plans.Count,
                tail = plan.Tail, movable = plan.Movable && parent == null, ribbon = plan.Ribbon, light = plan.Light,
                persistent = plan.Persistent, source = parent?.Index, parameters = plan.Parameters,
                waitingForTrack = plan.WaitingForTrack,
                socket = plan.ActorSource?.Socket == true,
                inactiveSources = plan.InactiveSources.Count > 0 ? plan.InactiveSources : null,
                missingSources = plan.MissingSources.Count > 0 ? plan.MissingSources : null };
        }
        return ids;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public NativeParticleFrame Resolve(NativeParticleFrame frame, short?[]? surface, CancellationToken token, CascadeCollision? walls = null)
    {
        Particles = 0;
        if (frame.Scene is { Streams.Length: > 0 } upload)
        {
            _streams = upload.Streams;
            _sections = upload.Sections;
        }
        _work.Clear();
        var groups = frame.Groups;
        if (!Array.Exists(groups, g => g.Simulation != null))
        {
            _active.Clear();
            return frame;
        }
        _frame++;
        if (_order.Length < groups.Length) _order = new (float, int)[groups.Length];
        long ticks = 0;
        foreach (var group in groups)
        {
            if (group.Simulation is { } req)
            {
                if (req.Id < 1 || req.Id > _plans.Count || !float.IsFinite(req.Ground) ||
                    group.Frames is not [> 0 and <= 4096, > 0 and <= 4096])
                    throw new InvalidDataException("Invalid particle program request.");
                var key = (req.Id, req.Seed, req.Generation);
                var plan = _plans[req.Id - 1];
                if (plan.Ribbon != group.Ribbon) throw new InvalidDataException("Mismatched particle geometry.");
                if (!_active.TryGetValue(key, out var state))
                    _active[key] = state = new(plan, req.Seed);
                if (state.Seen == _frame)
                {
                    if (group.Mesh && state.Mesh is { } first && _work[state.WorkIndex].Request == req &&
                        first.Matrix.AsSpan().SequenceEqual(group.Matrix) && first.Frames.AsSpan().SequenceEqual(group.Frames))
                        continue;
                    throw new InvalidDataException("Inconsistent repeated particle emitter.");
                }
                state.Mesh = group.Mesh ? group : null;
                state.WorkIndex = _work.Count;
                state.Packed = -1;
                state.Seen = _frame;
                ticks += req.Tick < state.Emitter.Tick ? req.Tick : req.Tick - state.Emitter.Tick;
                _work.Add((req, state));
            }
        }
        var actor = _work.Any(w => _plans[w.Request.Id - 1].NeedsActor) && frame.Scene is { } scene
            ? CreateActor(scene, frame.Sockets) : null;
        void Advance(int i)
        {
            var (req, state) = _work[i];
            state.Emitter.Advance(req.Tick, req.Stop, req.Anchor, req.Ground, surface, token, req.History, walls, maxSteps: 7200, actor: actor);
        }
        if (_work.Count >= 64 && ticks >= 512 && Environment.ProcessorCount > 2)
        {
            try
            {
                Parallel.For(0, _work.Count, new ParallelOptions
                {
                    MaxDegreeOfParallelism = Math.Min(4, Environment.ProcessorCount / 2), CancellationToken = token
                }, Advance);
            }
            catch (AggregateException error) when (error.InnerExceptions.All(e => e is InvalidDataException))
            {
                throw new InvalidDataException(error.InnerException!.Message, error);
            }
        }
        else
            for (int i = 0; i < _work.Count; i++) Advance(i);

        var view = NativeParticleFrame.Matrix(frame.View);
        List<float>? lights = null;
        int count = 0;
        int budget = 65_536 * CascadeEmitter.Stride;
        for (int i = 0; i < groups.Length; i++)
        {
            var group = groups[i];
            float depth = group.Depth;
            if (group.Simulation is { } request)
            {
                var state = _active[(request.Id, request.Seed, request.Generation)];
                var sim = state.Emitter;
                var plan = _plans[request.Id - 1];
                if (sim.DrawCount == 0) continue;
                if (state.Packed < 0)
                {
                    int size = sim.CapacityNeeded * CascadeEmitter.Stride;
                    if (size > budget) throw new InvalidDataException("Particle frame limit exceeded.");
                    if (state.Instances.Length < size) state.Instances = new float[Math.Max(size, state.Instances.Length * 2)];
                    var modelView = NativeParticleFrame.Matrix(group.Matrix) * view;
                    if (plan.DirectUV && (state.UvSizes == null || state.UvSizes.Length < sim.DrawCount))
                        state.UvSizes = new Vector2[state.Instances.Length / CascadeEmitter.Stride];
                    state.Packed = sim.Pack(state.Instances, group.Frames[0] * group.Frames[1], out var center, modelView, state.UvSizes);
                    state.Depth = Vector3.Transform(center, modelView).Z;
                    Particles += state.Packed;
                }
                if (state.Packed == 0) continue;
                if (plan.Light)
                {
                    if (frame.Scene != null)
                    {
                        lights ??= [.. frame.Scene.Lights];
                        AppendLights(lights, group, state.Instances, state.Packed);
                    }
                    continue;
                }
                depth = state.Depth;
                group = group with
                {
                    Instances = state.Instances, SimulatedCount = state.Packed, Sheets = plan.Sheets,
                    UvSizes = state.UvSizes, ScaleUV = plan.ScaleUV, DecalDepth = plan.DecalDepth,
                    MeshAtlas = plan.MeshAtlas && (plan.DirectUV || group.Frames[0] * group.Frames[1] > 1)
                };
            }
            budget -= group.Count * NativeParticleGroup.Stride;
            if (budget < 0 || !float.IsFinite(depth)) throw new InvalidDataException("Invalid particle frame.");
            group.Depth = depth;
            _order[count] = (depth, i);
            groups[count++] = group;
        }
        foreach (var (key, state) in _active)
            if (state.Seen != _frame) _active.Remove(key);
        Array.Sort(_order, groups, 0, count);
        if (lights != null) frame = frame with { Scene = frame.Scene! with { Lights = lights.ToArray() } };
        return count == groups.Length ? frame : frame with { Groups = groups[..count] };
    }

    internal static Vector3 LightTint(Vector3 colour, float alpha)
    {
        // Light components have their own brightness. Keep the particle's hue without a second HDR multiplier.
        var peak = MathF.Max(colour.X, MathF.Max(colour.Y, colour.Z));
        return Vector3.Max(colour, Vector3.Zero) * (Math.Clamp(alpha, 0, 1) / MathF.Max(1, peak));
    }

    private static void AppendLights(List<float> lights, NativeParticleGroup group, float[] instances, int count)
    {
        var matrix = NativeParticleFrame.Matrix(group.Matrix);
        var scale = new Vector3(matrix.M11, matrix.M12, matrix.M13).Length();
        if (group.Constants is not [var r, var g, var b, var exponent] || !float.IsFinite(scale) ||
            !float.IsFinite(r + g + b + exponent)) throw new InvalidDataException("Invalid particle light.");
        for (int i = 0; i < count && lights.Count < 32 * 8; i++)
        {
            var p = instances.AsSpan(i * CascadeEmitter.Stride, CascadeEmitter.Stride);
            var radius = MathF.Abs(p[12]) * scale;
            if (radius <= 0 || p[7] <= 0) continue;
            var centre = Vector3.Transform(new Vector3(p), matrix);
            var colour = LightTint(new Vector3(p[4..]), p[7]) * new Vector3(r, g, b);
            if (!float.IsFinite(centre.LengthSquared() + colour.LengthSquared() + radius))
                throw new InvalidDataException("Invalid simulated light.");
            lights.AddRange([centre.X, centre.Y, centre.Z, radius, colour.X, colour.Y, colour.Z, exponent]);
        }
    }
}
