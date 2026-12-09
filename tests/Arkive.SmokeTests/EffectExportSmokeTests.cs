using Arkive.Core.Extraction;
using Arkive.Core.Skills;

namespace Arkive.SmokeTests;

/// <summary>Exports of particle effects: the per-system data dump and the skill timing table.</summary>
internal static class EffectExportSmokeTests
{
    internal static IReadOnlyList<SmokeTestCase> Cases { get; } =
    [
        new("effect export writes a system's emitters, levels, modules, curves and tables as JSON and keeps unknown values raw", TestSystemDump),
        new("effect export writes a skill table with effect timings, sockets, projectiles and sound events", TestSkillTable),
    ];

    private static readonly string[] Names =
    [
        "None", "core", "engine", "package", "class", "particlesystem", "particlespriteemitter", "particlelodlevel", "particlemodulerequired",
        "particlemodulelifetime", "distributionfloatconstantcurve", "materialinstanceconstant", "fx_m_test", "mi_test",
        "par_test", "particlespriteemitter_0", "particlelodlevel_0", "particlemodulerequired_0", "particlemodulelifetime_0", "distributionfloatconstantcurve_0",
        "emitters", "arrayproperty", "lodlevels", "requiredmodule", "objectproperty", "modules", "emittername", "nameproperty", "smoke",
        "lifetime", "structproperty", "rawdistributionfloat", "distribution", "lookuptable", "constantcurve", "interpcurvefloat", "points",
        "inval", "floatproperty", "outval", "arrivetangent", "leavetangent", "interpmode", "byteproperty", "einterpcurvemode", "cim_linear",
        "material", "mysteryvalue", "mysteryproperty", "bkillondeactivate", "boolproperty",
    ];

    private static int N(string name) => Array.IndexOf(Names, name) is var index and >= 0 ? index : throw new ArgumentException(name);

    // A tagged property stream as the client writes it: tags of name, type, size and index, an extra name after a
    // struct, byte or int tag, a one-byte value for a bool, and None at the end.
    private sealed class Properties
    {
        private readonly MemoryStream _stream = new();
        private readonly BinaryWriter _writer;

        public Properties() => _writer = new BinaryWriter(_stream);

        private void Tag(string name, string type, int size)
        {
            _writer.Write(N(name)); _writer.Write(0); _writer.Write(N(type)); _writer.Write(0); _writer.Write(size); _writer.Write(0);
        }

        private void Name(string name) { _writer.Write(N(name)); _writer.Write(0); }

        public Properties Object(string name, int reference) { Tag(name, "objectproperty", 4); _writer.Write(reference); return this; }

        public Properties Objects(string name, params int[] references)
        {
            Tag(name, "arrayproperty", 4 + references.Length * 4);
            _writer.Write(references.Length);
            foreach (var reference in references) _writer.Write(reference);
            return this;
        }

        public Properties Floats(string name, params float[] values)
        {
            Tag(name, "arrayproperty", 4 + values.Length * 4);
            _writer.Write(values.Length);
            foreach (var value in values) _writer.Write(value);
            return this;
        }

        public Properties Float(string name, float value) { Tag(name, "floatproperty", 4); _writer.Write(value); return this; }

        public Properties NameValue(string name, string value) { Tag(name, "nameproperty", 8); Name(value); return this; }

        public Properties Enum(string name, string type, string value) { Tag(name, "byteproperty", 8); Name(type); Name(value); return this; }

        public Properties Bool(string name, bool value) { Tag(name, "boolproperty", 0); _writer.Write((byte)(value ? 1 : 0)); return this; }

        public Properties Struct(string name, string type, Properties inner)
        {
            var bytes = inner.End();
            Tag(name, "structproperty", bytes.Length); Name(type); _writer.Write(bytes);
            return this;
        }

        public Properties Structs(string name, params Properties[] elements)
        {
            var bytes = elements.Select(element => element.End()).ToArray();
            Tag(name, "arrayproperty", 4 + bytes.Sum(element => element.Length));
            _writer.Write(elements.Length);
            foreach (var element in bytes) _writer.Write(element);
            return this;
        }

        public Properties Unknown(string name, string type, byte[] value) { Tag(name, type, value.Length); _writer.Write(value); return this; }

        public byte[] End()
        {
            Name("None");
            return _stream.ToArray();
        }

        // An object's bytes: its net index, then its properties.
        public byte[] Object()
        {
            var properties = End();
            return [.. BitConverter.GetBytes(0), .. properties];
        }
    }

    private static Properties Point(float time, float value) =>
        new Properties().Float("inval", time).Float("outval", value).Float("arrivetangent", 0.5f).Float("leavetangent", -0.5f)
            .Enum("interpmode", "einterpcurvemode", "cim_linear");

