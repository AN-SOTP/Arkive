using System.Buffers.Binary;
using System.Text.Json.Nodes;

namespace Arkive.Core.Extraction;

/// <summary>
/// Checks that a glTF file hangs together: every index points at something, every accessor lies inside its buffer,
/// a mesh's attributes have one length, triangle indices stay inside their vertices, and animations and skins have
/// the counts they need. It reads structure, not looks; an export runs it on what it wrote before calling it done.
/// </summary>
public static class GltfCheck
{
    /// <summary>The problems of a .gltf file on disk (its .bin and the images it names are looked for beside it).</summary>
    public static IReadOnlyList<string> File(string gltfPath, bool imagesMustExist = true)
    {
        var problems = new List<string>();
        JsonNode? root;
        try { root = JsonNode.Parse(System.IO.File.ReadAllText(gltfPath)); }
        catch (Exception exception) when (exception is IOException or System.Text.Json.JsonException)
        {
            return [$"The file cannot be read as JSON: {exception.Message}"];
        }
        if (root is not JsonObject document) return ["The file is not a JSON object."];
        var directory = Path.GetDirectoryName(Path.GetFullPath(gltfPath))!;
        FileStream? buffer = null;
        try
        {
            if (document["buffers"] is JsonArray { Count: > 0 } buffers)
            {
                if (buffers.Count > 1) problems.Add("More than one buffer; Arkive writes one.");
                var uri = buffers[0]?["uri"]?.GetValue<string>();
                var path = uri is null ? null : Path.Combine(directory, Uri.UnescapeDataString(uri));
                if (path is null || !System.IO.File.Exists(path)) problems.Add($"The buffer file {uri ?? "(unnamed)"} is missing.");
                else buffer = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            }
            Check(document, buffer?.Length ?? 0, buffer is null ? null : (offset, count) => ReadAt(buffer, offset, count), problems);
            if (imagesMustExist)
                foreach (var image in Items(document, "images"))
                    if (image?["uri"]?.GetValue<string>() is { } uri && !System.IO.File.Exists(Path.Combine(directory, Uri.UnescapeDataString(uri))))
                        problems.Add($"The image file {uri} is missing.");
        }
        finally
        {
            buffer?.Dispose();
        }
        return problems;
    }

    /// <summary>The problems of a .glb held in memory.</summary>
    public static IReadOnlyList<string> Glb(ReadOnlySpan<byte> glb)
    {
        if (glb.Length < 20 || BinaryPrimitives.ReadUInt32LittleEndian(glb) != 0x46546C67) return ["Not a .glb file."];
        var jsonLength = BinaryPrimitives.ReadInt32LittleEndian(glb[12..]);
        if (jsonLength < 0 || 20 + (long)jsonLength > glb.Length) return ["The .glb's JSON part runs past the file."];
        if (JsonNode.Parse(glb.Slice(20, jsonLength)) is not JsonObject document) return ["The .glb's JSON part is not an object."];
        var binary = Array.Empty<byte>();
        var next = 20 + jsonLength;
        if (next + 8 <= glb.Length)
        {
            var length = BinaryPrimitives.ReadInt32LittleEndian(glb[next..]);
            if (length < 0 || next + 8 + (long)length > glb.Length) return ["The .glb's binary part runs past the file."];
            binary = glb.Slice(next + 8, length).ToArray();
        }
        var problems = new List<string>();
        Check(document, binary.Length, (offset, count) => binary.AsSpan(checked((int)offset), count).ToArray(), problems);
        return problems;
    }

