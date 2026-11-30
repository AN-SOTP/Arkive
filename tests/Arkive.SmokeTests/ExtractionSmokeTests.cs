using System.Numerics;
using Arkive.Core.Extraction;

namespace Arkive.SmokeTests;

/// <summary>The groundwork every export shares: the glTF writer, the check run on what it wrote, and the list of files written.</summary>
internal static class ExtractionSmokeTests
{
    internal static IReadOnlyList<SmokeTestCase> Cases { get; } =
    [
        new("writes a glTF scene whose buffers, meshes, nodes, lights and animations hang together", TestGltfBuilder),
        new("finds a glTF file's broken indices, short buffers and missing pictures", TestGltfCheck),
        new("lists exported files, skips unchanged ones on a second run and refuses paths outside the folder", TestExportManifest),
    ];

    private static void TestGltfBuilder()
    {
        var directory = Path.Combine(fixtureDirectory, "extraction-gltf");
        Directory.CreateDirectory(Path.Combine(directory, "textures"));
        File.WriteAllBytes(Path.Combine(directory, "textures", "stone wall.png"), [1, 2, 3]);
        var path = Path.Combine(directory, "scene.gltf");
        using (var gltf = GltfBuilder.ToFile(path))
        {
            var mesh = AddTriangle(gltf, gltf.AddTexture("textures/stone wall.png"));
            Assert(gltf.AddTexture("textures\\stone wall.png") == 0, "the same picture was listed twice");
            var first = gltf.AddNode(new JsonObject { ["name"] = "piece 1", ["mesh"] = mesh, ["matrix"] = GltfBuilder.Matrix(Matrix4x4.CreateTranslation(1, 2, 3)) });
            var second = gltf.AddNode(new JsonObject { ["name"] = "piece 2", ["mesh"] = mesh, ["translation"] = GltfBuilder.Numbers(4, 5, 6) });
            var light = gltf.AddNode(new JsonObject
            {
                ["name"] = "lamp",
                ["extensions"] = gltf.AddLight(new JsonObject { ["type"] = "point", ["color"] = GltfBuilder.Numbers(1, 0.5f, 0.25f), ["intensity"] = 40 }),
            });
            var times = gltf.AddFloats([0f, 0.5f, 1f], "SCALAR", bounds: true);
            var moves = gltf.AddFloats([4, 5, 6, 4, 6, 6, 4, 5, 6], "VEC3");
            gltf.AddAnimation(new JsonObject
            {
                ["name"] = "bob",
                ["samplers"] = new JsonArray(new JsonObject { ["input"] = times, ["output"] = moves, ["interpolation"] = "LINEAR" }),
                ["channels"] = new JsonArray(new JsonObject { ["sampler"] = 0, ["target"] = new JsonObject { ["node"] = second, ["path"] = "translation" } }),
            });
            var root = gltf.AddNode(new JsonObject { ["name"] = "map", ["children"] = new JsonArray(first, second, light) });
            gltf.AddScene("map", [root]);
            gltf.AssetExtras["units"] = "metres";
            gltf.Save();
        }

        var problems = GltfCheck.File(path);
        Assert(problems.Count == 0, "the written scene has problems: " + string.Join(" | ", problems));
        var document = JsonNode.Parse(File.ReadAllText(path))!;
        var buffer = File.ReadAllBytes(GltfBuilder.BufferPath(path));
        Assert(document["buffers"]![0]!["byteLength"]!.GetValue<long>() == buffer.Length && buffer.Length % 4 == 0 &&
               document["buffers"]![0]!["uri"]!.GetValue<string>() == "scene.bin",
            "the buffer file is not the length the scene says, or not named beside it");
        Assert(document["nodes"]!.AsArray().Count == 4 && document["meshes"]!.AsArray().Count == 1 &&
               document["nodes"]![0]!["mesh"]!.GetValue<int>() == document["nodes"]![1]!["mesh"]!.GetValue<int>(),
            "two placements do not share one mesh");
        var matrix = document["nodes"]![0]!["matrix"]!.AsArray().Select(value => value!.GetValue<float>()).ToArray();
        Assert(matrix.Length == 16 && matrix[12] == 1 && matrix[13] == 2 && matrix[14] == 3 && matrix[15] == 1,
            "a transform's move is not in the last column: " + string.Join(',', matrix));
        Assert(document["images"]![0]!["uri"]!.GetValue<string>() == "textures/stone%20wall.png", "a picture's path is not written as a relative URI");
        Assert(document["extensionsUsed"]![0]!.GetValue<string>() == GltfBuilder.LightsExtension &&
               document["extensions"]![GltfBuilder.LightsExtension]!["lights"]!.AsArray().Count == 1 &&
               document["nodes"]![2]!["extensions"]![GltfBuilder.LightsExtension]!["light"]!.GetValue<int>() == 0,
            "the light is not declared and referenced");
        var position = document["accessors"]![0]!;
        Assert(position["min"]!.AsArray().Select(value => value!.GetValue<float>()).SequenceEqual([0f, 0f, 0f]) &&
               position["max"]!.AsArray().Select(value => value!.GetValue<float>()).SequenceEqual([1f, 1f, 0f]),
            "positions have no bounds");
        Assert(document["asset"]!["extras"]!["units"]!.GetValue<string>() == "metres", "facts about the file were not written");

        // The same content in memory, as one .glb.
        using var memory = new GltfBuilder();
        memory.AddScene("one", [memory.AddNode(new JsonObject { ["mesh"] = AddTriangle(memory, null) })]);
        var glb = memory.ToGlb();
        Assert(BinaryPrimitives.ReadUInt32LittleEndian(glb) == 0x46546C67 && BinaryPrimitives.ReadInt32LittleEndian(glb.AsSpan(8)) == glb.Length,
            "the .glb header is wrong");
        Assert(GltfCheck.Glb(glb).Count == 0, "the .glb has problems: " + string.Join(" | ", GltfCheck.Glb(glb)));

        // A file that is never saved leaves no half-written buffer behind.
        var abandoned = Path.Combine(directory, "abandoned.gltf");
        using (var gltf = GltfBuilder.ToFile(abandoned)) AddTriangle(gltf, null);
        Assert(!File.Exists(abandoned) && !File.Exists(GltfBuilder.BufferPath(abandoned)), "an abandoned export left files behind");
    }

