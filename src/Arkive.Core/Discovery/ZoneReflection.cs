using System.Numerics;
using Arkive.Core.Viewer.Shaders;

namespace Arkive.Core.Discovery;

/// <summary>BG_Base materials can mix a 2D reflection into diffuse before lighting.
/// A tiled layer uses the level's XY axes, the other works in the tangent frame.</summary>
public sealed record ZoneReflection(int Texture, bool WorldAligned, float Tiling, float[] Tint, float Contrast, float Strength)
{
    /// <summary>The variant with no contrast parameter interpolates directly to the sample.</summary>
    public bool Blend { get; init; }

    internal static bool? WorldProjection(ShaderMaterialExpressions expressions)
    {
        if (!expressions.Textures.OfType<UniformTexture>().Any(t => t.Parameter == "texture_reflection") ||
            !expressions.Scalars.OfType<UniformScalarParameter>().Any(s => s.Name == "reflection_intensity")) return null;
        return expressions.Scalars.OfType<UniformScalarParameter>().Any(s => s.Name == "reflection_tiling");
    }

    internal static ZoneReflection? From(int texture, bool worldAligned,
        IReadOnlyDictionary<string, float> scalars, IReadOnlyDictionary<string, Vector4> vectors)
    {
        if (texture < 0) return null;
        float Read(string name, float initial, float upper) =>
            scalars.TryGetValue(name, out var value) && float.IsFinite(value) ? Math.Clamp(value, 0, upper) : initial;
        var strength = Read("reflection_intensity", 1, 64);
        if (strength == 0) return null;
        var tint = vectors.GetValueOrDefault("reflection_color", Vector4.One);
        if (!float.IsFinite(tint.X + tint.Y + tint.Z)) return null;
        return new(texture, worldAligned, Read("reflection_tiling", 1, 128), [tint.X, tint.Y, tint.Z],
            Read("reflection_contrast", .5f, 32), strength);
    }
}