    private static void Check(JsonObject document, long bufferLength, Func<long, int, byte[]>? read, List<string> problems)
    {
        if (document["asset"]?["version"]?.GetValue<string>() != "2.0") problems.Add("asset.version is not 2.0.");
        var views = Items(document, "bufferViews");
        var accessors = Items(document, "accessors");
        var nodes = Items(document, "nodes");
        var meshes = Items(document, "meshes");
        var materials = Items(document, "materials");
        var textures = Items(document, "textures");
        var images = Items(document, "images");
        var skins = Items(document, "skins");
        var cameras = Items(document, "cameras");
        var lights = document["extensions"]?[GltfBuilder.LightsExtension]?["lights"] as JsonArray;

        for (var index = 0; index < views.Count; index++)
        {
            var offset = Long(views[index], "byteOffset") ?? 0;
            var length = Long(views[index], "byteLength") ?? -1;
            if (length < 0 || offset < 0 || offset + length > bufferLength)
                problems.Add($"Buffer view {index} ({offset}+{length}) lies outside the {bufferLength}-byte buffer.");
        }

        var counts = new long[accessors.Count];
        for (var index = 0; index < accessors.Count; index++)
        {
            var accessor = accessors[index];
            var count = counts[index] = Long(accessor, "count") ?? -1;
            var size = ComponentSize(Int(accessor, "componentType")) * Width(accessor?["type"]?.GetValue<string>());
            var view = Int(accessor, "bufferView");
            if (count < 0 || size <= 0) problems.Add($"Accessor {index} has no usable count, component type or type.");
            else if (view is null || view < 0 || view >= views.Count) problems.Add($"Accessor {index} names buffer view {view}, which does not exist.");
            else if ((Long(accessor, "byteOffset") ?? 0) + count * size > (Long(views[view.Value], "byteLength") ?? 0))
                problems.Add($"Accessor {index} ({count} x {size} bytes) does not fit its buffer view.");
        }

        for (var index = 0; index < meshes.Count; index++)
        {
            var primitives = meshes[index]?["primitives"] as JsonArray;
            if (primitives is null || primitives.Count == 0)
            {
                problems.Add($"Mesh {index} has no primitives.");
                continue;
            }
            for (var p = 0; p < primitives.Count; p++)
            {
                var where = $"Mesh {index} primitive {p}";
                long? vertices = null;
                if (primitives[p]?["attributes"] is not JsonObject attributes || attributes["POSITION"] is null)
                {
                    problems.Add($"{where} has no POSITION.");
                    continue;
                }
                foreach (var (name, value) in attributes)
                {
                    var accessor = value?.GetValue<int>() ?? -1;
                    if (accessor < 0 || accessor >= accessors.Count)
                    {
                        problems.Add($"{where}: {name} names accessor {accessor}, which does not exist.");
                        continue;
                    }
                    vertices ??= counts[accessor];
                    if (counts[accessor] != vertices) problems.Add($"{where}: {name} has {counts[accessor]} elements, POSITION has {vertices}.");
                }
                if (Int(primitives[p], "material") is { } material && (material < 0 || material >= materials.Count))
                    problems.Add($"{where} names material {material}, which does not exist.");
                if (Int(primitives[p], "indices") is not { } indices) continue;
                if (indices < 0 || indices >= accessors.Count)
                {
                    problems.Add($"{where} names index accessor {indices}, which does not exist.");
                    continue;
                }
                if (counts[indices] % 3 != 0) problems.Add($"{where} has {counts[indices]} indices, not whole triangles.");
                if (read is not null && vertices is { } vertexCount && LargestIndex(accessors[indices], views, read) is { } largest &&
                    largest >= vertexCount)
                    problems.Add($"{where} has an index {largest} but only {vertexCount} vertices.");
            }
        }

        for (var index = 0; index < nodes.Count; index++)
        {
            var node = nodes[index];
            Reference(node, "mesh", meshes.Count, $"Node {index}", problems);
            Reference(node, "skin", skins.Count, $"Node {index}", problems);
            Reference(node, "camera", cameras.Count, $"Node {index}", problems);
            if (node?["matrix"] is JsonArray matrix && matrix.Count != 16) problems.Add($"Node {index} has a matrix of {matrix.Count} numbers.");
            if (node?["matrix"] is not null && (node["translation"] is not null || node["rotation"] is not null || node["scale"] is not null))
                problems.Add($"Node {index} has both a matrix and a translation, rotation or scale.");
            foreach (var child in node?["children"] as JsonArray ?? [])
                if (child?.GetValue<int>() is not { } childIndex || childIndex < 0 || childIndex >= nodes.Count || childIndex == index)
                    problems.Add($"Node {index} names child {child}, which does not exist.");
            if (node?["extensions"]?[GltfBuilder.LightsExtension]?["light"]?.GetValue<int>() is { } light && (lights is null || light < 0 || light >= lights.Count))
                problems.Add($"Node {index} names light {light}, which does not exist.");
        }
        var parents = new int[nodes.Count];
        for (var index = 0; index < nodes.Count; index++)
            foreach (var child in nodes[index]?["children"] as JsonArray ?? [])
                if (child?.GetValue<int>() is { } childIndex && childIndex >= 0 && childIndex < nodes.Count && ++parents[childIndex] == 2)
                    problems.Add($"Node {childIndex} has more than one parent.");

        foreach (var scene in Items(document, "scenes"))
            foreach (var node in scene?["nodes"] as JsonArray ?? [])
                if (node?.GetValue<int>() is not { } nodeIndex || nodeIndex < 0 || nodeIndex >= nodes.Count)
                    problems.Add($"A scene names node {node}, which does not exist.");

        for (var index = 0; index < skins.Count; index++)
        {
            var joints = skins[index]?["joints"] as JsonArray ?? [];
            if (joints.Count == 0) problems.Add($"Skin {index} has no joints.");
            foreach (var joint in joints)
                if (joint?.GetValue<int>() is not { } jointIndex || jointIndex < 0 || jointIndex >= nodes.Count)
                    problems.Add($"Skin {index} names joint node {joint}, which does not exist.");
            if (Int(skins[index], "inverseBindMatrices") is { } bind &&
                (bind < 0 || bind >= accessors.Count || counts[bind] != joints.Count || accessors[bind]?["type"]?.GetValue<string>() != "MAT4"))
                problems.Add($"Skin {index}'s inverse bind matrices do not match its {joints.Count} joints.");
        }

        var animations = Items(document, "animations");
        for (var index = 0; index < animations.Count; index++)
        {
            var samplers = animations[index]?["samplers"] as JsonArray ?? [];
            var channels = animations[index]?["channels"] as JsonArray ?? [];
            if (channels.Count == 0) problems.Add($"Animation {index} has no channels.");
            for (var s = 0; s < samplers.Count; s++)
            {
                var input = Int(samplers[s], "input") ?? -1;
                var output = Int(samplers[s], "output") ?? -1;
                if (input < 0 || input >= accessors.Count || output < 0 || output >= accessors.Count)
                {
                    problems.Add($"Animation {index} sampler {s} names an accessor that does not exist.");
                    continue;
                }
                if (accessors[input]?["min"] is null || accessors[input]?["max"] is null)
                    problems.Add($"Animation {index} sampler {s}: its times have no smallest and largest value.");
                var perKey = samplers[s]?["interpolation"]?.GetValue<string>() == "CUBICSPLINE" ? 3 : 1;
                if (counts[output] != counts[input] * perKey)
                    problems.Add($"Animation {index} sampler {s} has {counts[input]} times but {counts[output]} values.");
            }
            foreach (var channel in channels)
            {
                if (Int(channel, "sampler") is not { } sampler || sampler < 0 || sampler >= samplers.Count)
                    problems.Add($"Animation {index} has a channel naming sampler {channel?["sampler"]}, which does not exist.");
                if (channel?["target"]?["node"]?.GetValue<int>() is not { } target || target < 0 || target >= nodes.Count)
                    problems.Add($"Animation {index} has a channel naming node {channel?["target"]?["node"]}, which does not exist.");
                if (channel?["target"]?["path"]?.GetValue<string>() is not ("translation" or "rotation" or "scale" or "weights"))
                    problems.Add($"Animation {index} has a channel with an unknown path.");
            }
        }

        for (var index = 0; index < materials.Count; index++)
            foreach (var texture in TextureReferences(materials[index]))
                if (texture < 0 || texture >= textures.Count) problems.Add($"Material {index} names texture {texture}, which does not exist.");
        for (var index = 0; index < textures.Count; index++)
            Reference(textures[index], "source", images.Count, $"Texture {index}", problems);
    }

