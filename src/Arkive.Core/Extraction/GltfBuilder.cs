using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Arkive.Core.Extraction;

/// <summary>
/// Builds a glTF 2.0 file for Arkive's exports: the JSON tree and its one binary buffer. Numbers go into the buffer
/// as they are added, so a whole map can be written without holding it in memory; the JSON is written last.
/// Every exporter that writes glTF uses this, so they all lay their files out the same way.
/// </summary>
public sealed class GltfBuilder : IDisposable
{
    public const int UnsignedByte = 5121;
    public const int UnsignedShort = 5123;
    public const int UnsignedInt = 5125;
    public const int Float = 5126;
    public const int ArrayBuffer = 34962;
    public const int ElementArrayBuffer = 34963;
    public const string LightsExtension = "KHR_lights_punctual";

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };
    private readonly Stream _buffer;
    private readonly string? _gltfPath;
    private readonly JsonArray _views = [], _accessors = [], _nodes = [], _meshes = [], _materials = [], _textures = [],
        _images = [], _samplers = [], _animations = [], _skins = [], _scenes = [], _lights = [], _cameras = [];
    private readonly SortedSet<string> _extensionsUsed = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _textureByUri = new(StringComparer.Ordinal);
    private long _length;
    private bool _saved;

    /// <summary>A file kept in memory, for <see cref="ToGlb"/> and for small files.</summary>
    public GltfBuilder()
    {
        _buffer = new MemoryStream();
    }

    private GltfBuilder(string gltfPath)
    {
        _gltfPath = Path.GetFullPath(gltfPath);
        Directory.CreateDirectory(Path.GetDirectoryName(_gltfPath)!);
        _buffer = new FileStream(BufferPath(_gltfPath), FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
    }

    /// <summary>A file written to disk as it is built: <c>name.gltf</c> with its numbers in <c>name.bin</c> beside it.</summary>
    public static GltfBuilder ToFile(string gltfPath) => new(gltfPath);

    /// <summary>The buffer file that belongs to a .gltf file.</summary>
    public static string BufferPath(string gltfPath) => Path.ChangeExtension(gltfPath, ".bin");

    /// <summary>What made the file, for <c>asset.generator</c>.</summary>
    public string Generator { get; set; } = "Arkive";

    /// <summary>Free-form facts about the whole file, for <c>asset.extras</c>.</summary>
    public JsonObject AssetExtras { get; } = [];

    public int NodeCount => _nodes.Count;
    public int MeshCount => _meshes.Count;
    public long BufferLength => _length;

    /// <summary>Adds raw bytes as a buffer view, aligned to four bytes.</summary>
    public int AddView(ReadOnlySpan<byte> bytes, int? target = null)
    {
        Pad();
        var view = new JsonObject { ["buffer"] = 0, ["byteOffset"] = _length, ["byteLength"] = bytes.Length };
        if (target is { } bound) view["target"] = bound;
        _buffer.Write(bytes);
        _length += bytes.Length;
        _views.Add(view);
        return _views.Count - 1;
    }

    /// <summary>
    /// Adds floats as an accessor of <paramref name="type"/> (SCALAR, VEC2, VEC3, VEC4 or MAT4). With
    /// <paramref name="bounds"/> the smallest and largest value of each component are written, as positions and
    /// animation times need.
    /// </summary>
    public int AddFloats(ReadOnlySpan<float> values, string type, bool bounds = false, int? target = null)
    {
        var width = Width(type);
        if (values.Length % width != 0) throw new ArgumentException($"{values.Length} floats do not fill whole {type} elements.", nameof(values));
        var accessor = new JsonObject
        {
            ["bufferView"] = AddView(MemoryMarshal.AsBytes(values), target),
            ["componentType"] = Float,
            ["count"] = values.Length / width,
            ["type"] = type,
        };
        if (bounds && values.Length > 0)
        {
            var minimum = new float[width];
            var maximum = new float[width];
            Array.Fill(minimum, float.PositiveInfinity);
            Array.Fill(maximum, float.NegativeInfinity);
            for (var index = 0; index < values.Length; index++)
            {
                var component = index % width;
                if (values[index] < minimum[component]) minimum[component] = values[index];
                if (values[index] > maximum[component]) maximum[component] = values[index];
            }
            accessor["min"] = new JsonArray(minimum.Select(value => (JsonNode)value).ToArray());
            accessor["max"] = new JsonArray(maximum.Select(value => (JsonNode)value).ToArray());
        }
        _accessors.Add(accessor);
        return _accessors.Count - 1;
    }

    /// <summary>Adds triangle indices: 16-bit when every index fits, 32-bit otherwise.</summary>
    public int AddIndices(ReadOnlySpan<int> indices)
    {
        var largest = 0;
        foreach (var index in indices)
        {
            if (index < 0) throw new ArgumentException("A triangle index is negative.", nameof(indices));
            if (index > largest) largest = index;
        }
        int view;
        int componentType;
        if (largest < ushort.MaxValue)
        {
            var narrow = new ushort[indices.Length];
            for (var index = 0; index < indices.Length; index++) narrow[index] = (ushort)indices[index];
            view = AddView(MemoryMarshal.AsBytes<ushort>(narrow), ElementArrayBuffer);
            componentType = UnsignedShort;
        }
        else
        {
            view = AddView(MemoryMarshal.AsBytes(indices), ElementArrayBuffer);
            componentType = UnsignedInt;
        }
        _accessors.Add(new JsonObject { ["bufferView"] = view, ["componentType"] = componentType, ["count"] = indices.Length, ["type"] = "SCALAR" });
        return _accessors.Count - 1;
    }

    /// <summary>Adds unsigned 16-bit values (bone numbers of a skin) as an accessor of <paramref name="type"/>.</summary>
    public int AddUnsignedShorts(ReadOnlySpan<ushort> values, string type, int? target = null)
    {
        var width = Width(type);
        if (values.Length % width != 0) throw new ArgumentException($"{values.Length} values do not fill whole {type} elements.", nameof(values));
        _accessors.Add(new JsonObject
        {
            ["bufferView"] = AddView(MemoryMarshal.AsBytes(values), target),
            ["componentType"] = UnsignedShort,
            ["count"] = values.Length / width,
            ["type"] = type,
        });
        return _accessors.Count - 1;
    }

    /// <summary>
    /// A texture read from an image file named by a path relative to the .gltf file. The same path gives the same
    /// texture, so a picture many materials share is listed once.
    /// </summary>
    public int AddTexture(string relativeUri)
    {
        var uri = relativeUri.Replace('\\', '/');
        if (_textureByUri.TryGetValue(uri, out var known)) return known;
        if (_samplers.Count == 0) _samplers.Add(new JsonObject { ["magFilter"] = 9729, ["minFilter"] = 9987, ["wrapS"] = 10497, ["wrapT"] = 10497 });
        _images.Add(new JsonObject { ["uri"] = EscapeUri(uri) });
        _textures.Add(new JsonObject { ["sampler"] = 0, ["source"] = _images.Count - 1 });
        return _textureByUri[uri] = _textures.Count - 1;
    }

    public int AddMaterial(JsonObject material) => Add(_materials, material);

    public int AddMesh(JsonObject mesh) => Add(_meshes, mesh);

    public int AddNode(JsonObject node) => Add(_nodes, node);

    public int AddSkin(JsonObject skin) => Add(_skins, skin);

    public int AddAnimation(JsonObject animation) => Add(_animations, animation);

    public int AddCamera(JsonObject camera) => Add(_cameras, camera);

    public int AddScene(string name, IEnumerable<int> rootNodes) =>
        Add(_scenes, new JsonObject { ["name"] = name, ["nodes"] = new JsonArray(rootNodes.Select(node => (JsonNode)node).ToArray()) });

    /// <summary>The node at an index, to add children or extras to it after it was added.</summary>
    public JsonObject Node(int index) => (JsonObject)_nodes[index]!;

    /// <summary>Adds a light of the KHR_lights_punctual extension and returns the value a node's <c>extensions</c> takes to carry it.</summary>
    public JsonObject AddLight(JsonObject light)
    {
        _extensionsUsed.Add(LightsExtension);
        _lights.Add(light);
        return new JsonObject { [LightsExtension] = new JsonObject { ["light"] = _lights.Count - 1 } };
    }

    public void UseExtension(string name) => _extensionsUsed.Add(name);

    /// <summary>A transform as glTF writes it: sixteen numbers, column by column.</summary>
    public static JsonArray Matrix(Matrix4x4 matrix) =>
    [
        matrix.M11, matrix.M12, matrix.M13, matrix.M14,
        matrix.M21, matrix.M22, matrix.M23, matrix.M24,
        matrix.M31, matrix.M32, matrix.M33, matrix.M34,
        matrix.M41, matrix.M42, matrix.M43, matrix.M44,
    ];

    public static JsonArray Numbers(params float[] values) => new(values.Select(value => (JsonNode)value).ToArray());

    /// <summary>The JSON tree, with the buffer named by <paramref name="bufferUri"/> (null inside a .glb).</summary>
    public JsonObject ToJson(string? bufferUri)
    {
        var asset = new JsonObject { ["version"] = "2.0", ["generator"] = Generator };
        if (AssetExtras.Count > 0) asset["extras"] = AssetExtras.DeepClone();
        var root = new JsonObject { ["asset"] = asset };
        if (_extensionsUsed.Count > 0) root["extensionsUsed"] = new JsonArray(_extensionsUsed.Select(name => (JsonNode)name).ToArray());
        if (_lights.Count > 0) root["extensions"] = new JsonObject { [LightsExtension] = new JsonObject { ["lights"] = _lights.DeepClone() } };
        if (_scenes.Count > 0)
        {
            root["scene"] = 0;
            root["scenes"] = _scenes.DeepClone();
        }
        Put(root, "nodes", _nodes);
        Put(root, "meshes", _meshes);
        Put(root, "cameras", _cameras);
        Put(root, "skins", _skins);
        Put(root, "animations", _animations);
        Put(root, "materials", _materials);
        Put(root, "textures", _textures);
        Put(root, "images", _images);
        Put(root, "samplers", _samplers);
        Put(root, "accessors", _accessors);
        Put(root, "bufferViews", _views);
        if (_length > 0)
        {
            var buffer = new JsonObject { ["byteLength"] = _length };
            if (bufferUri is not null) buffer["uri"] = EscapeUri(bufferUri);
            root["buffers"] = new JsonArray(buffer);
        }
        return root;
    }

    /// <summary>Writes the .gltf file of a builder made with <see cref="ToFile"/> and closes its buffer file.</summary>
    public void Save()
    {
        if (_gltfPath is null) throw new InvalidOperationException("This glTF is kept in memory; use ToGlb or Save(path).");
        _buffer.Flush();
        _buffer.Dispose();
        File.WriteAllText(_gltfPath, ToJson(Path.GetFileName(BufferPath(_gltfPath))).ToJsonString(Indented), new UTF8Encoding(false));
        if (_length == 0) File.Delete(BufferPath(_gltfPath));
        _saved = true;
    }

    /// <summary>Writes an in-memory builder as <c>name.gltf</c> and <c>name.bin</c>.</summary>
    public void Save(string gltfPath)
    {
        if (_buffer is not MemoryStream memory) throw new InvalidOperationException("This glTF is already being written to a file.");
        var path = Path.GetFullPath(gltfPath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (_length > 0) File.WriteAllBytes(BufferPath(path), memory.ToArray());
        File.WriteAllText(path, ToJson(Path.GetFileName(BufferPath(path))).ToJsonString(Indented), new UTF8Encoding(false));
    }

    /// <summary>The whole file as one binary .glb, for a builder kept in memory.</summary>
    public byte[] ToGlb()
    {
        if (_buffer is not MemoryStream memory) throw new InvalidOperationException("A glTF written to a file cannot also be a .glb.");
        Pad();
        var json = Encoding.UTF8.GetBytes(ToJson(null).ToJsonString());
        var jsonLength = (json.Length + 3) & ~3;
        var binary = memory.ToArray();
        var total = 12 + 8 + jsonLength + (binary.Length > 0 ? 8 + binary.Length : 0);
        var result = new byte[total];
        BinaryPrimitives.WriteUInt32LittleEndian(result, 0x46546C67);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(4), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(8), (uint)total);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(12), (uint)jsonLength);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(16), 0x4E4F534A);
        json.CopyTo(result, 20);
        result.AsSpan(20 + json.Length, jsonLength - json.Length).Fill((byte)' ');
        if (binary.Length > 0)
        {
            var offset = 20 + jsonLength;
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(offset), (uint)binary.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(offset + 4), 0x004E4942);
            binary.CopyTo(result, offset + 8);
        }
        return result;
    }

    public void Dispose()
    {
        _buffer.Dispose();
        // A file that was never finished is not left behind half written.
        if (_gltfPath is not null && !_saved)
        {
            try { File.Delete(BufferPath(_gltfPath)); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
    }

    private static int Add(JsonArray array, JsonObject item)
    {
        array.Add(item);
        return array.Count - 1;
    }

    private static void Put(JsonObject root, string name, JsonArray items)
    {
        if (items.Count > 0) root[name] = items.DeepClone();
    }

    private void Pad()
    {
        var padding = (int)((4 - _length % 4) % 4);
        if (padding == 0) return;
        Span<byte> zeros = stackalloc byte[3];
        _buffer.Write(zeros[..padding]);
        _length += padding;
    }

    private static int Width(string type) => type switch
    {
        "SCALAR" => 1,
        "VEC2" => 2,
        "VEC3" => 3,
        "VEC4" => 4,
        "MAT4" => 16,
        _ => throw new ArgumentException($"Unknown accessor type {type}.", nameof(type)),
    };

    // A relative path as a URI: each part escaped, the slashes kept.
    private static string EscapeUri(string path) => string.Join('/', path.Split('/').Select(Uri.EscapeDataString));
}
