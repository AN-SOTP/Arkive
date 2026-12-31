using System.Numerics;

namespace Arkive.Core.Discovery;

/// <summary>Inputs of the animated cloud sheets used around floating arenas.</summary>
public sealed record ZoneCloud(int Diffuse, int Normal, int Overlay, int Mask,
    float[] Scroll, float[] Ambient, float[] Colour, float[] OverlayColour, float[] Rim, float[] Light, float[] Direction,
    float Brightness, float BumpOffset, float NormalStrength, float RimPower, float Opacity, float Density,
    float OpacityPower, float DepthBias)
{
    internal static ZoneCloud? From(int diffuse, int normal, int overlay, int mask,
        IReadOnlyDictionary<string, float> scalars, IReadOnlyDictionary<string, Vector4> vectors)
    {
        // The radial falloff and the opacity texture are independent. Some
        // packages clear the mask entirely and use a constant density.
        if (diffuse < 0) return null;
        float Scalar(string name, float fallback, float max = 64) =>
            scalars.TryGetValue(name, out var value) && float.IsFinite(value) ? Math.Clamp(value, 0, max) : fallback;
        Vector4 Vector(string name, Vector4 fallback) =>
            vectors.TryGetValue(name, out var v) && float.IsFinite(v.X + v.Y + v.Z + v.W) ? v : fallback;
        float[] Rgb(string name)
        {
            var v = Vector(name, Vector4.One);
            return [v.X, v.Y, v.Z];
        }

        var uv = Vector("uv_tiling_and_panning", new Vector4(1, 1, .03f, 0));
        return new(diffuse, normal, overlay, mask, [uv.X, uv.Y, uv.Z, uv.W], Rgb("ambient_light"),
            Rgb("cloud_color"), Rgb("cloud_overlay_color"), Rgb("rimlight_color"), Rgb("light_color"),
            Rgb("light_vector"), Scalar("brightness", 1), Scalar("bumpoffset", .05f), Scalar("normal_intensity", 1),
            Scalar("rimlight_power", 1), Scalar("opacity", 6), Scalar("opacity_density", 0), Scalar("opacity_power", 9),
            Scalar("opacity_depthbias", 1.5f));
    }
}