    private static IEnumerable<int> TextureReferences(JsonNode? node)
    {
        if (node is JsonObject item)
        {
            foreach (var (name, value) in item)
            {
                if (name.EndsWith("Texture", StringComparison.Ordinal) && value?["index"] is JsonValue index) yield return index.GetValue<int>();
                foreach (var nested in TextureReferences(value)) yield return nested;
            }
        }
        else if (node is JsonArray array)
        {
            foreach (var element in array)
                foreach (var nested in TextureReferences(element)) yield return nested;
        }
    }

    private static long? LargestIndex(JsonNode? accessor, JsonArray views, Func<long, int, byte[]> read)
    {
        var view = Int(accessor, "bufferView");
        var count = Long(accessor, "count") ?? 0;
        var size = ComponentSize(Int(accessor, "componentType"));
        if (view is null || view < 0 || view >= views.Count || count <= 0 || size <= 0) return null;
        var offset = (Long(views[view.Value], "byteOffset") ?? 0) + (Long(accessor, "byteOffset") ?? 0);
        long largest = 0;
        const int Step = 1 << 20;
        for (long done = 0; done < count; done += Step)
        {
            var take = (int)Math.Min(Step, count - done);
            var bytes = read(offset + done * size, take * size);
            for (var index = 0; index < take; index++)
            {
                long value = size switch
                {
                    1 => bytes[index],
                    2 => BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(index * 2)),
                    _ => BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(index * 4)),
                };
                if (value > largest) largest = value;
            }
        }
        return largest;
    }

    private static byte[] ReadAt(FileStream stream, long offset, int count)
    {
        var bytes = new byte[count];
        stream.Position = offset;
        stream.ReadExactly(bytes);
        return bytes;
    }

    private static void Reference(JsonNode? item, string name, int available, string where, List<string> problems)
    {
        if (Int(item, name) is { } index && (index < 0 || index >= available)) problems.Add($"{where} names {name} {index}, which does not exist.");
    }

    private static JsonArray Items(JsonObject document, string name) => document[name] as JsonArray ?? [];

    private static int? Int(JsonNode? item, string name) => item?[name] is JsonValue value && value.TryGetValue<int>(out var number) ? number : null;

    private static long? Long(JsonNode? item, string name) => item?[name] is JsonValue value && value.TryGetValue<long>(out var number) ? number : null;

    private static int ComponentSize(int? componentType) => componentType switch
    {
        5120 or 5121 => 1,
        5122 or 5123 => 2,
        5125 or 5126 => 4,
        _ => 0,
    };

    private static int Width(string? type) => type switch
    {
        "SCALAR" => 1,
        "VEC2" => 2,
        "VEC3" => 3,
        "VEC4" => 4,
        "MAT4" => 16,
        _ => 0,
    };
}
