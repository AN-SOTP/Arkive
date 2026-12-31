using System.IO;
using Arkive.Core.BossAttacks;
using Arkive.Core.Skills;
using Arkive.Core.Viewer;

namespace Arkive.App;

public sealed partial class SkillPreviewService
{
    public Func<long, CancellationToken, Task<BossActor?>>? BossActorLookup { get; init; }

    private sealed record SummonStage(string? Animation, float Duration, float Rate, bool Loop, SkillActionNotify[] Effects,
        SkillActionNotify[] Hidden, BossAttackStage Timeline, SkillActionNotify[] Sounds);
    private sealed record SummonModel(float Scale, List<ModelViewerSceneResult> Pieces, object[] Animations, List<SummonStage> Stages);
    public sealed record RelatedAction(string File, string Model, int Skill, string Match);
    private sealed record SummonInstance(int Stage, float Anchor, BossSpawn? Spawn, SummonModel Actor)
    {
        public int FirstPart { get; set; }
    }

    private async Task<List<SummonInstance>> PrepareSummonsAsync(string root, BossAttackStage?[] path, Func<int, float> duration,
        RelatedAction? overlay, CancellationToken token)
    {
        var instances = new List<SummonInstance>();
        if (BossActorLookup is null) return instances;
        var models = new Dictionary<long, SummonModel?>();
        for (var i = 0; i < path.Length; i++)
        foreach (var item in path[i]?.Events ?? [])
        {
            if (item.Spawns is null || item.Start > duration(i) + .0001f) continue;
            foreach (var spawn in item.Spawns)
            {
                if (spawn.Hit.Kind != BossHitKind.Summon || !spawn.PositionKnown) continue;
                token.ThrowIfCancellationRequested();
                var id = spawn.Hit.Reference;
                if (!models.TryGetValue(id, out var model))
                {
                    model = await TryLoadAsync(id, null);
                    models[id] = model;
                }
                if (model != null) instances.Add(new(i, item.Start, spawn, model));
            }
        }
        if (overlay != null && !string.IsNullOrWhiteSpace(overlay.Match))
        {
            if (await TryLoadAsync(0, overlay) is { } model)
                instances.Add(new(0, 0, null, model));
        }
        return instances;

        async Task<SummonModel?> TryLoadAsync(long id, RelatedAction? example)
        {
            try
            {
                var actor = example == null ? await BossActorLookup(id, token)
                    : new BossActor(example.Model, example.File, 1, example.Skill);
                return actor == null ? null : await SummonAsync(root, actor, token, example?.Match);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or
                Arkive.Core.External.UmodelBridgeException or Microsoft.Data.Sqlite.SqliteException)
            {
                log($"Skill preview: could not load separate actor {example?.File ?? id.ToString()}: {ex.Message}");
                return null;
            }
        }
    }

