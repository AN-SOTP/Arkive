using System.Text.Json;
using Arkive.Core.StaticMeshes;
using Arkive.Core.Assets;
using Arkive.Core.Particles;
using Arkive.Core.Textures;

namespace Arkive.SmokeTests;

internal static class ParticleSmokeTests
{
    public static IReadOnlyList<SmokeTestCase> Cases { get; } =
    [
        new("keeps native particle sections, colours, UV sets and tangent orientation in the preview GLB", TestParticleGeometry),
        new("reads Lost Ark particle property streams with their one-byte bools and named int tags", TestPropertyStream),
        new("resolves duplicate particle names by package-relative group", TestPlaybackPath),
        new("follows a localised particle reference only for one proven destination", TestLocalizedPlayback),
        new("binds only a unique missing particle flipbook", TestAtlas),
        new("validates particle bone lists as arrays of name references", TestBoneNames),
        new("inherits particle defaults without replacing explicit false, zero or nested seed overrides", TestDefaults),
        new("tints particle colour tables by hue, keeping brightness, the header and darkening colours", TestTint),
        new("writes particle patches only over the values they were made for", TestPatches),
        new("applies particle edit settings once per value, scaling base colours but not their over-life scales", TestRecipe),
        new("tints only the particle colours in a chosen hue range, or only the white ones, keeping neutral multipliers", TestTintSelected),
    ];

    private static void TestParticleGeometry()
    {
        // Two sections in reverse index-buffer order. Keep the second UV,
        // mirrored tangent sign and a different BGRA value on each corner.
        using var bytes = new MemoryStream();
        using var writer = new BinaryWriter(bytes);
        StaticMeshBufferEvidence Block(int stride, Action write)
        {
            int begin = (int)bytes.Length;
            write();
            var range = bytes.GetBuffer().AsSpan(begin, (int)bytes.Length - begin);
            return new("fixture", 0, begin, stride, range.Length / stride, range.Length, StaticMeshSemanticDecoder.Sha(range));
        }
        var positions = Block(12, () =>
        {
            for (int i = 0; i < 4; i++)
            {
                writer.Write(100f * (i & 1));
                writer.Write(200f * (i >> 1));
                writer.Write(300f);
            }
        });
        var vertices = Block(24, () =>
        {
            for (byte i = 0; i < 4; i++)
            {
                writer.Write(new byte[] { 255, 128, 128, 255, 128, 128, 255, (byte)(i % 2 == 0 ? 0 : 255) });
                writer.Write(i * .25f); writer.Write(1f);
                writer.Write(-.75f); writer.Write(i * .5f);
            }
        });
        var colours = Block(4, () =>
        {
            for (byte i = 0; i < 4; i++) writer.Write(new byte[] { 0, 100, 255, i });
        });
        var indices = Block(2, () =>
        {
            foreach (ushort index in new ushort[] { 0, 1, 2, 1, 3, 2 }) writer.Write(index);
        });
        var layout = new StaticMeshLodEvidence(0, 0, bytes.Length, 4, 2, true,
            [new(0, 42, "first", 3, 1, 1, 3, 0, 0, 0), new(1, 17, "second", 0, 1, 0, 2, 0, 0, 0)],
            positions, vertices, colours, indices, indices, indices, 0, 0, "");
        foreach (bool painted in new[] { true, false })
        {
            var decoded = new StaticMeshSemanticDecoder().DecodeOne(bytes.ToArray(), layout with { Colours = painted ? colours : null });
            var particle = new ParticleMeshGeometry(decoded);
            var glb = particle.ToGlb();
            int length = BitConverter.ToInt32(glb, 12);
            using var json = JsonDocument.Parse(glb.AsMemory(20, length));
            var root = json.RootElement;
            JsonElement Accessor(JsonElement id) => root.GetProperty("accessors")[id.GetInt32()];
            int Address(JsonElement id)
            {
                var accessor = Accessor(id);
                var view = root.GetProperty("bufferViews")[accessor.GetProperty("bufferView").GetInt32()];
                return 28 + length + view.GetProperty("byteOffset").GetInt32() + accessor.GetProperty("byteOffset").GetInt32();
            }
            var list = root.GetProperty("meshes")[0].GetProperty("primitives");
            var attrs = list[0].GetProperty("attributes");
            Assert(list.GetArrayLength() == 2 && BitConverter.ToUInt16(glb, Address(list[0].GetProperty("indices"))) == 1 &&
                BitConverter.ToUInt16(glb, Address(list[1].GetProperty("indices"))) == 0, "particle material slots were reordered");
            Assert(particle.Positions[3] == new System.Numerics.Vector3(1, 3, 2) &&
                BitConverter.ToSingle(glb, Address(attrs.GetProperty("TANGENT")) + 12) == 1 &&
                BitConverter.ToSingle(glb, Address(attrs.GetProperty("TANGENT")) + 28) == -1 &&
                BitConverter.ToSingle(glb, Address(attrs.GetProperty("TEXCOORD_1"))) == -.75f &&
                !attrs.TryGetProperty("TEXCOORD_2", out _), "axis swap, mirrored tangent or native UV count");
            Assert(attrs.TryGetProperty("COLOR_0", out var colour) == painted &&
                (!painted || Accessor(colour).GetProperty("normalized").GetBoolean() &&
                    glb.AsSpan(Address(colour) + 12, 4).SequenceEqual(new byte[] { 255, 100, 0, 3 })),
                "vertex paint was invented or lost");
        }
    }

