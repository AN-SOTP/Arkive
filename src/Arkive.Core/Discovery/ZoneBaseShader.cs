using System.Collections.Concurrent;
using System.Numerics;
using Arkive.Core.Assets;
using Arkive.Core.Archives;
using Arkive.Core.Inspection;
using Arkive.Core.Viewer.Shaders;

namespace Arkive.Core.Discovery;

/// <summary>The optional metal-area paths are static material switches. An unset
/// colour mask uses the regular diffuse branch, including its tint and saturation.</summary>
public sealed record ZonePbr(float MetalBrightness, float? MaskBrightness, float MaskSaturation, bool MetalRoughness);

/// <summary>Cooked BG_Base surface overlay. A painted mask uses 1 minus vertex red.
/// A directional mask uses either the specified world direction or the level's wind.</summary>
public sealed record ZoneOverlay(int Diffuse, int Normal, float[] Tint, float Saturation, float Tiling, float NormalStrength,
    float[] Direction, float Bias, float Sharpness, bool Painted, bool Inverted);

internal sealed record ZoneBaseShader(string Name, IReadOnlySet<string> Textures,
    IReadOnlySet<string> Parameters, bool? WorldProjection)
{
    public IReadOnlyList<string> OnSwitches { get; init; } = [];
    private IReadOnlyDictionary<string, float> Defaults { get; init; } = new Dictionary<string, float>();

    internal void ApplyScalars(Dictionary<string, float> values)
    {
        // MICs often have old values for an inactive branch. Use the permutation
        // to decide which controls to keep and the cooked defaults for omissions.
        foreach (var name in new[] { "uv_tiling", "uv_tiling_y_scale", "diffuse_saturation", "detail_normal_tiling",
                     "reflection_contrast", "roughness_intensity" })
        {
            if (!Parameters.Contains(name)) values.Remove(name);
            else if (Defaults.TryGetValue(name, out var fallback)) values.TryAdd(name, fallback);
        }
    }

    internal ZoneOverlay? Overlay(int diffuse, int normal, IReadOnlyDictionary<string, float> scalars,
        IReadOnlyDictionary<string, Vector4> vectors, string? invertSwitch)
    {
        if (diffuse < 0 || !Textures.Contains("texture_overlay_diffuse") || !Parameters.Contains("overlay_sharpeness"))
            return null;
        float Read(string name, float fallback, float min, float max)
        {
            if (!Parameters.Contains(name)) return fallback;
            var value = scalars.GetValueOrDefault(name, Defaults.GetValueOrDefault(name, fallback));
            return float.IsFinite(value) ? Math.Clamp(value, min, max) : fallback;
        }
        Vector3 Colour(string name, Vector3 fallback)
        {
            if (!Parameters.Contains(name) || !vectors.TryGetValue(name, out var value)) return fallback;
            var v = new Vector3(value.X, value.Y, value.Z);
            return float.IsFinite(v.LengthSquared()) ? v : fallback;
        }
        var tint = Colour("overlay_color", Vector3.One) * Read("overlay_brightness", 1, 0, 100);
        var axis = Vector3.Clamp(Colour("overlay_direction", Vector3.UnitZ), -Vector3.One, Vector3.One);
        return new(diffuse, Textures.Contains("texture_overlay_normal") ? normal : -1, [tint.X, tint.Y, tint.Z],
            Read("overlay_saturation", 1, 0, 4), Read("overlay_tiling", 1, -1024, 1024),
            Read("overlay_normal_intensity", 1, 0, 64), [axis.X, axis.Z, axis.Y],
            Read("overlay_amount", .5f, -10, 10) * 2 - 1, Read("overlay_sharpeness", .5f, 0, .99f),
            !Parameters.Contains("overlay_amount"), invertSwitch != null && OnSwitches.Contains(invertSwitch));
    }

    public bool Masked => Name.EndsWith("_MSK", StringComparison.Ordinal);
    public bool Pbr => Name is "BG_Base_PBR_OPA" or "BG_Base_PBR_MSK" or "BG_Base_PBR_TRN"
        or "Preset_PBR_Transition_MSK" or "Preset_PBR_Transition_TRN";
    public bool Translucent => Name is "BG_Base_TRN" or "BG_Base_PBR_TRN" or "BG_Base_TRN_AutoSorting" or "Preset_PBR_Transition_TRN";

    internal float OpacityFalloff(IReadOnlyDictionary<string, float> scalars)
    {
        const string key = "opacity_falloff";
        if (!Translucent || !Parameters.Contains(key)) return 0;
        var value = scalars.GetValueOrDefault(key, Defaults.GetValueOrDefault(key, 1));
        return float.IsFinite(value) ? Math.Clamp(value, 0, 1) : 0;
    }

    public static bool Supported(string name) => name is "BG_Base_OPA" or "BG_Base_MSK" or "BG_Base_PBR_OPA" or "BG_Base_PBR_MSK"
        or "BG_Base_TRN" or "BG_Base_PBR_TRN" or "BG_Base_TRN_AutoSorting"
        or "Preset_PBR_Transition_MSK" or "Preset_PBR_Transition_TRN";

    internal static ZoneBaseShader Read(string name, ShaderMaterialExpressions expressions) =>
        new(name, expressions.Textures.SelectMany(UniformExpressionEvaluator.ParameterNames).ToHashSet(StringComparer.OrdinalIgnoreCase),
            expressions.Scalars.Concat(expressions.Vectors).SelectMany(UniformExpressionEvaluator.ParameterNames)
                .ToHashSet(StringComparer.OrdinalIgnoreCase), ZoneReflection.WorldProjection(expressions))
        {
            Defaults = expressions.Scalars.OfType<UniformScalarParameter>().Where(s => float.IsFinite(s.Default))
                .GroupBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First().Default, StringComparer.OrdinalIgnoreCase)
        };

    // The same MIC can retain values for disabled switches. Filter those out before
    // filling in any unassigned samplers from the master material's expression tree.
    internal void Bind(Dictionary<string, string> textures, IReadOnlyDictionary<string, string>? defaults)
    {
        foreach (var name in textures.Keys.Where(n => n.StartsWith("texture_", StringComparison.OrdinalIgnoreCase) &&
                     !Textures.Contains(n)).ToArray()) textures.Remove(name);
        if (defaults == null) return;
        foreach (var name in Textures)
            if (defaults.TryGetValue(name, out var key)) textures.TryAdd(name, key);
    }

    internal ZonePbr? Surface(IReadOnlyDictionary<string, float> scalars)
    {
        float Read(string name, float max = 100) =>
            Parameters.Contains(name) && scalars.TryGetValue(name, out var f) && float.IsFinite(f) ? Math.Clamp(f, 0, max) : 1;
        return !Pbr ? null : new(Read("metallic_brightness"),
            Parameters.Contains("metallicmask_diffuse_brightness") ? Read("metallicmask_diffuse_brightness") : null,
            Read("metallicmask_diffuse_saturation", 4), Parameters.Contains("metalarea_roughness_intensity"));
    }
}

