using Arkive.Core.Mods;
using Arkive.Core.Outfits;

namespace Arkive.Core.Viewer;

public enum StudioSource { Original, Enabled, Isolated, Working }

public sealed record StudioBinding(ArkiveModTargetResolution Target, string? Problem)
{
    public ArkiveModAssetContender? Winner => Problem is null ? Target.Winner : null;
}

public sealed class StudioPreview
{
    private readonly Dictionary<ArkiveModTargetKey, ArkiveModTargetResolution> _targets;
    public IReadOnlyDictionary<string, ArkiveModLibraryEntry> Mods { get; }
    public StudioSource Source { get; }
    public OutfitLookResolution Looks { get; }

    // A mesh-only overlay (e.g. a weight edit) intentionally has no appearance of
    // its own. Pin the selected geometry even when disabled or overridden, and
    // resolve appearance dependencies with the same per-target rules as Apply.
    public static StudioPreview ForSavedMesh(ArkiveModLibraryEntry selected, IReadOnlyList<ArkiveModLibraryEntry> library)
    {
        if (selected.Manifest.Looks is not null || selected.Manifest.Assets.Any(a =>
            a.Kind is UnifiedPackageAssetKind.Texture2D or UnifiedPackageAssetKind.MaterialInstanceConstant))
            return new([selected], StudioSource.Isolated, selected.ModId);

        var entries = new List<ArkiveModLibraryEntry> { selected with { Enabled = true } };
        foreach (var mod in library)
        {
            if (!mod.Enabled || selected.ModId.Equals(mod.ModId, StringComparison.OrdinalIgnoreCase)) continue;
            var assets = mod.Manifest.Assets.Where(a => a.Kind is UnifiedPackageAssetKind.Texture2D
                or UnifiedPackageAssetKind.MaterialInstanceConstant).ToArray();
            if (assets.Length == 0 && mod.Manifest.Looks is null) continue;
            entries.Add(mod with { Manifest = mod.Manifest with { Assets = assets } });
        }
        return new(entries, StudioSource.Enabled);
    }

    public IReadOnlyList<OutfitLookEdit> MaterialSlots(string objectName)
    {
        var stem = objectName.EndsWith("_sk", StringComparison.OrdinalIgnoreCase) ? objectName[..^3] : objectName;
        return Looks.Looks.Where(l => !l.Tied && l.Entry.EndsWith("." + stem + ".loa", StringComparison.OrdinalIgnoreCase))
            .SelectMany(l => l.Winner.Edits).Where(e => e.Slot >= 0).ToArray();
    }

    public StudioPreview(IReadOnlyList<ArkiveModLibraryEntry> library, StudioSource source, string? isolatedId = null)
    {
        if (source == StudioSource.Isolated && !library.Any(mod => mod.ModId == isolatedId))
            throw new InvalidOperationException("Select a mod to preview on its own.");

        Source = source;
        var entries = source switch
        {
            StudioSource.Original => Array.Empty<ArkiveModLibraryEntry>(),
            StudioSource.Isolated => library.Where(mod => mod.ModId == isolatedId)
                .Select(mod => mod with { Enabled = true }).ToArray(),
            _ => library.Where(mod => mod.Enabled).ToArray(),
        };
        Mods = entries.ToDictionary(mod => mod.ModId, StringComparer.OrdinalIgnoreCase);
        _targets = ArkiveModConflictResolver.Resolve(entries).Targets.ToDictionary(target => target.Key);
        Looks = OutfitLookResolution.Resolve(entries);
    }

    public OutfitLook ResolveLook(OutfitLook original, ICollection<string> sources, ICollection<string> problems)
    {
        var contest = Looks.Looks.FirstOrDefault(l => l.Entry.Equals(original.Entry, StringComparison.OrdinalIgnoreCase));
        if (contest is null) return original;
        var name = OutfitLooks.ObjectName(original.Mesh);
        if (contest.Tied)
        {
            problems.Add($"{name}: equal priority for item settings. Showing original settings.");
            return original;
        }

        var settings = original.Settings;
        var materials = original.Materials.ToList();
        foreach (var edit in contest.Winner.Edits)
        {
            if (edit.Settings) settings = edit.Material;
            else if (edit.Controller) original = original with { Controller = edit.Material };
            else if (edit.Slot >= 0 && edit.Slot < materials.Count) materials[edit.Slot] = edit.Material;
            else if (edit.Slot == materials.Count) materials.Add(edit.Material);
            else problems.Add($"{name}: missing material slot {edit.Slot}.");
        }
        sources.Add($"{name} · item settings from {contest.Winner.Mod.Manifest.Name}");
        return original with { Settings = settings, Materials = materials };
    }