    private static void TestAtlas()
    {
        const string atlas = "fx_j_fire_sq8x8_01";
        var shape = new Dictionary<string, string> { ["shape_tex"] = "fx_c_symbol_003" };
        Assert(ParticleMaterialInfo.ResolveTrailingTexture(1, 2, ["flow"], shape) == "fx_c_symbol_003" &&
               ParticleMaterialInfo.ResolveTrailingTexture(1, 3, ["flow"], shape) is null &&
               ParticleMaterialInfo.ResolveTrailingTexture(1, 2, ["fx_c_symbol_003"], shape) is null,
            "the trailing mask was lost or duplicated");
        shape.Add("colour", "another");
        Assert(ParticleMaterialInfo.ResolveTrailingTexture(1, 2, ["flow"], shape) is null,
            "ambiguous collected defaults were guessed");
        string[] references = ["noise", atlas];
        Assert(ParticleMaterialInfo.ResolveAtlas("subuv_texture", references, ["Noise"]) == atlas &&
               ParticleMaterialInfo.ResolveAtlas("TextureSubUV", references, ["noise"]) == atlas,
            "the shader sampled a solid rectangle instead of the unused flipbook");
        Assert(ParticleMaterialInfo.ResolveAtlas("texture", references, ["noise"]) is null &&
               ParticleMaterialInfo.ResolveAtlas("texturesubuv", references, []) is null &&
               ParticleMaterialInfo.ResolveAtlas("texturesubuv", references, [atlas]) is null &&
               ParticleMaterialInfo.ResolveAtlas("texturesubuv", [.. references, "smoke_sq4x4"], ["noise"]) is null,
            "a non-atlas or ambiguous texture was bound by inference");
    }

    private static void TestLocalizedPlayback()
    {
        var target = new AssetCatalogEntry(11, "spark_loc_usa", "package.spark_loc_usa", "ParticleSystem", default, 0, 0);
        var catalog = new AssetCatalog
        {
            Summary = null!, Exports = [], Imports = [], Assets = [target], ProtectionProviderName = "",
            Names = [new(0,"none",0), new(1,"destinationlocobjectinfolist",0), new(2,"arrayproperty",0)]
        };
        using var data = new MemoryStream();
        using var writer = new BinaryWriter(data);
        // Object header, array tag, two entries with empty properties, None.
        foreach (int i in new[] { 0, 1, 0, 2, 0, 20, 0, 2, 0, 0, 0, 0, 0, 0, 11, 2, 0, 11 }) writer.Write(i);
        writer.Write((byte)4);
        writer.Write(2);
        writer.Write((ushort)'1');
        writer.Write(11);
        writer.Write((ushort)516);
        var bytes = data.ToArray();
        Assert(ParticleEffects.LocalizedDestination(catalog, bytes) == target, "shared local variant was lost");
        for (var i = 0; i < bytes.Length; i++)
            Assert(ParticleEffects.LocalizedDestination(catalog, bytes.AsSpan(0, i)) == null, "short redirect was accepted");
        Assert(ParticleEffects.LocalizedDestination(catalog with { Assets = [target with { ClassName = "Texture2D" }] }, bytes) == null,
            "a texture was selected as the effect");
        var only = new byte[20];
        BitConverter.TryWriteBytes(only.AsSpan(12), target.ExportIndex);
        foreach (var type in new[] { "Texture2D", "MaterialInstanceConstant", "ParticleSystem" })
        {
            var typed = target with { ClassName = type };
            Assert(LocalizedAsset.Destination(catalog with { Assets = [typed] }, only, type) == typed,
                $"lost a default-only local {type}");
        }
        Assert(LocalizedAsset.Destination(catalog, only, "Texture2D") == null &&
            LocalizedAsset.Destination(catalog, [.. only, 1], "ParticleSystem") == null, "bad default was accepted");
        bytes[^6] = 12;
        Assert(ParticleEffects.LocalizedDestination(catalog, bytes) == null, "ambiguous language was guessed");
        bytes[^6] = 11;
        BitConverter.TryWriteBytes(bytes.AsSpan(73), int.MinValue);
        Assert(ParticleEffects.LocalizedDestination(catalog, bytes) == null, "invalid string size was accepted");
    }