public sealed partial class ZoneMapSceneBuilder
{
    private readonly ConcurrentDictionary<string, ZoneBaseShader> _baseShaders = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<(string Name, string Id), ZoneBaseShader> _baseLayouts = new();
    private readonly Dictionary<string, Dictionary<string, string>> _baseDefaults = new(StringComparer.OrdinalIgnoreCase);

    private readonly Dictionary<string, string> _invertOverlay = new(StringComparer.OrdinalIgnoreCase);

    private void ReadBaseShader(string key, LogicalPackageStream logical, AssetCatalogEntry asset)
    {
        if (shaderIndex == null || !includeArenaFloors) return;
        try
        {
            if (shaderIndex.FindVariant(Bytes(logical, asset)) is not { Exact: true, Map: var map } ||
                !ZoneBaseShader.Supported(map.FriendlyName) || map.BasePassPixelShaderId is not { } id) return;
            _baseShaders[key] = _baseLayouts.GetOrAdd((map.FriendlyName, id),
                _ => ZoneBaseShader.Read(map.FriendlyName, shaderIndex.ReadExpressions(map)) with { OnSwitches = map.OnSwitches });
        }
        catch (Exception error) when (error is IOException or InvalidDataException or NotSupportedException or
            ArgumentException or UniformExpressionFormatException or OverflowException)
        {
            // Keep the instance-based approximation when a cooked permutation isn't available.
        }
    }

