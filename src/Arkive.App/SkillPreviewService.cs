using System.IO;
using Arkive.Core.Archives;
using Arkive.Core.Assets;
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

/// <summary>A prepared skill: the scene to show it on (the character with its weapon and any missing outfit half;
/// null to keep the shown scene) and the playback message for the page.</summary>
public sealed record SkillPlayback(string? SceneJson, object Message);

/// <summary>
/// The model viewer's skill preview: a player character plays one of its class's skills from the game's own action
/// data, with every effect the skill starts placed at its time and socket. A monster or NPC model plays the skills of
/// the NPCs that use it: each NPC names its model (a LookInfo\Monster look) and its action file in the game's NPC table.
/// </summary>
public sealed class SkillPreviewService(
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

    // The class each player body is most often seen as; the viewer lets the user pick another.
    private static readonly IReadOnlyDictionary<string, string> DefaultClass = new Dictionary<string, string>
    {
        ["guardianknight"] = "DRAGONKNIGHT", ["female-assassin"] = "BLADE", ["female-warrior"] = "BERSERKER_FEMALE",
        ["male-warrior"] = "BERSERKER", ["female-mage"] = "ELEMENTALMASTER", ["female-martial-artist"] = "BATTLEMASTER",
        ["male-gunner"] = "DEVILHUNTER", ["female-specialist"] = "YINYANGSHI", ["male-specialist"] = "SPECIALIST_MALE",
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
        if (BodyProfiles.ForObjectName(request.ObjectName) is not { } profile) return null;
        var classes = _classes ??= await Task.Run(ClassesAsync, cancellationToken);
        if (classes is null) return null;
        var preferred = DefaultClass.GetValueOrDefault(profile.Id);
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
        if (_npcClasses.TryGetValue(package, out var known)) return known;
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
        // Only skills the model can play: their first animation is in one of its look's AnimSet packages (an action file
        // also holds actions for other forms that share it).
        var sequences = new List<IReadOnlyList<Arkive.Core.Assets.UnrealNameEntry>>();
        if (libraryRoot() is { Length: > 0 } root && await NpcLookAsync(root, request, cancellationToken) is { } look)
            foreach (var named in look.AnimSets)
                if (await assets.FindObjectAsync(named.Object, "animset", named.Package, cancellationToken) is { } located)
                    sequences.Add(located.Catalog.Names);
        bool Playable(string? anim) => anim is null || sequences.Count == 0 || sequences.Any(table => HasSequenceName(table, anim));
        var classes = names.Select(pair =>
        {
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
        return _npcClasses[package] = classes;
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
        IReadOnlyList<float>? stageSeconds = null)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var timings = new List<string>();
        void Mark(string step) { timings.Add($"{step} {watch.Elapsed.TotalSeconds:0.0}s"); watch.Restart(); }
        progress("Reading the skill…", 0.02);
        // A boss attack shown along a path needs its boss's action file alone: the whole catalogue is read only when
        // a skill list has already asked for it.
        var catalog = (stagePath is not null && _catalog is not { IsCompletedSuccessfully: true }
                          ? await FileCatalogAsync(classFile, cancellationToken)
                          : await CatalogAsync()) ?? throw new InvalidDataException("The game's skill data could not be read.");
        var skill = catalog.Find(classFile, skillId) ?? throw new InvalidDataException("That skill is not in the game's data.");
        var branches = SkillCatalog.Branches(skill.Action);
        var branch = branches[Math.Clamp(branchIndex, 0, branches.Count - 1)];
        var root = libraryRoot() ?? throw new InvalidOperationException("Choose the game's Packages folder first.");
        var npc = !IsPlayer(request);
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
        var look = npc ? await NpcLookAsync(root, request, cancellationToken) : await LookAsync(root, classFile, cancellationToken);
        Mark("look");

        // The class's skill animations: the AnimSet holding the skill's first animation, exported once with its SK_ sequences.
        progress("Preparing the skill's animations (the first time for a class takes a while)…", 0.05);
        var animNames = branch.Stages.SelectMany(stage => stage.Notifies)
            .Where(notify => notify.Kind == "Anim" && notify.Asset is not null).Select(notify => notify.Asset!).ToArray();
        var animSet = await FindAnimSetAsync(root, animNames[0], look, cancellationToken) ??
                      throw new InvalidDataException($"The animation {animNames[0]} was not found in the indexed packages.");
        // Player skills are the SK_ sequences; a monster's attacks are named anything (Att_Battle_1_01), so all are kept.
        var set = await animations.PrepareAsync(animSet.Package, animSet.Name, keepAll: npc, cancellationToken: cancellationToken, skills: !npc);
        // A monster package holds several sets (Thaemine's MN_CDKCN_00_Ani, MN_CDKCN_00-2_Ani for its mounted phase...)
        // sharing one name table, so the set found by name may lack the clip: the package's other sets are tried.
        if (npc && !set.Animations.Any(item => item.Name.Equals(animNames[0], StringComparison.OrdinalIgnoreCase)))
        {
            var others = assets.Catalogs.Read(animSet.Package).Assets
                .Where(asset => asset.ClassName.Equals("AnimSet", StringComparison.OrdinalIgnoreCase) &&
                                !asset.ObjectName.Equals(animSet.Name, StringComparison.OrdinalIgnoreCase))
                .Select(asset => asset.ObjectName).ToArray();
            foreach (var other in others)
            {
                var candidate = await animations.PrepareAsync(animSet.Package, other, keepAll: true, cancellationToken: cancellationToken, skills: false);
                if (!candidate.Animations.Any(item => item.Name.Equals(animNames[0], StringComparison.OrdinalIgnoreCase))) continue;
                set = candidate;
                break;
            }
        }
        Mark("animations");

        // Each effect's particle model, by "Package.Object", read side by side from the packages the skill names.
        progress("Reading the skill's effects…", 0.25);
        var notifies = branch.Stages.SelectMany(stage => stage.Notifies)
            .Where(notify => notify.IsParticle && !notify.IsCamera && notify.Asset is not null &&
                             // FX_Post effects are screen effects (blur, colour noise) drawn over the whole view.
                             !notify.Asset.StartsWith("FX_Post.", StringComparison.OrdinalIgnoreCase)).ToArray();
        var systems = new System.Collections.Concurrent.ConcurrentDictionary<string, ParticleEffectModel>(StringComparer.OrdinalIgnoreCase);
        // Effects share modules with effects in other packages, found by their package's alias.
        var packageFiles = await assets.PackageFilesAsync(cancellationToken);
        var effectNames = notifies.Select(notify => notify.Asset!).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var read = 0;
        await Parallel.ForEachAsync(effectNames, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cancellationToken },
            async (asset, token) =>
            {
                var separator = asset.IndexOf('.');
                var (alias, name) = (asset[..separator], asset[(separator + 1)..]);
                var found = await assets.FindObjectAsync(name, "particlesystem", alias, token);
                if (found is null)
                {
                    log($"Skill preview: effect {asset} was not found in the index.");
                }
                else
                {
                    try
                    {
                        systems[asset] = await Task.Run(() => ParticleEffectModels.Build(found.PackagePath, alias, found.Entry.ObjectName, null,
                            protectionProvider, other => packageFiles?.GetValueOrDefault(other), assets.Catalogs.Read), token);
                    }
                    catch (Exception exception) when (exception is IOException or InvalidDataException)
                    {
                        log($"Skill preview: effect {asset} could not be read: {exception.Message}");
                    }
                }
                var count = Interlocked.Increment(ref read);
                progress($"Reading the skill's effects ({count} of {effectNames.Length})…", 0.25 + 0.15 * count / effectNames.Length);
            });
        Mark("effects");

        // The character as the skill shows it: the class's weapon in its hand and, for half an outfit, the class's
        // default other half.
        progress("Preparing the class's weapon and outfit…", 0.4);
        var (sceneJson, weapons) = await PrepareLookAsync(request, root, classFile, look, edits, cancellationToken);
        Mark("weapon");

        progress("Preparing the effects' textures, shaders and meshes…", 0.5);
        var emitters = systems.Values.SelectMany(model => model.Emitters).ToArray();
        var found = await assets.FindAsync(emitters, new Progress<double>(fraction =>
            progress($"Preparing the effects' textures, shaders and meshes ({fraction:P0})…", 0.5 + 0.45 * fraction)), cancellationToken);
        found = await WithTextureEditsAsync(found, edits, cancellationToken);
        Mark("assets");
        progress("Starting the skill…", 0.95);
        var animationFolder = Path.GetRelativePath(sceneCacheRoot, set.Directory).Replace('\\', '/');
        log($"Skill preview ready: class={classFile}, skill={skill.Id} {skill.Name}, branch={branch.Name}, stages={branch.Stages.Count}, " +
            $"effects={systems.Count}/{notifies.Select(notify => notify.Asset).Distinct().Count()}, animset={set.AnimSetName}, " +
            $"times: {string.Join(", ", timings)}.");
        return new SkillPlayback(sceneJson, new
        {
            type = "skill",
            weapons,
            name = skill.Name,
            branch = branch.Name,
            animations = new
            {
                baseUrl = $"https://scenes.arkive.local/{animationFolder}/",
                bones = set.Bones,
                list = set.Animations.Select(item => new { name = item.Name, frames = item.Frames, rate = item.Rate, file = item.File }),
            },
            stages = branch.Stages.Select((stage, index) => new
            {
                name = stage.Name,
                duration = path is { Length: > 0 } && stageSeconds is not null && index < stageSeconds.Count ? stageSeconds[index]
                    : path is { Length: > 0 } && bossStages?[index] is { } cut ? cut.End : stage.Duration,
                ground = bossStages?[index] is { } boss ? Ground(boss) : null,
                rate = stage.Rate,
                anim = stage.Notifies.FirstOrDefault(notify => notify.Kind == "Anim")?.Asset,
                notifies = stage.Notifies.Where(notify => notify.IsParticle && !notify.IsCamera && notify.Asset is not null &&
                                                          systems.ContainsKey(notify.Asset))
                    .Select(notify => new
                    {
                        start = notify.Start, duration = notify.Duration, system = notify.Asset, socket = notify.Socket, group = notify.Group, attach = notify.Attach,
                        offset = notify.Offset, lift = notify.Lift, rotation = notify.Rotation, scale = notify.Scale,
                        parameters = notify.Parameters.Select(parameter => new
                        {
                            name = parameter.Name, isVector = parameter.IsVector, value = parameter.Value,
                            x = parameter.X, y = parameter.Y, z = parameter.Z,
                        }),
                    }),
            }),
            systems,
            assets = ParticleEditorWindow.AssetsMessage(found),
        });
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

    private async Task<ClassLook?> NpcLookAsync(string root, ModelViewerRequest request, CancellationToken cancellationToken)
    {
        var key = "npc|" + request.PackageAlias + "|" + request.ObjectName;
        if (_looks.TryGetValue(key, out var look)) return look;
        try
        {
            look = await Task.Run(() => CharacterLooks.ForModel(root, request.PackageAlias, request.ObjectName, cancellationToken), cancellationToken);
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
            .OfType<string>().Where(reference => reference != ParticleShaderPlanner.SceneDepth)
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
                            sampler => sampler.Value == ParticleShaderPlanner.SceneDepth ? sampler.Value : Swap(sampler.Value)!),
                    }),
                },
            }, StringComparer.OrdinalIgnoreCase),
        };
    }

    private async Task<(string? SceneJson, object[] Weapons)> PrepareLookAsync(
        ModelViewerRequest request, string root, string classFile, ClassLook? look, ModelViewerEdits? edits,
        CancellationToken cancellationToken)
    {
        if (look is null) return (null, []);
        // The shown mesh keeps all of the mod's edits; the look's other parts and weapons show its texture and material edits.
        var partEdits = edits is null ? null : edits with { MeshGlbPath = null };
        var name = request.ObjectName.ToLowerInvariant();
        var halves = new List<LookMesh>();
        if (IsPlayer(request))
        {
            if (name.Contains("upper", StringComparison.Ordinal) && look.Parts.TryGetValue("Lower", out var lower)) halves.Add(lower);
            if (name.Contains("lower", StringComparison.Ordinal) && look.Parts.TryGetValue("Upper", out var upper)) halves.Add(upper);
        }
        // A monster's extra parts (armour, a cape) share its skeleton and are drawn with it.
        else halves.AddRange(look.Parts.Values.Where(part => !part.Object.Equals(request.ObjectName, StringComparison.OrdinalIgnoreCase)));
        var pieces = new List<ModelViewerSceneResult> { await Task.Run(() => scenes.PrepareAsync(request, edits, null, cancellationToken), cancellationToken) };
        foreach (var half in halves)
            if (await FindMeshAsync(root, half, cancellationToken) is { } halfRequest)
                pieces.Add(await Task.Run(() => scenes.PrepareAsync(halfRequest, partEdits, null, cancellationToken), cancellationToken));
        var weapons = new List<object>();
        // The class's skeleton mesh carries the sockets skills place effects at; outfit pieces often have none.
        if (look.DefaultMesh is { } skeleton && await FindMeshAsync(root, skeleton, cancellationToken) is { } skeletonRequest)
        {
            try
            {
                var sockets = edits is null && skeletonRequest == request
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
        var player = IsPlayer(request);
        foreach (var group in look.Weapons.GroupBy(weapon => weapon.Mesh.Object, StringComparer.OrdinalIgnoreCase))
        {
            if (await FindMeshAsync(root, group.First().Mesh, cancellationToken) is not { } weaponRequest) continue;
            var scene = await Task.Run(() => scenes.PrepareAsync(weaponRequest, partEdits, null, cancellationToken), cancellationToken);
            foreach (var weapon in player ? group.Take(1) : group.DistinctBy(weapon => weapon.BattleSocket, StringComparer.OrdinalIgnoreCase))
            {
                // Once in the scene for each socket it goes in.
                pieces.Add(scene);
                object? own = null;
                if (!player && weapon is { AnimSetPackage: { } setPackage, AnimSetName: { } setName })
                {
                    try
                    {
                        if (await assets.FindObjectAsync(setName, "animset", setPackage, cancellationToken) is { } located)
                        {
                            var set = await animations.PrepareAsync(located.PackagePath, located.Entry.ObjectName, keepAll: true, cancellationToken: cancellationToken);
                            var folder = Path.GetRelativePath(sceneCacheRoot, set.Directory).Replace('\\', '/');
                            own = new
                            {
                                baseUrl = $"https://scenes.arkive.local/{folder}/",
                                bones = set.Bones,
                                list = set.Animations.Select(item => new { name = item.Name, frames = item.Frames, rate = item.Rate, file = item.File }),
                            };
                        }
                    }
                    catch (Exception exception) when (exception is IOException or InvalidDataException or Arkive.Core.External.UmodelBridgeException)
                    {
                        log($"Skill preview: the animations of {weapon.Mesh.Object} could not be prepared: {exception.Message}");
                    }
                }
                weapons.Add(new { part = scene.Scene.Object.ObjectName, socket = weapon.BattleSocket, sockets = scene.Scene.Sockets, animations = own });
            }
        }
        if (pieces.Count == 1) return (null, weapons.ToArray());
        log($"Skill preview look: class={classFile}, look={look.Name}, halves={halves.Count}, weapons={weapons.Count}.");
        return (BodyProportionSceneCombiner.Combine(pieces, sceneCacheRoot).SceneJson, weapons.ToArray());
    }

    private async Task<ModelViewerRequest?> FindMeshAsync(string root, LookMesh mesh, CancellationToken cancellationToken)
    {
        // Through the look's own package name first; the index search finds pieces whose package was renamed.
        if (await assets.FindObjectAsync(mesh.Object, "skeletalmesh", mesh.Package, cancellationToken) is { } located &&
            located.Entry.ClassName.Equals("SkeletalMesh", StringComparison.OrdinalIgnoreCase))
            return new ModelViewerRequest(located.PackagePath, mesh.Package, root, located.Entry.ExportIndex, located.Entry.SerialOffset,
                located.Entry.SerialSize, located.Entry.ClassName, located.Entry.ObjectName);
        var found = await index.SearchAsync(root, mesh.Object, null, metadata(), PackageIndexSearchScope.ObjectName, null, resultLimit: 50);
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

    private readonly Dictionary<string, (string Package, string Name)> _animSets = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The package and AnimSet holding an animation sequence. The asset index does not list sequences, so the player
    /// AnimSets it lists are checked for the sequence's name in their package's name table.
    /// </summary>
    private async Task<(string Package, string Name)?> FindAnimSetAsync(string root, string sequence, ClassLook? look,
        CancellationToken cancellationToken)
    {
        // Bosses share sequence names (Att_Battle_1_01, Idle_Battle_1), so the set found is remembered per look.
        var cacheKey = $"{look?.Name ?? "-"}|{sequence}";
        if (_animSets.TryGetValue(cacheKey, out var known)) return known;
        // The class look names its AnimSets; the class's own (listed after the body's) usually holds its skills.
        (string Package, string Name)? first = null;
        foreach (var named in (look?.AnimSets ?? []).Reverse())
        {
            if (await assets.FindObjectAsync(named.Object, "animset", named.Package, cancellationToken) is not { } located) continue;
            first ??= (located.PackagePath, located.Entry.ObjectName);
            if (!HasSequenceName(located.Catalog.Names, sequence)) continue;
            return _animSets[cacheKey] = (located.PackagePath, located.Entry.ObjectName);
        }
        // A monster's animations are only ever in its look's own sets (a player set with the same sequence name would
        // play a human animation on it); the first set is tried and the missing clip reported.
        if (look is { Name: var lookName } && !lookName.StartsWith("EFDLChar_PC_", StringComparison.OrdinalIgnoreCase))
        {
            if (first is { } own) _animSets[cacheKey] = own;
            return first;
        }
        var found = await index.SearchAsync(root, "_ani", "Object", metadata(), PackageIndexSearchScope.ObjectName, null, resultLimit: 5000);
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
