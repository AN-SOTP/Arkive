using System.Numerics;
using Arkive.Core.Inspection;
using Arkive.Core.Viewer.Shaders;

namespace Arkive.SmokeTests;

internal static class ZoneSmokeTests
{
    internal static IReadOnlyList<SmokeTestCase> Cases { get; } =
    [
        new("groups zones that load the same levels into one map", TestZoneMapGrouping),
        new("sorts a map's assets into terrain, sky, fog, lighting and other parts", TestZonePartGroups),
        new("saves and reloads which maps use which assets, and rejects a stale index", TestZoneUsageIndex),
        new("recolours material colour parameters the way the Texture Viewer picks colours", TestWorkingCopyTintColours),
        new("recolours material and texture working copies and leaves masks alone", TestWorkingCopyTintMaterial),
        new("reads where a level places a mesh from its lower-case, Lost Ark-style property tags", TestLevelProperties),
        new("keeps mirrored scene tangent signs through the coordinate-system change", TestZoneTangents),
        new("uses the cooked texture colour space for arena surfaces and shared ORM defaults", TestArenaSampling),
        new("decodes and filters the level's directional Lightmass samples", TestLightVolume),
        new("places ambient emitters in metres and excludes scripted or attached actors", TestAmbientEmitter),
        new("resolves raid camera volumes, diagonal booms and default distance in metres", TestZoneCameras),
        new("selects per-component reflection maps only for unambiguous material slots", TestComponentProbe),
        new("selects nearby floor detail within the compressed mip budget", TestTextureBudget),
        new("retains stage and actor lighting when unused channels outnumber the light slots", TestLightSlots),
        new("inherits only non-overridden WorldInfo post-process fields, including colour grading", TestPostOverrides),
        new("bounds water surfaces, normalises wave controls and honours map reflection settings", TestWater),
        new("reads direct Kismet Show and Hide links only when the pins and complete arrays match", TestLayerCommands),
        new("places map meshes in the 3D view's space and reads foliage instances", TestZoneScenePlacement),
        new("splits a large destruction mesh without losing boundary triangles or changing winding", TestRingIndices),
        new("keeps sky domes and glow planes out of the 3D map's solid layer", TestZoneSceneLayers),
        new("reads sidedness only from a decoded opaque arena material", TestArenaSidedness),
        new("keeps separate level material groups with identical short names", TestGroupedFloor),
        new("reads where a placed mesh lies on its level's baked lightmaps", TestZoneSceneLightmaps),
        new("reads a dominant light behind its validated native shadow grid", TestDominantLight),
        new("preserves height fog defaults, explicit zeroes and world height through environment volumes", TestHeightFog),
        new("uses the linked default of a blend volume without enabling transition data", TestBlendVolume),
        new("chooses enabled environments by priority and size", TestEnvironmentChoice),
        new("matches movable lights to the level's authored mesh channels", TestLightingChannels),
        new("cuts landscape visibility masks into shared edges with matching UVs and weights", TestTerrainCutouts),
        new("preserves adjacent landscape coordinates far from the zone origin", TestTerrainCoordinates),
        new("reads directional and painted BG_Base overlays and their active controls", TestSurfaceOverlay),
        new("binds active arena samplers and independent metal controls from the base shader", TestBaseShader),
        new("selects legacy level reflections from active shader parameters", TestZoneReflection),
        new("keeps zone surface masks linear and handles missing or invalid strengths", TestZoneSurface),
        new("resolves map textures and meshes beside same-name redirectors", TestSceneIndex),
        new("zone colours decode byte and linear tags to the same display colour", TestZoneColour),
    ];

    private static void TestBlendVolume()
    {
        var link = new LevelProperty("enviromentvalue", "objectproperty", null, 0, BitConverter.GetBytes(47), 0);
        Assert(ZoneMapSceneBuilder.OwnsEnvironment("EFEnvironmentBlendVolume", 47, [link]) &&
               !ZoneMapSceneBuilder.OwnsEnvironment("efenvironmentblendvolume", 43, [link]) &&
               !ZoneMapSceneBuilder.OwnsEnvironment("efenvironmentblendvolume", 47, []) &&
               !ZoneMapSceneBuilder.OwnsEnvironment("efenvironmentblenddata", 47, [link]) &&
               !ZoneMapSceneBuilder.OwnsEnvironment("efenvironmentinfovolume", 47, [link with { Value = [] }]) &&
               ZoneMapSceneBuilder.OwnsEnvironment("efenvironmentinfovolume", 47, []),
            "volume base settings and transition-only objects were conflated");
        var names = new[] { new UnrealNameEntry(0, "None", 0) };
        var empty = new byte[12];
        empty[0] = 46;
        Assert(ZoneMapSceneBuilder.EnvironmentProperties(empty, names) is { Count: 0 } &&
               ZoneMapSceneBuilder.EnvironmentProperties(empty.AsSpan(1), names) == null,
            "a defaults-only volume must have a complete empty tag list");
        var tag = new LevelProperty("kismetbindname", "strproperty", null, 0, [5,0,0,0,82,97,105,110,0], 0);
        Assert(ZoneMapSceneBuilder.BlendName(tag) == "Rain" &&
            ZoneMapSceneBuilder.BlendName(tag with { Value = [5,0,0,0,82,97,105,110] }) == null &&
            ZoneMapSceneBuilder.BlendName(tag with { Value = [254,255,255,255,82,0,0,0] }) == "R",
            "invalid or truncated blend name");
        static LevelProperty Flag(string key) => new(key, "boolproperty", null, 0, [], 1);
        static LevelProperty Scalar(string key, float value) => new(key, "floatproperty", null, 0, BitConverter.GetBytes(value), 0);
        var fields = ZoneMapSceneBuilder.BlendFields([Flag("ddl_override"), Scalar("ddl_brightness", 3),
            Flag("ehf_override"), Scalar("ehf_fogdensity", .1f), Scalar("ehf_startdistance", 400)],
            [Flag("ehf_blendoverride"), Scalar("ehf_fogdensity", 0), Scalar("ddl_brightness", 2)]);
        var fog = ZoneMapSceneBuilder.ReadHeightFog(null, fields);
        Assert(fog.Density == 0 && fog.Start == 0 && fields.Float("ddl_brightness") == 3 && fields.Bool("ddl_override"),
            "the blend leaked a disabled property or kept the base volume's fog defaults");
    }

    private static void TestComponentProbe()
    {
        static LevelProperty Maps(params int[] ids) => new("pbrenvironmentmapoverrides", "arrayproperty", null, 0,
            BitConverter.GetBytes(ids.Length).Concat(ids.SelectMany(v => BitConverter.GetBytes(v))).ToArray(), 0);
        static LevelProperty Angle(float degrees) => new("pbrenvironmentcubemapangleoverride", "floatproperty",
            null, 0, BitConverter.GetBytes(degrees), 0);
        static string? Resolve(int n) => n == -3 ? "Area.Cube" : null;
        var tint = new LevelProperty("pbrenvironmentcoloroverride", "structproperty", "linearcolor", 0,
            new float[] { .287f, 0, 1.7f, 1 }.SelectMany(v => BitConverter.GetBytes(v)).ToArray(), 0);
        Assert(ZoneProbe.Read([Maps(-3, -3), Angle(450), tint], Resolve) == new ZoneProbe("area.cube", 90, .287f, 0, 1.7f) &&
               ZoneProbe.Read([Maps(-3)], Resolve) == new ZoneProbe("area.cube", 0, 1, 1, 1),
            "local reflection capture lost its linear tint, untagged defaults or rotation");
        Assert(ZoneProbe.Read([Maps(-3, 2)], Resolve) == null && ZoneProbe.Read([Maps(0)], Resolve) == null &&
               ZoneProbe.Read([Maps(-3), Angle(float.NaN)], Resolve) == null && ZoneProbe.Read([], Resolve) == null &&
               ZoneProbe.Read([Maps(-3) with { Value = [1, 0, 0, 0] }], Resolve) == null,
            "mixed, invalid or missing component probes should inherit the level");
    }

    private static void TestGroupedFloor()
    {
        var baseFloor = new Arkive.Core.Assets.AssetCatalogEntry(1, "floor", "encoded.mat.floor",
            "materialinstanceconstant", default, 0, 0);
        var later = baseFloor with { ExportIndex = 2, ObjectPath = "encoded.transition_after.floor" };
        var alias = "level.Transition_After.floor";
        Assert(ZoneMapSceneBuilder.ShortKey(alias) == "level.floor" &&
               ZoneMapSceneBuilder.ShortKey("level.floor") == "level.floor" &&
               ZoneMapSceneBuilder.GroupedInstance(alias, [baseFloor, later]) == later &&
               ZoneMapSceneBuilder.GroupedInstance(alias, [baseFloor]) == null &&
               ZoneMapSceneBuilder.GroupedInstance(alias, [later, later]) == null,
            "a replacement floor inherited the wrong material from a same-name group");
    }

    private static void TestTerrainCoordinates()
    {
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        var uv = new Vector2(-480.5f, 286.75f);
        var range = ZoneMapSceneBuilder.WriteTerrainUvs(writer, [uv, uv + new Vector2(.125f, .125f)]);
        var data = buffer.ToArray();
        Assert(range.Offset == 0 && range.Count == 2 && data.Length == 16 &&
            BitConverter.ToSingle(data, 8) - BitConverter.ToSingle(data, 0) == .125f &&
            BitConverter.ToSingle(data, 12) - BitConverter.ToSingle(data, 4) == .125f,
            "landscape UVs collapsed across adjacent quads");
    }

