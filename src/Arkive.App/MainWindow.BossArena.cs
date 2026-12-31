using System.IO;
using System.Text.Json;
using Arkive.Core.BossAttacks;
using Arkive.Core.Discovery;

namespace Arkive.App;

public partial class MainWindow
{
    private readonly SemaphoreSlim _arenaBuild = new(1);
    private NativeArena? _bossArena;
    private CancellationTokenSource? _arenaLoading;

    private sealed class ArenaProgress(Action<ZoneSceneProgress> update) : IProgress<ZoneSceneProgress>
    {
        private readonly IProgress<ZoneSceneProgress> _ui = new Progress<ZoneSceneProgress>(update);
        private long _last;

        public void Report(ZoneSceneProgress value)
        {
            var now = Environment.TickCount64;
            var last = Volatile.Read(ref _last);
            if (value.Completed == value.Total ||
                now - last >= 100 && Interlocked.CompareExchange(ref _last, now, last) == last)
                _ui.Report(value);
        }
    }

    private void ClearBossArena()
    {
        _arenaLoading?.Cancel();
        _arenaLoading = null;
        _bossArena = null;
    }

    private async Task SetBossArenaAsync(JsonElement message)
    {
        ClearBossArena();
        var selected = message.GetProperty("index").GetInt32();
        if (selected < 0) return;
        NativeParticleRenderer.Warmup(arena: true);
        var variant = message.TryGetProperty("variant", out var value) ? value.GetInt32() : 0;
        var request = message.GetProperty("request").GetInt32();
        var file = message.GetProperty("actionFile").GetString();
        using var loading = _arenaLoading = new CancellationTokenSource();
        var token = loading.Token;
        void Status(string text)
        {
            if (_arenaLoading == loading) PostBossAttacks(new { type = "arena", request, text });
        }
        try
        {
            if (_zoneMap is not { } zones || _gameMetadataIndex is not { } metadata ||
                string.IsNullOrEmpty(_libraryRootPath) || BossAttackData() is not { } data)
                throw new InvalidOperationException("Load the game database and Asset Library to use arenas.");
            var root = _libraryRootPath;
            Status("Looking up boss placements…");
            var table = await data;
            var boss = await Task.Run(() => table.Bosses(cancellationToken: token).First(b => b.ActionFile == file), token);
            await _arenaBuild.WaitAsync(token);
            try
            {
                var placements = await Task.Run(() => table.Placements(token), token);
                token.ThrowIfCancellationRequested();
                Status("Locating the arena's map packages…");
                var files = await _packageIndexStore.PackageFilesByAliasAsync(root, metadata, token)
                    ?? throw new InvalidOperationException("No game packages were found in the selected folder.");
                var choices = await Task.Run(() =>
                {
                    var ids = boss.NpcIds.ToHashSet();
                    return BossArenas.Locations(root, zones.Zones, files.Keys,
                        BossArenas.EncounterPlacements(ids, placements), token);
                }, token);
                if (selected >= choices.Length) throw new InvalidOperationException("No recorded placement in an indexed map for this boss.");
                var (map, spawn) = choices[selected];
                var name = BossArenas.LocationName(map, spawn);
                Status($"Preparing {name}…");
                var progress = new ArenaProgress(p => Status($"{name} · {p.Stage} {p.Completed}/{p.Total}"));
                var props = await Task.Run(() => table.ArenaProps(spawn.ZoneId, token), token);
                var (directory, scene) = await BuildZoneSceneAsync(map, progress, token, bossArena: true, arenaProps: props);
                if (scene.Environments.Count == 0) throw new InvalidDataException("The map has no usable environment.");
                var alternatives = BossArenas.AlternatePlatforms(spawn, scene.Arenas)
                    .Where(p => !choices.Any(c => c.map.Key == map.Key && System.Numerics.Vector3.DistanceSquared(c.spawn.Origin, p.Origin) < 1))
                    .ToArray();
                if (variant < 0 || variant > alternatives.Length) throw new InvalidOperationException("This alternate platform is no longer available.");
                var arena = new NativeArena(scene, directory, variant == 0 ? spawn : alternatives[variant - 1]);
                var platformNames = alternatives.Select((p, i) => p.Platform == ArenaPlatform.Ruined
                    ? BossArenas.LocationName(map, p) : $"Alternate platform {i + 1}").ToArray();
                if (scene.Emitters.Count > 0)
                {
                    Status($"Preparing {name} · Loading the arena's effects…");
                    var finder = ParticleAssets();
                    try
                    {
                        var effects = await Task.Run(() => finder.ArenaEffectsAsync(arena, token), token);
                        arena = arena with { Effects = effects };
                    }
                    catch (Exception ex) when (ex is IOException or InvalidDataException or NotSupportedException or
                        UnauthorizedAccessException or ArgumentException or OverflowException)
                    {
                        Log($"The arena's ambient effects could not be prepared. {ex.Message}");
                    }
                }
                var set = await ZoneEnvironmentsAsync([arena.Lighting.Cubemap], token);
                token.ThrowIfCancellationRequested();
                if (set != null)
                    PostBossViewer(JsonSerializer.Serialize(ModelViewerWindow.EnvironmentMessage(ModelViewerService().Cache.RootDirectory, set), BossViewerJson));
                var env = arena.Lighting;
                var (distance, fov) = ZoneCamera.At(scene.Cameras, arena.Spawn.Origin);
                var eye = System.Numerics.Vector3.TransformNormal(
                    new System.Numerics.Vector3(-.5f, MathF.Sqrt(.5f), -.5f) * distance, arena.Spawn.ToLocalRotation);
                _bossArena = arena;
                PostBossAttacks(new
                {
                    type = "arena", request, selected, variant, env.Cubemap,
                    cubemapAngle = env.CubemapAngle + arena.Spawn.Facing,
                    raidCamera = new { offset = new[] { eye.X, eye.Y, eye.Z }, distance, fov },
                    locations = choices.Select((c, i) => $"{i + 1}. {BossArenas.LocationName(c.map, c.spawn)} · {c.spawn.NpcId}"),
                    alternatives = alternatives.Length, platformNames,
                    text = variant == 0 ? name : arena.Spawn.Platform == ArenaPlatform.Ruined
                        ? platformNames[variant - 1] : $"{name} · {platformNames[variant - 1]}"
                });
            }
            finally { _arenaBuild.Release(); }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!token.IsCancellationRequested)
            {
                _bossArena = null;
                PostBossAttacks(new { type = "arena", request, error = ex.Message });
            }
        }
        finally
        {
            if (_arenaLoading == loading) _arenaLoading = null;
        }
    }
}
