using System.Collections.Concurrent;
using System.IO;
using Arkive.Core.Archives;
using Arkive.Core.Assets;
using Arkive.Core.BossAttacks;
using Arkive.Core.Discovery;
using Arkive.Core.Packages;
using Arkive.Core.Particles;
using Arkive.Core.Proportions;
using Arkive.Core.Skills;
using Arkive.Core.Viewer;

namespace Arkive.App;

/// <summary>The classes and skills the viewer offers for a player body (or the NPCs that use a monster model), and
/// the one it starts on.</summary>
public sealed record SkillPreviewOffer(string DefaultClass, IReadOnlyList<SkillPreviewClass> Classes, bool Npc = false);

public sealed record SkillPreviewClass(string File, string Name, IReadOnlyList<SkillPreviewSkill> Skills);

public sealed record SkillPreviewSkill(int Id, string Name, IReadOnlyList<string> Branches);

public sealed record FullActionLook(MotionAction Action, MotionPath Path, ClassLook Look, IReadOnlyList<ModelViewerSceneResult> Body);

/// <summary>A prepared skill: the scene to show it on (the character with its weapon and any missing outfit half;
/// null to keep the shown scene) and the playback message for the page.</summary>
public sealed record SkillPlayback(string? SceneJson, object Message)
{
    internal IReadOnlyList<ModelViewerObject> BodyObjects { get; init; } = [];
    public ParticleEditorAssets? Assets { get; init; }
    internal IReadOnlyList<AttackSoundCue> Sounds { get; init; } = [];
}

internal sealed record AttackSoundCue(float Time, string Actor, int Step, string? Animation, float Offset, string Event);