    private static int AddTriangle(GltfBuilder gltf, int? texture)
    {
        var positions = gltf.AddFloats([0, 0, 0, 1, 0, 0, 0, 1, 0], "VEC3", bounds: true, target: GltfBuilder.ArrayBuffer);
        var uvs = gltf.AddFloats([0, 0, 1, 0, 0, 1], "VEC2", target: GltfBuilder.ArrayBuffer);
        var indices = gltf.AddIndices([0, 1, 2]);
        var pbr = new JsonObject { ["baseColorFactor"] = GltfBuilder.Numbers(1, 1, 1, 1) };
        if (texture is { } index) pbr["baseColorTexture"] = new JsonObject { ["index"] = index };
        var material = gltf.AddMaterial(new JsonObject { ["name"] = "stone", ["pbrMetallicRoughness"] = pbr });
        return gltf.AddMesh(new JsonObject
        {
            ["name"] = "triangle",
            ["primitives"] = new JsonArray(new JsonObject
            {
                ["attributes"] = new JsonObject { ["POSITION"] = positions, ["TEXCOORD_0"] = uvs },
                ["indices"] = indices,
                ["material"] = material,
            }),
        });
    }

    private static void TestGltfCheck()
    {
        var directory = Path.Combine(fixtureDirectory, "extraction-check");
        Directory.CreateDirectory(directory);
        string Write(string name, Action<JsonNode> change, bool withPicture = false)
        {
            var path = Path.Combine(directory, name + ".gltf");
            using (var gltf = new GltfBuilder())
            {
                var mesh = AddTriangle(gltf, withPicture ? gltf.AddTexture("missing.png") : null);
                var node = gltf.AddNode(new JsonObject { ["mesh"] = mesh });
                var times = gltf.AddFloats([0f, 1f], "SCALAR", bounds: true);
                var values = gltf.AddFloats([0, 0, 0, 1, 1, 1], "VEC3");
                gltf.AddAnimation(new JsonObject
                {
                    ["samplers"] = new JsonArray(new JsonObject { ["input"] = times, ["output"] = values }),
                    ["channels"] = new JsonArray(new JsonObject { ["sampler"] = 0, ["target"] = new JsonObject { ["node"] = node, ["path"] = "translation" } }),
                });
                gltf.AddScene("s", [node]);
                gltf.Save(path);
            }
            var document = JsonNode.Parse(File.ReadAllText(path))!;
            change(document);
            File.WriteAllText(path, document.ToJsonString());
            return path;
        }

        Assert(GltfCheck.File(Write("sound", _ => { })).Count == 0, "an untouched file was reported broken");
        (string Name, Action<JsonNode> Change, string Expected)[] cases =
        [
            ("node-mesh", document => document["nodes"]![0]!["mesh"] = 7, "names mesh 7"),
            ("scene-node", document => document["scenes"]![0]!["nodes"] = new JsonArray(3), "A scene names node 3"),
            ("view-length", document => document["bufferViews"]![0]!["byteLength"] = 4000, "lies outside"),
            ("accessor-count", document => document["accessors"]![0]!["count"] = 30, "does not fit its buffer view"),
            ("attribute-count", document => document["accessors"]![1]!["count"] = 2, "TEXCOORD_0 has 2 elements"),
            ("material", document => document["meshes"]![0]!["primitives"]![0]!["material"] = 4, "names material 4"),
            ("animation-node", document => document["animations"]![0]!["channels"]![0]!["target"]!["node"] = 9, "naming node 9"),
            ("animation-count", document => document["accessors"]![4]!["count"] = 1, "2 times but 1 values"),
            ("version", document => document["asset"]!["version"] = "1.0", "asset.version"),
        ];
        foreach (var (name, change, expected) in cases)
        {
            var problems = GltfCheck.File(Write(name, change));
            Assert(problems.Any(problem => problem.Contains(expected, StringComparison.Ordinal)),
                $"a file with a broken {name} was not reported ({expected}): " + string.Join(" | ", problems));
        }

        // An index that points past the vertices is found by reading the buffer.
        var indexed = Write("index", _ => { });
        var bufferPath = GltfBuilder.BufferPath(indexed);
        var bytes = File.ReadAllBytes(bufferPath);
        var view = JsonNode.Parse(File.ReadAllText(indexed))!["bufferViews"]![2]!;
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(view["byteOffset"]!.GetValue<int>() + 2), 50);
        File.WriteAllBytes(bufferPath, bytes);
        Assert(GltfCheck.File(indexed).Any(problem => problem.Contains("index 50", StringComparison.Ordinal)), "an index past the vertices was not reported");

