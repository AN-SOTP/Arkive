using System.IO;
using System.Numerics;
using Arkive.Core.Particles;
using Arkive.Core.Viewer.Shaders;

namespace Arkive.App;

/// <summary>Per-playback scenery. Only live raid previews receive these groups.
/// Seeking replays the same seeded systems at the requested attack time.</summary>
internal sealed class NativeArenaParticles
{
    private readonly List<PlaybackStream> _streams = [];
    private readonly List<NativeParticleMesh> _meshes = [];
    public int Draws { get; private set; }
    public (string Material, string Factory)[] Shaders { get; }

    public NativeArenaParticles(ArenaEffects set)
    {
        foreach (var item in set.Emitters)
        {
            var material = set.Textures[item.Material].Shader!;
            if (MakeGroup(item, material) is not { } group) continue;
            var shader = material.Shaders[material.Factories[group.Factory]];
            if (item.Mesh != null)
            {
                var index = _meshes.IndexOf(item.Mesh);
                if (index < 0)
                {
                    index = _meshes.Count;
                    _meshes.Add(item.Mesh);
                }
                group = group with { MeshIndex = index, MeshAtlas = item.Program.MeshAtlas, ScaleUV = item.Program.ScaleUV };
            }
            _streams.Add(new PlaybackStream(item, group, Passes(group, material, shader)));
        }
        Shaders = _streams.SelectMany(s => s.Passes.Select(p => (s.Group.Material, p.Factory))).Distinct().ToArray();
    }

    internal static bool SupportsBlend(ParticleShaderSet material) =>
        material.BlendMode.ToLowerInvariant() is "blend_translucent" or "blend_additive" or "blend_alphacomposite";