    public IReadOnlyList<StudioBinding> Bind(ModelViewerScene scene, string? meshPath = null)
    {
        var result = new List<StudioBinding>();
        if (_targets.Count == 0) return result;
        var packages = scene.ObjectPackages;
        var file = scene.Object.PackageFile;
        void Match(string name, UnifiedPackageAssetKind kind, string? path = null)
        {
            string? owner = kind is UnifiedPackageAssetKind.SkeletalMesh or UnifiedPackageAssetKind.StaticMesh ? file : packages?.GetValueOrDefault(name);
            if (string.IsNullOrEmpty(owner)) return;
            var key = ArkiveModTargetKey.From(owner, kind, path ?? name);
            if (!_targets.TryGetValue(key, out var target)) return;
            var issue = target.IsBlockingTie ? "Equal priority: showing original" :
                path is null && target.Winner?.Asset.Target.ObjectPath is not null ? "Unverified group: showing original" : null;
            result.Add(new StudioBinding(target, issue));
        }

        Match(scene.Object.ObjectName, scene.Object.Kind == Arkive.Core.Assets.AssetKind.StaticMesh
            ? UnifiedPackageAssetKind.StaticMesh : UnifiedPackageAssetKind.SkeletalMesh, meshPath);
        foreach (var material in scene.Materials.DistinctBy(m => m.Name, StringComparer.OrdinalIgnoreCase))
            Match(material.Name, UnifiedPackageAssetKind.MaterialInstanceConstant);
        foreach (var texture in scene.Textures)
            Match(texture.Name, UnifiedPackageAssetKind.Texture2D);
        return result;
    }

    public async Task<ModelViewerEdits> ReadAsync(
        ArkiveModLibrary library, IReadOnlyList<StudioBinding> bindings, string scratch,
        ArkiveModEditSnapshot? working, ICollection<string> problems, CancellationToken token)
    {
        string? glb = null;
        var images = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var materials = new Dictionary<string, ModelViewerMaterialEdit>(StringComparer.OrdinalIgnoreCase);
        foreach (var binding in bindings)
        {
            token.ThrowIfCancellationRequested();
            if (binding.Problem is { } issue) problems.Add($"{binding.Target.ObjectName}: {issue}");
            if (binding.Winner is not { } winner) continue;
            var asset = winner.Asset;
            var mod = Mods[winner.ModId];
            var name = asset.Target.ObjectName;
            var local = Source == StudioSource.Working && mod.BindingFor(asset.AssetId) is { } saved
                ? working?.Find(saved.EditId) : null;
            if (local is not null && (local.TargetKey != binding.Target.Key || !local.Included))
            {
                problems.Add($"{name}: local edit is excluded or out of date. Showing saved version.");
                local = null;
            }
            switch (local?.Entry)
            {
                case Meshes.SkeletalMeshEditWorkspaceEntry mesh when File.Exists(mesh.EditedGlbPath):
                    glb = mesh.EditedGlbPath;
                    continue;
                case GuidedTextureModProjectEntry texture when File.Exists(texture.Manifest.EditableImagePath):
                    images[name] = texture.Manifest.EditableImagePath;
                    continue;
                case Materials.MaterialInstanceEditEntry material:
                    materials[name] = FromDocument(material.Document);
                    continue;
            }

            if (local is not null) problems.Add($"{name}: working file missing. Showing saved version.");
            var path = library.GetModFilePath(mod);
            var file = new FileInfo(path);
            if (!file.Exists || file.Length != mod.FileBytes || file.LastWriteTimeUtc != mod.FileLastWriteTimeUtc.UtcDateTime)
                throw new InvalidDataException($"{winner.ModName} is missing or changed. Refresh the mod library first.");
            if (asset.Material is { } values)
            {
                if (values.Parent?.Changed == true)
                    problems.Add($"{name}: a changed parent material is not previewed.");
                materials[name] = FromValues(values.Scalars, values.Vectors,
                    values.Textures.Where(item => item.Changed).Select(item => (item.Name, item.TargetResolvedObject)));
                continue;
            }
            var files = await ArkiveModFileService.ExtractAssetFilesAsync(path, asset,
                Path.Combine(scratch, Guid.NewGuid().ToString("N")), token).ConfigureAwait(false);
            if (asset.Kind is UnifiedPackageAssetKind.SkeletalMesh or UnifiedPackageAssetKind.StaticMesh) glb = files[ArkiveModFileFormat.GlbRole];
            else images[name] = files[ArkiveModFileFormat.ImageRole];
        }
        return new ModelViewerEdits("Character Studio", glb, images, materials, []) { IsStudio = true };
    }