    private async Task<SummonModel?> SummonAsync(string root, BossActor actor, CancellationToken token, string? match = null)
    {
        var catalog = await FileCatalogAsync(actor.ActionFile, token);
        if (catalog?.Find(actor.ActionFile, actor.Skill)?.Action is not { } action ||
            action.Name.Contains("투명 스폰", StringComparison.Ordinal) ||
            match != null && !action.Name.Replace('_', ' ').Contains(match, StringComparison.Ordinal)) return null;
        var attack = BossAttacks == null ? null : await BossAttacks(actor.ActionFile, actor.Skill, token);
        if (attack?.Stages.Count != action.Stages.Count)
            attack = BossAttackReader.Read([action], _ => null, _ => null, _ => null).FirstOrDefault();
        if (attack == null || attack.Stages.Count != action.Stages.Count) return null;
        var stages = new List<SummonStage>();
        for (var i = 0; i < attack.Stages.Count;)
        {
            var stage = attack.Stages[i];
            if (stage.End > 0)
            {
                var source = action.Stages[i].ForPlayback();
                var loop = source.Notifies.FirstOrDefault(n => n.Kind == "Anim")?.LoopAnimation ?? false;
                stages.Add(new(stage.Anim, stage.End, source.Rate, loop,
                    source.Notifies.Where(n => n.IsPlaybackParticle && n.Start <= stage.End).ToArray(),
                    source.Notifies.Where(n => n.HideActor || n.Kind == "MaintainHidePawn").ToArray(), stage,
                    source.Notifies.Where(n => n.Kind == "AKEvent" && n.Asset != null && n.Start <= stage.End).ToArray()));
            }
            if (stage.Exit is not { Stages: { Count: > 0 } choices } exit) break;
            var next = choices[0];
            if (next <= i || (exit.Condition != "Next" && (choices.Count < 2 || choices.Any(c => c != next)))) break;
            i = next;
        }
        var clips = stages.Select(s => s.Animation).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (clips.Length == 0) return null;
        var look = await Task.Run(() => CharacterLooks.ForLook(root, actor.Model, token), token);
        if (look?.DefaultMesh is not { } mesh || await FindMeshAsync(root, mesh, token) is not { } request) return null;
        var body = await SummonPieceAsync(request, look, token);
        var sets = await NpcAnimationsAsync(request, look, actor.ActionFile, body.Scene.Bones, clips, token);
        if (sets.Count == 0) return null;
        var pieces = new List<ModelViewerSceneResult> { body };
        foreach (var part in look.Parts.Values.Where(p => !p.Object.Equals(mesh.Object, StringComparison.OrdinalIgnoreCase)))
            if (await FindMeshAsync(root, part, token) is { } extra)
                pieces.Add(await SummonPieceAsync(extra, look, token));
        if (look.Attachments.Count > 0)
            stages[0] = stages[0] with { Effects = [.. stages[0].Effects, .. look.Attachments.Where(n => n.IsPlaybackParticle)] };
        return new(actor.Scale, pieces, sets.Select(set => AnimationMessage(set, clips)).ToArray(), stages);
    }

    private async Task<ModelViewerSceneResult> SummonPieceAsync(ModelViewerRequest request, ClassLook look, CancellationToken token)
    {
        request = await ApplyNpcMaterialsAsync(request, look, token);
        return await Task.Run(() => scenes.PrepareAsync(request, null, null, token), token);
    }

    // LookInfo supplies an ordered list for each piece. Only use a complete list.
    // The scene builder checks its length against the actual mesh's section slots.
    internal async Task<ModelViewerRequest> ApplyNpcMaterialsAsync(ModelViewerRequest request, ClassLook look, CancellationToken token)
    {
        if (request.LookMaterials != null || request.PartialLook ||
            !look.Materials.TryGetValue(request.ObjectName, out var slots) || slots.Length == 0) return request;
        var materials = new List<ModelViewerRequest?>(slots.Length);
        try
        {
            foreach (var slot in slots)
            {
                if (slot == null) { materials.Add(null); continue; }
                if (await assets.FindLookMaterialAsync(slot.Package, slot.Object, token) is not { } found) return request;
                var entry = found.Entry;
                materials.Add(new(found.PackagePath, slot.Package, request.PackageSearchRoot, entry.ExportIndex - 1,
                    entry.SerialOffset, entry.SerialSize, entry.ClassName, entry.ObjectName));
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException)
        {
            log($"Skill preview could not resolve the materials of {request.ObjectName}. {ex.Message}");
            return request;
        }
        return request with { LookMaterials = materials };
    }

    private void AppendSummons(List<ModelViewerSceneResult> pieces, List<SummonInstance> summons)
    {
        if (summons.Count == 0) return;
        static int Sections(ModelViewerSceneResult part) => part.Scene.Lods.FirstOrDefault()?.Sections.Count ?? 1;
        var count = pieces.Sum(Sections);
        // Leave the boss playable when a crowd would exceed the native scene's stream or section capacity.
        summons.RemoveAll(instance =>
        {
            var extra = instance.Actor.Pieces;
            var sections = extra.Sum(Sections);
            if (pieces.Count + extra.Count > 64 || count + sections > 256)
            {
                log($"Skill preview: scene full, skipping the additional model for NPC {instance.Spawn?.Hit.Reference}.");
                return true;
            }
            instance.FirstPart = pieces.Count;
            pieces.AddRange(extra);
            count += sections;
            return false;
        });
    }
}