    /// <summary>A package with one particle system: an emitter, a detail level, a required module and a lifetime module with a curve.</summary>
    private static void WriteEffectPackage(string path)
    {
        using var names = new MemoryStream();
        using (var writer = new BinaryWriter(names, Encoding.UTF8, leaveOpen: true))
            foreach (var name in Names) { WriteUnrealString(writer, name); writer.Write(0x0007001000000000UL); }
        // -1 core, -2 engine, -3..-8 classes in engine, -9 the material's package, -10 the material.
        (string Package, string Class, int Outer, string Name)[] imports =
        [
            ("core", "package", 0, "core"), ("core", "package", 0, "engine"),
            ("core", "class", -2, "particlesystem"), ("core", "class", -2, "particlespriteemitter"), ("core", "class", -2, "particlelodlevel"),
            ("core", "class", -2, "particlemodulerequired"), ("core", "class", -2, "particlemodulelifetime"),
            ("core", "class", -2, "distributionfloatconstantcurve"),
            ("core", "package", 0, "fx_m_test"), ("engine", "materialinstanceconstant", -9, "mi_test"),
        ];
        using var importBytes = new MemoryStream();
        using (var writer = new BinaryWriter(importBytes, Encoding.UTF8, leaveOpen: true))
            foreach (var (package, @class, outer, name) in imports)
            {
                WriteNameReference(writer, N(package)); WriteNameReference(writer, N(@class)); writer.Write(outer); WriteNameReference(writer, N(name));
            }

        var curve = new Properties().Struct("constantcurve", "interpcurvefloat", new Properties().Structs("points", Point(0, 1), Point(1, 2))).Object();
        var lifetime = new Properties()
            .Struct("lifetime", "rawdistributionfloat", new Properties().Object("distribution", 6).Floats("lookuptable", 1, 2, 1, 2))
            .Object();
        var required = new Properties().Object("material", -10).Bool("bkillondeactivate", true)
            .Unknown("mysteryvalue", "mysteryproperty", [0xAB, 0xCD, 0xEF]).Object();
        var level = new Properties().Object("requiredmodule", 4).Objects("modules", 5).Object();
        var emitter = new Properties().NameValue("emittername", "smoke").Objects("lodlevels", 3).Object();
        var system = new Properties().Objects("emitters", 2).Object();
        (int Class, int Outer, string Name, byte[] Bytes)[] exports =
        [
            (-3, 0, "par_test", system), (-4, 1, "particlespriteemitter_0", emitter), (-5, 2, "particlelodlevel_0", level),
            (-6, 1, "particlemodulerequired_0", required), (-7, 1, "particlemodulelifetime_0", lifetime), (-8, 5, "distributionfloatconstantcurve_0", curve),
        ];

        const int nameOffset = 160;
        var importOffset = nameOffset + (int)names.Length;
        var exportOffset = importOffset + (int)importBytes.Length;
        const int exportRecord = 68;
        var dependsOffset = exportOffset + exports.Length * exportRecord;
        var headerSize = dependsOffset + exports.Length * 4;
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var output = new BinaryWriter(stream);
        WriteSummary(output, headerSize, Names.Length, nameOffset, exports.Length, exportOffset, imports.Length, importOffset, dependsOffset, headerSize, []);
        while (stream.Position < nameOffset) output.Write((byte)0);
        output.Write(names.ToArray());
        output.Write(importBytes.ToArray());
        var offset = headerSize;
        foreach (var (@class, outer, name, bytes) in exports)
        {
            output.Write(@class); output.Write(0); output.Write(outer); WriteNameReference(output, N(name)); output.Write(0);
            output.Write(0U); output.Write(0x000F0005U); output.Write(bytes.Length); output.Write(offset); output.Write(0U); output.Write(0);
            output.Write(Guid.Empty.ToByteArray()); output.Write(0);
            offset += bytes.Length;
        }
        output.Write(new byte[exports.Length * 4]);
        foreach (var export in exports) output.Write(export.Bytes);
    }

