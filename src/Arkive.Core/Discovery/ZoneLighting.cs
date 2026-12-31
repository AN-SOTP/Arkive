using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Numerics;
using Arkive.Core.Archives;
using Arkive.Core.Assets;

namespace Arkive.Core.Discovery;

/// <summary>A UE3 sky light, with separate upper and lower hemisphere colours and a channel mask.</summary>
public sealed record ZoneSkyLight(float[] Upper, float UpperBrightness, float[] Lower, float LowerBrightness, uint Channels);

public sealed partial class ZoneMapSceneBuilder
{
    private readonly ConcurrentBag<ZoneSkyLight> _skyLights = [];

    internal readonly record struct HeightFog(Vector3 Colour, float Brightness, Vector3 Opposite,
        float OppositeBrightness, float Angle, float Density, float Falloff, float Start, float Opacity, float Height);

    // Cooked properties omit class defaults. EF's override carries the same
    // defaults as ExponentialHeightFogComponent.uc, with a separate switch.
    // Keep height in the world frame, even for a local override.
    internal static HeightFog ReadHeightFog(IReadOnlyList<LevelProperty>? component,
        IReadOnlyList<LevelProperty>? volume = null)
    {
        var local = volume?.Bool("ehf_override") == true;
        var source = local ? volume! : component ?? [];
        var prefix = local ? "ehf_" : "";
        float Value(string name, float fallback) =>
            source.Float(prefix + name) is { } value && float.IsFinite(value) ? value : fallback;
        var height = component?.Float("fogheight") ?? 0;
        var active = (local || component != null) && source.Find(prefix + "benabled") is not { BoolValue: 0 };
        return new(
            Colour(source, prefix + "lightinscatteringcolor") ?? new Vector3(245, 212, 41) / 255,
            Value("lightinscatteringbrightness", 1),
            Colour(source, prefix + "oppositelightcolor") ?? new Vector3(177, 208, 255) / 255,
            Value("oppositelightbrightness", .2f), Value("lightterminatorangle", 45),
            active ? Value("fogdensity", .02f) : 0, Value("fogheightfalloff", .2f),
            Value("startdistance", 0) * .01f, Value("fogmaxopacity", 1),
            Value("fogheight", float.IsFinite(height) ? height : 0) * .01f);
    }

    private void ReadSkyLight(AssetCatalog catalog, LogicalPackageStream logical, AssetCatalogEntry asset)
    {
        if (asset.SerialSize is <= 0 or > 1048576 ||
            LevelProperties.Read(Bytes(logical, asset), catalog.Names, out _) is not { } p ||
            p.Find("benabled") is { BoolValue: 0 }) return;
        var channels = LightingChannels(p, catalog, 7);
        var upper = p.Float("brightness") ?? 1;
        var lower = p.Float("lowerbrightness") ?? 0;
        if (channels == 0 || upper is not (>= 0 and <= 65504) || lower is not (>= 0 and <= 65504) ||
            upper + lower == 0) return;
        _skyLights.Add(new ZoneSkyLight(Array(Colour(p, "lightcolor") ?? Vector3.One), upper,
            Array(Colour(p, "lowercolor") ?? Vector3.One), lower, channels));
    }

    // DominantDirectionalLightComponent.Serialize writes a native array of
    // WORD depths before the component header and tagged properties. Do not
    // search for plausible tags inside millions of bytes of shadow samples.
    internal static IReadOnlyList<LevelProperty>? DominantProperties(ReadOnlySpan<byte> bytes,
        IReadOnlyList<UnrealNameEntry> names)
    {
        if (bytes.Length < 12) return null;
        int count = BinaryPrimitives.ReadInt32LittleEndian(bytes);
        if (count == 0) return LevelProperties.Read(bytes, names, out _);
        if (count < 0 || count > (bytes.Length - 12) / 2) return null;
        var tags = LevelProperties.ReadAt(bytes, names, 12 + count * 2, out var end);
        if (tags?.Find("dominantlightshadowinfo") is not { StructName: "dominantshadowinfo" } info ||
            end != bytes.Length || LevelProperties.ReadAt(info.Value, names, 0, out _) is not { } fields ||
            fields.Int("shadowmapsizex") is not (> 0 and var width) ||
            fields.Int("shadowmapsizey") is not (> 0 and var height) || (long)width * height != count) return null;
        return tags;
    }
}