    private static void TestPlaybackPath()
    {
        var system = new AssetCatalogEntry(1, "dust", "encoded.dust", "ParticleSystem", default, 0, 0);
        var water = system with { ExportIndex = 2, ObjectPath = "encoded.water.dust" };
        var catalog = new AssetCatalog { Summary = null!, Names = [], Exports = [], Imports = [],
            Assets = [water, system], ProtectionProviderName = "" };
        Assert(ParticleEffects.ResolvePlaybackPath(catalog, "FX_Test.Dust") == system.ObjectPath &&
            ParticleEffects.ResolvePlaybackPath(catalog, "FX_Test.Water.Dust") == water.ObjectPath &&
            ParticleEffects.ResolvePlaybackPath(catalog, "FX_Test.Other.Dust") == null, "qualified particle lookup");
    }

    private static void TestTintSelected()
    {
        // Header, then gold, white, blue, purple and a darkening (negative) colour.
        float[] table = [0, 2, 2, 1.6f, 0.4f, 1, 1, 1, 0.1f, 0.2f, 2, 0.6f, 0.1f, 1, -1, -1, -1];
        var red = new ParticleEffectTint(1, 0, 0);
        var gold = ParticleEffects.TintSelected(table, red, 1, ColourSelection.ColourRange, 45, 25);
        Assert(gold[..2].SequenceEqual(table[..2]) && gold[2..5].SequenceEqual(new[] { 2f, 0, 0 }) && gold[5..].SequenceEqual(table[5..]),
            "a gold hue range did not tint only the gold colour at its own brightness: " + string.Join(",", gold));
        var blue = ParticleEffects.TintSelected(table, red, 1, ColourSelection.ColourRange, 225, 20);
        Assert(blue[8..11].SequenceEqual(new[] { 2f, 0, 0 }) && blue[2..8].SequenceEqual(table[2..8]) && blue[11..].SequenceEqual(table[11..]),
            "a blue hue range did not tint only the blue colour: " + string.Join(",", blue));
        var white = ParticleEffects.TintSelected(table, red, 1, ColourSelection.LightAreas, 0, 0);
        Assert(white[5..8].SequenceEqual(new[] { 1f, 0, 0 }) && white[2..5].SequenceEqual(table[2..5]) && white[8..].SequenceEqual(table[8..]),
            "light areas did not tint only the white colour");
        var scale = ParticleEffects.TintSelected(table, red, 1, ColourSelection.LightAreas, 0, 0, baseColour: false);
        Assert(scale.SequenceEqual(table), "a scale-over-life table's neutral (unchanging) multiplier was tinted");

        var everything = new ParticleEffectRecipe(red);
        var bluesOnly = everything with { TintSelection = ColourSelection.ColourRange, TintHue = 225, TintRange = 20 };
        var goldTable = new ParticleValueTable(null!, "", "startcolor", ParticleTableKind.Color, 0, [0, 1, 1, 0.8f, 0.2f]);
        Assert(ParticleEffects.Apply(goldTable, everything)[2..].SequenceEqual(new[] { 1f, 0, 0 }) &&
               ParticleEffects.Apply(goldTable, bluesOnly)[2..].SequenceEqual(new[] { 1, 0.8f, 0.2f }),
            "the recipe's colour range did not decide whether a gold colour is tinted");
        var web = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
        var json = System.Text.Json.JsonSerializer.Serialize(bluesOnly, web);
        var page = System.Text.Json.JsonSerializer.Deserialize<ParticleEffectRecipe>(
            """{"tint":{"red":1,"green":0,"blue":0},"tintStrength":1,"tintSelection":"ColourRange","tintHue":225,"tintRange":20}""", web);
        Assert(json.Contains("\"tintSelection\":\"ColourRange\"") &&
               page is { TintSelection: ColourSelection.ColourRange, TintHue: 225, TintRange: 20 },
            "the colour range did not travel to and from the effect editor's page by name: " + json);
    }