    public static ModelViewerMaterialEdit FromDocument(Materials.MaterialInstanceEditDocument document) =>
        FromValues(document.Scalars, document.Vectors,
            document.Textures.Where(item => item.ObjectReference != item.SourceObjectReference && item.ObjectReference != 0)
                .Select(item => (item.Name, item.ResolvedObject)));

    public static ModelViewerEdits WithAppearance(ModelViewerScene scene, ModelViewerEdits edits,
        CharacterPreset preset, CharacterParts parts, bool hair, ICollection<string> sources, ICollection<string> problems,
        bool outfit = false)
    {
        var changes = new Dictionary<string, ModelViewerMaterialEdit>(edits.Materials, StringComparer.OrdinalIgnoreCase);
        var applied = false;
        foreach (var material in scene.Materials)
        {
            var body = material.Name.Contains("_basebody_", StringComparison.OrdinalIgnoreCase)
                && material.Scalars.ContainsKey("var_base_skinspecularintensity_ui");
            if (outfit && !body && !material.Vectors.ContainsKey("var_base_skincolor_ui")) continue;
            var existing = changes.GetValueOrDefault(material.Name);
            var vectors = preset.Colours.Where(p => material.Vectors.ContainsKey(p.Key) &&
                    (!outfit || p.Key == "var_base_skincolor_ui"))
                .ToDictionary(p => p.Key, p => p.Value, StringComparer.OrdinalIgnoreCase);
            if (body && !vectors.ContainsKey("var_base_skincolor_ui") && material.Vectors.ContainsKey("diffusecolor"))
                vectors["diffusecolor"] = preset.Colours["var_base_skincolor_ui"];
            var scalars = preset.Scalars.Where(p => material.Scalars.ContainsKey(p.Key) &&
                    (!outfit || p.Key == "var_base_skinspecularintensity_ui"))
                .ToDictionary(p => p.Key, p => p.Value, StringComparer.OrdinalIgnoreCase);
            var textures = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (!hair && !outfit)
            {
                foreach (var (key, path) in parts.FaceTextures)
                {
                    if (!material.Textures.ContainsKey(key)) continue;
                    var name = OutfitLooks.ObjectName(path);
                    var resource = scene.Textures.FirstOrDefault(t => t.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                    if (resource is null)
                    {
                        problems.Add($"Face texture {name} not available. Using the mesh default.");
                        continue;
                    }
                    textures[key] = resource.Name;
                }
            }
            if (textures.Count == 0 && vectors.Count == 0 && scalars.Count == 0) continue;
            applied = true;
            if (existing is not null)
            {
                foreach (var pair in existing.Scalars) scalars[pair.Key] = pair.Value;
                foreach (var pair in existing.Vectors) vectors[pair.Key] = pair.Value;
                foreach (var pair in existing.Textures) textures[pair.Key] = pair.Value;
            }
            changes[material.Name] = new ModelViewerMaterialEdit(scalars, vectors, textures);
            sources.Add(outfit ? $"Skin · {material.Name}" : hair ? $"Hair tint · {preset.HairColour} (estimated)" :
                $"Face material · {string.Join(", ", textures.Values)}");
        }
        if (!applied && !outfit) problems.Add(hair ? "No hair tint parameter. Using the mesh colour." : "Using default face materials.");
        return edits with { Materials = changes, FaceShape = hair || outfit ? null : parts.Shape };
    }

    private static ModelViewerMaterialEdit FromValues(IEnumerable<Materials.MaterialScalarEdit> scalars,
        IEnumerable<Materials.MaterialVectorEdit> vectors, IEnumerable<(string Name, string Reference)> textures)
    {
        static string Leaf(string reference)
        {
            var path = reference[(reference.IndexOf('\'') + 1)..].TrimEnd('\'');
            return path[(path.LastIndexOf('.') + 1)..];
        }

        return new ModelViewerMaterialEdit(
            scalars.Where(item => item.Changed).ToDictionary(item => item.Name, item => item.Value, StringComparer.OrdinalIgnoreCase),
            vectors.Where(item => item.Changed).ToDictionary(item => item.Name,
                item => new[] { item.Red, item.Green, item.Blue, item.Alpha }, StringComparer.OrdinalIgnoreCase),
            textures.ToDictionary(item => item.Name, item => Leaf(item.Reference), StringComparer.OrdinalIgnoreCase));
    }
}