    private readonly HashSet<string> _singleSided = new(StringComparer.OrdinalIgnoreCase);

    // UE3 omits default properties. A decoded UMaterial defaults to opaque and
    // single-sided. TwoSidedLightingMask is an independent lighting input.
    internal static bool SingleSidedOpaque(IReadOnlyList<LevelProperty>? properties) =>
        properties?.Find("expressions") is { Type: "arrayproperty" } &&
        properties.Find("blendmode") == null &&
        properties.Find("twosided") is null or { Type: "boolproperty", BoolValue: 0 };

    // CollectedTextureParameters is empty for these base materials. The texture
    // is on each TextureSampleParameter expression, including the shared ORM map.
    // Read only the matching masters, once per level, before the parallel texture pass.
    private void ReadBaseDefaults(CancellationToken token)
    {
        const string package = "efbasematerial_prologue";
        if (!packageFiles.TryGetValue(package, out var file)) return;
        var roots = _imports.Values.Where(key => key.StartsWith(package + ".", StringComparison.OrdinalIgnoreCase))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (_baseShaders.IsEmpty && roots.Count == 0) return;
        var masters = _baseShaders.Values.Select(s => s.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        try
        {
            var catalog = new AssetCatalogReader(protectionProvider: protectionProvider).Read(file);
            using var logical = new LogicalPackageStream(catalog.Summary, protectionProvider);
            foreach (var entry in catalog.Assets)
            {
                if (entry.ClassName.Equals("material", StringComparison.OrdinalIgnoreCase) &&
                    entry.SerialSize is > 0 and <= 65536)
                {
                    token.ThrowIfCancellationRequested();
                    var root = QualifiedExport(entry.ObjectPath, package, package + "." + entry.ObjectName);
                    if (roots.Contains(root) && SingleSidedOpaque(LevelProperties.Read(Bytes(logical, entry), catalog.Names, out _)))
                        _singleSided.Add(root);
                    continue;
                }
                if (masters.Count == 0) continue;
                bool isSwitch = entry.ClassName.Equals("materialexpressionstaticswitchparameter", StringComparison.OrdinalIgnoreCase);
                if ((!isSwitch && !entry.ClassName.StartsWith("materialexpressiontexturesampleparameter", StringComparison.OrdinalIgnoreCase)) ||
                    entry.ExportIndex <= 0 || entry.ExportIndex > catalog.Exports.Count || entry.SerialSize is <= 0 or > 65536) continue;
                var owner = catalog.Exports[entry.ExportIndex - 1].OuterIndex;
                if (owner <= 0 || owner > catalog.Exports.Count) continue;
                var name = catalog.Exports[owner - 1].ObjectName.Resolve(catalog.Names);
                if (!masters.Contains(name)) continue;
                token.ThrowIfCancellationRequested();
                var props = LevelProperties.Read(Bytes(logical, entry), catalog.Names, out _);
                if (props?.Text("parametername") is not { } parameter) continue;
                if (isSwitch)
                {
                    if (parameter.Equals("1.invert_overlay", StringComparison.OrdinalIgnoreCase) &&
                        props.Find("expressionguid")?.Value is { Length: 16 } guid)
                        _invertOverlay[name] = Convert.ToHexString(guid.AsSpan(0, 4));
                    continue;
                }
                if (Reference(catalog, props.Object("texture"), package) is not { } texture) continue;
                if (!_baseDefaults.TryGetValue(name, out var values))
                    _baseDefaults.Add(name, values = new(StringComparer.OrdinalIgnoreCase));
                values.TryAdd(parameter, texture);
            }
        }
        catch (Exception error) when (error is IOException or InvalidDataException or NotSupportedException or
            ArgumentException or OverflowException)
        {
            // Instanced textures are still usable when the original material package is missing or incomplete.
        }
    }
}