        var pictured = Write("picture", _ => { }, withPicture: true);
        Assert(GltfCheck.File(pictured).Any(problem => problem.Contains("missing.png", StringComparison.Ordinal)), "a missing picture was not reported");
        Assert(GltfCheck.File(pictured, imagesMustExist: false).Count == 0, "a missing picture was reported when pictures were not asked for");
        File.Delete(GltfBuilder.BufferPath(pictured));
        Assert(GltfCheck.File(pictured, imagesMustExist: false).Any(problem => problem.Contains("buffer file", StringComparison.Ordinal)), "a missing buffer file was not reported");
    }

    private static void TestExportManifest()
    {
        var root = Path.Combine(fixtureDirectory, "extraction-manifest");
        var manifest = new ExportManifest(root);
        var relative = "textures/rock/rock_d.png";
        Directory.CreateDirectory(Path.GetDirectoryName(manifest.PathOf(relative))!);
        File.WriteAllBytes(manifest.PathOf(relative), [1, 2, 3, 4]);
        Assert(!manifest.Has(relative), "a file that was never written down counts as exported");
        var added = manifest.Add(relative, "texture", "rock.rock_d");
        Assert(added.Bytes == 4 && added.Sha256 == Convert.ToHexString(SHA256.HashData([1, 2, 3, 4])) && manifest.Has("textures\\rock\\rock_d.png"),
            "the file's size and SHA-256 were not written down");
        manifest.Skip("rock.rock_lut", "The texture could not be read.");
        manifest.Skip("rock.rock_lut", "The texture could not be read.");
        manifest.Fact("zone", "41001");
        manifest.FinishUnit("mesh:rock.rock_sm", "v1", [relative]);
        manifest.Save();
        Assert(manifest.Skipped.Count == 1, "one skipped object was listed twice");

        var again = new ExportManifest(root);
        Assert(again.Files.Count == 1 && again.Files[0].Source == "rock.rock_d" && again.Fact("zone") == "41001", "the saved list did not read back");
        Assert(again.Has(relative) && again.UnitDone("mesh:rock.rock_sm", "v1"), "an unchanged file would be written again");
        Assert(!again.UnitDone("mesh:rock.rock_sm", "v2"), "work whose inputs changed counts as done");
        Assert(again.Under("textures/rock").Count == 1 && again.Under("meshes").Count == 0, "files are not found by their folder");

        // A file changed since the export is written again, and so is one that is gone.
        File.WriteAllBytes(manifest.PathOf(relative), [1, 2, 3, 5]);
        var changed = new ExportManifest(root);
        Assert(!changed.Has(relative) && !changed.UnitDone("mesh:rock.rock_sm", "v1"), "a changed file counts as exported");
        File.Delete(manifest.PathOf(relative));
        Assert(!new ExportManifest(root).Has(relative), "a deleted file counts as exported");

        foreach (var outside in new[] { "..\\outside.txt", "textures/../../outside.txt", Path.Combine(Path.GetTempPath(), "outside.txt") })
        {
            try
            {
                _ = manifest.PathOf(outside);
                throw new InvalidDataException("a path outside the export folder was accepted: " + outside);
            }
            catch (InvalidOperationException)
            {
            }
        }
        Assert(ExportManifest.SafeName("a:b/c*d?.") == "a_b_c_d_" && ExportManifest.SafeName("...") == "_", "object names are not made into file names");
        Assert(manifest.Relative(manifest.PathOf("a\\b.txt")) == "a/b.txt", "a relative path is not written with forward slashes");

        // A 2x1 picture as .tga: 18 header bytes, then blue, green, red, alpha.
        var tga = TgaImage.Encode(new RgbaImage(2, 1, [10, 20, 30, 40, 50, 60, 70, 80]));
        Assert(tga.Length == 26 && tga[2] == 2 && tga[12] == 2 && tga[14] == 1 && tga[16] == 32 &&
               tga.AsSpan(18).SequenceEqual(new byte[] { 30, 20, 10, 40, 70, 60, 50, 80 }), "the .tga picture is wrong");
        Assert(ExportTextures.RelativePath("BG_Rock", "Rock_D", ExportTextureFormat.Dds) == "textures/bg_rock/rock_d.dds", "a texture's place in the export is wrong");
    }
}