    // Use the same sprite axes, pivots and vertex factory variants as the skill viewer.
    internal static NativeParticleGroup? MakeGroup(ArenaEmitter item, ParticleShaderSet material)
    {
        bool translucent = SupportsBlend(material);
        if (!translucent && item.Mesh == null) return null;
        var modules = item.Model.Modules;
        if (modules.FirstOrDefault(m => m.Class == "particlemodulerequired")?.Values is not { } values) return null;
        int Frames(string key) => values.GetValueOrDefault(key) is int count ? Math.Clamp(count, 1, 4096) : 1;
        float Offset(string key) => values.GetValueOrDefault(key) is float f && float.IsFinite(f) ? f : .5f;
        var frames = values.GetValueOrDefault("interpolationmethod") as string ?? "psuvim_none";
        bool pivot = values.GetValueOrDefault("boffsetcenter") is true;
        bool velocity = values.GetValueOrDefault("screenalignment") is "psa_velocity";
        var dynamic = modules.Any(m => m.Class.StartsWith("particlemoduleparameterdynamic", StringComparison.Ordinal))
            ? "dynamicparameter" : "";
        var uv = frames == "psuvim_none" ? "" : "subuv";
        var centre = pivot ? "offsetcenter" : "";
        string[] choices = item.Mesh != null ? ["fparticleinstancedmeshvertexfactory", "flocalvertexfactory"] :
            [$"fparticle{uv}{centre}{dynamic}vertexfactory", $"fparticle{uv}{centre}vertexfactory",
            $"fparticle{uv}{centre}dynamicparametervertexfactory", $"fparticle{centre}{dynamic}vertexfactory",
            $"fparticle{centre}vertexfactory", $"fparticle{centre}dynamicparametervertexfactory",
            $"fparticle{uv}{dynamic}vertexfactory", $"fparticle{uv}offsetcenter{dynamic}vertexfactory",
            $"fparticle{uv}dynamicparametervertexfactory", $"fparticle{uv}offsetcenterdynamicparametervertexfactory",
            $"fparticle{dynamic}vertexfactory", "fparticlevertexfactory", "fparticledynamicparametervertexfactory",
            "fparticleoffsetcenterdynamicparametervertexfactory"];
        if (choices.FirstOrDefault(f => translucent ? material.Factories.ContainsKey(f) : material.CanDrawSurface(f)) is not { } factory ||
            !material.Shaders.TryGetValue(material.Factories[factory], out var shader)) return null;
        var axis = modules.FirstOrDefault(m => m.Class == "particlemoduleorientationaxislock")?.Values.GetValueOrDefault("lockaxisflags");
        int plane = velocity ? 4 : 2;
        (int Align, float[] U, float[] V) orientation = axis switch
        {
            "epal_x" => (plane, [0,0,1], [0,1,0]),
            "epal_negative_x" => (plane, [0,0,-1], [0,1,0]),
            "epal_y" => (plane, [1,0,0], [0,1,0]),
            "epal_negative_y" => (plane, [-1,0,0], [0,1,0]),
            "epal_z" => (plane, [1,0,0], [0,0,1]),
            "epal_negative_z" => (plane, [1,0,0], [0,0,-1]),
            "epal_rotate_x" => (3, [1,0,0], [0,0,1]),
            "epal_rotate_y" => (3, [0,0,1], [0,0,1]),
            "epal_rotate_z" => (3, [0,1,0], [0,0,1]),
            _ => (velocity ? 1 : 0, [1,0,0], [0,0,1])
        };
        var pivotY = Offset("offsetcentery") - .5f;
        // Match the upright, end-pivoted beam cards in particle-sim.js.
        // A constant velocity normal to that card has no in-plane projection.
        if (pivot && velocity && item.Program.Local && orientation.V[1] == 1 && MathF.Abs(pivotY) == .5f &&
            modules.FirstOrDefault(m => (m.Class is "particlemodulevelocity" or "particlemodulevelocity_seeded") &&
                m.Values.GetValueOrDefault("benabled") is not false)?.Values.GetValueOrDefault("startvelocity")
                is ParticleTableModel { Dimensions: 3, ChunkSize: 3, Values.Length: 8 } motion &&
            motion.Values is [_, _, var x, var y, 0, var x1, var y1, 0] && x == x1 && y == y1)
        {
            if (orientation.U[2] != 0 && x != 0 && y == 0) orientation.U = [orientation.U[2], 0, 0];
            else if (orientation.U[0] != 0 && y != 0 && x == 0) orientation.U = [0, 0, orientation.U[0]];
        }
        // Match the signed length convention in particle-sim.js.
        if (pivot && velocity && values.GetValueOrDefault("ballowimageflipping") is not true &&
            modules.FirstOrDefault(m => (m.Class is "particlemodulesize" or "particlemodulesize_seeded") &&
                m.Values.GetValueOrDefault("benabled") is not false)?.Values.GetValueOrDefault("startsize")
                is ParticleTableModel { Dimensions: 3, ChunkSize: 3, Values.Length: 8 } size &&
            size.Values[3] < 0 && size.Values[3] == size.Values[6]) pivotY = -pivotY;
        var m = item.Program.Local ? item.Anchor : Matrix4x4.Identity;
        return new(item.Material, factory,
            [m.M11,m.M12,m.M13,0, m.M21,m.M22,m.M23,0, m.M31,m.M32,m.M33,0, m.M41,m.M42,m.M43,1],
            -1, [], shader.ConstantBuffers.GetValueOrDefault("ark_cb0")?.ToArray() ?? [],
            orientation.Align, orientation.U, orientation.V, 0, pivot ? [.5f - Offset("offsetcenterx"), pivotY] : [0,0],
            [Frames("subimages_horizontal"), Frames("subimages_vertical")], frames.EndsWith("_blend", StringComparison.Ordinal));
    }

    // A material can both colour the scene and displace its background. The
    // two programs use separate constants and share one set of simulated instances.
    private sealed class PixelPass(string factory, ParticleShader shader, float[] constants)
    {
        public readonly string Factory = factory;
        public readonly float[] Constants = constants;
        private readonly UniformExpression[] _animated = shader.Animations?.Select(a => a.ToExpression()).ToArray() ?? [];

        public void Update(float age)
        {
            if (_animated.Length > 0)
            {
                for (int i = 0; i < _animated.Length; i++)
                {
                    var slot = shader.Animations![i];
                    var values = UniformExpressionEvaluator.Evaluate(_animated[i], _ => null, _ => null, age);
                    Array.Copy(values, 0, Constants, slot.Slot, slot.Width);
                }
            }
            else if (shader.TimeRates is { Length: > 0 } rates && shader.ConstantBuffers.TryGetValue("ark_cb0", out var start))
            {
                for (int i = 0; i < Math.Min(Constants.Length, rates.Length); i++) Constants[i] = start[i] + rates[i] * age;
            }
        }
    }

    private static PixelPass[] Passes(NativeParticleGroup group, ParticleShaderSet material, ParticleShader colour)
    {
        var main = new PixelPass(group.Factory, colour, group.Constants);
        if (!SupportsBlend(material) || material.DistortionFactories?.GetValueOrDefault(group.Factory) is not { } id ||
            !material.Shaders.TryGetValue(id, out var offset) || offset.ZeroOffset != false) return [main];
        var distortion = new PixelPass("distort:" + group.Factory, offset,
            offset.ConstantBuffers.GetValueOrDefault("ark_cb0")?.ToArray() ?? []);
        // As in particle-sim.js, heat haze can bind a noise sampler in both
        // programs but only read it in the distortion program. The additive
        // fallback would then draw the entire sprite as a solid white quad.
        if (material.BlendMode.Equals("blend_additive", StringComparison.OrdinalIgnoreCase) &&
            colour.Function.Length > 0 && !colour.Function.Contains("ark_gt", StringComparison.Ordinal) &&
            offset.Function.Contains("ark_gt", StringComparison.Ordinal)) return [distortion];
        return [main, distortion];
    }