    private static readonly UnrealNameEntry[] Names = new[] { "none", "lifetime", "structproperty", "rawdistributionfloat",
        "distribution", "objectproperty", "lookuptable", "arrayproperty", "bkillondeactivate", "boolproperty",
        "emitterloops", "intproperty", "lodvalidity", "byteproperty" }
        .Select((value, index) => new UnrealNameEntry(index, value, 0)).ToArray();

    private static int Name(string value) => Array.FindIndex(Names, name => name.Value == value);

    // A ParticleModuleLifetime as the client stores it: net index, a RawDistributionFloat whose LookupTable holds
    // [header, header, 0.14, 0.14], a one-byte bool, an int tag with its extra name, a byte enum and None.
    private static byte[] LifetimeModule()
    {
        var stream = new MemoryStream();
        var writer = new BinaryWriter(stream);
        void Tag(string name, string type, int size) { writer.Write(Name(name)); writer.Write(0); writer.Write(Name(type)); writer.Write(0); writer.Write(size); writer.Write(0); }
        void NameRef(string name) { writer.Write(Name(name)); writer.Write(0); }
        writer.Write(14887);
        var nested = new MemoryStream();
        var inner = new BinaryWriter(nested);
        void InnerTag(string name, string type, int size) { inner.Write(Name(name)); inner.Write(0); inner.Write(Name(type)); inner.Write(0); inner.Write(size); inner.Write(0); }
        InnerTag("distribution", "objectproperty", 4); inner.Write(0);
        InnerTag("lookuptable", "arrayproperty", 20); inner.Write(4); inner.Write(0.14f); inner.Write(0.14f); inner.Write(0.14f); inner.Write(0.14f);
        inner.Write(Name("none")); inner.Write(0);
        Tag("lifetime", "structproperty", (int)nested.Length); NameRef("rawdistributionfloat"); writer.Write(nested.ToArray());
        Tag("bkillondeactivate", "boolproperty", 0); writer.Write((byte)1);
        Tag("emitterloops", "intproperty", 4); NameRef("none"); writer.Write(1);
        Tag("lodvalidity", "byteproperty", 1); NameRef("none"); writer.Write((byte)3);
        NameRef("none");
        return stream.ToArray();
    }

    private static void TestPropertyStream()
    {
        var bytes = LifetimeModule();
        var properties = ParticlePropertyStream.Read(bytes, Names) ?? throw new InvalidOperationException("the stream was not read");
        Assert(properties.Select(property => property.Name).SequenceEqual(["lifetime", "bkillondeactivate", "emitterloops", "lodvalidity"]),
            "properties were not read in order: " + string.Join(", ", properties.Select(property => property.Name)));
        var table = properties[0].Child("lookuptable") ?? throw new InvalidOperationException("the nested table is missing");
        Assert(properties[0].StructName == "rawdistributionfloat" && table.Size == 20 &&
               BitConverter.ToSingle(bytes, table.ValueOffset + 4) == 0.14f, "the LookupTable value offset is wrong");
        Assert(bytes[properties[1].ValueOffset] == 1 && BitConverter.ToInt32(bytes, properties[2].ValueOffset) == 1 &&
               bytes[properties[3].ValueOffset] == 3, "bool, int or byte values were read from the wrong place");
        Assert(ParticlePropertyStream.Read(bytes.AsSpan(0, bytes.Length - 1), Names) is null, "a cut-off stream was accepted");
    }