    private static void TestSurfaceOverlay()
    {
        var program = new ShaderMaterialExpressions(
            [new UniformVectorParameter("overlay_color", [1, 1, 1, 1]),
             new UniformVectorParameter("overlay_direction", [0, 0, 1, 1])],
            [new UniformScalarParameter("overlay_sharpeness", .75f),
             new UniformScalarParameter("overlay_amount", .5f),
             new UniformScalarParameter("overlay_brightness", 1),
             new UniformScalarParameter("roughness_intensity", 0)],
            [new UniformTexture("texture_overlay_diffuse", 2), new UniformTexture("texture_overlay_normal", 3)]);
        var shader = ZoneBaseShader.Read("BG_Base_PBR_OPA", program) with { OnSwitches = ["00112233"] };
        var s = new Dictionary<string, float> { ["overlay_amount"] = .4f, ["overlay_brightness"] = 2,
            ["uv_tiling"] = 9, ["diffuse_saturation"] = 0, ["overlay_tiling"] = 400 };
        var v = new Dictionary<string, Vector4> { ["overlay_color"] = new(.5f, .25f, .75f, 1),
            ["overlay_direction"] = new(0, 2, .75f, 1) };
        shader.ApplyScalars(s);
        Assert(!s.ContainsKey("uv_tiling") && !s.ContainsKey("diffuse_saturation") && s["roughness_intensity"] == 0,
            "Ignored a compiled default or kept an inactive MIC value.");
        var layer = shader.Overlay(7, 8, s, v, "00112233");
        Assert(layer is { Painted: false, Inverted: true, Sharpness: .75f, Normal: 8, Tiling: 1,
                Tint: [1, .5f, 1.5f], Direction: [0, .75f, 1] } && Math.Abs(layer.Bias + .2f) < 1e-5f,
            "Direction, tint, active sampler, bias or invert switch was lost.");
        var painted = ZoneBaseShader.Read("BG_Base_MSK", program with
        {
            Scalars = [new UniformScalarParameter("overlay_sharpeness", .5f)], Textures = [program.Textures[0]]
        });
        s["overlay_sharpeness"] = 1;
        Assert(painted.Overlay(7, 8, s, v, null) is { Normal: -1, Painted: true, Inverted: false, Sharpness: .99f } &&
            shader.Overlay(-1, 8, s, v, null) == null, "Disabled or missing overlay inputs were used.");
    }

    private static void TestArenaSidedness()
    {
        // Kazeros' throne panels inherit BG_Base_PBR_OPA. Its lighting mask
        // is present even though the TwoSided flag is omitted.
        LevelProperty graph = new("expressions", "arrayproperty", null, 0, [0, 0, 0, 0], 0);
        LevelProperty lighting = new("twosidedlightingmask", "structproperty", null, 0, [], 0);
        LevelProperty flag = new("twosided", "boolproperty", null, 0, [], 1);
        LevelProperty blend = new("blendmode", "byteproperty", null, 0, [], 0);
        Assert(ZoneMapSceneBuilder.SingleSidedOpaque([graph, lighting]) &&
            ZoneMapSceneBuilder.SingleSidedOpaque([graph, flag with { BoolValue = 0 }]),
            "Lost the default single-sided material or confused it with its lighting mask");
        Assert(!ZoneMapSceneBuilder.SingleSidedOpaque(null) && !ZoneMapSceneBuilder.SingleSidedOpaque([lighting]) &&
            !ZoneMapSceneBuilder.SingleSidedOpaque([graph, flag]) && !ZoneMapSceneBuilder.SingleSidedOpaque([graph, blend]) &&
            !ZoneMapSceneBuilder.SingleSidedOpaque([graph, flag with { Type = "byteproperty", BoolValue = 0 }]),
            "Culled an unknown, two-sided or blended surface");
    }

    private static void TestBaseShader()
    {
        var intensity = new UniformScalarParameter("metalarea_roughness_intensity", 1);
        var mask = new UniformScalarParameter("metallicmask_diffuse_brightness", 1);
        var saturation = new UniformScalarParameter("metallicmask_diffuse_saturation", 1);
        var light = new UniformScalarParameter("metallic_brightness", 1);
        var program = new ShaderMaterialExpressions([], [new UniformClamp(intensity, new UniformConstant([0]),
            new UniformConstant([100])), mask, new UniformMath(1, new UniformConstant([1]), saturation), light],
            [new UniformTexture("texture_diffuse", 0), new UniformTexture("texture_orm", 1)]);
        var layout = ZoneBaseShader.Read("BG_Base_PBR_MSK", program);
        var samplers = new Dictionary<string, string> { ["texture_diffuse"] = "local", ["texture_reflection"] = "unused" };
        layout.Bind(samplers, new Dictionary<string, string> { ["texture_diffuse"] = "default", ["texture_orm"] = "packed" });
        Assert(layout.Masked && samplers.Count == 2 && samplers["texture_diffuse"] == "local" &&
            samplers["texture_orm"] == "packed", "base sampler replaced an override or used a disabled switch");
        var values = new Dictionary<string, float> { [light.Name] = 1.25f, [mask.Name] = 7, [saturation.Name] = .4f };
        Assert(layout.Surface(values) is { MetalBrightness: 1.25f, MaskBrightness: 7, MaskSaturation: .4f, MetalRoughness: true },
            "metal area brightness must be independent of the mask");
        Assert(ZoneBaseShader.Read("BG_Base_PBR_OPA", program with { Scalars = [light] }).Surface(values)
            is { MaskBrightness: null, MetalRoughness: false, MaskSaturation: 1 }, "stale overrides affected an inactive branch");
        Assert(ZoneBaseShader.Read("BG_Base_OPA", program).Surface(values) == null, "changed legacy lighting");
        var before = ZoneBaseShader.Read("Preset_PBR_Transition_MSK", program);
        var after = ZoneBaseShader.Read("Preset_PBR_Transition_TRN", program);
        Assert(ZoneBaseShader.Supported(before.Name) && before.Masked && before.Pbr && !before.Translucent &&
            ZoneBaseShader.Supported(after.Name) && !after.Masked && after.Pbr && after.Translucent,
            "transition endpoint failed to use the cooked base shader");
        var falloff = new UniformScalarParameter("opacity_falloff", .8f);
        var glass = ZoneBaseShader.Read("BG_Base_PBR_TRN", program with { Scalars = [falloff, light] });
        Assert(ZoneBaseShader.Supported(glass.Name) && !glass.Masked && glass.Translucent &&
            glass.Surface(values) is { MetalBrightness: 1.25f } && glass.OpacityFalloff(values) == .8f,
            "the translucent shader lost its PBR path or cooked falloff");
        values[falloff.Name] = .25f;
        Assert(glass.OpacityFalloff(values) == .25f && layout.OpacityFalloff(values) == 0 &&
            ZoneBaseShader.Read("BG_Base_TRN", program).OpacityFalloff(values) == 0,
            "opacity falloff must be active on the selected permutation");
    }

    private static void TestZoneReflection()
    {
        var intensity = new UniformScalarParameter("reflection_intensity", 1);
        var tiling = new UniformScalarParameter("reflection_tiling", 1);
        var program = new ShaderMaterialExpressions([], [intensity, tiling], [new UniformTexture("texture_reflection", 0)]);
        Assert(ZoneReflection.WorldProjection(program) == true &&
            ZoneReflection.WorldProjection(program with { Scalars = [intensity] }) == false &&
            ZoneReflection.WorldProjection(program with { Textures = [] }) == null, "unused or missing reflection texture");
        var inputs = new Dictionary<string, float> { ["reflection_intensity"] = 4, ["reflection_tiling"] = 6, ["reflection_contrast"] = .125f };
        var colours = new Dictionary<string, Vector4> { ["reflection_color"] = new(1, .8f, .7f, 1) };
        Assert(ZoneReflection.From(1, true, inputs, colours) is
            { WorldAligned: true, Tiling: 6, Strength: 4, Tint: [1, .8f, .7f], Contrast: .125f }, "reflection values");
        inputs["reflection_intensity"] = 0;
        Assert(ZoneReflection.From(1, true, inputs, colours) == null && ZoneReflection.From(-1, true, inputs, colours) == null,
            "unavailable or disabled reflection");
    }

    private static void TestZoneColour()
    {
        LevelProperty bytes = new("tint", "structproperty", "color", 0, [0, 128, 255, 255], 0);
        LevelProperty linear = new("tint", "structproperty", "linearcolor", 0,
            [.. BitConverter.GetBytes(1f), .. BitConverter.GetBytes(.2158605f), .. BitConverter.GetBytes(0f), .. BitConverter.GetBytes(1f)], 0);
        var a = ZoneMapSceneBuilder.Colour([bytes], "tint");
        var b = ZoneMapSceneBuilder.Colour([linear], "tint");
        Assert(a is { X: 1, Z: 0 } && b.HasValue && System.Numerics.Vector3.Distance(a.Value, b.Value) < .0001f,
            "environment colour was gamma corrected twice");
        BitConverter.GetBytes(float.NaN).CopyTo(linear.Value, 0);
        Assert(ZoneMapSceneBuilder.Colour([linear], "tint") == null, "invalid environment hue");
    }

    private static void TestSceneIndex()
    {
        IndexedAsset redirect = new(1, AssetKind.Object, "objectredirector", "floor", 16, 0);
        IndexedAsset texture = new(2, AssetKind.Texture, "Texture2D", "floor", 256, 16);
        IndexedAsset mesh = new(3, AssetKind.StaticMesh, "StaticMesh", "floor", 1024, 272);
        foreach (var assets in new[] { new[] { redirect, texture, mesh }, new[] { texture, mesh, redirect } })
        {
            var index = PackageIndexStore.IndexSceneAssets([new("", "", "arena", 0, 0, default, assets, null)]);
            Assert(index["arena.floor"].Asset == texture &&
                   index["arena.floor" + ZoneMapSceneBuilder.StaticMeshSuffix].Asset == mesh,
                "a redirector shadowed a renderable asset");
        }
    }