/// <summary>
/// The model viewer's skill preview: a player character plays one of its class's skills from the game's own action
/// data, with every effect the skill starts placed at its time and socket. A monster or NPC model plays the skills of
/// the NPCs that use it: each NPC names its model (a LookInfo\Monster look) and its action file in the game's NPC table.
/// </summary>
public sealed partial class SkillPreviewService(
    PackageIndexStore index,
    Func<string?> libraryRoot,
    Func<GameAssetMetadataIndex?> metadata,
    UpkPackageReader reader,
    IChunkProtectionProvider protectionProvider,
    ModelViewerAnimationService animations,
    ModelViewerSceneService scenes,
    string sceneCacheRoot,
    ParticleAssetFinder assets,
    Action<string> log)
{
    private Task<SkillCatalog?>? _catalog;
    private IReadOnlyList<SkillPreviewClass>? _classes;
    private readonly Dictionary<string, ClassLook?> _looks = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, IReadOnlyList<SkillPreviewClass>> _npcClasses = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A boss attack by action file and skill id, for the areas its hits cover; null where none is known.</summary>
    public Func<string, int, CancellationToken, Task<Arkive.Core.BossAttacks.BossAttack?>>? BossAttacks { get; init; }

    // Shared proportions don't imply shared skills or animation sets. Use action filenames from the client.
    internal static string? DefaultClass(string objectName) => BodyProfiles.BasePackageName(objectName) switch
    {
        "pc_dk_00" => "DRAGONKNIGHT",
        "pc_dl_00" => "BLADE",
        "pc_wr_f_00" => "BERSERKER_FEMALE",
        "pc_wr_00" => "BERSERKER",
        "pc_mg_00" => "ELEMENTALMASTER",
        "pc_ft_00" => "BATTLEMASTER",
        "pc_ft_m_00" => "BATTLEMASTER_MALE",
        "pc_gn_00" => "HUNTER",
        "pc_gn_f_00" => "HUNTER_FEMALE",
        "pc_sp_00" => "YINYANGSHI",
        "pc_sp_m_00" => "SPECIALIST_MALE",
        _ => null
    };

    // One action file's skills, kept for the last few files asked for.
    private readonly List<(string File, Task<SkillCatalog?> Catalog)> _fileCatalogs = [];

    private Task<SkillCatalog?> FileCatalogAsync(string classFile, CancellationToken cancellationToken)
    {
        lock (_fileCatalogs)
        {
            var index = _fileCatalogs.FindIndex(item => item.File.Equals(classFile, StringComparison.OrdinalIgnoreCase));
            if (index >= 0 && !_fileCatalogs[index].Catalog.IsFaulted) return _fileCatalogs[index].Catalog;
            if (index >= 0) _fileCatalogs.RemoveAt(index);
            var reading = Task.Run(() => libraryRoot() is { Length: > 0 } root ? SkillCatalog.LoadFile(root, classFile) : null, CancellationToken.None);
            _fileCatalogs.Add((classFile, reading));
            if (_fileCatalogs.Count > 4) _fileCatalogs.RemoveAt(0);
            return reading.WaitAsync(cancellationToken);
        }
    }

    private Task<SkillCatalog?> CatalogAsync() => _catalog ??= Task.Run(() =>
    {
        try
        {
            return libraryRoot() is { Length: > 0 } root ? SkillCatalog.Load(root) : null;
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            log($"Skill preview unavailable: {exception.Message}");
            _catalog = null;
            return null;
        }
    });

    /// <summary>
    /// Whether the mesh is a player body, which can play its class's skills, or a monster/NPC model, which may have
    /// skills of its own (decided without reading anything).
    /// </summary>
    public static bool CanOffer(ModelViewerRequest request) =>
        request.ClassName.Equals("SkeletalMesh", StringComparison.OrdinalIgnoreCase) &&
        (BodyProfiles.ForObjectName(request.ObjectName) is { IsNpc: false } || IsNpcModel(request));

    // Monster and NPC models live in packages named after them (MN_CDKCN_00, NP_ASCT_00).
    private static bool IsNpcModel(ModelViewerRequest request) =>
        request.PackageAlias.StartsWith("MN_", StringComparison.OrdinalIgnoreCase) ||
        request.PackageAlias.StartsWith("NP_", StringComparison.OrdinalIgnoreCase);

    private static bool IsPlayer(ModelViewerRequest request) => BodyProfiles.ForObjectName(request.ObjectName) is { IsNpc: false };

    /// <summary>Null when the mesh is not a player body or an NPC model with skills, or the game's skill data can't be read.</summary>
    public async Task<SkillPreviewOffer?> OfferAsync(ModelViewerRequest request, CancellationToken cancellationToken)
    {
        if (!CanOffer(request)) return null;
        if (!IsPlayer(request))
        {
            var npcs = await NpcClassesAsync(request, cancellationToken);
            return npcs is { Count: > 0 } ? new SkillPreviewOffer(npcs[0].File, npcs, Npc: true) : null;
        }
        var classes = _classes ??= await Task.Run(ClassesAsync, cancellationToken);
        if (classes is null) return null;
        var preferred = DefaultClass(request.ObjectName);
        var start = classes.FirstOrDefault(item => item.File.Equals(preferred, StringComparison.OrdinalIgnoreCase)) ?? classes.FirstOrDefault();
        return start is null ? null : new SkillPreviewOffer(start.File, classes);
    }

    // Every class with skills of its own, read once.
    private async Task<IReadOnlyList<SkillPreviewClass>?> ClassesAsync()
    {
        if (await CatalogAsync() is not { } catalog) return null;
        var classNames = metadata()?.Entities
            .Where(entity => entity.EntityType.Equals("PC", StringComparison.OrdinalIgnoreCase))
            .GroupBy(entity => entity.EntityId).ToDictionary(group => group.Key, group => group.First().DisplayName) ?? [];
        var classes = catalog.Classes.Where(file => catalog.Skills(file).Any(skill => skill.LearnClass != 0)).Select(file =>
        {
            var skills = catalog.Skills(file);
            var learnClass = skills.Where(skill => skill.LearnClass != 0).GroupBy(skill => skill.LearnClass)
                .OrderByDescending(group => group.Count()).Select(group => group.Key).FirstOrDefault();
            var name = classNames.TryGetValue(learnClass, out var display) ? GameClassNames.Label(display) : file;
            // Only the class's own skills: an action file also holds shared actions (dying, standing up).
            return new SkillPreviewClass(file, name, skills.Where(skill => skill.LearnClass != 0).Select(skill => new SkillPreviewSkill(skill.Id, skill.Name,
                SkillCatalog.Branches(skill.Action).Select(branch => branch.Name).ToArray())).ToArray());
        }).OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        return classes;
    }

    /// <summary>
    /// The action files of the NPCs that use a monster model, named after the NPCs. The NPC table names each NPC's model
    /// as a look ("EFDLChar_MN_CDKCN_00-1.MN_CDKCN_00-1", a variant of MN_CDKCN_00) and its action file (MN_CDKCN_00, or
    /// another model's: Brelshaza's MN_CUAS_04 plays MN_CUAS_03), or the file named after the package when none does.
    /// NPC skills have no names in the game's text, so they show the developers' names with their first animation.
    /// </summary>
    private async Task<IReadOnlyList<SkillPreviewClass>?> NpcClassesAsync(ModelViewerRequest request, CancellationToken cancellationToken)
    {
        var package = request.PackageAlias;
        var modelKey = $"{package}.{request.ObjectName}";
        if (_npcClasses.TryGetValue(modelKey, out var known)) return known;
        if (await CatalogAsync() is not { } catalog) return null;
        cancellationToken.ThrowIfCancellationRequested();
        static string ModelObject(string model) => model[(model.LastIndexOf('.') + 1)..];
        static string Base(string name) => System.Text.RegularExpressions.Regex.Replace(name, @"-\d+$", "");
        bool OfThisModel(string model) =>
            ModelObject(model).Equals(package, StringComparison.OrdinalIgnoreCase) ||
            Base(ModelObject(model)).Equals(package, StringComparison.OrdinalIgnoreCase);
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var npc in catalog.Npcs.Where(npc => OfThisModel(npc.Model) && catalog.Skills(npc.ActionGroup).Count > 0)
                     .OrderBy(npc => npc.Name.Length == 0 ? 1 : 0))
            names.TryAdd(npc.ActionGroup, npc.Name.Length > 0 ? npc.Name : npc.ActionGroup);
        // An action file named after the model itself, when the NPC table names none. Files named after its variants
        // (MN_CDKCN_00-2, the mounted phase) belong to other models and stay with them.
        if (catalog.Skills(package).Count > 0) names.TryAdd(package, package);
        var look = libraryRoot() is { Length: > 0 } root ? await NpcLookAsync(root, request, cancellationToken) : null;
        var packages = await NpcAnimationPackagesAsync(request, look, cancellationToken);
        var files = await assets.PackageFilesAsync(cancellationToken);
        var classes = names.Select(pair =>
        {
            var form = ActionPackage(files, pair.Key);
            bool Playable(string? anim) => anim is null || look is null || look.AnimSets.Count == 0 ||
                (form is not null && HasSequenceName(form.Names, anim)) || packages.Values.Any(p => HasSequenceName(p.Names, anim));
            var skills = catalog.Skills(pair.Key).Select(skill => (skill,
                    anim: skill.Action.Notifies.FirstOrDefault(notify => notify.Kind == "Anim" && notify.Asset is not null)?.Asset))
                .Where(item => Playable(item.anim))
                .Select(item => new SkillPreviewSkill(item.skill.Id, item.anim is null ? item.skill.Name : $"{item.skill.Name} ({item.anim})",
                    SkillCatalog.Branches(item.skill.Action).Select(branch => branch.Name).ToArray()))
                .OrderBy(skill => skill.Id).ToArray();
            var label = pair.Value.Equals(pair.Key, StringComparison.OrdinalIgnoreCase) ? pair.Key : $"{pair.Value} ({pair.Key})";
            return new SkillPreviewClass(pair.Key, label, skills);
        }).Where(item => item.Skills.Count > 0).OrderBy(item => item.File.Equals(package, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
          .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        log($"Skill preview: {package} is used by {classes.Length} NPC action file(s) with skills.");
        return _npcClasses[modelKey] = classes;
    }

    /// <summary>
    /// The effects to add to a mod for a model: one skill's (when <paramref name="skillId"/> is given) or every skill's
    /// of the action file plus the ones its look always plays (a boss's aura), as PACKAGE.Object. Effects from packages
    /// many action files share are listed apart: changing them changes other skills and bosses too.
    /// </summary>
    public async Task<(IReadOnlyList<string> Own, IReadOnlyList<string> Shared)> EffectsForModAsync(
        ModelViewerRequest request, string classFile, int? skillId, CancellationToken cancellationToken)
    {
        var catalog = await CatalogAsync().WaitAsync(cancellationToken) ??
                      throw new InvalidOperationException("The game's skill data could not be read.");
        var (own, shared) = catalog.Effects(classFile, skillId);
        if (skillId is not null || libraryRoot() is not { Length: > 0 } root) return (own, shared);
        var look = IsPlayer(request) ? await LookAsync(root, classFile, cancellationToken) : await NpcLookAsync(root, request, cancellationToken);
        var always = (look?.Effects ?? []).Where(effect =>
            !catalog.IsSharedPackage(effect.Contains('.') ? effect[..effect.IndexOf('.')] : effect)).ToArray();
        return (own.Concat(always).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(), shared);
    }

    /// <summary>
    /// Everything the viewer needs to play one branch of a skill: the class's skill animations, each effect's
    /// particle model (from the game's current packages, so installed mods show) and their textures and meshes.
    /// </summary>
    /// <param name="edits">The mod's working files the viewer shows, drawn on the look's parts and the effects too.</param>
    /// <param name="progress">What is being done and how far along (0-1).</param>
    /// <param name="stagePath">Stages to play in this order (a boss attack's path through its splits) instead of a branch.</param>
    /// <param name="stageSeconds">How long each stage of <paramref name="stagePath"/> plays (a stage that moves on is cut
    /// at its move); without it, each plays up to its move.</param>
    public async Task<SkillPlayback> PrepareAsync(ModelViewerRequest request, string classFile, int skillId, int branchIndex,
        ModelViewerEdits? edits, Action<string, double?> progress, CancellationToken cancellationToken, IReadOnlyList<int>? stagePath = null,
        IReadOnlyList<float>? stageSeconds = null, string? modelLook = null, RelatedAction? overlay = null, FullActionLook? fullAction = null)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var timings = new List<string>();
        void Mark(string step) { timings.Add($"{step} {watch.Elapsed.TotalSeconds:0.0}s"); watch.Restart(); }
        progress("Reading the skill…", 0.02);
        // A boss attack shown along a path needs its boss's action file alone: the whole catalogue is read only when
        // a skill list has already asked for it.
        var catalog = fullAction != null ? null : (stagePath is not null && _catalog is not { IsCompletedSuccessfully: true }
                          ? await FileCatalogAsync(classFile, cancellationToken)
                          : await CatalogAsync()) ?? throw new InvalidDataException("The game's skill data could not be read.");
        var skill = fullAction != null ? new SkillCatalogEntry(classFile, skillId, fullAction.Action.Title, 0, fullAction.Action.Data) :
            catalog!.Find(classFile, skillId) ?? throw new InvalidDataException("That skill is not in the game's data.");
        var branches = fullAction == null ? SkillCatalog.Branches(skill.Action) : [fullAction.Path.Playback(skill.Action)];
        var branch = branches[Math.Clamp(branchIndex, 0, branches.Count - 1)];
        var root = libraryRoot() ?? throw new InvalidOperationException("Choose the game's Packages folder first.");
        var npc = fullAction == null && !IsPlayer(request);
        // A boss attack plays the stages of the path it was shown with, each up to where it moves on, with its hits'
        // areas on the ground.
        var attack = npc && BossAttacks is not null ? await BossAttacks(classFile, skillId, cancellationToken) : null;
        var path = stagePath?.Where(index => index >= 0 && index < skill.Action.Stages.Count).ToArray();
        if (path?.Length != stagePath?.Count) stageSeconds = null;
        if (path is { Length: > 0 }) branch = new SkillBranch("Path", path.Select(index => skill.Action.Stages[index]).ToArray());
        var bossStages = path is { Length: > 0 } && attack is not null
            ? path.Select(index => attack.Stages.ElementAtOrDefault(index)).ToArray()
            : attack?.Stages is { } all ? branch.Stages.Select(stage => all.ElementAtOrDefault(IndexOf(skill.Action.Stages, stage))).ToArray()
            : null;
        // Look up the original indices first. Stitched actions already use
        // playback seconds. Projectiles and spawned actors own their clocks.
        if (fullAction == null)
            branch = branch with { Stages = branch.Stages.Select(stage => stage.ForPlayback()).ToArray() };
        var look = npc ? await NpcLookAsync(root, request, cancellationToken, modelLook ?? $"EFDLChar_{classFile}.{classFile}")
            : fullAction?.Look ?? await LookAsync(root, classFile, cancellationToken);
        if (npc && branch.Stages.Count > 0)
        {
            var stages = branch.Stages.ToArray();
            if (look?.Attachments.Count > 0)
                stages[0] = stages[0] with { Notifies = [.. stages[0].Notifies, .. look.Attachments] };
            branch = branch with { Stages = WithCounterEffects(stages, stageSeconds) };
        }
        Mark("look");

        progress("Preparing the character and its parts…", 0.04);
        var summons = path is { Length: > 0 } && bossStages != null
            ? await PrepareSummonsAsync(root, bossStages, Duration, overlay, cancellationToken) : [];
        var sceneLook = npc && look != null ? WithActionWeapons(look, classFile, branch.Stages) : look;
        var (sceneJson, weapons, bones, bodyObjects) = await PrepareLookAsync(request, root, classFile, sceneLook, edits, summons, cancellationToken, fullAction?.Body);
        Mark("model");

        progress("Preparing the skill's animations…", 0.08);
        var animNames = branch.Stages.SelectMany(stage => stage.Notifies)
            .Where(notify => notify.Kind == "Anim" && notify.Asset is not null).Select(notify => notify.Asset!).ToArray();
        var equipment = npc && look?.Weapons.Count > 1 ? catalog!.EquipmentStates(classFile) : null;
        var stances = (npc && look?.Weapons.Count > 0 ? catalog!.Stances(classFile) : [])
            .Select(s => new
            {
                anim = s.Notifies.FirstOrDefault(n => n.Kind == "Anim")?.Asset,
                hidden = s.Notifies.Where(n => n.Start == 0 && n.HideParts).SelectMany(n => n.MeshParts).Distinct().Order().ToArray()
            }).Where(s => s.anim != null && s.hidden.Length > 0).DistinctBy(s => s.anim).Take(16).ToArray();
        IReadOnlyList<ModelViewerAnimationSet> sets = [];
        if (npc)
            sets = await NpcAnimationsAsync(request, look, classFile, bones,
                [.. animNames, .. stances.Select(s => s.anim!)], cancellationToken);
        else if (fullAction == null && animNames.Length > 0)
        {
            var animSet = await FindPlayerAnimSetAsync(root, animNames[0], look, cancellationToken) ??
                          throw new InvalidDataException($"The animation {animNames[0]} was not found in the indexed packages.");
            sets = [await animations.PrepareAsync(animSet.Package, animSet.Name, skills: true, cancellationToken: cancellationToken)];
        }
        Mark("animations");

        // Search uses short names, but playback must distinguish group-qualified exports.
        progress("Reading the skill's effects…", 0.25);
        var notifies = branch.Stages.SelectMany(stage => stage.Notifies)
            .Concat(summons.SelectMany(s => s.Actor.Stages).SelectMany(s => s.Effects))
            .Where(notify => notify.IsPlaybackParticle &&
                             (path is { Length: > 0 } || !notify.Asset.StartsWith("FX_Post.", StringComparison.OrdinalIgnoreCase))).ToArray();
        var systems = new ConcurrentDictionary<string, ParticleEffectModel>(StringComparer.OrdinalIgnoreCase);
        var substitutions = new ConcurrentDictionary<string, BossParticleFallbacks.Source>(StringComparer.OrdinalIgnoreCase);
        // Effects share modules with effects in other packages, found by their package's alias.
        var packageFiles = await assets.PackageFilesAsync(cancellationToken);
        static string AssetKey(SkillActionNotify notify) => notify.ParticlePath ?? notify.Asset!;
        static string SystemKey(SkillActionNotify notify) => notify.TrailTrack is { } track
            ? $"{track}:{AssetKey(notify)}" : AssetKey(notify);
        float Duration(int i) => path is { Length: > 0 } && stageSeconds is not null && i < stageSeconds.Count ? stageSeconds[i]
            : path is { Length: > 0 } && bossStages?[i] is { } cut ? cut.End : branch.Stages[i].Duration;
        var timelines = branch.Stages.Select((_, i) => (Stage: bossStages?[i], End: Duration(i)))
            .Concat(summons.SelectMany(s => s.Actor.Stages.Select(a => (Stage: (BossAttackStage?)a.Timeline, End: a.Duration))));
        var launches = timelines.Distinct().ToDictionary(t => t, t => (t.Stage?.Events ?? [])
            .Where(item => t.End <= 0 || item.Start <= t.End + .0001f)
            .SelectMany(item => item.Effects.Select(fx => new
            {
                start = item.Start + fx.Delay, duration = fx.Duration, system = AssetKey(fx.Particle),
                offset = fx.Particle.Offset, lift = fx.Particle.Lift, scale = fx.Particle.Scale, rotation = fx.Particle.Rotation,
                parameters = fx.Particle.Parameters,
                projectile = new
                {
                    anchor = item.Start, x = fx.X, y = fx.Y, angle = fx.Angle, speed = fx.Speed,
                    spread = item.Projectile?.Kind is "Missile" or "Trace" ? item.Hit?.OffsetAngleRandom ?? 0 : 0,
                    launch = item.Launch, traceAge = fx.TraceAge,
                    fixedId = item.Projectile?.Kind == "FixArea" ? item.ProjectileId : null,
                },
            })).ToArray());
        var effectNames = notifies.Select(AssetKey).Concat(launches.Values.SelectMany(list => list.Select(fx => fx.system)))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var read = 0;
        await Parallel.ForEachAsync(effectNames, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cancellationToken },
            async (asset, token) =>
            {
                var separator = asset.IndexOf('.');
                if (separator <= 0 || asset.EndsWith('.')) return;
                var alias = asset[..separator];
                try
                {
                    var found = await assets.FindPlaybackSystemAsync(asset, token);
                    if (found is null)
                    {
                        var source = npc ? BossParticleFallbacks.Lookup(classFile, skill.Id, asset) : null;
                        if (source != null && assets.ReadFallback(source, packageFiles, token) is { } fallback)
                        {
                            // Keep the action key, parameters and timing on both render paths.
                            systems[asset] = fallback;
                            substitutions[asset] = source;
                            log($"Skill preview: {asset} unavailable, using {source.Asset} from skill {source.Skill}.");
                        }
                        else log($"Skill preview: effect {asset} was not found in the index.");
                    }
                    else
                    {
                        var name = asset[(asset.LastIndexOf('.') + 1)..];
                        var objectPath = found.Entry.ObjectName.Equals(name, StringComparison.OrdinalIgnoreCase)
                            ? ParticleEffects.ResolvePlaybackPath(found.Catalog, asset) : found.Entry.ObjectPath;
                        systems[asset] = await Task.Run(() => ParticleEffectModels.Build(found.PackagePath, alias, found.Entry.ObjectName, objectPath,
                            protectionProvider, other => packageFiles?.GetValueOrDefault(other), assets.Catalogs.Read), token);
                    }
                }
                catch (Exception exception) when (exception is IOException or InvalidDataException)
                {
                    log($"Skill preview: effect {asset} could not be read: {exception.Message}");
                }
                var count = Interlocked.Increment(ref read);
                progress($"Reading the skill's effects ({count} of {effectNames.Length})…", 0.25 + 0.15 * count / effectNames.Length);
            });
        Mark("effects");
        var tracks = notifies.Where(n => n.TrailTrack != null).DistinctBy(SystemKey, StringComparer.OrdinalIgnoreCase).ToArray();
        if (tracks.Length > 0 && packageFiles != null)
        {
            await Task.Run(() =>
            {
                foreach (var notify in tracks)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var track = notify.TrailTrack!;
                    int separator = track.IndexOf('.');
                    if (!systems.TryGetValue(AssetKey(notify), out var system)) continue;
                    if (separator < 1 || !packageFiles.TryGetValue(track[..separator], out var file))
                    {
                        log($"Skill preview: missing trail package for {track}.");
                        continue;
                    }
                    try
                    {
                        var samples = ParticleEffectModels.ReadTrail(assets.Catalogs.Read(file), track[(separator + 1)..], protectionProvider);
                        if (samples == null) { log($"Skill preview: missing trail samples for {track}."); continue; }
                        systems[SystemKey(notify)] = system with
                        {
                            Emitters = system.Emitters.Select(e => e with { TrailSamples = samples }).ToArray()
                        };
                    }
                    catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
                    {
                        log($"Skill preview: trail {track} could not be read: {ex.Message}");
                    }
                }
            }, cancellationToken);
            var used = notifies.Select(SystemKey).Concat(launches.Values.SelectMany(list => list.Select(fx => fx.system)))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var asset in effectNames)
                if (!used.Contains(asset)) systems.TryRemove(asset, out _);
            Mark("trails");
        }


        progress("Preparing the effects' textures, shaders and meshes…", 0.5);
        var emitters = systems.Values.SelectMany(model => model.Emitters).ToArray();
        var found = await assets.FindAsync(emitters, new Progress<double>(fraction =>
            progress($"Preparing the effects' textures, shaders and meshes ({fraction:P0})…", 0.5 + 0.45 * fraction)), cancellationToken);
        found = await WithTextureEditsAsync(found, edits, cancellationToken);
        Mark("assets");
        var inputs = notifies.Select(n => (System: SystemKey(n), n.Parameters))
            .Concat(launches.Values.SelectMany(list => list.Select(fx => (System: fx.system, Parameters: fx.parameters))))
            .Where(n => n.Parameters.Count > 0)
            .GroupBy(n => n.System, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Select(n => n.Parameters).ToArray(), StringComparer.OrdinalIgnoreCase);
        progress("Starting the skill…", 0.95);
        string[] MissingSystems(IEnumerable<SkillActionNotify> effects, BossAttackStage? stage, float duration) =>
            effects.Where(n => n.IsPlaybackParticle && n.Start <= duration + .0001f)
                .Select(SystemKey).Concat(launches[(stage, duration)].Select(fx => fx.system))
                .Where(key => !systems.ContainsKey(key)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

        log($"Skill preview ready: class={classFile}, skill={skill.Id} {skill.Name}, branch={branch.Name}, stages={branch.Stages.Count}, " +
            $"effects={systems.Count}, trail bindings={tracks.Length}, animset={string.Join("+", sets.Select(set => set.AnimSetName))}, " +
            $"times: {string.Join(", ", timings)}.");
        return new SkillPlayback(sceneJson, new
        {
            type = "skill",
            fullAction = fullAction != null,
            weapons,
            summons = summons.Select(s => new
            {
                npc = s.Spawn?.Hit.Reference, stage = s.Stage, anchor = s.Anchor, start = s.Anchor + (s.Spawn?.Delay ?? 0),
                x = s.Spawn?.X ?? 0, y = s.Spawn?.Y ?? 0, angle = s.Spawn?.Angle ?? 0, fixedWorld = s.Spawn?.FixedWorld ?? true, scale = s.Actor.Scale,
                firstPart = s.FirstPart, partCount = s.Actor.Pieces.Count, animations = s.Actor.Animations,
                sockets = s.Actor.Pieces[0].Scene.Sockets,
                stages = s.Actor.Stages.Select(a => new
                {
                    anim = a.Animation, duration = a.Duration, rate = a.Rate, loop = a.Loop,
                    missingSystems = MissingSystems(a.Effects, a.Timeline, a.Duration),
                    projectiles = launches[(a.Timeline, a.Duration)].Where(fx => systems.ContainsKey(fx.system)),
                    hidden = a.Hidden.Select(n => new { start = n.Start, end = n.Kind == "MaintainHidePawn" ? a.Duration : n.Start + n.Duration }),
                    effects = a.Effects.Where(n => systems.ContainsKey(SystemKey(n))).Select(n => new
                    {
                        start = n.Start, duration = n.Duration, system = SystemKey(n), socket = n.Socket,
                        group = n.Group, attach = n.Attach, actorAligned = n.ActorAligned, offset = n.Offset, lift = n.Lift,
                        rotation = n.Rotation, scale = n.Scale, parameters = n.Parameters,
                    }),
                }),
            }),
            bodyParts = look?.Parts.Values.Where(part => npc && part.PartIndex >= 0 &&
                    !part.Object.Equals(request.ObjectName, StringComparison.OrdinalIgnoreCase))
                .Select(part => new { part = part.Object, partIndex = part.PartIndex }),
            stances,
            equipment,
            bladeMounts = npc && classFile.Equals("MN_CNCT_00", StringComparison.OrdinalIgnoreCase)
                ? ArchdemonMounts(skill.Id, branch.Stages) : null,
            replacesHandWeapons = npc && branch.Stages.Any(UsesPairedWeaponMeshes),
            unarmed = npc && look is not null && UsesBareHands(skill.Action) &&
                look.Weapons.Any(w => w.BattleSocket.Equals("wp_1", StringComparison.OrdinalIgnoreCase) &&
                    look.Weapons.Any(other => other.BattleSocket.Equals("wp_2", StringComparison.OrdinalIgnoreCase) && other.Mesh == w.Mesh)),
            name = skill.Name,
            branch = branch.Name,
            animations = sets.Select(set => AnimationMessage(set)),
            stages = branch.Stages.Select((stage, index) => new
            {
                name = stage.Name,
                duration = Duration(index),
                missingSystems = path is { Length: > 0 } ? MissingSystems(stage.Notifies, bossStages?[index], Duration(index)) : null,
                projectiles = launches[(bossStages?[index], Duration(index))].Where(fx => systems.ContainsKey(fx.system)),
                timed = fullAction != null || path is { Length: > 0 },
                ground = bossStages?[index] is { } boss ? Ground(boss) : null,
                rate = stage.Rate,
                loop = stage.Notifies.FirstOrDefault(n => n.Kind == "Anim")?.LoopAnimation ?? false,
                anim = stage.Notifies.FirstOrDefault(notify => notify.Kind == "Anim")?.Asset,
                visibility = stage.Notifies.Where(n => npc && n.MeshParts.Count > 0).OrderBy(n => n.Start)
                    .Select(n => new { start = n.Start, duration = n.Duration, hide = n.HideParts, parts = n.MeshParts }),
                notifies = stage.Notifies.Where(notify => notify.IsPlaybackParticle &&
                                                          (path is not { Length: > 0 } || notify.Start <= Duration(index) + .0001f) &&
                                                          systems.ContainsKey(SystemKey(notify)))
                    .Select(notify => new
                    {
                        start = notify.Start, duration = notify.Duration, system = SystemKey(notify), socket = notify.Socket, group = notify.Group, attach = notify.Attach,
                        appearance = index == 0 && look?.Attachments.Any(item => ReferenceEquals(item, notify)) == true,
                        offset = substitutions.TryGetValue(SystemKey(notify), out var source)
                            ? source.PlaybackOffset(notify.Offset, bossStages?[index]) : notify.Offset,
                        lift = notify.Lift, rotation = notify.Rotation, scale = notify.Scale,
                        actorAligned = notify.ActorAligned,
                        parameters = notify.Parameters.Select(parameter => new
                        {
                            name = parameter.Name, isVector = parameter.IsVector, value = parameter.Value,
                            x = parameter.X, y = parameter.Y, z = parameter.Z,
                        }),
                    }),
            }),
            systems,
            substitutions,
            assets = ParticleEditorWindow.AssetsMessage(found),
        })
        {
            BodyObjects = bodyObjects,
            Assets = found with { Systems = systems, Inputs = inputs },
            Sounds = path is { Length: > 0 } ? SoundCues() : []
        };

        IReadOnlyList<AttackSoundCue> SoundCues()
        {
            var cues = new List<AttackSoundCue>();
            var elapsed = 0f;
            for (var i = 0; i < branch.Stages.Count; i++)
            {
                var stage = branch.Stages[i];
                var animation = stage.Notifies.FirstOrDefault(n => n.Kind == "Anim")?.Asset;
                Add(classFile, i, elapsed, animation, stage.Notifies.Where(n => n.Start <= Duration(i) + .0001f));
                foreach (var (index, instance) in summons.Index())
                {
                    if (instance.Stage != i) continue;
                    var start = elapsed + instance.Anchor + (instance.Spawn?.Delay ?? 0);
                    var actor = $"{instance.Spawn?.Hit.Reference.ToString() ?? "Related"} #{index + 1}";
                    foreach (var (step, child) in instance.Actor.Stages.Index())
                    {
                        Add(actor, step, start, child.Animation, child.Sounds);
                        start += child.Duration;
                    }
                }
                elapsed += Math.Max(.01f, Duration(i));
            }
            return cues.OrderBy(c => c.Time).ToArray();

            void Add(string actor, int step, float start, string? anim, IEnumerable<SkillActionNotify> notifies)
            {
                foreach (var n in notifies)
                    if (n.Kind == "AKEvent")
                        cues.Add(new(start + n.Start, actor, step + 1, anim, n.Start, n.Asset?.Split('.').Last() ?? ""));
            }
        }
    }

    internal static SkillActionStage[] WithCounterEffects(SkillActionStage[] stages, IReadOnlyList<float>? seconds)
    {
        const string start = "FX_BS_08.Par_D_CounterStart_01";
        const string state = "FX_BS_08.Par_D_CounterState_01";
        float elapsed = 0, end = -1;
        for (int i = 0; i < stages.Length; i++)
        {
            var stage = stages[i];
            var length = seconds != null && i < seconds.Count ? seconds[i] : stage.Duration;
            foreach (var cue in stage.Notifies.Where(n => n.Kind == "CounterAttack" && n.Start <= length).OrderBy(n => n.Start))
            {
                var at = elapsed + cue.Start;
                var duration = Math.Min(Math.Max(.05f, cue.Duration), length - cue.Start);
                if (duration <= 0) continue;
                var additions = new List<SkillActionNotify>();
                void Add(string system, float life)
                {
                    if (stage.Notifies.Any(n => string.Equals(n.Asset, system, StringComparison.OrdinalIgnoreCase) &&
                                                Math.Abs(n.Start - cue.Start) < .01f)) return;
                    additions.Add(new SkillActionNotify("PlayParticleEffect", cue.Start, life, null, system, null, []) { Attach = true });
                }
                if (at > end + .001f) Add(start, .5f);
                Add(state, duration);
                end = Math.Max(end, at + duration);
                stages[i] = stages[i] with { Notifies = [.. stages[i].Notifies, .. additions] };
            }
            elapsed += length;
        }
        return stages;
    }

    // Reuse the normal weapon rig only when the action explicitly mounts the same pair throughout.
    // A partial-stage mesh or an unrelated hand animation must not become a persistent weapon.
    internal static ClassLook WithActionWeapons(ClassLook look, string owner, IReadOnlyList<SkillActionStage> stages)
    {
        if (look.Weapons.Count != 0 || stages.Count == 0) return look;
        LookWeapon[]? pair = null;
        foreach (var stage in stages)
        {
            var clip = stage.Notifies.FirstOrDefault(n => n.Kind == "Anim")?.Asset;
            var weapons = stage.Notifies.Where(n => n.Start == 0 && n.Duration > 0 && n.Duration + .001f >= stage.Duration &&
                n.Mount is { } mount && mount.Weapon.Mesh.Package.Equals(owner, StringComparison.OrdinalIgnoreCase) &&
                mount.Clip.Equals(clip, StringComparison.OrdinalIgnoreCase))
                .Select(n => n.Mount!.Value.Weapon).OrderBy(w => w.BattleSocket, StringComparer.OrdinalIgnoreCase).ToArray();
            if (weapons.Length != 2 || weapons[0].Mesh != weapons[1].Mesh ||
                weapons[0].BattleSocket.Equals(weapons[1].BattleSocket, StringComparison.OrdinalIgnoreCase) ||
                pair != null && !pair.SequenceEqual(weapons)) return look;
            pair = weapons;
        }
        return look with { Weapons = pair! };
    }

    internal static bool UsesPairedWeaponMeshes(SkillActionStage stage)
    {
        var hands = stage.Notifies.Where(n => n.Kind == "PlaySkeletalMesh" && n.Group == "FX-WP").ToArray();
        return hands.Any(left => left.Name == "L" && hands.Any(right => right.Name == "R" && right.Start == left.Start));
    }

    // The look holds two single blades (WP_1/2) and their combined version (WP_3).
    // These variants omit the usual HidePawn records. Follow their actual weapon FX,
    // carrying the previous stance through a gap and looking ahead for the opening pose.
    internal static string?[]? ArchdemonMounts(int skillId, IReadOnlyList<SkillActionStage> stages)
    {
        if (skillId is < 4301345 or > 4301347) return null;
        var result = new string?[stages.Count];
        string? current = null;
        for (var i = 0; i < stages.Count; i++)
        {
            var sockets = stages[i].Notifies.Where(n => n.IsParticle).Select(n => n.Socket)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var pair = sockets.Contains("WP_1") || sockets.Contains("WP_2");
            var combined = sockets.Contains("WP_3");
            if (pair != combined) current = combined ? "combined" : "pair";
            result[i] = current;
        }
        var first = Array.FindIndex(result, mount => mount != null);
        if (first < 0) return null;
        Array.Fill(result, result[first], 0, first);
        return result;
    }

    internal static bool UsesBareHands(SkillAction action)
    {
        // Some twin-blade throws also emit arm horns. The developer's stance tag and weapon tracks take precedence.
        if (action.Name.Contains("(쌍날검)", StringComparison.Ordinal) ||
            action.Notifies.Any(n => n.Name == "WP-Attach" || n.Kind == "Trails")) return false;
        // Archdemon's regional piercing rush and hellfire have only foot/hand casts.
        return action.Id is 4301343 or 4301344 ||
            action.Name.Contains("잽 콤보", StringComparison.Ordinal) ||
            action.Name.Contains("주먹 발", StringComparison.Ordinal) ||
            action.Name.Contains("훅 펀치", StringComparison.Ordinal) ||
            action.Notifies.Any(n => n.IsParticle && n.Group == "FX-ArmHorn" &&
                (n.Socket?.StartsWith("B_L_elbow", StringComparison.OrdinalIgnoreCase) == true ||
                 n.Socket?.StartsWith("B_R_elbow", StringComparison.OrdinalIgnoreCase) == true));
    }

    private static int IndexOf(IReadOnlyList<SkillActionStage> stages, SkillActionStage stage)
    {
        for (var index = 0; index < stages.Count; index++)
            if (ReferenceEquals(stages[index], stage)) return index;
        return -1;
    }

    // A stage's areas on the ground for the page: in game units in the boss's frame (X forward, Y right).
    private static object[] Ground(Arkive.Core.BossAttacks.BossAttackStage stage) =>
        Arkive.Core.BossAttacks.BossAttackGround.Shapes(stage).Select(shape => (object)new
        {
            kind = shape.Kind, start = shape.Start, duration = shape.Duration, shape = shape.Area.Shape.ToString().ToLowerInvariant(),
            range = shape.Area.Range, inner = shape.Area.Inner, width = shape.Area.Angle, x = shape.X, y = shape.Y, angle = shape.Angle,
            onTarget = shape.Area.Origin != 0,
        }).ToArray();

    /// <summary>
    /// The scene a skill plays on: the shown mesh, the class's weapons and, when the mesh is only an outfit's upper or
    /// lower half, the class's default other half; joined like the proportion editor's outfit. Null when nothing is
    /// added. The weapons list says which socket holds each weapon and the weapon's own sockets.
    /// </summary>
    private async Task<ClassLook?> LookAsync(string root, string classFile, CancellationToken cancellationToken)
    {
        if (_looks.TryGetValue(classFile, out var look)) return look;
        try
        {
            look = await Task.Run(() => CharacterLooks.ForClass(root, classFile, cancellationToken), cancellationToken);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException)
        {
            log($"Skill preview: the class look of {classFile} could not be read: {exception.Message}");
            look = null;
        }
        return _looks[classFile] = look;
    }

    /// <summary>
    /// The packages a model's body, parts and weapons live in (by alias), from its look file; the model's own package
    /// first. An NPC without a look file is just its own package.
    /// </summary>
    public async Task<IReadOnlyList<string>> ModelPackagesAsync(ModelViewerRequest request, string? classFile,
        CancellationToken cancellationToken)
    {
        var packages = new List<string> { request.PackageAlias };
        if (libraryRoot() is not { Length: > 0 } root) return packages;
        var look = IsPlayer(request) && classFile is not null
            ? await LookAsync(root, classFile, cancellationToken)
            : await NpcLookAsync(root, request, cancellationToken);
        if (look is not null)
            packages.AddRange(new[] { look.DefaultMesh }.Concat(look.Parts.Values).Concat(look.Weapons.Select(weapon => weapon.Mesh))
                .OfType<LookMesh>().Select(mesh => mesh.Package));
        return packages.Where(package => package.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private async Task<ClassLook?> NpcLookAsync(string root, ModelViewerRequest request, CancellationToken cancellationToken, string? modelLook = null)
    {
        var key = "npc|" + request.PackageAlias + "|" + request.ObjectName + "|" + modelLook;
        if (_looks.TryGetValue(key, out var look)) return look;
        try
        {
            look = await Task.Run(() =>
            {
                if (modelLook != null && CharacterLooks.ForLook(root, modelLook, cancellationToken) is { DefaultMesh: { } mesh } exact &&
                    mesh.Package.Equals(request.PackageAlias, StringComparison.OrdinalIgnoreCase) &&
                    mesh.Object.Equals(request.ObjectName, StringComparison.OrdinalIgnoreCase)) return exact;
                return CharacterLooks.ForModel(root, request.PackageAlias, request.ObjectName, cancellationToken);
            }, cancellationToken);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException)
        {
            log($"Skill preview: the look of {request.PackageAlias} could not be read: {exception.Message}");
            look = null;
        }
        return _looks[key] = look;
    }

    /// <summary>
    /// The effects' textures with the mod's working images in place of the game's: a texture an effect draws with
    /// (on a sprite or a mesh particle, or bound to one of its shaders) that has the same name as an edited texture
    /// shows the edit. The images are written to a fresh folder beside the effect cache, and older ones are removed.
    /// </summary>
    private async Task<ParticleEditorAssets> WithTextureEditsAsync(ParticleEditorAssets found, ModelViewerEdits? edits,
        CancellationToken cancellationToken)
    {
        if (edits is not { TextureImages.Count: > 0 }) return found;
        var references = TextureNames(found).Where(edits.TextureImages.ContainsKey).ToArray();
        if (references.Length == 0) return found;
        var editsRoot = Path.Combine(assets.CacheRoot, "edits");
        var folder = Path.Combine(editsRoot, $"{DateTime.UtcNow:yyyyMMddHHmmssfff}-{Guid.NewGuid():N}"[..26]);
        Directory.CreateDirectory(folder);
        foreach (var old in Directory.EnumerateDirectories(editsRoot).Where(path => !path.Equals(folder, StringComparison.OrdinalIgnoreCase)))
        {
            try { Directory.Delete(old, recursive: true); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
        var swapped = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in references)
        {
            var target = Path.Combine(folder, name + ".png");
            try
            {
                await ModelViewerSceneService.WriteEditedImageAsync(edits.TextureImages[name], target, cancellationToken);
                swapped[name] = Path.GetRelativePath(assets.CacheRoot, target);
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or NotSupportedException or
                                                  UnauthorizedAccessException or FormatException)
            {
                log($"Skill preview: the edited {name} could not be shown on the effects: {exception.Message}");
            }
        }
        log($"Skill preview effects drawn with {swapped.Count:N0} edited texture(s): {string.Join(", ", swapped.Keys)}.");
        return WithTextures(found, swapped);
    }

    /// <summary>The names of the textures the effects draw with (their exported files are named after them).</summary>
    internal static IEnumerable<string> TextureNames(ParticleEditorAssets found) =>
        found.Textures.Values.Select(texture => texture.RelativePath)
            .Concat(found.Textures.Values.SelectMany(texture => texture.Shader?.Shaders.Values.SelectMany(shader => shader.Samplers.Values) ?? []))
            .OfType<string>().Where(reference => !ParticleShaderPlanner.IsSceneTexture(reference))
            .Select(Path.GetFileNameWithoutExtension).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase);

    /// <summary>The effects' textures with each texture named in <paramref name="swapped"/> pointing at its new file.</summary>
    internal static ParticleEditorAssets WithTextures(ParticleEditorAssets found, IReadOnlyDictionary<string, string> swapped)
    {
        string? Swap(string? reference) =>
            reference is not null && Path.GetFileNameWithoutExtension(reference) is { } name && swapped.TryGetValue(name, out var edited)
                ? edited
                : reference;
        return found with
        {
            Textures = found.Textures.ToDictionary(pair => pair.Key, pair => pair.Value with
            {
                RelativePath = Swap(pair.Value.RelativePath),
                Shader = pair.Value.Shader is not { } set ? null : set with
                {
                    Shaders = set.Shaders.ToDictionary(item => item.Key, item => item.Value with
                    {
                        Samplers = item.Value.Samplers.ToDictionary(sampler => sampler.Key,
                            sampler => ParticleShaderPlanner.IsSceneTexture(sampler.Value) ? sampler.Value : Swap(sampler.Value)!),
                    }),
                },
            }, StringComparer.OrdinalIgnoreCase),
        };
    }

    private async Task<(string? SceneJson, object[] Weapons, IReadOnlyList<ModelViewerBone> Bones, ModelViewerObject[] Body)> PrepareLookAsync(
        ModelViewerRequest request, string root, string classFile, ClassLook? look, ModelViewerEdits? edits,
        List<SummonInstance> summons, CancellationToken cancellationToken, IReadOnlyList<ModelViewerSceneResult>? body = null)
    {
        if (look is null && summons.Count == 0) return (null, [], [], []);
        look ??= new ClassLook(classFile, null, new Dictionary<string, LookMesh>(), []);
        // The shown mesh keeps all of the mod's edits; the look's other parts and weapons show its texture and material edits.
        var partEdits = edits is null ? null : edits with { MeshGlbPath = null };
        var name = request.ObjectName.ToLowerInvariant();
        var halves = new List<LookMesh>();
        var player = IsPlayer(request);
        if (body == null && player)
        {
            if (name.Contains("upper", StringComparison.Ordinal) && look.Parts.TryGetValue("Lower", out var lower)) halves.Add(lower);
            if (name.Contains("lower", StringComparison.Ordinal) && look.Parts.TryGetValue("Upper", out var upper)) halves.Add(upper);
        }
        // A monster's extra parts (armour, a cape) share its skeleton and are drawn with it.
        else if (body == null) halves.AddRange(look.Parts.Values.Where(part => !part.Object.Equals(request.ObjectName, StringComparison.OrdinalIgnoreCase)));
        var pieces = body?.ToList() ?? [await Task.Run(() => scenes.PrepareAsync(request, edits, null, cancellationToken), cancellationToken)];
        foreach (var half in halves)
            if (await FindMeshAsync(root, half, cancellationToken) is { } halfRequest)
            {
                if (!player) halfRequest = await ApplyNpcMaterialsAsync(halfRequest, look, cancellationToken);
                pieces.Add(await Task.Run(() => scenes.PrepareAsync(halfRequest, partEdits, null, cancellationToken), cancellationToken));
            }
        var weapons = new List<object>();
        // The class's skeleton mesh carries the sockets skills place effects at; outfit pieces often have none.
        if (look.DefaultMesh is { } skeleton && await FindMeshAsync(root, skeleton, cancellationToken) is { } skeletonRequest)
        {
            try
            {
                var sockets = edits is null && body == null &&
                    skeletonRequest.PackagePath.Equals(request.PackagePath, StringComparison.OrdinalIgnoreCase) &&
                    skeletonRequest.ObjectName.Equals(request.ObjectName, StringComparison.OrdinalIgnoreCase)
                    ? pieces[0]
                    : await Task.Run(() => scenes.PrepareAsync(skeletonRequest, null, cancellationToken), cancellationToken);
                weapons.Add(new { part = (string?)null, socket = (string?)null, sockets = sockets.Scene.Sockets });
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or Arkive.Core.External.UmodelBridgeException)
            {
                log($"Skill preview: the sockets of {skeleton.Object} could not be read: {exception.Message}");
            }
        }
        // A weapon used in both hands (Gunslinger's pistols) is one mesh; the preview shows it once. A monster's look
        // may put one mesh in several sockets (three swords around a boss): the page copies it for each. A part with
        // an AnimSet of its own (a boss's coffin) comes with its animations, which it plays alongside its owner's.
        // Only the character pieces, in scene order. An added outfit half can
        // have a different source package; weapons and summons are independent.
        ModelViewerObject[] bodyObjects = player ? pieces.Select(p => p.Scene.Object).ToArray() : [];
        foreach (var group in look.Weapons.GroupBy(weapon => weapon.Mesh.Object, StringComparer.OrdinalIgnoreCase))
        {
            if (await FindMeshAsync(root, group.First().Mesh, cancellationToken) is not { } weaponRequest) continue;
            if (!player) weaponRequest = await ApplyNpcMaterialsAsync(weaponRequest, look, cancellationToken);
            var scene = await Task.Run(() => scenes.PrepareAsync(weaponRequest, partEdits, null, cancellationToken), cancellationToken);
            foreach (var weapon in player && body == null ? group.Take(1) : group.DistinctBy(weapon => weapon.BattleSocket, StringComparer.OrdinalIgnoreCase))
            {
                // Once in the scene for each socket it goes in.
                pieces.Add(scene);
                object? own = null;
                if ((!player || body != null) && weapon is { AnimSetPackage: { } setPackage, AnimSetName: { } setName })
                {
                    try
                    {
                        if (await assets.FindObjectAsync(setName, "animset", setPackage, cancellationToken) is { } located)
                        {
                            var set = await animations.PrepareAsync(located.PackagePath, located.Entry.ObjectName, keepAll: true, cancellationToken: cancellationToken);
                            own = AnimationMessage(set);
                        }
                    }
                    catch (Exception exception) when (exception is IOException or InvalidDataException or Arkive.Core.External.UmodelBridgeException)
                    {
                        log($"Skill preview: the animations of {weapon.Mesh.Object} could not be prepared: {exception.Message}");
                    }
                }
                weapons.Add(new { part = scene.Scene.Object.ObjectName, partIndex = weapon.PartIndex,
                    socket = weapon.BattleSocket, sockets = scene.Scene.Sockets, animations = own });
            }
        }
        var bones = pieces[0].Scene.Bones;
        var summonStart = pieces.Count;
        AppendSummons(pieces, summons);
        if (pieces.Count == 1) return (null, weapons.ToArray(), bones, bodyObjects);
        log($"Skill preview look: class={classFile}, look={look.Name}, halves={halves.Count}, weapons={weapons.Count}.");
        return (BodyProportionSceneCombiner.Combine(pieces, sceneCacheRoot, summonStart).SceneJson, weapons.ToArray(), bones, bodyObjects);
    }

    private async Task<ModelViewerRequest?> FindMeshAsync(string root, LookMesh mesh, CancellationToken cancellationToken)
    {
        // Through the look's own package name first; the index search finds pieces whose package was renamed.
        if (await assets.FindObjectAsync(mesh.Object, "skeletalmesh", mesh.Package, cancellationToken) is { } located &&
            located.Entry.ClassName.Equals("SkeletalMesh", StringComparison.OrdinalIgnoreCase))
            return new ModelViewerRequest(located.PackagePath, mesh.Package, root, located.Entry.ExportIndex, located.Entry.SerialOffset,
                located.Entry.SerialSize, located.Entry.ClassName, located.Entry.ObjectName);
        var found = await index.SearchAsync(root, mesh.Object, null, metadata(), PackageIndexSearchScope.ObjectName, null, resultLimit: 50,
            cancellationToken: cancellationToken);
        var match = found.Matches.FirstOrDefault(item => item.ObjectName.Equals(mesh.Object, StringComparison.OrdinalIgnoreCase) &&
                                                         item.PackageAlias.Equals(mesh.Package, StringComparison.OrdinalIgnoreCase) &&
                                                         item.ClassName.Equals("SkeletalMesh", StringComparison.OrdinalIgnoreCase) &&
                                                         File.Exists(item.SourcePath))
                    ?? found.Matches.FirstOrDefault(item => item.ObjectName.Equals(mesh.Object, StringComparison.OrdinalIgnoreCase) &&
                                                            item.ClassName.Equals("SkeletalMesh", StringComparison.OrdinalIgnoreCase) &&
                                                            File.Exists(item.SourcePath));
        if (match is null)
        {
            log($"Skill preview: {mesh.Package}.{mesh.Object} was not found in the index.");
            return null;
        }
        return new ModelViewerRequest(match.SourcePath, match.PackageAlias, root, match.ExportIndex, match.SerialOffset,
            match.SerialSize, match.ClassName, match.ObjectName);
    }

    private object AnimationMessage(ModelViewerAnimationSet set, string[]? clips = null)
    {
        var folder = Path.GetRelativePath(sceneCacheRoot, set.Directory).Replace('\\', '/');
        return new
        {
            baseUrl = $"https://scenes.arkive.local/{folder}/",
            bones = set.Bones,
            list = set.Animations.Where(item => clips == null || clips.Contains(item.Name, StringComparer.OrdinalIgnoreCase))
                .Select(item => new { name = item.Name, frames = item.Frames, rate = item.Rate, file = item.File }),
        };
    }

    private async Task<Dictionary<string, AssetCatalog>> NpcAnimationPackagesAsync(ModelViewerRequest request,
        ClassLook? look, CancellationToken cancellationToken)
    {
        var packages = new Dictionary<string, AssetCatalog>(StringComparer.OrdinalIgnoreCase)
        {
            [request.PackagePath] = assets.Catalogs.Read(request.PackagePath),
        };
        foreach (var named in (look?.AnimSets ?? []).Distinct())
        {
            if (await assets.FindObjectAsync(named.Object, "animset", named.Package, cancellationToken) is { } located)
                packages.TryAdd(located.PackagePath, located.Catalog);
        }
        return packages;
    }

    // A variant may keep its combat clips beside the action file's namesake, not the look's shared mesh.
    private AssetCatalog? ActionPackage(IReadOnlyDictionary<string, string>? files, string actionFile)
    {
        if (files?.GetValueOrDefault(actionFile) is not { } file || !File.Exists(file)) return null;
        try { return assets.Catalogs.Read(file); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            log($"Skill preview: animation package {actionFile} unavailable: {ex.Message}");
            return null;
        }
    }

    private async Task<IReadOnlyList<ModelViewerAnimationSet>> NpcAnimationsAsync(ModelViewerRequest request,
        ClassLook? look, string actionFile, IReadOnlyList<ModelViewerBone> bones, string[] clips, CancellationToken cancellationToken)
    {
        if (clips.Length == 0) return [];
        look ??= new ClassLook(actionFile, new LookMesh(request.PackageAlias, request.ObjectName), new Dictionary<string, LookMesh>(), []);
        var resolver = new SkillAnimationResolver(bones.Select(bone => bone.Name), clips);
        var animatedProp = look.Weapons.Count > 1 && look.Weapons.Any(w => w.AnimSetName is not null);
        var packages = await NpcAnimationPackagesAsync(request, look, cancellationToken);
        var files = await assets.PackageFilesAsync(cancellationToken);
        if (ActionPackage(files, actionFile) is { } form) packages.TryAdd(form.Summary.FilePath, form);
        var sources = packages.SelectMany(package => package.Value.Assets
            .Where(asset => asset.ClassName.Equals("AnimSet", StringComparison.OrdinalIgnoreCase))
            .Select(asset => new SkillAnimationSource(package.Key, asset.ObjectName)));
        foreach (var source in SkillAnimationResolver.Candidates(look, actionFile, sources))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!resolver.Missing.Any(clip => HasSequenceName(packages[source.PackagePath].Names, clip))) continue;
            try
            {
                var set = await animations.PrepareAsync(source.PackagePath, source.Name, keepAll: true, cancellationToken: cancellationToken);
                if (!resolver.Include(set, includeIdleReference: animatedProp))
                    log($"Skill preview: {source.Name} does not match the skeleton of {request.ObjectName}.");
                if (resolver.Missing.Count == 0) break;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or Arkive.Core.External.UmodelBridgeException)
            {
                log($"Skill preview: animation set {source.Name} unavailable: {ex.Message}");
            }
        }
        if (resolver.Missing.Count > 0)
            log($"Skill preview: {actionFile} has no matching body clips for {request.ObjectName}: {string.Join(", ", resolver.Missing)}.");
        return resolver.Sets;
    }

    private readonly Dictionary<string, (string Package, string Name)> _animSets = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The package and AnimSet holding an animation sequence. The asset index does not list sequences, so the player
    /// AnimSets it lists are checked for the sequence's name in their package's name table.
    /// </summary>
    private async Task<(string Package, string Name)?> FindPlayerAnimSetAsync(string root, string sequence, ClassLook? look,
        CancellationToken cancellationToken)
    {
        var cacheKey = $"{look?.Name ?? "-"}|{sequence}";
        if (_animSets.TryGetValue(cacheKey, out var known)) return known;
        // The class look names its AnimSets; the class's own (listed after the body's) usually holds its skills.
        foreach (var named in (look?.AnimSets ?? []).Reverse())
        {
            if (await assets.FindObjectAsync(named.Object, "animset", named.Package, cancellationToken) is not { } located) continue;
            if (!HasSequenceName(located.Catalog.Names, sequence)) continue;
            return _animSets[cacheKey] = (located.PackagePath, located.Entry.ObjectName);
        }
        var found = await index.SearchAsync(root, "_ani", "Object", metadata(), PackageIndexSearchScope.ObjectName, null, resultLimit: 5000,
            cancellationToken: cancellationToken);
        var candidates = found.Matches
            .Where(item => item.ClassName.Equals("AnimSet", StringComparison.OrdinalIgnoreCase) &&
                           item.PackageAlias.StartsWith("pc_", StringComparison.OrdinalIgnoreCase) && File.Exists(item.SourcePath))
            .GroupBy(item => item.SourcePath, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var result = await Task.Run(() =>
        {
            foreach (var package in candidates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                AssetCatalog catalogue;
                try
                {
                    catalogue = new AssetCatalogReader(reader, protectionProvider).Read(package.Key);
                }
                catch (Exception exception) when (exception is IOException or InvalidDataException)
                {
                    continue;
                }
                if (!HasSequenceName(catalogue.Names, sequence)) continue;
                var set = catalogue.Assets.FirstOrDefault(asset => asset.ClassName.Equals("AnimSet", StringComparison.OrdinalIgnoreCase));
                if (set is not null) return ((string Package, string Name)?)(package.Key, set.ObjectName);
            }
            return null;
        }, cancellationToken);
        if (result is { } value) _animSets[cacheKey] = value;
        return result;
    }

    /// <summary>
    /// Whether a package's name table holds a sequence. A name ending in _N (N without a leading zero) is stored as
    /// the base name with a number, so Thaemine's Idle_Battle_1 is the entry "Idle_Battle"; Att_Battle_1_01 is whole.
    /// </summary>
    private static bool HasSequenceName(IReadOnlyList<Arkive.Core.Assets.UnrealNameEntry> names, string sequence)
    {
        if (names.Any(name => name.Value.Equals(sequence, StringComparison.OrdinalIgnoreCase))) return true;
        var split = System.Text.RegularExpressions.Regex.Match(sequence, @"^(?<base>.+)_(?<number>[1-9]\d*)$");
        return split.Success && names.Any(name => name.Value.Equals(split.Groups["base"].Value, StringComparison.OrdinalIgnoreCase));
    }
}
