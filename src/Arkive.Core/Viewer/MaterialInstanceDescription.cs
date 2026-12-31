namespace Arkive.Core.Viewer;

/// <summary>
/// A material instance with its parameters flattened along the parent chain
/// (the leaf instance wins), as read from UModel's exported property text.
/// </summary>
public sealed record MaterialInstanceDescription(
    string Name,
    string ClassName,
    IReadOnlyList<string> ParentChain,
    string RootMaterial,
    IReadOnlyDictionary<string, float> Scalars,
    IReadOnlyDictionary<string, float[]> Vectors,
    IReadOnlyDictionary<string, string> Textures,
    IReadOnlyDictionary<string, bool> StaticSwitches,
    bool TwoSided,
    bool Masked,
    string BlendMode,
    float OpacityMaskClipValue,
    IReadOnlyList<string>? ReferencedTextures = null)
{
    // UModel also prints None for non-null imports pointing at a LocAssetRedirector.
    // Keep the owning instance so the viewer can check the actual object reference.
    internal IReadOnlyDictionary<string, string>? UnresolvedTextures { get; init; }
}

public static class MaterialInstanceDescriptionReader
{
    private const int MaximumParentDepth = 16;

    /// <summary>
    /// Reads every "*.props.txt" under a UModel export folder and resolves each
    /// material's parent chain against the other exported materials.
    /// </summary>
    public static IReadOnlyDictionary<string, MaterialInstanceDescription> ReadExportFolder(string exportRoot, bool particleDefaults = false) =>
        ReadExportFolder(exportRoot, particleDefaults, null);