    private static void TestSystemDump()
    {
        var packages = Path.Combine(fixtureDirectory, "effect-export", "Packages");
        Directory.CreateDirectory(packages);
        WriteEffectPackage(Path.Combine(packages, "fx_smoke.upk"));
        var game = ExportGame.Open(packages);
        var alias = game.PackageFiles.Keys.Single();
        var root = Path.Combine(fixtureDirectory, "effect-export", "out");

        EffectExportResult Export()
        {
            var manifest = new ExportManifest(root);
            var textures = new ExportTextures(manifest, game.Protection);
            return EffectExport.ExportAsync(game, manifest, textures,
                new EffectExportRequest { Packages = [alias], Systems = ["no_such_package.par_x"] }).GetAwaiter().GetResult();
        }

        var result = Export();
        Assert(result.Systems.Count == 1 && !result.Systems[0].Reused, "the package's one system was not exported: " + string.Join(" | ", result.Problems));
        var exported = result.Systems[0];
        // The one object not read is the material, whose package the game lacks.
        Assert(exported is { Emitters: 1, LodLevels: 1, Modules: 2, Distributions: 1, RawProperties: 1, UnreadObjects: 1 },
            $"the counts are wrong: {exported}");
        Assert(result.NotFound.SequenceEqual(["no_such_package.par_x"]), "a system of a package the game lacks was not reported as not found");
        Assert(exported.File == EffectExport.SystemPath(alias, string.Empty, "par_test") && exported.File.StartsWith("effects/", StringComparison.Ordinal),
            "the system's file is not at effects/<package>/<system>.json: " + exported.File);

        var json = JsonNode.Parse(File.ReadAllText(Path.Combine(root, exported.File)))!;
        Assert(json["format"]!.GetValue<string>() == EffectDump.Format && json["note"]!.GetValue<string>().Contains("rebuilding an effect by hand") &&
               json["what"] is not null && json["conventions"]!.AsArray().Count > 5,
            "the file does not say plainly what it is");
        var level = json["emitters"]![0]!["lodLevels"]![0]!;
        Assert(json["emitters"]![0]!["name"]!.GetValue<string>() == "smoke", "the emitter's name is missing");
        var required = level["requiredModule"]!["properties"]!;
        Assert(required["material"]!["package"]!.GetValue<string>() == "fx_m_test" && required["material"]!["object"]!.GetValue<string>() == "mi_test" &&
               required["material"]!["class"]!.GetValue<string>() == "materialinstanceconstant",
            "the material reference is not written as package and object: " + required["material"]!.ToJsonString());
        Assert(required["bkillondeactivate"]!.GetValue<bool>(), "a one-byte bool was not read");
        Assert(required["mysteryvalue"]!["raw"]!.GetValue<string>() == "ABCDEF" && required["mysteryvalue"]!["size"]!.GetValue<int>() == 3 &&
               required["mysteryvalue"]!["type"]!.GetValue<string>() == "mysteryproperty",
            "a value of an unknown type was not kept as raw bytes");
        var lifetime = level["modules"]![0]!["properties"]!["lifetime"]!;
        Assert(lifetime["lookuptable"]!.AsArray().Select(value => value!.GetValue<float>()).SequenceEqual([1f, 2f, 1f, 2f]),
            "the baked lookup table is not a list of floats");
        var points = lifetime["distribution"]!["properties"]!["constantcurve"]!["points"]!.AsArray();
        Assert(lifetime["distribution"]!["class"]!.GetValue<string>() == "distributionfloatconstantcurve" && points.Count == 2 &&
               points[1]!["inval"]!.GetValue<float>() == 1 && points[1]!["outval"]!.GetValue<float>() == 2 &&
               points[1]!["arrivetangent"]!.GetValue<float>() == 0.5f && points[1]!["leavetangent"]!.GetValue<float>() == -0.5f &&
               points[1]!["interpmode"]!.GetValue<string>() == "cim_linear",
            "the curve's keys (in, out, tangents, interpolation) were not written: " + lifetime.ToJsonString());
        var text = File.ReadAllText(Path.Combine(root, exported.File));
        Assert(text.Contains("\"inval\": 1.0") && text.Contains("\"emitters\": 1,"), "floats and whole numbers cannot be told apart in the file");
        var assets = json["assets"]!.AsArray();
        Assert(assets.Count == 1 && assets[0]!["kind"]!.GetValue<string>() == "material" &&
               assets[0]!["file"]!.GetValue<string>() == EffectExport.MaterialPath("fx_m_test", "mi_test") && assets[0]!["chain"] is null,
            "the material is not listed once with its own file: " + assets.ToJsonString());
        var material = JsonNode.Parse(File.ReadAllText(Path.Combine(root, EffectExport.MaterialPath("fx_m_test", "mi_test"))))!;
        Assert(material["material"]!["chain"]!.AsArray().Count == 1 && material["material"]!["chain"]![0]!["notRead"] is not null,
            "a material the game lacks is not written with the reason its settings are missing");
        Assert(File.ReadAllText(Path.Combine(root, EffectExport.ReadmeFile)).Contains("not a playable effect"), "the README does not say what the export is");

        var again = Export();
        Assert(again.Systems.Single() is { Reused: true, Emitters: 1, Modules: 2 }, "an unchanged system was written again or lost its counts");
        Assert(Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).All(file => Path.GetFullPath(file).StartsWith(Path.GetFullPath(root) + Path.DirectorySeparatorChar)),
            "a file was written outside the export folder");
        Assert(!EffectExport.SystemPath("..", "..", "..").Contains(".."), "a system's name led out of its folder");
    }

    private static void TestSkillTable()
    {
        var effect = new SkillActionNotify("PlayParticleEffect", 0.5f, 0, "WP", "FX_Smoke.Par_Test", "Bip_Hand",
            [new SkillEffectParameter("Color", 3, 0, 1, 0.5f, 0.25f), new SkillEffectParameter("Size", 1, 2, 0, 0, 0)])
        {
            Offset = [10, 0, 5], Lift = [0, 0, 150], Rotation = [-90, 0, 0], Scale = [1, 1, 1], Attach = true, Group = "FX-00",
        };
        var sound = new SkillActionNotify("AKEvent", 0.25f, 0, null, "S_Test.Test_Attack01", null, []);
        var action = new SkillAction(4200001, "attack", [new SkillActionStage("start", 1.5f, 1, [sound, effect])]);
        var projectile = new EffectProjectile(77, "data1.lpk:/Projectile/77.loa", [420000101], ["CEFSequenceSummonsActionCreateFX"],
            ["FX_Smoke.Par_Shot"], ["S_Test.Test_Hit01"]);
        var document = EffectSkillTable.Build("MN_TEST", "data3.lpk:/Action/MN_TEST.loa", [action],
            id => id == 4200001 ? [projectile] : []);

        Assert(document.Systems.SequenceEqual(["FX_Smoke.Par_Shot", "FX_Smoke.Par_Test"]), "the systems played are not listed: " + string.Join(", ", document.Systems));
        Assert(document.SoundEvents.SequenceEqual(["S_Test.Test_Attack01", "S_Test.Test_Hit01"]) && document.Projectiles == 1,
            "the sound events of the skill and its projectile are not listed: " + string.Join(", ", document.SoundEvents));
        var json = JsonNode.Parse(document.ToJson())!;
        Assert(json["format"]!.GetValue<string>() == EffectSkillTable.Format && json["note"]!.GetValue<string>().Contains("by hand"), "the table does not say what it is");
        var stage = json["skills"]![0]!["stages"]![0]!;
        Assert(stage["duration"]!.GetValue<float>() == 1.5f && stage["notifies"]!.AsArray().Count == 2, "the stage's length or events are missing");
        var played = stage["notifies"]![1]!;
        Assert(played["system"]!.GetValue<string>() == "FX_Smoke.Par_Test" && played["start"]!.GetValue<float>() == 0.5f &&
               played["socket"]!.GetValue<string>() == "Bip_Hand" && played["attach"]!.GetValue<bool>() &&
               played["offset"]!.AsArray().Select(value => value!.GetValue<float>()).SequenceEqual([10f, 0f, 5f]) &&
               played["lift"]!.AsArray().Select(value => value!.GetValue<float>()).SequenceEqual([0f, 0f, 150f]) &&
               played["rotation"]!.AsArray().Select(value => value!.GetValue<float>()).SequenceEqual([-90f, 0f, 0f]) &&
               played["parameters"]![0]!["name"]!.GetValue<string>() == "Color" &&
               played["parameters"]![0]!["vector"]!.AsArray().Select(value => value!.GetValue<float>()).SequenceEqual([1f, 0.5f, 0.25f]),
            "an effect's timing, socket, offset, lift, rotation or colour is missing: " + played.ToJsonString());
        Assert(stage["notifies"]![0]!["asset"]!.GetValue<string>() == "S_Test.Test_Attack01", "a sound event's notify does not name its event");
        var fired = json["skills"]![0]!["projectiles"]![0]!;
        Assert(fired["id"]!.GetValue<int>() == 77 && fired["skillEffects"]![0]!.GetValue<long>() == 420000101 &&
               fired["systems"]![0]!.GetValue<string>() == "FX_Smoke.Par_Shot",
            "the projectile is not listed with its hits and systems: " + fired.ToJsonString());
        Assert(json["skills"]![0]!["soundEvents"]!.AsArray().Count == 2 && json["soundEvents"]!.AsArray().Count == 2 &&
               json["projectileSystems"]![0]!.GetValue<string>() == "FX_Smoke.Par_Shot",
            "the file's lists of sound events and projectile systems are missing");
    }
}
