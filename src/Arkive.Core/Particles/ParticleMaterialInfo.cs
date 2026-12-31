using System.Globalization;
using System.Text.RegularExpressions;

namespace Arkive.Core.Particles;

/// <summary>
/// What the particle preview takes from an effect material exported by UModel: the texture that carries its shape,
/// its blend mode and the colour it multiplies the particles by.
/// </summary>
/// <param name="TexturePath">The exported PNG, or null when none was exported.</param>
/// <param name="Additive">True for BLEND_Additive materials; the others draw as translucent.</param>
/// <param name="Tint">The material instance's emissive or main colour, when it sets one.</param>
public sealed record ParticleMaterialInfo(string? TexturePath, bool Additive, float[]? Tint)
{
    /// <summary>
    /// The material's scalar settings that shape how much of the texture shows, as Lost Ark's effect materials name
    /// them: power (main_tex_power, 37.power) sharpens the texture's mask, strength (alpha_strength) scales its
    /// opacity, and fresnel strength and power (32.fresnal_power) fade a mesh towards its edges or centre.
    /// </summary>
    public IReadOnlyDictionary<string, float> Scalars { get; init; } = new Dictionary<string, float>();

    private static readonly Regex TextureParameter = new(
        @"ParameterValue = Texture2D'(?<texture>[^']+)'\s*\r?\n\s*ParameterName = (?<name>\S+)",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex ScalarParameter = new(
        @"ParameterValue = (?<value>-?[\d.]+(?:[eE]-?\d+)?)\s*\r?\n\s*ParameterName = (?<name>\S+)",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex VectorParameter = new(
        @"ParameterValue = \{ R=(?<r>[-\d.eE]+), G=(?<g>[-\d.eE]+), B=(?<b>[-\d.eE]+), A=[-\d.eE]+ \}\s*\r?\n\s*ParameterName = (?<name>\S+)",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    // Lost Ark's effect materials name the texture that shapes the particle main_texture, emissive_tex, map_a...
    private static readonly string[] ShapeNames = ["main", "emissive_tex", "emissive_texture", "map_a", "diffuse", "base", "tex"];

    private static readonly HashSet<string> EditorLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        "fx_e_adba", "fx_e_addi", "fx_e_adex", "fx_e_adli", "fx_e_adsi",
        "fx_e_maba", "fx_e_mase", "fx_e_masi", "fx_e_noise", "fx_e_normal",
        "fx_e_tral", "fx_e_trba", "fx_e_trdi", "fx_e_trex", "fx_e_trli", "fx_e_trmac", "fx_e_trsi"
    };

    public static bool IsEditorLabel(string? texture) =>
        Path.GetFileNameWithoutExtension(texture) is { } name && EditorLabels.Contains(name);

    internal static string? ResolveTrailingTexture(int index, int count, IReadOnlyList<string>? referenced,
        IReadOnlyDictionary<string, string> parameters)
    {
        if (referenced is not { Count: > 0 } || index != referenced.Count || count != index + 1 ||
            referenced.Any(string.IsNullOrEmpty)) return null;
        var remaining = parameters.Values.Except(referenced, StringComparer.OrdinalIgnoreCase).ToArray();
        return remaining is [var name] && !IsEditorLabel(name) ? name : null;
    }

    internal static string? ResolveAtlas(string? parameter, IReadOnlyList<string>? referenced, IEnumerable<string> bound)
    {
        if (referenced is not { Count: > 1 } ||
            parameter?.ToLowerInvariant() is not ("subuv_texture" or "texturesubuv")) return null;
        var unused = referenced.Except(bound, StringComparer.OrdinalIgnoreCase).ToArray();
        return unused is [var atlas] && Regex.IsMatch(atlas, @"(?:^|_)sq[1-9]\d?x[1-9]\d?(?:_|$)", RegexOptions.IgnoreCase)
            ? atlas : null;
    }

    internal static string? ResolveLabel(string? name, IReadOnlyDictionary<string, string> textures)
    {
        if (!IsEditorLabel(name)) return name;
        if (string.Equals(name, "fx_e_normal", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(name, "fx_e_noise", StringComparison.OrdinalIgnoreCase)) return null;
        // Some cooked maps call the instance's emissive_tex simply "texture".
        return textures.TryGetValue("emissive_tex", out var emissive) && !IsEditorLabel(emissive) ? emissive : "null";
    }

    private static void AddSetting(Dictionary<string, float> scalars, string name, float value)
    {
        // Settings are numbered by group in many masters ("37.power"); the name after the number is what matters.
        var key = name.Contains('.') && char.IsDigit(name[0]) ? name[(name.IndexOf('.') + 1)..] : name;
        string? role = key switch
        {
            _ when key.Contains("fres") && key.Contains("pow") => "fresnelPower",
            _ when key.Contains("fres") && key.Contains("str") => "fresnelStrength",
            _ when key.Contains("distort") => "distortion",
            "main_tex_power" or "power" or "main_pow" or "map_pow" or "tex_power" => "power",
            "alpha_strength" or "alpha_str" or "opacity" or "str" or "main_str" => "strength",
            _ => null,
        };
        if (role is not null) scalars.TryAdd(role, value);
    }

    /// <summary>Simple preview controls when a particle uses the cooked material reader.</summary>
    public static ParticleMaterialInfo FromSource(ParticleMaterialLayer leaf, Viewer.MaterialInstanceDescription material)
    {
        var settings = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in leaf.Scalars) AddSetting(settings, key.ToLowerInvariant(), value);
        var tint = leaf.Vectors.FirstOrDefault(pair => pair.Key.Contains("color", StringComparison.OrdinalIgnoreCase)).Value;
        string? Shape(IReadOnlyDictionary<string, string> names)
        {
            foreach (var key in ShapeNames)
                foreach (var (parameter, texture) in names)
                    if (parameter.Contains(key, StringComparison.OrdinalIgnoreCase) && Usable(texture)) return texture;
            return names.Values.FirstOrDefault(Usable);
        }
        bool Usable(string name) => name.Length > 0 && !name.Equals("null", StringComparison.OrdinalIgnoreCase) && !IsEditorLabel(name);
        var shape = Shape(leaf.Textures) ?? Shape(material.Textures) ?? material.ReferencedTextures?.FirstOrDefault(Usable);
        return new(shape, material.BlendMode.Contains("Additive", StringComparison.OrdinalIgnoreCase),
            tint is { Length: >= 3 } ? tint[..3] : null) { Scalars = settings };
    }

    public static ParticleMaterialInfo Read(IReadOnlyList<string> exportedFiles, string material)
    {
        var pngs = exportedFiles.Where(path => path.EndsWith(".png", StringComparison.OrdinalIgnoreCase) && !IsEditorLabel(path)).ToArray();
        string? Png(string name) => pngs.FirstOrDefault(path => Path.GetFileNameWithoutExtension(path).Equals(name, StringComparison.OrdinalIgnoreCase));
        var props = exportedFiles.Where(path => path.EndsWith(".props.txt", StringComparison.OrdinalIgnoreCase)).ToArray();
        // An instance that sets no parameters is exported as its parent, which it draws as.
        var own = props.FirstOrDefault(path => Path.GetFileName(path).Equals(material + ".props.txt", StringComparison.OrdinalIgnoreCase))
                  ?? props.FirstOrDefault();
        var additive = props.Any(path => File.ReadAllText(path).Contains("BLEND_Additive", StringComparison.OrdinalIgnoreCase));
        string? texture = null;
        float[]? tint = null;
        var scalars = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
        if (own is not null)
        {
            var text = File.ReadAllText(own);
            var textures = TextureParameter.Matches(text).Select(match => (Texture: match.Groups["texture"].Value, Name: match.Groups["name"].Value.ToLowerInvariant())).ToArray();
            foreach (var shape in ShapeNames)
            {
                texture = textures.Where(item => item.Name.Contains(shape, StringComparison.Ordinal)).Select(item => Png(item.Texture)).FirstOrDefault(path => path is not null);
                if (texture is not null) break;
            }
            texture ??= textures.Select(item => Png(item.Texture)).FirstOrDefault(path => path is not null);
            var colour = VectorParameter.Matches(text)
                .FirstOrDefault(match => match.Groups["name"].Value.Contains("color", StringComparison.OrdinalIgnoreCase));
            if (colour is not null)
                tint = new[] { "r", "g", "b" }.Select(channel => float.Parse(colour.Groups[channel].Value, CultureInfo.InvariantCulture)).ToArray();
            foreach (Match match in ScalarParameter.Matches(text))
            {
                if (!float.TryParse(match.Groups["value"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) || !float.IsFinite(value)) continue;
                var name = match.Groups["name"].Value.ToLowerInvariant();
                AddSetting(scalars, name, value);
            }
        }
        // Otherwise the first texture UModel lists for the material.
        var mat = exportedFiles.FirstOrDefault(path => Path.GetFileName(path).Equals(material + ".mat", StringComparison.OrdinalIgnoreCase))
                  ?? exportedFiles.FirstOrDefault(path => path.EndsWith(".mat", StringComparison.OrdinalIgnoreCase));
        if (texture is null && mat is not null)
            foreach (var line in File.ReadLines(mat))
                if (line.Split('=', 2) is [_, var name] && Png(name.Trim()) is { } png)
                {
                    texture = png;
                    break;
                }
        return new ParticleMaterialInfo(texture ?? pngs.FirstOrDefault(), additive, tint is { Length: 3 } && tint.All(float.IsFinite) ? tint : null)
        {
            Scalars = scalars,
        };
    }
}