    private static void TestDefaults()
    {
        Assert(ParticlePropertyStream.IsDefaultOnly(new byte[12], Names) &&
               !ParticlePropertyStream.IsDefaultOnly(new byte[11], Names), "empty module tags were not validated");
        var original = new Dictionary<string, object> { ["randomseeds"] = new[] { 74 }, ["reset"] = true };
        var defaults = new Dictionary<string, object> { ["spinaxis"] = "z", ["power"] = 100f, ["randomseedinfo"] = original };
        var seed = new Dictionary<string, object> { ["reset"] = false };
        var values = new Dictionary<string, object> { ["power"] = 0f, ["randomseedinfo"] = seed };
        ParticleEffectModels.Inherit(values, defaults);
        var turns = new ParticleTableModel([0, 1, 0, 0, 0, 1, 1, 1], 3, 6, 0, 0, null) { Operation = 2 };
        var rotation = new ParticleProperty("startrotation", "structproperty", "rawdistributionvector", 0, 0, 5,
            [new("distribution", "objectproperty", null, 0, 0, 4, []), new("op", "byteproperty", null, 0, 4, 1, [])]);
        var extremes = turns.WithOverrides([0, 0, 0, 0, 3], rotation);
        Assert(extremes.Operation == 3 && turns.Operation == 2 && extremes.Values == turns.Values,
            "a seeded rotation lost its extremes-only override or altered the shared class default");
        var textures = new Dictionary<string, string> { ["emissive_tex"] = "flare" };
        Assert(ParticleMaterialInfo.ResolveLabel("fx_e_adba", textures) == "flare" &&
               ParticleMaterialInfo.ResolveLabel("spark", textures) == "spark", "a flare used the master's label or replaced another texture");
        textures["emissive_tex"] = "fx_e_adsi";
        Assert(ParticleMaterialInfo.ResolveLabel("fx_e_adba", textures) == "null", "an unbound sprite used an editor label");
        Assert(ParticleMaterialInfo.IsEditorLabel("cache/FX_E_TRMAC.png") && ParticleMaterialInfo.IsEditorLabel("fx_e_mase") &&
            !ParticleMaterialInfo.IsEditorLabel("fx_e_noise_002.png") &&
            ParticleMaterialInfo.ResolveLabel("fx_e_normal", textures) == null, "a master label was sampled or genuine noise suppressed");
        Assert(values["spinaxis"] is "z" && values["power"] is 0f, "explicit zero was lost");
        Assert(seed["randomseeds"] is int[] { Length: 1 } seeds && seeds[0] == 74 && seed["reset"] is false &&
               original["reset"] is true, "a partial seed override changed the inherited settings");
    }

    private static void TestBoneNames()
    {
        var property = new ParticleProperty("validassociatedbones", "arrayproperty", null, 0, 1, 20, []);
        byte[] bytes = [0, 2,0,0,0, 1,0,0,0, 0,0,0,0, 2,0,0,0, 0,0,0,0];
        UnrealNameEntry[] names = [new(0, "None", 0), new(1, "b_root", 0), new(2, "b_head", 0)];
        Assert(ParticlePropertyStream.ReadNameArray(bytes, property, names) is ["b_root", "b_head"], "lost the bone order");
        Assert(ParticlePropertyStream.ReadNameArray(bytes.AsSpan(0, 20), property, names) is null, "accepted truncated data");
        bytes[13] = 3;
        Assert(ParticlePropertyStream.ReadNameArray(bytes, property, names) is null, "accepted a missing name");
    }

    private static void TestTint()
    {
        // Header, then an orange sample, a white HDR sample, a darkening sample and a red-with-negative sample.
        float[] table = [0.3f, 9f, 1f, 0.5f, 0f, 3f, 3f, 3f, -1f, -1f, -1f, 9f, -1f, 0.5f];
        var red = ParticleEffects.Tint(table, new ParticleEffectTint(2, 0.1f, 0));
        Assert(red[0] == 0.3f && red[1] == 9f, "the table header was changed");
        static bool Near(IEnumerable<float> actual, float[] expected) => actual.Zip(expected).All(pair => Math.Abs(pair.First - pair.Second) < 1e-5f);
        Assert(Near(red.Skip(2).Take(3), [1f, 0.05f, 0f]) && Near(red.Skip(5).Take(3), [3f, 0.15f, 0f]),
            "colours did not take the hue at their own brightness: " + string.Join(", ", red));
        Assert(red.Skip(8).Take(3).SequenceEqual([-1f, -1f, -1f]), "a darkening colour was tinted");
        Assert(Near(red.Skip(11).Take(3), [9f, 0.45f, 0f]), "a colour with a negative channel was not tinted by its strongest channel");
        Assert(!new ParticleEffectTint(0, 0, 0).IsValid && !new ParticleEffectTint(-1, 1, 1).IsValid && new ParticleEffectTint(1, 0, 0).IsValid,
            "tints without colour or with negative channels were accepted");
    }

