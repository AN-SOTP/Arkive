using System.Buffers.Binary;
using Arkive.Core.Archives;
using Arkive.Core.Assets;
using Arkive.Core.Discovery;
using Arkive.Core.Viewer;

namespace Arkive.Core.Particles;

/// <summary>One cooked material export. Preserve the parent reference and the
/// order of the resource's texture slots until all instance overrides are known.</summary>
public sealed record ParticleMaterialLayer(
    string Name, string ClassName, string? Parent,
    IReadOnlyDictionary<string, float> Scalars,
    IReadOnlyDictionary<string, float[]> Vectors,
    IReadOnlyDictionary<string, string> Textures,
    IReadOnlyList<string> Unassigned,
    IReadOnlyList<string> Referenced,
    string Blend, bool TwoSided, float Clip)
{
    public int ParentReference { get; init; }
    public IReadOnlyDictionary<string, int> References { get; init; } = new Dictionary<string, int>();

    public static ParticleMaterialLayer? Read(AssetCatalog catalog, AssetCatalogEntry entry, LogicalPackageStream stream,
        ReadOnlySpan<byte> data, CancellationToken token)
    {
        var names = catalog.Names;
        var type = entry.ClassName.ToLowerInvariant();
        if (type is not ("material" or "decalmaterial" or "materialinstanceconstant")) return null;
        if (LevelProperties.ReadAt(data, names, 4, out var end) is not { } props) return null;
        var scalars = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
        var vectors = new Dictionary<string, float[]>(StringComparer.OrdinalIgnoreCase);
        var textures = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var empty = new List<string>();
        var referenced = new List<string>();
        string? parent = null;
        string blend = "BLEND_Opaque";

        var references = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        string? Texture(int id)
        {
            var name = ObjectName(id);
            if (name != null && !references.TryAdd(name, id) && references[name] != id) return null;
            return name;
        }
        string? ObjectName(int id)
        {
            if (id > 0 && id <= catalog.Exports.Count)
                return catalog.Exports[id - 1].ObjectName.Resolve(names);
            return id < 0 && id >= -catalog.Imports.Count ? catalog.Imports[-id - 1].ObjectName.Resolve(names) : null;
        }

        if (type == "materialinstanceconstant")
        {
            parent = ObjectName(props.Object("parent"));
            if (string.IsNullOrEmpty(parent)) return null;
            if (!ReadArray("scalarparametervalues", (key, item) =>
                {
                    if (item.Float("parametervalue") is not { } value || !float.IsFinite(value)) return false;
                    scalars[key] = value;
                    return true;
                }) ||
                !ReadArray("vectorparametervalues", (key, item) =>
                {
                    if (item.Vector4("parametervalue") is not { } value || !float.IsFinite(value.LengthSquared())) return false;
                    vectors[key] = [value.X, value.Y, value.Z, value.W];
                    return true;
                }) ||
                !ReadArray("textureparametervalues", (key, item) =>
                {
                    var id = item.Object("parametervalue");
                    if (id == 0) empty.Add(key);
                    else if (Texture(id) is { } texture) textures[key] = texture;
                    else return false;
                    return true;
                })) return null;
        }
        else
        {
            if (props.Find("blendmode") is { } mode)
            {
                if (mode.Type != "byteproperty" || mode.Value.Length != 8) return null;
                var id = BinaryPrimitives.ReadInt32LittleEndian(mode.Value);
                if ((uint)id >= names.Count || !names[id].Value.StartsWith("blend_", StringComparison.OrdinalIgnoreCase))
                    return null;
                blend = names[id].Value;
            }
            if (ResourceTextures(data[end..]) is not { } slots) return null;
            foreach (var slot in slots)
            {
                if (slot == 0) referenced.Add("");
                else if (Texture(slot) is { } texture) referenced.Add(texture);
                else return null;
            }
            // Parameter defaults live on the master's expressions. They do not
            // necessarily appear in the ordered slots of this shader permutation.
            foreach (var id in props.Objects("expressions"))
            {
                if (id <= 0 || id > catalog.Assets.Count || id > catalog.Exports.Count ||
                    catalog.Exports[id - 1].OuterIndex != entry.ExportIndex) continue;
                var expression = catalog.Assets[id - 1];
                if (expression.ExportIndex != id || !IsTextureParameter(expression.ClassName)) continue;
                token.ThrowIfCancellationRequested();
                if (expression.SerialSize is <= 0 or > 65536 || expression.SerialOffset < 0 ||
                    expression.SerialOffset > stream.Length - expression.SerialSize) return null;
                var bytes = new byte[expression.SerialSize];
                stream.Position = expression.SerialOffset;
                stream.ReadExactly(bytes);
                if (LevelProperties.ReadAt(bytes, names, 4, out _) is not { } parameter ||
                    parameter.Text("parametername") is not { } key) continue;
                if (Texture(parameter.Object("texture")) is { } texture) textures.TryAdd(key, texture);
            }
        }
        return new(entry.ObjectName, entry.ClassName, parent, scalars, vectors, textures, empty, referenced, blend,
            props.Bool("twosided"), props.Float("opacitymaskclipvalue") is float clip && float.IsFinite(clip) ? clip : .3333f)
            { ParentReference = props.Object("parent"), References = references };

        bool ReadArray(string name, Func<string, IReadOnlyList<LevelProperty>, bool> add)
        {
            if (props.Find(name) is not { } property) return true;
            if (property.Value.Length < 4 || BinaryPrimitives.ReadInt32LittleEndian(property.Value) is not (>= 0 and <= 4096))
                return false;
            var items = props.Structs(name, names);
            return items.Count == BinaryPrimitives.ReadInt32LittleEndian(property.Value) &&
                items.All(item => item.Text("parametername") is { Length: > 0 } key && add(key, item));
        }
    }

    private static bool IsTextureParameter(string type) =>
        type.StartsWith("materialexpressiontexturesampleparameter", StringComparison.OrdinalIgnoreCase) ||
        type.Equals("materialexpressiontextureobjectparameter", StringComparison.OrdinalIgnoreCase);

    // Lost Ark's cooked FMaterialResource. Read only this observed layout:
    // resource mask, empty error/dependency arrays, depth, GUID, UV count,
    // then a counted list of uniform texture references. Never search for indices.
    internal static int[]? ResourceTextures(ReadOnlySpan<byte> data)
    {
        if (data.Length < 40 || BinaryPrimitives.ReadInt32LittleEndian(data) is not (1 or 3) ||
            BinaryPrimitives.ReadInt64LittleEndian(data[4..]) != 0 ||
            BinaryPrimitives.ReadInt32LittleEndian(data[32..]) is < 0 or > 16) return null;
        var count = BinaryPrimitives.ReadInt32LittleEndian(data[36..]);
        if (count < 0 || count > 4096 || 40 + count * 4 > data.Length) return null;
        var references = new int[count];
        for (var i = 0; i < count; i++)
            references[i] = BinaryPrimitives.ReadInt32LittleEndian(data[(40 + i * 4)..]);
        return references;
    }

    /// <summary>Resolve leaf first, retaining a master's default for a texture left unset.</summary>
    public static MaterialInstanceDescription? Combine(IReadOnlyList<ParticleMaterialLayer> chain)
    {
        if (chain.Count == 0 || chain[^1].Parent != null) return null;
        var root = chain[^1];
        var leaf = chain[0];
        var scalars = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
        var vectors = new Dictionary<string, float[]>(StringComparer.OrdinalIgnoreCase);
        var textures = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < chain.Count; i++)
        {
            var layer = chain[i];
            if (i > 0 && !string.Equals(chain[i - 1].Parent, layer.Name, StringComparison.OrdinalIgnoreCase)) return null;
            foreach (var (name, value) in layer.Scalars) scalars.TryAdd(name, value);
            foreach (var (name, value) in layer.Vectors) vectors.TryAdd(name, value);
            foreach (var (name, value) in layer.Textures) textures.TryAdd(name, value);
        }
        if (root.Referenced.Count > 1)
        {
            var absent = chain.SelectMany(m => m.Unassigned).Except(textures.Keys, StringComparer.OrdinalIgnoreCase).ToArray();
            var unused = root.Referenced.Except(textures.Values, StringComparer.OrdinalIgnoreCase).ToArray();
            if (absent is [var key] && unused is [{ Length: > 0 } name]) textures[key] = name;
        }
        return new(leaf.Name, leaf.ClassName, chain.Skip(1).Select(m => m.Name).ToArray(), root.Name,
            scalars, vectors, textures, new Dictionary<string, bool>(), root.TwoSided,
            root.Blend.Contains("masked", StringComparison.OrdinalIgnoreCase), root.Blend, root.Clip, root.Referenced);
    }
}