    private static void TestZoneSurface()
    {
        Assert(ZoneMapSceneBuilder.HasSurfaceOverride(["level.bg_rock_mi"]) &&
            !ZoneMapSceneBuilder.HasSurfaceOverride(["lv_navimesh.lv_common_mesh_trans_mi"]) &&
            !ZoneMapSceneBuilder.HasSurfaceOverride(["fx_01.light_tr"]) &&
            !ZoneMapSceneBuilder.HasSurfaceOverride([null]) && !ZoneMapSceneBuilder.HasSurfaceOverride([]),
            "collision helpers and surfaced platforms were not distinguished");
        var tile = new ZoneSceneMaterial("tile", 3, [], -1, [], 1, false, [])
            { Normal = 8, Surface = ZoneSurface.From(-1, 4, new Dictionary<string, float>()) };
        var overlay = new ZoneSceneMaterial("specialresource.shadow_mi", -1, [], -1, [], 1, false, []);
        Assert(ZoneMapSceneBuilder.IsUnboundEffect(overlay) &&
            ZoneMapSceneBuilder.IsUnboundEffect(overlay with { Key = "level.lv_att_riese_sandswirl_nonparticle_02_mi_04" }) &&
            !ZoneMapSceneBuilder.IsUnboundEffect(overlay with { Key = "level.shadow_mi" }) &&
            !ZoneMapSceneBuilder.IsUnboundEffect(overlay with { OpacityMap = 0 }) &&
            !ZoneMapSceneBuilder.IsUnboundEffect(overlay with { Diffuse = 7 }),
            "unbound overlays occlude the floor or suppress a textured surface");
        var known = tile with { Surface = tile.Surface with { Orm = 15, Reflection = .3f } };
        var tiles = new List<ZoneSceneMaterial> { tile, known, tile with { Normal = 2 }, tile with { Translucent = true } };
        ZoneMapSceneBuilder.RecoverSurfaceMaps(tiles);
        Assert(tiles[0].Surface is { Orm: 15, Reflection: 1 } && tiles[2].Surface?.Orm == -1 &&
               tiles[3].Surface?.Orm == -1, "surface recovery crossed material inputs or replaced scalar settings");
        tiles.Add(tile);
        tiles.Add(known with { Surface = known.Surface with { Orm = 16 } });
        ZoneMapSceneBuilder.RecoverSurfaceMaps(tiles);
        Assert(tiles[^2].Surface?.Orm == -1, "ambiguous packed surface map was guessed");
        Assert(ZoneMapSceneBuilder.PairedDiffuse("a.tile_n_ksr") == "a.tile_d_ksr" &&
               ZoneMapSceneBuilder.PairedDiffuse("a.tile_n") == "a.tile_d" &&
               ZoneMapSceneBuilder.PairedDiffuse("a_n_b.tile_normal") == null, "wrong normal map sibling");
        var surface = ZoneSurface.From(4, 6, new Dictionary<string, float>
        {
            ["metallic_intensity"] = 0, ["ao_power"] = float.NaN, ["roughness_intensity"] = .535f,
            ["detail_normal_tiling"] = 160, ["specular_pbr_intensity"] = 4, ["metallic_power"] = .05f,
        });
        Assert(surface is { Orm: 4, DetailNormal: 6, Occlusion: 1, OcclusionPower: 1, Roughness: .535f, Metalness: 0,
            DetailTiling: 160, Specular: 1, MetalnessPower: .05f }, "zone material lost an override or used an invalid default");
        var masked = ZoneSurface.From(2, -1, new Dictionary<string, float>
        {
            ["metallic_brightness"] = 2, ["metallicmask_diffuse_brightness"] = .125f,
            ["metalarea_roughness_intensity"] = .35f, ["reflection_intensity"] = float.PositiveInfinity,
            ["reflection_contrast"] = .6f, ["diffuse_brightness"] = .035f
        }, new System.Numerics.Vector3(.2f, 1, .8f), new System.Numerics.Vector3(.6f, .8f, 1));
        Assert(masked is { ReflectionTint: [.6f, .8f, 1], ReflectionContrast: .6f, DiffuseBrightness: .035f } &&
            surface is { ReflectionTint: [1, 1, 1], ReflectionContrast: 1 }, "lost arena reflection controls");
        Assert(masked is { MetalTint: [.2f, 1, .8f], MetalBrightness: .25f, MetalRoughness: .35f, Reflection: 1 }
            && surface.MetalTint is [1, 1, 1], "metallic masks changed the base surface or discarded the authored tint");
    }

    private static void TestDominantLight()
    {
        var names = new[] { "none", "dominantlightshadowinfo", "structproperty", "dominantshadowinfo",
            "shadowmapsizex", "shadowmapsizey", "intproperty", "brightness", "floatproperty" }
            .Select((name, index) => new UnrealNameEntry(index, name, 0)).ToArray();
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        void Name(int index) => writer.Write((long)index);
        void Tag(int key, int type, int size)
        {
            Name(key);
            Name(type);
            writer.Write(size);
            writer.Write(0);
        }
        writer.Write(255);
        writer.Write(new byte[255 * 2 + 8]); // beyond the general level-property probe
        Tag(1, 2, 80);
        Name(3);
        foreach (var (key, value) in new[] { (4, 15), (5, 17) })
        {
            Tag(key, 6, 4);
            Name(0);
            writer.Write(value);
        }
        Name(0);
        Tag(7, 8, 4);
        writer.Write(2.75f);
        Name(0);
        var bytes = buffer.ToArray();
        Assert(ZoneMapSceneBuilder.DominantProperties(bytes, names)?.Float("brightness") == 2.75f, "missed key light after depth grid");
        bytes[12 + 510 + 32 + 32] = 14;
        Assert(ZoneMapSceneBuilder.DominantProperties(bytes, names) == null, "accepted wrong shadow-map dimensions");
        Assert(ZoneMapSceneBuilder.DominantProperties(bytes.AsSpan(0, 400), names) == null, "accepted truncated depth data");
        BitConverter.TryWriteBytes(bytes, int.MaxValue);
        Assert(ZoneMapSceneBuilder.DominantProperties(bytes, names) == null, "accepted oversized depth data");
        Assert(ZoneMapSceneBuilder.DominantProperties(bytes.AsSpan(510, bytes.Length - 510), names)?.Float("brightness") == 2.75f,
            "did not handle a movable light without a baked depth map");
    }

