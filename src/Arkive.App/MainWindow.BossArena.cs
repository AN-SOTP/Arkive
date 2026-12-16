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
                var files = await _packageIndexStore.PackageFilesByAliasAsync(root, metadata, token)
                    ?? throw new InvalidOperationException("The Asset Library's index is not ready yet.");
                var choices = await Task.Run(() =>
                {
                    var ids = boss.NpcIds.ToHashSet();
                    var matches = placements.Where(p => ids.Contains(p.NpcId)).ToLookup(p => p.ZoneId);
                    var maps = ZoneMap.Group(zones.Zones.Where(z => matches.Contains(z.Id)), files.Keys);
                    return maps.SelectMany(map => map.Zones.SelectMany(z => matches[z.Id]).Select(p => (map, spawn: p)))
                        .OrderBy(c => c.spawn.NpcId).ThenBy(c => c.spawn.ZoneId)
                        .DistinctBy(c => (c.map.Key, c.spawn.Origin)).ToArray();
                }, token);
                if (selected >= choices.Length) throw new InvalidOperationException("No recorded placement in an indexed map for this boss.");
                var (map, spawn) = choices[selected];
                Status($"Preparing {map.Name}…");
                var progress = new ArenaProgress(p => Status($"{map.Name} · {p.Stage} {p.Completed}/{p.Total}"));
                var (directory, scene) = await BuildZoneSceneAsync(map, progress, token, bossArena: true);
                if (scene.Environments.Count == 0) throw new InvalidDataException("The map has no usable environment.");
                var alternatives = BossArenas.AlternatePlatforms(spawn, scene.Arenas)
                    .Where(p => !choices.Any(c => c.map.Key == map.Key && System.Numerics.Vector3.DistanceSquared(c.spawn.Origin, p.Origin) < 1))
                    .ToArray();
                if (variant < 0 || variant > alternatives.Length) throw new InvalidOperationException("This alternate platform is no longer available.");
                var arena = new NativeArena(scene, directory, variant == 0 ? spawn : alternatives[variant - 1]);
                var set = await ZoneEnvironmentsAsync([arena.Lighting.Cubemap], token);
                token.ThrowIfCancellationRequested();
                if (set != null)
                    PostBossViewer(JsonSerializer.Serialize(ModelViewerWindow.EnvironmentMessage(ModelViewerService().Cache.RootDirectory, set), BossViewerJson));
                var env = arena.Lighting;
                _bossArena = arena;
                PostBossAttacks(new
                {
                    type = "arena", request, selected, variant, env.Cubemap, env.CubemapAngle,
                    locations = choices.Select((c, i) => $"{i + 1}. {c.map.Name} · {c.spawn.NpcId}"),
                    alternatives = alternatives.Length,
                    text = variant == 0 ? map.Name : $"{map.Name} · alternate platform {variant}"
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
