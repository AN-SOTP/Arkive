using System.IO;
using System.Numerics;
using Arkive.Core.BossAttacks;
using Arkive.Core.Discovery;
using Arkive.Core.Particles;

namespace Arkive.App;

internal sealed record ArenaEmitter(CascadeProgram Program, ParticleEmitterModel Model, string Material,
    Matrix4x4 Anchor, int Seed, int Priority, float Warmup, float MaxDistance, NativeParticleMesh? Mesh = null);

internal sealed record ArenaEffects(ArenaEmitter[] Emitters, IReadOnlyDictionary<string, ParticleEditorTexture> Textures);

public sealed partial class ParticleAssetFinder
{
    // The map can contain thousands of placements. Bound the independent
    // scenery pass by visible distance, templates, placements and draw calls.
    internal async Task<ArenaEffects?> ArenaEffectsAsync(NativeArena arena, CancellationToken token)
    {
        var files = await PackageFilesAsync(token);
        if (files == null) return null;
        var map = BossArenas.CombatScene(arena.Map, arena.Spawn);
        var home = arena.Spawn;
        var camera = ZoneCamera.At(map.Cameras, home.Origin).Distance;
        var nearby = map.Emitters.Where(e => e.Transform is { Length: 16 })
            .Select(e => (Emitter: e, Range: Vector3.Distance(e.Position, home.Origin)))
            .Where(x => x.Range <= Math.Clamp(camera * 2.5f, 35, 64) &&
                (x.Emitter.MaxDistance <= 0 || x.Range <= x.Emitter.MaxDistance + camera))
            .OrderBy(x => x.Range).Select(x => x.Emitter).ToArray();
        if (nearby.Length == 0) return null;
        var systems = new Dictionary<string, ParticleEffectModel>(StringComparer.OrdinalIgnoreCase);
        foreach (var asset in nearby.Select(e => e.System).Distinct(StringComparer.OrdinalIgnoreCase).Take(12))
        {
            var separator = asset.IndexOf('.');
            if (separator <= 0 || !files.TryGetValue(asset[..separator], out var file)) continue;
            token.ThrowIfCancellationRequested();
            try
            {
                // A level import is an exact reference. Do not search another
                // package for an equally named fire, dust or smoke system.
                var catalog = _catalogs.Read(file);
                var name = asset[(asset.LastIndexOf('.') + 1)..];
                var path = ParticleEffects.ResolvePlaybackPath(catalog, asset);
                if (path == null) continue;
                var model = ParticleEffectModels.Build(file, asset[..separator], name, path,
                    protectionProvider, other => files.GetValueOrDefault(other), _catalogs.Read);
                if (model.Emitters.Any(AmbientEmitter)) systems.Add(asset, model);
            }
            catch (Exception e) when (e is IOException or InvalidDataException or NotSupportedException or UnauthorizedAccessException)
            {
                log($"Arena effect {asset} is unavailable. {e.Message}");
            }
        }
        var candidates = systems.Values.SelectMany(m => m.Emitters).Where(AmbientEmitter).ToArray();
        if (candidates.Length == 0) return null;
        // Scenery never travels through the WebView. Pack supported static
        // meshes here, without exporting intermediate files for them.
        // The attack path already rotates its geometry in rotatedMesh. Map
        // emitters bypass the browser and need that same rotation before scale.
        static (ParticleMeshMaterial Asset, Quaternion Turn) Key(ParticleEmitterModel model)
        {
            var type = model.Modules.FirstOrDefault(m => m.Class == "particlemoduletypedatamesh")?.Values;
            float Degrees(string name) => type?.GetValueOrDefault(name) switch
            {
                float f when float.IsFinite(f) => f,
                int n => n,
                _ => 0
            };
            const float rad = MathF.PI / 180;
            var turn = Quaternion.CreateFromAxisAngle(Vector3.UnitY, -Degrees("yaw") * rad) *
                Quaternion.CreateFromAxisAngle(Vector3.UnitZ, Degrees("pitch") * rad) *
                Quaternion.CreateFromAxisAngle(Vector3.UnitX, -Degrees("roll") * rad);
            return (new(model.Mesh!, model.MeshPackage), turn);
        }
        var meshes = new Dictionary<(ParticleMeshMaterial Asset, Quaternion Turn), NativeParticleMesh?>();
        foreach (var emitter in candidates.Where(e => e.Mesh != null))
        {
            var key = Key(emitter);
            if (!meshes.TryAdd(key, null) || key.Asset.Package == null || !files.TryGetValue(key.Asset.Package, out var file)) continue;
            token.ThrowIfCancellationRequested();
            try
            {
                if (InPackage(file, key.Asset.Name, "staticmesh") is { } found && ReadParticleMesh(found) is { } source)
                    meshes[key] = NativeParticleMesh.FromParticle(source, key.Turn);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                log($"Arena mesh {key.Asset.Name} is unavailable. {ex.Message}");
            }
        }
        NativeParticleMesh? Geometry(ParticleEmitterModel e) =>
            e.Mesh == null ? null : meshes.GetValueOrDefault(Key(e));
        var assets = await FindAsync(candidates.Where(e => e.Mesh == null || Geometry(e) != null)
            .Select(e => e with { Mesh = null, MeshMaterials = null, MeshFallback = null }), null, token);
        var textures = new Dictionary<string, ParticleEditorTexture>(StringComparer.OrdinalIgnoreCase);
        var result = new List<ArenaEmitter>();
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        int seed = 0;
        foreach (var item in nearby)
        {
            token.ThrowIfCancellationRequested();
            if (result.Count >= 64 || seed >= 32) break;
            if (!systems.TryGetValue(item.System, out var model) || counts.GetValueOrDefault(item.System) >= 10) continue;
            var plans = CascadeProgram.CompileSystem(model, item.Parameters, assets.Fields, resolveByEmitterOrder: true);
            var frame = NativeParticleFrame.Matrix(item.Transform) *
                Matrix4x4.CreateTranslation(-home.Origin) * home.ToLocalRotation;
            if (!Matrix4x4.Invert(frame, out _)) continue;
            seed++;
            foreach (var emitter in model.Emitters.Where(AmbientEmitter))
            {
                if (result.Count >= 64) break;
                var mesh = Geometry(emitter);
                if (emitter.Mesh != null && mesh == null) continue;
                var name = emitter.Material!;
                if (emitter.MaterialPackage != null && !assets.Textures.ContainsKey(name))
                    name = QualifiedKey(name, emitter.MaterialPackage);
                if (plans.GetValueOrDefault(emitter.Index) is not { Looping: true, NeedsActor: false, Ribbon: false,
                        Light: false, DirectUV: false } plan ||
                    assets.Textures.GetValueOrDefault(name) is not { Shader: { } shader } texture ||
                    !NativeArenaParticles.SupportsBlend(shader) && (mesh == null ||
                        !shader.CanDrawSurface("flocalvertexfactory") && !shader.CanDrawSurface("fparticleinstancedmeshvertexfactory")))
                    continue;
                var key = "arena/" + name;
                textures[key] = texture;
                result.Add(new(plan, emitter, key, frame, seed * 65537 + emitter.Index + 7, item.Priority,
                    item.Warmup, item.MaxDistance, mesh));
            }
            counts[item.System] = counts.GetValueOrDefault(item.System) + 1;
        }
        return result.Count == 0 ? null : new(result.ToArray(), textures);
    }

    private static bool AmbientEmitter(ParticleEmitterModel model) =>
        model.Enabled && model.Material != null &&
        !model.Modules.Any(m => m.Class.StartsWith("particlemoduletypedata", StringComparison.Ordinal) &&
            (m.Class != "particlemoduletypedatamesh" || model.Mesh == null) ||
            m.Class == "particlemodulerequired" && m.Values.GetValueOrDefault("emitterloops") is int loops && loops != 0);
}
