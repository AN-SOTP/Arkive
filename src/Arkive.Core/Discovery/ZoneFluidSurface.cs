using System.Collections.Concurrent;
using System.Numerics;
using Arkive.Core.Archives;
using Arkive.Core.Assets;

namespace Arkive.Core.Discovery;

/// <summary>Screen-space reflections requested by a level's WorldInfo. An omitted
/// enable flag is different from a level with quality settings alone.</summary>
public sealed record ZoneReflections(float RoughnessLimit, float Quality, float Intensity, bool Filter)
{
    internal static ZoneReflections? Read(IReadOnlyList<LevelProperty> world)
    {
        if (!world.Bool("benablessr")) return null;
        // Cooked WorldInfos may omit unchanged defaults. Use conservative values for
        // the omitted fields and honour an explicit zero as a disabled pass.
        float maximum = world.Float("ssrmaxroughness") ?? .6f;
        float quality = world.Float("ssrquality") ?? 50;
        float intensity = world.Float("ssrintensity") ?? 100;
        if (!float.IsFinite(maximum + quality + intensity) || maximum <= 0 || quality <= 0 || intensity <= 0)
            return null;
        return new(Math.Min(1, maximum), Math.Min(100, quality), Math.Min(1, intensity * .01f), world.Bool("benablessrfilter"));
    }
}

/// <summary>UE3 FluidSurfaceComponent. Width and height describe the full surface,
/// independent of the simulation grid which only follows the viewer.</summary>
public sealed record ZoneFluidSurface(string Material, float[] Centre, float[] U, float[] V, string? Cubemap,
    float GridSpacing, float HeightScale, int Priority)
{
    public ZoneWater? Water { get; init; }

    public bool Near(Vector3 point, float extent)
    {
        var offset = point - new Vector3(Centre[0], Centre[1], Centre[2]);
        var u = new Vector3(U[0], U[1], U[2]);
        var v = new Vector3(V[0], V[1], V[2]);
        return MathF.Abs(Vector3.Dot(offset, u)) <= u.LengthSquared() + extent * u.Length() &&
            MathF.Abs(Vector3.Dot(offset, v)) <= v.LengthSquared() + extent * v.Length() &&
            MathF.Abs(Vector3.Dot(offset, Vector3.Normalize(Vector3.Cross(v, u)))) <= extent;
    }

    internal static ZoneFluidSurface? Read(string material, string? cubemap, Matrix4x4 world, IReadOnlyList<LevelProperty> fields)
    {
        var width = fields.Float("fluidwidth") ?? 0;
        var height = fields.Float("fluidheight") ?? 0;
        if (width is not (> 0 and <= 4000000) || height is not (> 0 and <= 4000000) ||
            fields.Bool("bhiddeningame") || fields.Bool("bhidden") || string.IsNullOrWhiteSpace(material)) return null;
        Vector3 centre = world.Translation;
        var u = Vector3.TransformNormal(Vector3.UnitX * (width * .005f), world);
        var v = Vector3.TransformNormal(Vector3.UnitZ * (height * .005f), world);
        if (!float.IsFinite(centre.LengthSquared()) || u.LengthSquared() is not (> .0001f and < 1e10f) ||
            v.LengthSquared() is not (> .0001f and < 1e10f) ||
            MathF.Abs(Vector3.Dot(Vector3.Normalize(u), Vector3.Normalize(v))) > .001f) return null;
        var spacing = fields.Float("gridspacing") ?? 10;
        var scale = fields.Float("fluidheightscale") ?? 1;
        if (!float.IsFinite(spacing) || !float.IsFinite(scale)) return null;
        return new(material, [centre.X, centre.Y, centre.Z], [u.X, u.Y, u.Z], [v.X, v.Y, v.Z], cubemap,
            Math.Clamp(spacing * .01f, .01f, 100), Math.Clamp(scale, 0, 100),
            fields.Int("translucencysortpriority") ?? 0);
    }
}