    private static void TestPatches()
    {
        var bytes = LifetimeModule();
        var table = ParticlePropertyStream.Read(bytes, Names)![0].Child("lookuptable")!;
        var patch = new ParticleEffectPatch("pkg.system.module", "particlemodulelifetime", 3, 0, bytes.Length, new string('0', 64),
            "lifetime", table.ValueOffset + 4, [0.14f, 0.14f, 0.14f, 0.14f], [0.14f, 0.14f, 0.5f, 0.5f]);
        var patched = ParticleEffects.ApplyPatches(bytes, [patch]);
        Assert(patched.Length == bytes.Length && BitConverter.ToSingle(patched, table.ValueOffset + 12) == 0.5f &&
               patched.Take(table.ValueOffset).SequenceEqual(bytes.Take(table.ValueOffset)),
            "the patch did not write only its own values");
        Assert(ParticlePropertyStream.Read(patched, Names) is not null, "the patched export no longer reads through");
        try
        {
            ParticleEffects.ApplyPatches(patched, [patch]);
            throw new InvalidOperationException("a patch was written over values it was not made for");
        }
        catch (InvalidDataException)
        {
        }
        Assert(ParticleEffects.ContentSha256([patch]) != ParticleEffects.ContentSha256([patch with { Value = [0.14f, 0.14f, 0.6f, 0.5f] }]),
            "the content hash ignores patched values");
    }

    private static void TestRecipe()
    {
        // Apply only reads the table's kind, property and values.
        static ParticleValueTable Table(string property, ParticleTableKind kind, params float[] values) =>
            new(null!, new string('0', 64), property, kind, 0, values);
        var recipe = new ParticleEffectRecipe(new ParticleEffectTint(1, 0, 0), 1, Brightness: 2, Opacity: 0.5f, Size: 3, Lifetime: 1.5f, SpawnRate: 4, Speed: 0.25f);
        Assert(ParticleEffects.Apply(Table("startcolor", ParticleTableKind.Color, 1, 1, 0.5f, 0.5f, 0.5f), recipe).SequenceEqual([2f, 2f, 1f, 0f, 0f]),
            "a base colour was not tinted, then brightened with its header");
        Assert(ParticleEffects.Apply(Table("colorscaleoverlife", ParticleTableKind.Color, 1, 1, 0.5f, 0.5f, 0.5f), recipe).SequenceEqual([1f, 1f, 0.5f, 0f, 0f]),
            "a colour scale over life was brightened as well as the base colour");
        Assert(ParticleEffects.Apply(Table("startalpha", ParticleTableKind.Alpha, 1, 1, 0.8f), recipe).SequenceEqual([0.5f, 0.5f, 0.4f]) &&
               ParticleEffects.Apply(Table("alphascaleoverlife", ParticleTableKind.Alpha, 1, 1, 0.8f), recipe).SequenceEqual([1f, 1f, 0.8f]),
            "opacity did not scale the base alpha only");
        Assert(ParticleEffects.Apply(Table("startsize", ParticleTableKind.Size, 10, 20, 15), recipe).SequenceEqual([30f, 60f, 45f]) &&
               ParticleEffects.Apply(Table("lifetime", ParticleTableKind.Lifetime, 2, 2, 2), recipe).SequenceEqual([3f, 3f, 3f]) &&
               ParticleEffects.Apply(Table("spawnrate", ParticleTableKind.SpawnRate, 5, 5, 5), recipe).SequenceEqual([20f, 20f, 20f]) &&
               ParticleEffects.Apply(Table("startvelocity", ParticleTableKind.Speed, 8, 8, 8), recipe).SequenceEqual([2f, 2f, 2f]),
            "size, lifetime, spawn rate or speed did not scale their tables");
        var unchanged = Table("startsize", ParticleTableKind.Size, 10, 20, 15);
        Assert(ParticleEffects.Apply(unchanged, ParticleEffectRecipe.Unchanged).SequenceEqual(unchanged.Values) && ParticleEffectRecipe.Unchanged.IsUnchanged,
            "the unchanged settings changed a table");
        Assert(!(recipe with { Size = -1 }).IsValid && !(recipe with { Speed = ParticleEffectRecipe.MaximumMultiplier + 1 }).IsValid &&
               !(recipe with { Tint = new ParticleEffectTint(0, 0, 0) }).IsValid && recipe.IsValid,
            "settings out of range were accepted");
    }
}