    private static void TestZoneTangents()
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(0);
        var range = ZoneMapSceneBuilder.WriteTangents(writer, [new(1, 0, 0, 1), new(0, 0, -1, -1)]);
        Assert(range.Offset == 4 && range.Count == 2 &&
            stream.ToArray().AsSpan(4).SequenceEqual(new byte[] { 127, 0, 0, 129, 0, 0, 129, 127 }),
            "A unit tangent or its bitangent sign changed while packing scene geometry.");
    }

    private static void TestArenaSampling()
    {
        static TexturePropertyEvidence Tag(string key, string value, long? number = null) =>
            new(0, 0, key, number == null ? "ByteProperty" : "BoolProperty", 0, 0, null, 0, 0, value, number, "");
        var bc1 = Tag("format", "PF_DXT1");
        Assert(ZoneSceneTexture.ReadSrgb(4, [bc1]) == true &&
               ZoneSceneTexture.ReadSrgb(4, [Tag("SRGB", "False", 0), bc1]) == false &&
               ZoneSceneTexture.ReadSrgb(4, [Tag("compressionSettings", "TC_NormalmapAlpha")]) == false &&
               ZoneSceneTexture.ReadSrgb(0, [Tag("Format", "pf_bc5"), Tag("SRGB", "True", 1)]) == false &&
               ZoneSceneTexture.ReadSrgb(null, []) == null, "Texture colour space changed or lost its fallback.");
    }

    private static void TestLightVolume()
    {
        // Synthetic level tail with a two metre surface sample and a coarse
        // four metre sample at the same point, in native Unreal centimetres.
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(42);
        writer.Write(1);
        foreach (float bound in new[] { -500f, -500, -500, 500, 500, 500 }) writer.Write(bound);
        writer.Write((byte)1);
        writer.Write(0f);
        writer.Write(2);
        foreach (float radius in new[] { 200f, 400f })
        {
            writer.Write(100f); writer.Write(-200f); writer.Write(150f); writer.Write(radius);
            writer.Write(new byte[] { 0, 128, 0, 128 }); // Up in engine space.
            writer.Write(new byte[] { 0, 255, 0, 128 });
            writer.Write(0);
            writer.Write(radius == 200 ? new byte[] { 0, 0, 255, 128 } : new byte[] { 255, 0, 0, 129 });
            writer.Write((byte)0);
        }
        writer.Write(new byte[73]);
        var level = stream.ToArray();
        var records = ZoneLightVolume.Read(level) ?? throw new Exception("Valid Lightmass sample array was not found.");
        var point = new Vector3(1, 1.5f, -2);
        var rotation = Matrix4x4.CreateRotationY(.7f);
        var c = new Vector4[ZoneLightVolume.Coefficients];
        Assert(ZoneLightVolume.Sample(records, point, rotation, c) &&
            Vector4.Distance(c[0], new(.8f, .25f, .4f, 0)) < .00001f && c[2].Y == .5f,
            "The surface sample must carry four times the weight, BGRE must retain HDR and Unreal Z must be up.");
        var up = c[0] + c[2] + c[5];
        var tile = ZoneLightVolume.Tile(records, new(1, 0, -2), rotation, default)!;
        int size = ZoneLightVolume.Side * ZoneLightVolume.Side;
        Assert(tile.Length == size * ZoneLightVolume.Planes &&
            Vector4.Distance(tile[^((size+1)/2)], up + Vector4.UnitW) < .00001f &&
            tile[0] == Vector4.Zero, "The irradiance tile must preserve the upward lobe and blank uncovered cells.");
        Assert(!ZoneLightVolume.Sample(records, point + 4 * Vector3.UnitY, rotation, c) && c.All(v => v == default),
            "Sample spheres must not leak beyond their radius.");
        level[^1] = 1;
        Assert(ZoneLightVolume.Read(level) == null, "Unknown level suffix must not be scanned as lighting.");
        level[^1] = 0;
        BitConverter.GetBytes(float.NaN).CopyTo(level, 41 + 12);
        Assert(ZoneLightVolume.Read(level) == null && ZoneLightVolume.Read(level.AsSpan(0, 15)) == null,
            "Non-finite radii or incomplete data must not reach the shader.");
    }

    private static void TestAmbientEmitter()
    {
        static LevelProperty Location(string name, int x, int y, int z) => new(name, "structproperty", "vector", 0,
            new[] { (float)x, y, z }.SelectMany(BitConverter.GetBytes).ToArray(), 0);
        LevelProperty[] actor = [Location("location", 300, 500, -200),
            new("drawscale", "floatproperty", null, 0, BitConverter.GetBytes(.2f), 0)];
        LevelProperty[] component = [Location("translation", 100, 0, 0),
            new("cachedmaxdrawdistance", "floatproperty", null, 0, BitConverter.GetBytes(8000f), 0)];
        var mist = ZoneMapSceneBuilder.PlaceEmitter("fx.mist", actor, component, []);
        Assert(mist != null && mist.MaxDistance == 80 && Vector3.Distance(mist.Position, new(3.2f, -2, 5)) < .001f &&
            MathF.Abs(mist.Transform[0] - .002f) < .00001f, "actor scale, emitter offset or view distance was lost");
        Assert(ZoneMapSceneBuilder.PlaceEmitter("fx.mist", actor,
            [.. component, new("bautoactivate", "boolproperty", null, 0, [], 0)], []) == null &&
            ZoneMapSceneBuilder.PlaceEmitter("fx.mist", [.. actor, new("base", "objectproperty", null, 0,
                BitConverter.GetBytes(12), 0)], component, []) == null, "scripted or attached particle was made permanent");
    }

    private static void TestTextureBudget()
    {
        static ZoneSceneTexture Image(string key, string format = "ATI2") =>
            new(key, "", format, 2048, 1024, [0, 0, 0]) { PreviewLimit = 512 };
        ZoneSceneTexture[] images = [Image("B"), Image("A"), Image("sky"), Image("tiny") with { PreviewLimit = 0 }];
        const int full = 2048 * 1024, middle = 1024 * 512;
        Assert(ZoneTextureDetail.FirstMips(images, [2, 1, 500, 0], full + middle).SequenceEqual([2, 0, 2, 0]) &&
            ZoneTextureDetail.FirstMips(images, [1, 1, 500, 0], full + middle).SequenceEqual([2, 0, 2, 0]) &&
            ZoneTextureDetail.FirstMips(images, [1, 2, 500, 0], middle).SequenceEqual([1, 2, 2, 0]) &&
            ZoneTextureDetail.FirstMips(images, [1, 2, 500, 0], 0).SequenceEqual([2, 2, 2, 0]),
            "mip admission lost proximity, stable tie-break, smaller level or budget");
        Assert(ZoneTextureDetail.FirstMips([Image("stone", "DXT1")], [0], (full + middle) / 2)[0] == 0 &&
            ZoneTextureDetail.FloorTexture("rad.BG_Rad_Corvuth_Floor07_n") &&
            !ZoneTextureDetail.FloorTexture("bg_floor_set.skydome_d"), "texture role or block size");
    }

    private static void TestLightSlots()
    {
        var unused = new ZoneSceneLight([0,1,0], [0,-1,0], [1,1,1], .3f, 0, 2, 0, 0, 131072);
        var actor = unused with { Channels = 6, Position = [1000,0,0] };
        var rim = unused with { Channels = 8192, Radius = 95, InnerCone = 6.25f, OuterCone = 50, Position = [0,36,0], Brightness = 1.9f };
        var wrongWay = rim with { Direction = [0,1,0], Position = [0,6,0] };
        var edge = rim with { Channels = 7, Radius = 17, Position = [0,16,0], Brightness = .75f };
        var lights = Enumerable.Repeat(unused, 32).Concat([wrongWay, edge, actor, rim]).ToArray();
        Assert(ZoneSceneLight.ForView(lights, Vector3.Zero, 8195, 3).SequenceEqual([actor, rim, edge]) &&
            ZoneSceneLight.ForView(lights, Vector3.Zero, 1, 3).SequenceEqual([actor, edge]),
            "unused directionals or a spotlight facing away displaced a light on the platform");
    }

    private static void TestPostOverrides()
    {
        static LevelProperty Float(string name, float value) => new(name, "floatproperty", null, 0, BitConverter.GetBytes(value), 0);
        static LevelProperty Override(string field, byte value) => new("boverride_" + field, "boolproperty", null, 0, [], value);
        LevelProperty[] world = [Float("bloom_scale", 1.1f), Float("bloom_threshold", .5f),
            Float("scene_tonemapperscale", .9f), Float("scene_desaturation", .1f), Float("ambientocclusion_occlusionpower", .8f)];
        var volume = ZoneMapSceneBuilder.VolumePostSettings(world, [
            Override("bloom_threshold", 0), Float("bloom_threshold", 10), Override("scene_desaturation", 0),
            Float("bloom_scale", .25f), Override("ambientocclusion_occlusionpower", 1)]);
        Assert(volume.Float("bloom_scale") == .25f && volume.Float("bloom_threshold") == .5f &&
            volume.Float("scene_desaturation") == .1f && volume.Float("scene_tonemapperscale") == .9f &&
            volume.Find("ambientocclusion_occlusionpower") == null, "stale disabled property or explicit reset kept");
        Assert(!ZoneMapSceneBuilder.OverridesPostSetting([], "colorgrading_lookuptable") &&
            ZoneMapSceneBuilder.OverridesPostSetting([Override("scene_colorgradinglut", 1)], "colorgrading_lookuptable") &&
            ZoneMapSceneBuilder.OverridesPostSetting([], "scene_shadows") &&
            !ZoneMapSceneBuilder.OverridesPostSetting([Override("enablebloom", 0)], "benablebloom") &&
            ReferenceEquals(world, ZoneMapSceneBuilder.VolumePostSettings(world, null)), "UE3 override flag defaults");
    }

    private static void TestWater()
    {
        static LevelProperty Float(string name, float value) => new(name, "floatproperty", null, 0, BitConverter.GetBytes(value), 0);
        static LevelProperty Flag(string name) => new(name, "boolproperty", null, 0, [], 1);
        LevelProperty[] valid = [Float("fluidwidth", 600), Float("fluidheight", 1200), Float("gridspacing", 17),
            Float("fluidheightscale", .015f), new("translucencysortpriority", "intproperty", null, 0, BitConverter.GetBytes(-1), 0)];
        var world = Matrix4x4.CreateScale(2, 1, 3) * Matrix4x4.CreateRotationY(MathF.PI / 2) *
            Matrix4x4.CreateTranslation(100, 2, -300);
        var sheet = ZoneFluidSurface.Read("tar", "mirror", world, valid);
        Assert(sheet is { Priority: -1, HeightScale: .015f, Cubemap: "mirror" } &&
            MathF.Abs(sheet.GridSpacing - .17f) < 1e-5f && sheet.Near(new(117, 2, -305), 0) && !sheet.Near(new(119, 2, -300), 0) &&
            !sheet.Near(new(100, 2, -307), 0) && sheet.Near(new(100, 2, -307), 2) &&
            !sheet.Near(new(100, 3, -300), .5f), "liquid coverage ignored transform, slope or height");
        Assert(ZoneFluidSurface.Read("tar", null, world, [..valid, Flag("bhiddeningame")]) == null &&
            ZoneFluidSurface.Read("tar", null, world, [Float("fluidwidth", float.NaN), Float("fluidheight", 200)]) == null &&
            ZoneFluidSurface.Read("tar", null, Matrix4x4.CreateScale(0, 1, 1), valid) == null &&
            ZoneFluidSurface.Read("", null, world, valid) == null, "invisible or malformed fluid was submitted");
        var controls = ZoneWater.From(false, 0, 1, 2, -1, -1, new Dictionary<string,float> {
            ["01.opacity"] = .5f, ["03.deepdepthbiasalpha"] = -60, ["13.depthbiasalpha"] = -100,
            ["02.length"] = float.PositiveInfinity, ["93.numwave"] = 0 },
            new Dictionary<string, Vector4> { ["01.direct(x, y) amplitude(z) speed(a)"] = new(0, -3, 2, .05f) });
        Assert(controls.Waves[0] is [0, -1, 2, .05f] && controls.Lengths[0] == 5 && controls.Shape[0] > 0 &&
            MathF.Abs(controls.Distortion[3] - .61f) < 1e-5f && MathF.Abs(controls.Fade[3] - 1.01f) < 1e-5f,
            "wave axis, deep or shallow depth bias lost");
        var ocean = ZoneWater.From(true, -1, -1, -1, 0, 1, new Dictionary<string, float>(),
            new Dictionary<string, Vector4> { ["01.amplitude(a, b, c, d)"] = new(8, 3, 7, 4) });
        Assert(ocean.Waves.Select(w => w[2]).SequenceEqual([8f, 3, 7, 4]), "ocean uses the separate amplitude vector");

        LevelProperty[] options = [Float("ssrmaxroughness", .7f), Float("ssrquality", 60), Float("ssrintensity", 70)];
        Assert(ZoneReflections.Read(options) == null &&
            ZoneReflections.Read([Flag("benablessr"), Flag("benablessrfilter"), ..options]) is
                { Quality: 60, Filter: true, Intensity: .7f, RoughnessLimit: .7f } &&
            ZoneReflections.Read([Flag("benablessr"), Float("ssrquality", 0)]) == null &&
            ZoneReflections.Read([Flag("benablessr"), Float("ssrintensity", float.NaN)]) == null &&
            ZoneReflections.Read([Flag("benablessr"), Float("ssrintensity", 200)]) is { Intensity: 1, Filter: false },
            "unrequested, disabled or unsafe reflection configuration");
    }

    private static void TestHeightFog()
    {
        static LevelProperty Float(string name, float value) => new(name, "floatproperty", null, 0, BitConverter.GetBytes(value), 0);
        LevelProperty[] map = [Float("oppositelightbrightness", .3f), Float("fogheight", -2500), Float("fogdensity", .1f)];
        var fog = ZoneMapSceneBuilder.ReadHeightFog(map, [
            new("ehf_override", "boolproperty", null, 0, [], 1), Float("ehf_fogdensity", 5),
            Float("ehf_startdistance", 2200), Float("ehf_lightinscatteringbrightness", 0)]);
        Assert(fog is { OppositeBrightness: .2f, Angle: 45, Brightness: 0, Density: 5, Start: 22, Height: -25 } &&
            fog.Opposite == new Vector3(177, 208, 255) / 255, "incomplete override ignored the SDK's defaults");
        var inherited = ZoneMapSceneBuilder.ReadHeightFog(map, [Float("ehf_fogdensity", 20)]);
        Assert(inherited is { Density: .1f, OppositeBrightness: .3f } &&
            ZoneMapSceneBuilder.ReadHeightFog(null).Density == 0 &&
            ZoneMapSceneBuilder.ReadHeightFog([]).Density == .02f, "absent, default and inherited fog were conflated");
    }

    private static void TestEnvironmentChoice()
    {
        static ZoneSceneEnvironment Volume(float size) => new("test", [0,0,0], [-size,-size,-size], [size,size,size],
            [0,-1,0], [1,1,1], 1, [1,1,1], [0,0,0], 0, 0, 0, 1, null, [0,0,0], [1,1,1], [1,1,1], 0);
        ZoneSceneEnvironment[] choices = [Volume(100), Volume(1) with { Enabled = false }, Volume(5), Volume(4)];
        Assert(ZoneMapSceneBuilder.LightingAt(choices, Vector3.Zero) == 3, "disabled or larger volume selected");
        choices[1] = choices[1] with { Switches = [new("env_on", true), new("env_off", false),
            new("ambiguous", true), new("ambiguous", false)] };
        Assert(ZoneMapSceneBuilder.LightingAt(choices, Vector3.Zero, "env_on") == 1 &&
            ZoneMapSceneBuilder.LightingAt(choices, new(3, 0, 0), "env_on") == 3 &&
            ZoneMapSceneBuilder.LightingAt(choices, Vector3.Zero, "ambiguous") == 3 &&
            ZoneMapSceneBuilder.LightingAt(choices, Vector3.Zero, "env_off") == 3 &&
            ZoneMapSceneBuilder.LightingAt(choices, Vector3.Zero) == 3, "Kismet altered the wrong environment or leaked across stages.");
        choices[2] = choices[2] with { Priority = 1 };
        Assert(ZoneMapSceneBuilder.LightingAt(choices, Vector3.Zero) == 2 &&
            ZoneMapSceneBuilder.LightingAt(choices, Vector3.UnitX * 20) == 0, "ignored priority or used a distant volume");
        choices[1] = choices[1] with { Blend = "Rain" };
        Assert(ZoneMapSceneBuilder.LightingAt(choices, Vector3.Zero, blend: "rain") == 1 &&
            ZoneMapSceneBuilder.LightingAt(choices, Vector3.Zero, blend: "Thunder") == 2 &&
            ZoneMapSceneBuilder.LightingAt(choices, Vector3.Zero, "env_on") == 2 &&
            ZoneMapSceneBuilder.LightingAt(choices, Vector3.UnitX * 3, blend: "Rain") == 2,
            "a blend was activated by an unrelated event or outside its area");
    }

    private static void TestLightingChannels()
    {
        static LevelProperty Flag(string name, byte value = 1) => new(name, "boolproperty", null, 0, [], value);
        var light = ZoneMapSceneBuilder.ChannelMask([Flag("static", 0), Flag("dynamic", 0),
            Flag("compositedynamic", 0), Flag("cinematic_3")], 7);
        var floor = ZoneMapSceneBuilder.ChannelMask([Flag("dynamic"), Flag("cinematic_3")], 0);
        var other = ZoneMapSceneBuilder.ChannelMask([Flag("cinematic_10"), Flag("gameplay_3"), Flag("gameplay_4")], 1);
        Assert((light & floor) != 0 && (light & other) == 0 && (light & 7) == 0, "a cinematic light crossed channels");
        Assert(ZoneMapSceneBuilder.ChannelMask([Flag("cinematic_99"), Flag("unknown")], 1) == 1,
            "an unknown channel changed the default");
    }

    private static void TestLevelProperties()
    {
        UnrealNameEntry[] names = new[] { "none", "location", "structproperty", "vector", "staticmesh", "objectproperty", "visibilityid",
            "intproperty", "materials", "arrayproperty", "hiddengame", "boolproperty", "layername", "nameproperty", "layer01" }
            .Select((name, index) => new UnrealNameEntry(index, name, 0)).ToArray();
        var bytes = new List<byte> { 0xEC, 0xFF, 0xFF, 0xFF, 0x09 };  // an odd-length header before the tags
        void Name(int index) { bytes.AddRange(BitConverter.GetBytes(index)); bytes.AddRange(BitConverter.GetBytes(0)); }
        void Int(int value) => bytes.AddRange(BitConverter.GetBytes(value));
        void Tag(int name, int type, int size) { Name(name); Name(type); Int(size); Int(0); }
        Tag(1, 2, 12); Name(3); bytes.AddRange(BitConverter.GetBytes(150f)); bytes.AddRange(BitConverter.GetBytes(-20f)); bytes.AddRange(BitConverter.GetBytes(4.5f));
        Tag(4, 5, 4); Int(-7);
        Tag(6, 7, 4); Name(0); Int(183);  // Lost Ark's IntProperty tag carries one extra name
        Tag(8, 9, 12); Int(2); Int(-3); Int(0);
        Tag(10, 11, 0); bytes.Add(1);
        Name(0);
        var properties = LevelProperties.Read(bytes.ToArray(), names, out var end);
        Assert(properties is not null && end == bytes.Count, $"the property tags were not read to their end ({end} of {bytes.Count})");
        properties ??= [];
        Assert(properties.Vector("location") == new System.Numerics.Vector3(150, -20, 4.5f) && properties.Object("staticmesh") == -7 &&
               properties.Int("visibilityid") == 183 && properties.Objects("materials").SequenceEqual([-3, 0]) && properties.Bool("hiddengame"),
            "a level object's location, mesh, ids, materials or flags were misread");
        var element = new List<byte>();
        bytes = element;
        Tag(12, 13, 8); Name(14); Name(0);
        var array = new List<byte>(BitConverter.GetBytes(1));
        array.AddRange(element);
        var holder = new List<LevelProperty> { new("weightmaplayerallocations", "arrayproperty", null, 0, array.ToArray(), 0) };
        Assert(holder.Structs("weightmaplayerallocations", names).Single().Text("layername") == "layer01",
            "an array of structs (a landscape's layer allocations) was misread");
    }

    private static void TestTerrainCutouts()
    {
        Vector3[] points = [Vector3.Zero, Vector3.UnitX, Vector3.UnitZ, Vector3.UnitX + Vector3.UnitZ];
        Vector2[] uvs = [Vector2.Zero, Vector2.UnitX, Vector2.UnitY, Vector2.One];
        uint[] faces = [0, 2, 1, 1, 2, 3];
        byte[] blend = [255, 0, 0, 255, 255, 0, 0, 255];
        var half = ZoneMapSceneBuilder.ClipLandscape(points, uvs, faces, blend, 2, [0, 255, 0, 255]);
        Assert(half.Positions.Length == 5 && half.Indices.Length == 9 && half.Weights is { Length: 10 },
            "terrain edge vertices were doubled, lost, or detached from their blend weights");
        var area = 0f;
        for (var i = 0; i < half.Indices.Length; i += 3)
        {
            var a = half.Positions[half.Indices[i]];
            var b = half.Positions[half.Indices[i + 1]];
            var c = half.Positions[half.Indices[i + 2]];
            var normal = Vector3.Cross(b - a, c - a);
            Assert(normal.Y > 0, "clipped terrain has a reversed or degenerate face");
            area += normal.Y / 2;
        }
        Assert(Math.Abs(area - .5f) < 1e-6, "a half-hidden tile did not keep half its surface");
        for (var i = 0; i < half.Positions.Length; i++)
        {
            var point = half.Positions[i];
            Assert(half.Uvs[i] == new Vector2(point.X, point.Z) && point.X <= .5f &&
                   half.Weights![i * 2 + 1] == MathF.Round(255 * point.X), "landscape UVs or layer blends shifted");
        }
        Assert(ZoneMapSceneBuilder.ClipLandscape(points, uvs, faces, null, 0, [255, 255, 255, 255]).Indices.Length == 0 &&
               ZoneMapSceneBuilder.ClipLandscape(points, uvs, faces, null, 0, [255]).Indices == faces &&
               ZoneMapSceneBuilder.ClipLandscape(points, uvs, faces, null, 0, null).Positions == points,
            "all-hidden tiles survived or a missing mask removed land");
    }

    private static void TestZoneCameras()
    {
        var origin = new Vector3(14, 5, 9);
        var boom = ZoneCamera.Boom(origin, new(-8, 11.3137f, -8), 60);
        Assert(boom != null && ZoneCamera.Boom(origin, new(0, 16, 0), 55) == null,
            "a non-gameplay camera was used as the player view");
        LevelProperty Number(string name, float x) => new(name, "floatproperty", null, 0, BitConverter.GetBytes(x), 0);
        var wide = ZoneCamera.Volume([Number("viewdistance", 2100), Number("viewfov", 50)],
            origin - new Vector3(5), origin + new Vector3(5));
        var narrow = ZoneCamera.Volume([Number("viewfov", 65)], origin - Vector3.One, origin + Vector3.One);
        Assert(wide != null && narrow != null && ZoneCamera.At([boom!, wide!], origin) == (21, 50),
            "the active volume lost its camera range or field of view");
        var (distance, angle) = ZoneCamera.At([narrow!, wide!, boom!], origin);
        Assert(Math.Abs(distance - 16) < .001 && angle == 65 &&
               ZoneCamera.At([wide!, boom!], origin + Vector3.UnitY * 100) == (16, 55),
            "missing view distance or a camera at a different elevation overrode the gameplay view");
        Assert(ZoneCamera.Volume([Number("viewdistance", float.PositiveInfinity)], origin, origin) == null,
            "an invalid camera range reached the fog calculation");
    }

    private static void TestLayerCommands()
    {
        UnrealNameEntry[] names = new[] { "none", "links", "arrayproperty", "linkedop", "objectproperty", "inputlinkidx",
            "intproperty", "linkdesc", "strproperty", "bdisabled", "boolproperty", "linkedvariables" }
            .Select((s, i) => new UnrealNameEntry(i, s, 0)).ToArray();
        byte[] Integer(int n) => BitConverter.GetBytes(n);
        byte[] Name(int n) => [.. Integer(n), .. Integer(0)];
        byte[] Tag(int name, int type, byte[] bytes) =>
            [.. Name(name), .. Name(type), .. Integer(bytes.Length), .. Integer(0), .. bytes];
        byte[] Pin(string s) => [.. Tag(7, 8, [.. Integer(s.Length + 1), .. System.Text.Encoding.ASCII.GetBytes(s), 0]), .. Name(0)];
        const string layer = "lv_kismet_layer_hidden_base";
        IReadOnlyList<ZoneLayerCommand> Read(int input = 1, int target = 7, string second = "Hide", bool disabled = false,
            bool truncated = false)
        {
            byte[] link = [.. Tag(3, 4, Integer(target)), .. Name(5), .. Name(6), .. Integer(4), .. Integer(0),
                .. Name(0), .. Integer(input), .. Name(0)];
            byte[] output = [.. Tag(1, 2, [.. Integer(1), .. link]), .. Name(9), .. Name(10), .. Name(0),
                (byte)(disabled ? 1 : 0), .. Name(0)];
            LevelProperty[] trigger = [
                new("eventname", "nameproperty", null, 0, [], 0, "Combat"),
                new("outputlinks", "arrayproperty", null, 0, [.. Integer(truncated ? 2 : 1), .. output], 0)];
            LevelProperty[] action = [
                new("layer", "nameproperty", null, 0, [], 0, layer),
                new("inputlinks", "arrayproperty", null, 0, [.. Integer(2), .. Pin("Show"), .. Pin(second)], 0)];
            return ZoneLayerVisibility.Commands(names, trigger,
                new Dictionary<int, IReadOnlyList<LevelProperty>> { [7] = action }).ToArray();
        }
        Assert(Read().Single() == new ZoneLayerCommand("combat", layer, false) && Read(0).Single().Show,
            "reversed Show or Hide on a direct Kismet connection");
        Assert(Read(2).Count + Read(target: -7).Count + Read(second: "Stop").Count + Read(disabled: true).Count +
               Read(truncated: true).Count == 0, "a disabled, external or incomplete link hid a layer");
        (int Volume, ZoneVolumeSwitch Command)[] Switch(int input, string pin = "Target", int volume = 19)
        {
            byte[] link = [.. Tag(3, 4, Integer(4)), .. Name(5), .. Name(6), .. Integer(4), .. Integer(0),
                .. Name(0), .. Integer(input), .. Name(0)];
            byte[] output = [.. Tag(1, 2, [.. Integer(1), .. link]), .. Name(0)];
            byte[] variable = [.. Tag(11, 2, [.. Integer(1), .. Integer(12)]), .. Pin(pin)];
            LevelProperty[] trigger = [
                new("eventname", "nameproperty", null, 0, [], 0, "Env_On"),
                new("outputlinks", "arrayproperty", null, 0, [.. Integer(1), .. output], 0)];
            LevelProperty[] toggle = [
                new("inputlinks", "arrayproperty", null, 0,
                    [.. Integer(3), .. Pin("Turn On"), .. Pin("Turn Off"), .. Pin("Toggle")], 0),
                new("variablelinks", "arrayproperty", null, 0, [.. Integer(1), .. variable], 0)];
            return ZoneLayerVisibility.VolumeSwitches(names, trigger,
                new Dictionary<int, IReadOnlyList<LevelProperty>> { [4] = toggle },
                new Dictionary<int, int> { [12] = volume }).ToArray();
        }
        Assert(Switch(0).Single() == (19, new ZoneVolumeSwitch("env_on", true)) &&
               Switch(1).Single() == (19, new ZoneVolumeSwitch("env_on", false)) &&
               Switch(2).Length + Switch(0, "Toggle").Length + Switch(0, volume: -1).Length == 0,
            "Failed to follow an explicit local toggle, or inferred a state from an ambiguous pin or variable.");
        Assert(ZoneLayerVisibility.Groups($"editor, {layer.ToUpperInvariant()},{layer}") == layer &&
               ZoneLayerVisibility.Groups("editor,hidden") == null, "level visibility tags were confused with editor groups");
    }

    private static void TestZoneScenePlacement()
    {
        var yaw = ZoneMapSceneBuilder.Rotation((0, 16384, 0));
        Assert(Math.Abs(yaw.M11) < 1e-5 && Math.Abs(yaw.M12 - 1) < 1e-5, "a quarter turn of yaw did not turn X into Y");
        var world = System.Numerics.Matrix4x4.CreateScale(2) * System.Numerics.Matrix4x4.CreateTranslation(100, 200, 300);
        var viewer = ZoneMapSceneBuilder.ToViewer(world);
        Assert(Math.Abs(viewer.M41 - 1) < 1e-5 && Math.Abs(viewer.M42 - 3) < 1e-5 && Math.Abs(viewer.M43 - 2) < 1e-5 && Math.Abs(viewer.M22 - 2) < 1e-5,
            $"Unreal centimetres with Z up did not become metres with Y up: {viewer}");
        var tail = new List<byte>(new byte[12]);
        tail.AddRange(BitConverter.GetBytes(80));
        tail.AddRange(BitConverter.GetBytes(2));
        for (var instance = 0; instance < 2; instance++)
        {
            var matrix = System.Numerics.Matrix4x4.CreateTranslation(instance * 500, 10, 0);
            foreach (var value in new[] { matrix.M11, matrix.M12, matrix.M13, matrix.M14, matrix.M21, matrix.M22, matrix.M23, matrix.M24,
                         matrix.M31, matrix.M32, matrix.M33, matrix.M34, matrix.M41, matrix.M42, matrix.M43, matrix.M44 })
                tail.AddRange(BitConverter.GetBytes(value));
            tail.AddRange(new byte[16]);
        }
        var instances = ZoneMapSceneBuilder.Instances(tail.ToArray()).ToArray();
        Assert(instances.Length == 2 && instances[1].M41 == 500 && instances[1].M42 == 10, "foliage instances were not read from a component's data");
        Assert(!ZoneMapSceneBuilder.Instances(new byte[64]).Any(), "foliage instances were found in data with none");
        var picture = new RgbaImage(4, 4, Enumerable.Repeat((byte)200, 64).ToArray());
        Assert(ZoneMapSceneBuilder.Shrink(picture, 2) is { Width: 2, Height: 2 } small && small.Pixels.All(value => value == 200),
            "a texture was not shrunk to the 3D map's size");
    }

    private static void TestZoneSceneLightmaps()
    {
        // A collection component's data after its properties, as Final Day stores it: one level of detail, no shadow
        // maps, a texture lightmap (type 2) with no light GUIDs, its two textures and the empty third with their
        // scales, then the scale and offset of the component's lightmap coordinates.
        var tail = Convert.FromHexString(
            "01000000000000000000000002000000000000007D0A00000000803F0000803F0000803F980500000000803F0000803F0000803F" +
            "000000000000004000000040000000400000BC3D00003C3E0040103F0000423E0104000000");
        var lightmap = ZoneMapSceneBuilder.Lightmap(tail, reference => reference is 0xA7D or 0x598);
        Assert(lightmap is { Colour: 0xA7D, Directions: 0x598 } found && Math.Abs(found.Place.X - 0.0918f) < 1e-3 &&
               Math.Abs(found.Place.Y - 0.1836f) < 1e-3 && Math.Abs(found.Place.Z - 0.5635f) < 1e-3 && found.ColourScale.X == 1,
            $"a component's lightmap textures and coordinates were misread: {lightmap}");
        Assert(ZoneMapSceneBuilder.Lightmap(tail, _ => false) is null, "a lightmap was found where no texture is a lightmap");
        Assert(ZoneMapSceneBuilder.Lightmap(new byte[8], _ => true) is null, "a lightmap was found in a component without one");

        var instances = new List<byte>(BitConverter.GetBytes(80));
        instances.AddRange(BitConverter.GetBytes(1));
        foreach (var value in new float[] { 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 5, 6, 7, 1, 0.25f, 0.5f, 0, 0 }) instances.AddRange(BitConverter.GetBytes(value));
        Assert(ZoneMapSceneBuilder.InstanceEntries(instances.ToArray()).Single() is var entry && entry.LightmapBias == new System.Numerics.Vector2(0.25f, 0.5f) &&
               entry.Matrix.M41 == 5, "a foliage instance's corner of its lightmap was misread");
    }

    private static void TestRingIndices()
    {
        uint[] source = [12, 34, 56, .. Enumerable.Range(0, 65_001).Select(i => 140_000u - (uint)i), 139_999, 76_000, 10, 1, 2, 3];
        var pieces = ZoneMapSceneBuilder.SplitSection(source, 3, source.Length - 6).ToArray();
        Assert(pieces.Length == 2 && pieces.All(c => c.Vertices.Length <= 65_000 && c.Indices.Length % 3 == 0)
            && pieces.SelectMany(c => c.Indices.Select(i => c.Vertices[i])).SequenceEqual(source[3..^3]),
            "split didn't reconstruct source section");
        Assert(!ZoneMapSceneBuilder.SplitSection(source, source.Length, 0).Any(), "empty section");
    }

    private static void TestZoneSceneLayers()
    {
        Assert(ZoneMapSceneBuilder.Layer("lv_kur_death_06.sky_01", []) == "sky" &&
               ZoneMapSceneBuilder.Layer("bfx_sm_00.bfm_planbottom_01", ["lv_kur_death_05.preset_cloud_trn_new_06_10"]) == "sky",
            "a sky dome or cloud plane was not on the sky layer");
        Assert(ZoneMapSceneBuilder.Layer("fx_sm_00.fm_a_hemisphere_008", []) == "effect" &&
               ZoneMapSceneBuilder.Layer("lv_module.lv_module_water01_1024", []) == "effect" &&
               ZoneMapSceneBuilder.Layer("bg_x.plane_sm", ["lv_kur_death_05_b.bfx_d_me_ringmaster_01_03_tr_02"]) == "effect",
            "a glow, water plane or translucent effect mesh was not on the effect layer");
        Assert(ZoneMapSceneBuilder.Layer("bg_rad_abrelshud_e.bg_rad_abrelshud_floor18d_sm",
                   ["lv_rhd_astalgiap_04.lv_rhd_astalgiap_matte_01_mi_07", "lv_rhd_astalgiap_04.bg_rad_abrelshud_floor18d_mi_ksr_01"]) == "solid" &&
               ZoneMapSceneBuilder.Layer("bg_eud_moray.bg_eud_moray_floor01_sm_ysi", []) == "solid" &&
               ZoneMapSceneBuilder.Layer("bg_cloudless.bg_x_ray_03", []) == "effect",
            "architectural tiles were classified as backdrop or ray effects");
        Assert(ZoneMapSceneBuilder.Layer("bg_rad_kazeroth_o.bg_rad_kazeroth_stone_wave01_sm", ["bg_rad_kazeroth_o.bg_rad_kazeroth_stone_wave01_mi_hhk"]) == "solid" &&
               ZoneMapSceneBuilder.Layer("bg_rad_kazeroth_m.bg_rad_kazeroth_statue04_sm", ["lv_kur_death_04.bg_rad_kazeroth_statue_mi_trim"]) == "solid",
            "a rock or statue was taken off the map's solid layer");
    }

    private static void TestZoneMapGrouping()
    {
        GameZone[] zones =
        [
            new(37545, "Land of Death and Order", ["lv_kur_death_ed_05_ps"]),
            new(37555, "Land of Death and Order", ["LV_KUR_DEATH_ED_05_PS"]),
            new(37546, "Collapsed Diaspero", ["lv_kur_death_ed_06_ps"]),
            new(99999, "Removed Zone", ["lv_removed_ps"]),
        ];
        var maps = ZoneMap.Group(zones,
            ["lv_kur_death_ed_05_ps", "lv_kur_death_ed_05_sl01", "lv_kur_death_ed_06_ps", "lv_kur_death_04", "bg_rad_kazeroth_m"]);
        Assert(maps.Count == 2, $"zones were not grouped into the two maps that exist: {maps.Count}");
        Assert(maps[0].Zones.Select(zone => zone.Id).SequenceEqual([37545L, 37555L]) && maps[0].Name == "Land of Death and Order",
            "a gate and its hard mode, which load the same levels, were not one map");
        Assert(maps[0].LevelPackages.SequenceEqual(["lv_kur_death_ed_05_ps", "lv_kur_death_ed_05_sl01"]),
            "a map's level packages were wrong: " + string.Join(", ", maps[0].LevelPackages));
        Assert(maps.All(map => map.Zones.All(zone => zone.Id != 99999)), "a zone whose levels are gone was listed as a map");
    }

    private static void TestZonePartGroups()
    {
        var terrain = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "lv_kur_death_04.lv_kur_death_04_land_mi_01", "lv_ground_01.lv_common_ground_103_d" };
        var generated = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "lv_kur_death_ed_04_land01.texture2d_151" };
        var characters = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "mn_cncu_00" };
        var effects = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "bfx_high_00", "lv_kur_death_04_d" };
        ZonePartGroup Group(string package, string name, string className) =>
            ZoneParts.Classify(package, name, className, terrain, generated, characters, effects);

        Assert(Group("lv_kur_death_04", "lv_kur_death_04_land_mi_01", "MaterialInstanceConstant") == ZonePartGroup.Terrain &&
               Group("lv_ground_01", "lv_common_ground_103_d", "Texture2D") == ZonePartGroup.Terrain,
            "the landscape's layer materials and textures were not Terrain");
        Assert(Group("lv_kur_death_ed_04_land01", "texture2d_151", "Texture2D") == ZonePartGroup.GeneratedMaps &&
               Group("lv_kur_death_ed_05_sl01", "directionalmaxcomponent0_1", "LightMapTexture2D") == ZonePartGroup.GeneratedMaps &&
               Group("lv_kur_death_ed_05_sl01", "shadowmaptexture2d_2384", "ShadowMapTexture2D") == ZonePartGroup.GeneratedMaps,
            "lightmaps, shadow maps and blend masks were not kept apart");
        Assert(Group("lv_kur_death_06", "lv_kur_death_lut_07", "Texture2D") == ZonePartGroup.Lighting &&
               Group("lv_kur_death_04", "lv_kur_death_04_lut_01", "Texture2D") == ZonePartGroup.Lighting &&
               Group("lv_kur_death_04", "lv_fmd_berna_lightfunction01_mi_02", "MaterialInstanceConstant") == ZonePartGroup.Lighting,
            "colour grading or light functions were not Lighting");
        Assert(Group("bg_lut_zamount_a", "bg_lut_zamount_brokenfortresscrack01_n_lkj", "Texture2D") == ZonePartGroup.Textures,
            "a Luterra (bg_lut_) texture was taken for colour grading");
        Assert(Group("lv_kur_death_ed_05_ps", "fogvolumemi_0", "MaterialInstanceConstant") == ZonePartGroup.Fog,
            "the fog volume material was not Fog");
        Assert(Group("lv_kur_death_04_b", "test_lv_sky_0092_d", "Texture2D") == ZonePartGroup.Sky &&
               Group("lv_kur_death_05", "preset_cloud_trn_new_06_10", "MaterialInstanceConstant") == ZonePartGroup.Sky,
            "sky and cloud parts were not Sky");
        Assert(Group("mn_cncu_00", "mn_cncu_00_sk", "SkeletalMesh") == ZonePartGroup.Characters &&
               Group("mn_cncu_00", "mn_cncu_00-01_mi", "MaterialInstanceConstant") == ZonePartGroup.Characters,
            "a boss model and its material were not Characters");
        Assert(Group("bfx_high_00", "par_d_heavymist_02", "ParticleSystem") == ZonePartGroup.Effects &&
               Group("bfx_high_00", "bfx_mist_mi", "MaterialInstanceConstant") == ZonePartGroup.Effects,
            "an effect and its package's material were not Effects");
        Assert(Group("lv_kur_death_04_d", "bg_ber_chaosth_pillar05_mi_ksr_03", "MaterialInstanceConstant") == ZonePartGroup.Materials,
            "a mesh material in a level package that also holds effects was taken for an effect");
        Assert(Group("bg_kurzan_stone_a", "bg_kur_stone_rock03p_sm", "StaticMesh") == ZonePartGroup.Meshes &&
               Group("bg_kurzan_stone_a", "bg_kur_stone_rock03d_d_ksr", "Texture2D") == ZonePartGroup.Textures,
            "rocks and their textures were not Meshes and Textures");
        Assert(ZoneParts.ReferencedName("materialinstanceconstant'lv_kur_death_04_land_mi_04'") == "lv_kur_death_04_land_mi_04" &&
               ZoneParts.ReferencedName("texture2d'978T20F8XPW4TH8TWP8T6Y8T94NP6D.texture2d_151'") == "texture2d_151" &&
               ZoneParts.ReferencedName("None") is null,
            "a material's references were not read as object names");
        var settings = ZoneLevelSettings.Count([new Dictionary<string, int>
        {
            ["dominantdirectionallightcomponent"] = 1, ["pointlightcomponent"] = 3, ["spotlightcomponent"] = 2,
            ["exponentialheightfogcomponent"] = 1, ["fogvolumeconstantdensitycomponent"] = 1, ["efenvironmentinfovolume"] = 2,
            ["dynamiclightenvironmentcomponent"] = 5, ["staticmeshcomponent"] = 40,
        }]);
        Assert(settings == new ZoneLevelSettings(1, 5, 2, 2), $"level settings were miscounted: {settings}");
    }

    private static void TestZoneUsageIndex()
    {
        var directory = Path.Combine(fixtureDirectory, "zone-usage");
        Directory.CreateDirectory(directory);
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["lv_kur_death_ed_05_ps"] = Path.Combine(directory, "a.upk"),
            ["lv_kur_death_ed_05_sl01"] = Path.Combine(directory, "b.upk"),
            ["lv_kur_death_ed_06_ps"] = Path.Combine(directory, "c.upk"),
        };
        foreach (var file in files.Values) File.WriteAllBytes(file, [1, 2, 3]);
        var zones = new ZoneMapDocument(1, DateTimeOffset.UnixEpoch, "leveldata1.lpk", 10, 20,
        [
            new GameZone(37545, "Land of Death and Order", ["lv_kur_death_ed_05_ps"]),
            new GameZone(37546, "Collapsed Diaspero", ["lv_kur_death_ed_06_ps"]),
        ]);
        var path = Path.Combine(directory, "metadata.zone-usage.bin.gz");
        // The fixture files are not packages: each level is skipped, as an unreadable one is in the game.
        var built = ZoneUsageIndex.BuildAsync(path, zones, files, NoChunkProtectionProvider.Instance).GetAwaiter().GetResult();
        Assert(built.Maps.Count == 2 && File.Exists(path), "the map usage index was not built and saved");
        Assert(built.MapOf(37545)?.Name == "Land of Death and Order", "a zone's map was not found");
        var holders = built.MapsUsing("lv_kur_death_ed_05_sl01", "directionalmaxcomponent0_1");
        Assert(holders.Count == 1 && holders[0].Zones[0].Id == 37545, "an object in a map's own level package was not that map's");
        Assert(built.MapsUsing("bg_rad_kazeroth_m", "anything").Count == 0, "an object no map imports had users");
        var maps = ZoneMap.Group(zones.Zones, files.Keys);
        var loaded = ZoneUsageIndex.TryLoad(path, ZoneUsageIndex.ComputeFingerprint(zones, maps, files));
        Assert(loaded is not null && loaded.Maps.Count == 2 && loaded.MapOf(37546)?.LevelPackages.SequenceEqual(["lv_kur_death_ed_06_ps"]) == true,
            "the saved map usage index did not load back");
        File.WriteAllBytes(files["lv_kur_death_ed_06_ps"], [1, 2, 3, 4]);
        Assert(ZoneUsageIndex.TryLoad(path, ZoneUsageIndex.ComputeFingerprint(zones, maps, files)) is null,
            "an index built before a level package changed was still used");
    }

    private static void TestWorkingCopyTintColours()
    {
        var red = new TextureRecolour(1, 0, 0, Strength: 1);
        var (r, g, b) = WorkingCopyTint.Recolour(red, 0.2f, 0.4f, 1.6f);
        Assert(Math.Abs(r - 1.6f) < 1e-4 && g == 0 && b == 0, $"a glowing blue did not keep its strength as red: {r}, {g}, {b}");
        var gold = new TextureRecolour(0, 0, 1, Strength: 1) { Selection = ColourSelection.ColourRange, RangeHue = 45, RangeWidth = 20 };
        Assert(WorkingCopyTint.Recolour(gold, 0.2f, 0.4f, 1) == (0.2f, 0.4f, 1f), "a colour outside the chosen hues changed");
        var (gr, gg, gb) = WorkingCopyTint.Recolour(gold, 1, 0.75f, 0.1f);
        Assert(gb > 0.9f && gr < 0.05f, $"a gold colour inside the chosen hues did not change: {gr}, {gg}, {gb}");
        var none = new TextureRecolour(1, 0, 0, Strength: 0);
        Assert(WorkingCopyTint.Recolour(none, 0.3f, 0.6f, 0.9f) == (0.3f, 0.6f, 0.9f), "a tint with no strength changed a colour");
        var darker = new TextureRecolour(1, 1, 1, Strength: 0, Brightness: -0.5f);
        var (dr, _, _) = WorkingCopyTint.Recolour(darker, 0.8f, 0.4f, 0.2f);
        Assert(Math.Abs(dr - 0.4f) < 1e-4, $"Brightness did not darken a colour: {dr}");
    }

    private static void TestWorkingCopyTintMaterial()
    {
        var directory = Path.Combine(fixtureDirectory, "zone-tint");
        Directory.CreateDirectory(directory);
        var documentPath = Path.Combine(directory, MaterialInstanceEditWorkspaceStore.DocumentFileName);
        var document = new MaterialInstanceEditDocument(MaterialInstanceEditService.CurrentEditSchemaVersion, "edit-1",
            DateTimeOffset.UnixEpoch, "Fog", "recon.json", "package.upk", new string('0', 64), "lv_kur_death_ed_05_ps", 1,
            "MaterialInstanceConstant", "fogvolumemi_0", 10, 20, new string('0', 64), [],
            [
                new MaterialVectorEdit("emissivecolor", 1, 0.61f, 0.39f, 1, 1, 0.61f, 0.39f, 1),
                new MaterialVectorEdit("layermask_layer01", 1, 0, 0, 0, 1, 0, 0, 0),
            ], []);
        File.WriteAllText(documentPath, JsonSerializer.Serialize(document));
        var edit = new ArkiveModLocalEdit(UnifiedPackageAssetKind.MaterialInstanceConstant, "edit-1", documentPath, "Fog",
            "package.upk", "fogvolumemi_0", true, new MaterialInstanceEditEntry(directory, documentPath, document));
        var result = new WorkingCopyTint().TintAsync(new MaterialTintRequest([edit], new TextureRecolour(0.2f, 0.4f, 1, Strength: 1)))
            .GetAwaiter().GetResult();
        Assert(result.Changed == 1 && result.Skipped.Count == 0, $"the material was not recoloured: {result}");
        var saved = JsonSerializer.Deserialize<MaterialInstanceEditDocument>(File.ReadAllText(documentPath),
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var fog = saved.Vectors.Single(vector => vector.Name == "emissivecolor");
        var mask = saved.Vectors.Single(vector => vector.Name == "layermask_layer01");
        Assert(fog.Blue > fog.Red && fog.SourceRed == 1 && fog.Changed, $"the fog colour did not turn blue: {fog}");
        Assert(!mask.Changed, "a layer mask vector was recoloured");
        var picturePath = Path.Combine(directory, "sky.png");
        // Two gold pixels and two blue ones; a gold-only recolour turns only the gold ones red.
        PngRgbaCodec.WriteAsync(picturePath, new RgbaImage(2, 2, [230, 180, 40, 255, 220, 170, 30, 255, 40, 80, 220, 255, 30, 60, 200, 255]))
            .GetAwaiter().GetResult();
        var texture = new ArkiveModLocalEdit(UnifiedPackageAssetKind.Texture2D, "edit-3", Path.Combine(directory, "texture.json"), "Sky",
            "package.upk", "sky_d", true, new GuidedTextureModProjectEntry(Path.Combine(directory, "texture.json"), directory,
                new GuidedTextureModProjectManifest(1, "edit-3", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, "Sky", "lv_sky",
                    "lv_sky", "package.upk", "Texture2D", "sky_d", 1, "PF_DXT1", 2, 2, "native.json", picturePath,
                    GuidedTextureModState.Editing, null, [])));
        var goldToRed = new TextureRecolour(1, 0, 0, Strength: 1) { Selection = ColourSelection.ColourRange, RangeHue = 45, RangeWidth = 20 };
        var textured = new WorkingCopyTint().TintAsync(new MaterialTintRequest([texture], goldToRed)).GetAwaiter().GetResult();
        var pixels = PngRgbaCodec.ReadAsync(picturePath).GetAwaiter().GetResult().Pixels;
        Assert(textured.Changed == 1 && pixels[0] == 230 && pixels[1] == 0 && pixels[8] == 40 && pixels[10] == 220,
            $"the texture working copy was not recoloured in its gold pixels only: {string.Join(",", pixels)}");
        var unchanged = new WorkingCopyTint().TintAsync(new MaterialTintRequest([texture],
            goldToRed with { RangeHue = 120 })).GetAwaiter().GetResult();
        Assert(unchanged.Unchanged == 1 && unchanged.Changed == 0, "a texture with none of the chosen colours was counted as changed");
        var other = new ArkiveModLocalEdit(UnifiedPackageAssetKind.StaticMesh, "edit-2", documentPath, "Rock", "package.upk", "rock_sm",
            true, new object());
        var skipped = new WorkingCopyTint().TintAsync(new MaterialTintRequest([other], new TextureRecolour(1, 0, 0, Strength: 1)))
            .GetAwaiter().GetResult();
        Assert(skipped.Skipped.Count == 1 && skipped.Changed == 0, "a mesh working copy was not skipped with a reason");
    }
}