/// <summary>Material inputs for the four-wave tar and ocean variants.</summary>
public sealed record ZoneWater(int Normal, int Phase, int Sky, int FoamA, int FoamB, bool Ocean,
    float[] Low, float[] High, float[] Horizon, float[] SkyColour, float[] PhaseTint, float[] NormalScroll, float[] PhaseScroll,
    float[] Fade, float[] Distortion, float[] Response, float[] Shape, float[] Lengths, float[][] Waves)
{
    internal static ZoneWater From(bool ocean, int normal, int phase, int sky, int foamA, int foamB,
        IReadOnlyDictionary<string, float> scalars, IReadOnlyDictionary<string, Vector4> vectors)
    {
        float S(string key, float fallback, float min = 0, float max = 100)
        {
            float value = scalars.GetValueOrDefault(key, fallback);
            return float.IsFinite(value) ? Math.Clamp(value, min, max) : fallback;
        }
        float[] V(string key, float x, float y, float z, float w)
        {
            if (!vectors.TryGetValue(key, out var v) || v.LengthSquared() is not (>= 0 and <= 1e8f))
                return [x, y, z, w];
            return [v.X, v.Y, v.Z, v.W];
        }
        const string wave = "1.direct(x, y) amplitude(z) speed(a)";
        float[][] waves = [V("0" + wave, 1, .1f, 3, .15f), V("1" + wave, 1, -.5f, 2, .15f),
            V("2" + wave, -1, 1, 1, .1f), V("3" + wave, -1, -1, .5f, .1f)];
        var amplitudes = V("01.amplitude(a, b, c, d)", 1, 1, .5f, .5f);
        for (var i = 0; i < waves.Length; i++)
        {
            if (ocean) waves[i][2] = amplitudes[i];
            var axis = new Vector2(waves[i][0], waves[i][1]);
            axis = axis.LengthSquared() > 1e-8f ? Vector2.Normalize(axis) : Vector2.UnitX;
            waves[i][0] = axis.X;
            waves[i][1] = axis.Y;
            waves[i][2] = Math.Clamp(waves[i][2], .001f, 100);
        }
        return new(normal, phase, sky, foamA, foamB, ocean,
            V("01.color_low", .017f, .1f, .144f, .5f), V("02.color_high", .15f, .57f, .6f, 1),
            V(ocean ? "12.colorenvironment" : "11.colorenvironment", .22f, .57f, .6f, 1),
            V(ocean ? "10.colorsky" : "02.skycolor", 1, 1, 1, 5),
            V("01.color_waterphase", .017f, .1f, .144f, 20), V("13.midnormalmap_tiling_panning", .3f, .3f, .03f, .03f),
            V("03.waterphasetiling_panning", .01f, .01f, .01f, 0),
            [S("01.opacity", 1), S("04.opacity_power", 1, .001f), S("05.minalpha", 0, 0, 1),
                Math.Max(.001f, 1 - S("13.depthbiasalpha", -100, -100000)) * .01f],
            [S("14.middlenormal_uvdistortion", .01f), S("12.middlenormal_intemsity", 1), S("99.wholenormal_intemsity", 1),
                Math.Max(.001f, 1 - S("03.deepdepthbiasalpha", -100, -100000)) * .01f],
            [S("25.skyrotation", 0, 0, 12), S("26.uv.curvature", 1, .01f), S("pbr_metallic_intensity", 0, 0, 1),
                S("roughness_intensity", .1f, .04f, 1)],
            [S(ocean ? "03.numwave" : "93.numwave", .05f, .001f), S(ocean ? "04.steepness" : "94.steepness", 1.2f),
                S("04.rotation", 1, -100), S("03.distance", 5000, 1, 100000) * .01f],
            [S("02.length", 5, .01f), S("12.length", 4, .01f), S("22.length", 3, .01f), S("32.length", 2, .01f)], waves);
    }
}

public sealed partial class ZoneMapSceneBuilder
{
    private readonly ConcurrentBag<ZoneFluidSurface> _fluids = [];

    private void ReadFluid(string alias, AssetCatalog catalog, LogicalPackageStream logical,
        Dictionary<int, AssetCatalogEntry> byIndex, AssetCatalogEntry component)
    {
        if (component.SerialSize is <= 0 or > 1048576 ||
            !byIndex.TryGetValue(catalog.Exports[component.ExportIndex - 1].OuterIndex, out var owner) ||
            owner.ClassName.ToLowerInvariant() is not ("fluidsurfaceactor" or "fluidsurfaceactormovable") ||
            owner.SerialSize is <= 0 or > 1048576 ||
            LevelProperties.Read(Bytes(logical, owner), catalog.Names, out _) is not { } actor ||
            actor.Object("fluidcomponent") != component.ExportIndex || actor.Bool("bhidden") ||
            LevelProperties.Read(Bytes(logical, component), catalog.Names, out _) is not { } fields ||
            Reference(catalog, fields.Object("fluidmaterial"), alias) is not { } material) return;
        var cube = fields.Objects("pbrenvironmentmapoverrides") is [var reference]
            ? ObjectName(Reference(catalog, reference, alias)) : null;
        if (ZoneFluidSurface.Read(material, cube, ToViewer(ComponentTransform(fields) * ActorMatrix(actor)), fields) is { } surface)
            _fluids.Add(surface);
    }

    private async Task<ZoneWater?> ReadWaterAsync(MaterialValues values, string directory, CancellationToken token)
    {
        bool ocean = values.Chain.Any(p => p.EndsWith("'preset_pandemcl_oceanworld_trn'", StringComparison.OrdinalIgnoreCase));
        if (!ocean && !values.Chain.Any(p => p.EndsWith("'preset_gerstnerwave_pbr_trn_temp'", StringComparison.OrdinalIgnoreCase)))
            return null;
        Task<int> Texture(string name) => values.Textures.TryGetValue(name, out var key)
            ? TextureAsync(key, directory, TextureSize, token) : Task.FromResult(-1);
        return ZoneWater.From(ocean, await Texture("06.midwave.normaltex").ConfigureAwait(false),
            await Texture("02.waterphasetexturemap").ConfigureAwait(false),
            await Texture("00.skytexturemap").ConfigureAwait(false),
            await Texture("13.foam_texture_type1").ConfigureAwait(false),
            await Texture("14.foam_texture_type2").ConfigureAwait(false), values.Scalars, values.Vectors);
    }
}