    internal static IReadOnlyDictionary<string, MaterialInstanceDescription> ReadExportFolder(string exportRoot, bool particleDefaults,
        IReadOnlyDictionary<(string Material, string Parameter), string>? regional)
    {
        var raw = new Dictionary<string, (string ClassName, UmodelPropertyNode Tree)>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in Directory.EnumerateFiles(exportRoot, "*.props.txt", SearchOption.AllDirectories))
        {
            var className = Path.GetFileName(Path.GetDirectoryName(path)) ?? string.Empty;
            if (!className.Contains("Material", StringComparison.OrdinalIgnoreCase)) continue;
            var name = Path.GetFileName(path)[..^".props.txt".Length];
            // A master instance often shares its base material's name, so the class is part of the key.
            raw[Key(className, name)] = (className, UmodelPropertyTree.Parse(File.ReadAllText(path)));
        }
        return raw.Keys.ToDictionary(key => key, key => Resolve(key, raw, particleDefaults, regional), StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Lookup key for a material, e.g. <c>MaterialInstanceConstant'mn_hair_mi'</c>.</summary>
    public static string Key(string className, string name) => $"{className}'{name}'";

    /// <summary>Key for an object reference such as <c>MaterialInstanceConstant'mat.mn_hair_mi'</c>.</summary>
    public static string? KeyForReference(string? reference) =>
        UmodelPropertyTree.ParseObjectReference(reference) is { } parsed ? Key(parsed.ClassName, parsed.Name) : null;

    public static MaterialInstanceDescription Resolve(
        string key,
        IReadOnlyDictionary<string, (string ClassName, UmodelPropertyNode Tree)> materials, bool particleDefaults = false) =>
        Resolve(key, materials, particleDefaults, null);

    internal static MaterialInstanceDescription Resolve(string key,
        IReadOnlyDictionary<string, (string ClassName, UmodelPropertyNode Tree)> materials, bool particleDefaults,
        IReadOnlyDictionary<(string Material, string Parameter), string>? regional)
    {
        var chain = new List<(string Name, string ClassName, UmodelPropertyNode Tree)>();
        var current = key;
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (current is not null && visited.Add(current) && chain.Count < MaximumParentDepth &&
               materials.TryGetValue(current, out var entry))
        {
            chain.Add((current[(current.IndexOf('\'') + 1)..^1], entry.ClassName, entry.Tree));
            current = KeyForReference(entry.Tree.ChildValue("Parent"));
        }
        if (chain.Count == 0)
            return new MaterialInstanceDescription(key, "Unknown", [], key,
                new Dictionary<string, float>(), new Dictionary<string, float[]>(),
                new Dictionary<string, string>(), new Dictionary<string, bool>(), false, false, "BLEND_Opaque", 0.3333f);

        var scalars = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
        var vectors = new Dictionary<string, float[]>(StringComparer.OrdinalIgnoreCase);
        var textures = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, string>? unresolved = null;
        var switches = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        // Lost Ark's base materials list every parameter's default under Collected*Parameters. An instance that leaves a
        // texture parameter unset draws with that default; the cooked shader data holds no other record of it.
        foreach (var element in chain[^1].Tree.Elements("CollectedTextureParameters"))
            if (element.ChildValue("Name") is { } parameter &&
                UmodelPropertyTree.ParseObjectReference(element.ChildValue("Texture")) is { } texture)
                textures[parameter] = texture.Name;
        var root = chain[^1];
        var referenced = root.Tree.Elements("ReferencedTextures")
            .Select(element => UmodelPropertyTree.ParseObjectReference(element.Value)?.Name ?? "").ToArray();
        // Some FX masters omit a default from CollectedTextureParameters. Only infer a binding for
        // an explicit None with one unaccounted-for texture, before applying instance overrides.
        if (particleDefaults && referenced.Length > 1)
        {
            var unbound = chain.SelectMany(item => item.Tree.Elements("TextureParameterValues"))
                .Where(item => item.ChildValue("ParameterValue") == "None")
                .Select(item => item.ChildValue("ParameterName")).OfType<string>()
                .Except(textures.Keys, StringComparer.OrdinalIgnoreCase).ToArray();
            var unused = referenced.Except(textures.Values, StringComparer.OrdinalIgnoreCase).ToArray();
            if (unbound is [var parameter] && unused is [var name] && name.Length > 0) textures[parameter] = name;
        }
        // Apply from the root towards the leaf so the most specific instance wins.
        for (var index = chain.Count - 1; index >= 0; index--)
        {
            var tree = chain[index].Tree;
            foreach (var element in tree.Elements("ScalarParameterValues"))
                if (element.ChildValue("ParameterName") is { } parameter &&
                    UmodelPropertyTree.TryParseFloat(element.ChildValue("ParameterValue"), out var value))
                    scalars[parameter] = value;
            foreach (var element in tree.Elements("VectorParameterValues"))
                if (element.ChildValue("ParameterName") is { } parameter &&
                    UmodelPropertyTree.ParseColor(element.Child("ParameterValue")) is { } color)
                    vectors[parameter] = color;
            foreach (var element in tree.Elements("TextureParameterValues"))
            {
                if (element.ChildValue("ParameterName") is not { } parameter) continue;
                var value = element.ChildValue("ParameterValue");
                // Apply a resolved redirect at the instance where it occurs. A
                // child instance can still override it, just as for a direct texture.
                if (regional is { Count: > 0 } && regional.TryGetValue(
                    (chain[index].Name.ToLowerInvariant(), parameter.ToLowerInvariant()), out var target))
                {
                    textures[parameter] = target;
                    unresolved?.Remove(parameter);
                }
                else if (UmodelPropertyTree.ParseObjectReference(value) is { } texture)
                {
                    textures[parameter] = texture.Name;
                    unresolved?.Remove(parameter);
                }
                else if (value == "None" && !particleDefaults)
                    (unresolved ??= new(StringComparer.OrdinalIgnoreCase))[parameter] = chain[index].Name;
            }
            if (tree.Child("StaticParameters") is { } statics)
                foreach (var element in statics.Elements("StaticSwitchParameters"))
                    if (element.ChildValue("ParameterName") is { } parameter)
                        switches[parameter] = string.Equals(element.ChildValue("Value"), "true", StringComparison.OrdinalIgnoreCase);
        }

        // A breakable boss part (Echidna's dress pieces) is a channel of texture_mask_variation, shown while that channel
        // of mask_variation_visible is on. Instances store all channels off and the game switches on the intact parts
        // at runtime, so a model shown whole has them all on.
        var blendMode = root.Tree.ChildValue("BlendMode") ?? "BLEND_Opaque";
        var masked = IsTrue(root.Tree.ChildValue("bIsMasked")) || blendMode.Contains("Masked", StringComparison.OrdinalIgnoreCase);
        if (vectors.TryGetValue("mask_variation_visible", out var visible)
            ? visible.All(channel => channel == 0)
            : masked && textures.ContainsKey("texture_mask_variation") && !particleDefaults)
            vectors["mask_variation_visible"] = [1f, 1f, 1f, 1f];

        var clip = UmodelPropertyTree.TryParseFloat(root.Tree.ChildValue("OpacityMaskClipValue"), out var parsedClip)
            ? parsedClip
            : 0.3333f;
        return new MaterialInstanceDescription(
            chain[0].Name,
            chain[0].ClassName,
            chain.Skip(1).Select(item => item.Name).ToArray(),
            root.Name,
            scalars,
            vectors,
            textures,
            switches,
            IsTrue(root.Tree.ChildValue("TwoSided")),
            masked,
            blendMode.Split(' ')[0],
            clip,
            referenced) { UnresolvedTextures = unresolved };
    }

    private static bool IsTrue(string? value) => string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
}