    private sealed class PlaybackStream(ArenaEmitter spec, NativeParticleGroup group, PixelPass[] passes)
    {
        public readonly NativeParticleGroup Group = group;
        public readonly PixelPass[] Passes = passes;
        public readonly int Priority = spec.Priority;
        private readonly CascadeEmitter _emitter = new(spec.Program, spec.Seed);
        private float[] _particles = [];
        private bool _failed;

        public NativeParticleGroup? At(float time, Matrix4x4 view, int remaining, CancellationToken token)
        {
            if (_failed || (spec.MaxDistance > 0 && Vector3.Transform(spec.Anchor.Translation, view).Length() > spec.MaxDistance))
                return null;
            // The party enters a running level. Pre-roll by the longest particle
            // lifetime (bounded for seeking), or use the component's explicit warmup.
            float age = time + (spec.Warmup > 0 ? spec.Warmup : Math.Clamp(spec.Program.Tail, .5f, 8));
            int tick = (int)MathF.Floor(age * 60);
            if (tick < 0 || !float.IsFinite(age)) return null;
            // Keep bounded replay even on long, repeating encounter paths.
            // Leave one minute of pre-roll instead of restarting from an empty system.
            if (tick > 7200) tick = 3600 + tick % 3600;
            try
            {
                _emitter.Advance(tick, int.MaxValue, spec.Anchor, 0, cancellationToken: token, maxSteps: 7200);
                if (_emitter.DrawCount == 0 || _emitter.CapacityNeeded > remaining) return null;
                int words = _emitter.CapacityNeeded * CascadeEmitter.Stride;
                if (_particles.Length < words) _particles = new float[Math.Max(words, _particles.Length * 2)];
                var transform = NativeParticleFrame.Matrix(Group.Matrix) * view;
                int count = _emitter.Pack(_particles, Group.Frames[0] * Group.Frames[1], out var centre, transform);
                if (count == 0) return null;
                var depth = Vector3.Transform(centre, transform).Z;
                if (!float.IsFinite(depth)) return null;
                foreach (var pass in Passes) pass.Update(age);
                return Group with { Depth = depth, Instances = _particles, SimulatedCount = count };
            }
            catch (Exception ex) when (ex is InvalidDataException or ArgumentException or OverflowException)
            {
                _failed = true;
                return null;
            }
        }
    }

    public NativeParticleFrame AddTo(NativeParticleFrame frame, CancellationToken token)
    {
        Draws = 0;
        if (_streams.Count == 0) return frame;
        var view = NativeParticleFrame.Matrix(frame.View);
        var groups = new List<(int Priority, NativeParticleGroup Group)>(_streams.Count + frame.Groups.Length);
        var remaining = Math.Min(8192, 65536 - frame.Groups.Sum(g => g.Count));
        int meshDraws = 192, meshIndices = 300_000;
        foreach (var stream in _streams)
        {
            if (remaining <= 0) break;
            if (stream.At(frame.Time, view, remaining, token) is not { } group) continue;
            foreach (var pass in stream.Passes)
            {
                if (group.Count > remaining) break;
                int index = -1;
                if (group.Mesh)
                {
                    var cost = (long)_meshes[group.MeshIndex].Indices.Length * group.Count;
                    if (group.Count > meshDraws || cost > meshIndices) break;
                    meshDraws -= group.Count;
                    meshIndices -= (int)cost;
                    index = frame.Meshes.Length + group.MeshIndex;
                }
                groups.Add((stream.Priority, group with
                {
                    Factory = pass.Factory, Constants = pass.Constants, MeshIndex = index
                }));
                remaining -= group.Count;
            }
        }
        Draws = groups.Count;
        if (Draws == 0) return frame;
        foreach (var group in frame.Groups) groups.Add((0, group));
        return frame with
        {
            Groups = groups.OrderBy(x => x.Priority).ThenBy(x => x.Group.Depth).Select(x => x.Group).ToArray(),
            Meshes = _meshes.Count == 0 ? frame.Meshes : [.. frame.Meshes, .. _meshes]
        };
    }
}
