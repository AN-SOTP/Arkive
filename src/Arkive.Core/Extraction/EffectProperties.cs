using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Arkive.Core.Assets;
using Arkive.Core.Particles;

namespace Arkive.Core.Extraction;

/// <summary>How much of what an effect export read came out as values, and how much had to be left as raw bytes.</summary>
public sealed class EffectDecodeCounts
{
    public int Systems { get; set; }

    public int Emitters { get; set; }

    public int LodLevels { get; set; }

    /// <summary>Modules written out in full; a module several levels share is counted once.</summary>
    public int Modules { get; set; }

    public int Distributions { get; set; }

    /// <summary>Materials, material parameters and other objects written out with their properties.</summary>
    public int OtherObjects { get; set; }

    /// <summary>Objects whose properties could not be read at all.</summary>
    public int UnreadObjects { get; set; }

    /// <summary>Properties written as values (numbers, names, references, structs and lists).</summary>
    public long Properties { get; set; }

    /// <summary>Properties written as raw bytes because their layout is not known for certain.</summary>
    public long RawProperties { get; set; }

    /// <summary>The raw ones by what they are: "struct name", "array name" or a property type.</summary>
    public SortedDictionary<string, long> RawKinds { get; } = new(StringComparer.Ordinal);

    public void Add(EffectDecodeCounts other)
    {
        Systems += other.Systems;
        Emitters += other.Emitters;
        LodLevels += other.LodLevels;
        Modules += other.Modules;
        Distributions += other.Distributions;
        OtherObjects += other.OtherObjects;
        UnreadObjects += other.UnreadObjects;
        Properties += other.Properties;
        RawProperties += other.RawProperties;
        foreach (var (kind, count) in other.RawKinds) RawKinds[kind] = RawKinds.GetValueOrDefault(kind) + count;
    }

    internal void Raw(string kind)
    {
        RawProperties++;
        RawKinds[kind] = RawKinds.GetValueOrDefault(kind) + 1;
    }
}

/// <summary>What the reader does with the references it meets while it writes one object.</summary>
internal sealed class EffectReadScope
{
    /// <summary>True for a referenced object whose own properties are written in place (a distribution).</summary>
    public required Func<EffectReference, bool> Expand { get; init; }

    /// <summary>Called for every other reference: the object, where the reference is, and the parameter name beside it.</summary>
    public Action<EffectReference, string, string?>? Reference { get; init; }

    /// <summary>The objects being written right now, so two that point at each other end.</summary>
    public HashSet<(string Package, int Index)> Writing { get; } = [];
}

/// <summary>
/// Writes an object's tagged properties as JSON without knowing its class: numbers, flags, names, text, references,
/// structs and lists. A property tag gives the type of a value but not what a list holds, so a list is written as
/// values only when its elements are tagged structs or text (which prove themselves) or when its name is one of the
/// engine's lists whose element type is known. Everything else is written as raw bytes with its type.
/// </summary>
internal sealed class EffectPropertyReader(EffectPackages packages, EffectDecodeCounts counts)
{
    private enum Elements { Objects, Floats, Ints, Names, Vectors, Vectors2, Text }

    // Lists of the engine's particle and material classes whose element type the tag does not say.
    private static readonly Dictionary<string, Elements> KnownLists = new(StringComparer.OrdinalIgnoreCase)
    {
        ["emitters"] = Elements.Objects, ["lodlevels"] = Elements.Objects, ["modules"] = Elements.Objects,
        ["meshmaterials"] = Elements.Objects, ["defaultmaterials"] = Elements.Objects,
        ["particlemoduleeventstosendtogame"] = Elements.Objects, ["expressions"] = Elements.Objects,
        ["lookuptable"] = Elements.Floats, ["loddistances"] = Elements.Floats,
        ["randomseeds"] = Elements.Ints,
        ["materialparameters"] = Elements.Names, ["validassociatedbones"] = Elements.Names, ["ownerbonesocketspawntype"] = Elements.Names,
        ["sourceoffsetdefaults"] = Elements.Vectors,
        ["cutoutgeometry"] = Elements.Vectors2,
        ["ownerbonename"] = Elements.Text, ["ownersoketname"] = Elements.Text,
    };

    public EffectDecodeCounts Counts => counts;

    /// <summary>A referenced object with its own properties: its name, class, where it is, and every property.</summary>
    public JsonObject Object(EffectReference reference, EffectReadScope scope, string path, IReadOnlySet<string>? leaveOut = null)
    {
        var node = new JsonObject { ["object"] = reference.Object, ["class"] = reference.Class, ["package"] = reference.Package };
        if (reference.Outer.Length > 0) node["outer"] = reference.Outer;
        if (reference.Target is not { } target)
        {
            node["notRead"] = packages.Open(reference.Package) is null
                ? $"The game has no package named {reference.Package}, so the object's properties are not here."
                : $"The package {reference.Package} has no such object, so its properties are not here.";
            counts.UnreadObjects++;
            return node;
        }
        if (!scope.Writing.Add((target.Package.Alias, target.Index)))
        {
            node["notRead"] = "This object is being written further up; it is not written again inside itself.";
            return node;
        }
        try
        {
            if (packages.Load(target.Package, target.Index) is not { } loaded)
            {
                node["notRead"] = "The object's bytes do not read as a list of properties.";
                counts.UnreadObjects++;
                return node;
            }
            node["properties"] = Properties(loaded, loaded.Properties, scope, path, leaveOut);
            if (loaded.Leading && !reference.Class.Contains("material", StringComparison.Ordinal))
                node["notRead"] = "Data that follows the object's properties was not read.";
            return node;
        }
        finally
        {
            scope.Writing.Remove((target.Package.Alias, target.Index));
        }
    }

    /// <summary>A list of properties as a JSON object, in the order the game stores them.</summary>
    public JsonObject Properties(EffectObject source, IReadOnlyList<ParticleProperty> properties, EffectReadScope scope, string path,
        IReadOnlySet<string>? leaveOut = null)
    {
        var node = new JsonObject();
        Fill(node, source, properties, scope, path, leaveOut);
        return node;
    }

    private void Fill(JsonObject node, EffectObject source, IReadOnlyList<ParticleProperty> properties, EffectReadScope scope, string path,
        IReadOnlySet<string>? leaveOut)
    {
        // A material parameter is a name beside a value; the name is handed on with a texture found next to it.
        var parameter = properties.FirstOrDefault(property => property.Name.Equals("parametername", StringComparison.OrdinalIgnoreCase) &&
                                                               property is { Type: "nameproperty", Size: 8 }) is { } named
            ? Name(source, named.ValueOffset) : null;
        foreach (var property in properties)
        {
            if (leaveOut is not null && leaveOut.Contains(property.Name)) continue;
            var key = property.ArrayIndex > 0 ? $"{property.Name}[{property.ArrayIndex}]" : property.Name;
            for (var again = 2; node.ContainsKey(key); again++) key = $"{property.Name}#{again}";
            node[key] = Value(source, property, scope, path.Length > 0 ? path + "." + key : key, parameter);
        }
    }

    private JsonNode? Value(EffectObject source, ParticleProperty property, EffectReadScope scope, string path, string? parameter)
    {
        var bytes = source.Bytes.AsSpan(property.ValueOffset, property.Size);
        counts.Properties++;
        switch (property.Type)
        {
            case "floatproperty" when property.Size == 4:
                return EffectJson.Float(BinaryPrimitives.ReadSingleLittleEndian(bytes));
            case "intproperty" when property.Size == 4:
                return BinaryPrimitives.ReadInt32LittleEndian(bytes);
            case "boolproperty" when property.Size == 1 && bytes[0] <= 1:
                return bytes[0] == 1;
            case "byteproperty" when property.Size == 1:
                return (int)bytes[0];
            case "byteproperty" when property.Size == 8 && Name(source, property.ValueOffset) is { } enumName:
                return enumName;
            case "nameproperty" when property.Size == 8 && Name(source, property.ValueOffset) is { } name:
                return name;
            case "strproperty" when ReadText(bytes, 0, out var text, out var end) && end == bytes.Length:
                return text;
            case "objectproperty" when property.Size == 4:
                return Reference(source, BinaryPrimitives.ReadInt32LittleEndian(bytes), scope, path, parameter) ?? Raw(property, bytes, "objectproperty");
            case "structproperty":
                return Struct(source, property, scope, path);
            case "arrayproperty":
                return List(source, property, scope, path);
            default:
                return Raw(property, bytes, property.Type);
        }
    }

    // null is written for "nothing"; a C# null result means the number points outside the package's tables.
    private JsonNode? Reference(EffectObject source, int reference, EffectReadScope scope, string path, string? parameter)
    {
        if (reference == 0) return EffectJson.Raw("null");
        if (packages.Describe(source.Package, reference) is not { } described) return null;
        if (scope.Expand(described))
        {
            if (described.Class.Contains("distribution", StringComparison.Ordinal)) counts.Distributions++;
            else counts.OtherObjects++;
            return Object(described, scope, path);
        }
        scope.Reference?.Invoke(described, path, parameter);
        return EffectJson.Raw(ReferenceText(described));
    }

    public static string ReferenceText(EffectReference reference)
    {
        var members = new List<(string, string)>
        {
            ("package", EffectJson.Text(reference.Package)), ("object", EffectJson.Text(reference.Object)), ("class", EffectJson.Text(reference.Class)),
        };
        if (reference.Outer.Length > 0) members.Add(("outer", EffectJson.Text(reference.Outer)));
        return EffectJson.ObjectText(members);
    }

    private JsonNode Struct(EffectObject source, ParticleProperty property, EffectReadScope scope, string path)
    {
        var bytes = source.Bytes.AsSpan(property.ValueOffset, property.Size);
        var name = property.StructName?.ToLowerInvariant() ?? string.Empty;
        if (PlainStruct(name, bytes) is { } plain) return EffectJson.Raw(plain);
        if (property.Children.Count > 0)
        {
            var node = new JsonObject { ["struct"] = name };
            Fill(node, source, property.Children, scope, path, null);
            return node;
        }
        // A struct that keeps every default is just the end marker.
        if (property.Size == 8 && EffectPackages.IsNone(source.Package, source.Bytes, property.ValueOffset)) return new JsonObject { ["struct"] = name };
        return Raw(property, bytes, "struct " + name);
    }

    /// <summary>
    /// The engine's plain structs, which are stored as bare numbers without tags. Each is taken only at its exact
    /// size. The text is a one-line JSON object, or null for any other struct.
    /// </summary>
    private static string? PlainStruct(string name, ReadOnlySpan<byte> bytes)
    {
        static string F(ReadOnlySpan<byte> span, int offset) => EffectJson.Text(BinaryPrimitives.ReadSingleLittleEndian(span[offset..]));
        static string I(ReadOnlySpan<byte> span, int offset) => BinaryPrimitives.ReadInt32LittleEndian(span[offset..]).ToString(CultureInfo.InvariantCulture);
        static string Vector(ReadOnlySpan<byte> span, int offset) =>
            EffectJson.ObjectText([("x", F(span, offset)), ("y", F(span, offset + 4)), ("z", F(span, offset + 8))]);
        switch (name, bytes.Length)
        {
            case ("vector", 12):
                return Vector(bytes, 0);
            case ("rotator", 12):
                return EffectJson.ObjectText([("pitch", I(bytes, 0)), ("yaw", I(bytes, 4)), ("roll", I(bytes, 8))]);
            case ("vector2d", 8):
                return EffectJson.ObjectText([("x", F(bytes, 0)), ("y", F(bytes, 4))]);
            case ("linearcolor", 16):
                return EffectJson.ObjectText([("r", F(bytes, 0)), ("g", F(bytes, 4)), ("b", F(bytes, 8)), ("a", F(bytes, 12))]);
            case ("color", 4):
                // A colour of bytes is stored blue first.
                return EffectJson.ObjectText([("r", bytes[2].ToString(CultureInfo.InvariantCulture)), ("g", bytes[1].ToString(CultureInfo.InvariantCulture)),
                    ("b", bytes[0].ToString(CultureInfo.InvariantCulture)), ("a", bytes[3].ToString(CultureInfo.InvariantCulture))]);
            case ("vector4", 16) or ("quat", 16) or ("plane", 16):
                return EffectJson.ObjectText([("x", F(bytes, 0)), ("y", F(bytes, 4)), ("z", F(bytes, 8)), ("w", F(bytes, 12))]);
            case ("twovectors", 24):
                return EffectJson.ObjectText([("v1", Vector(bytes, 0)), ("v2", Vector(bytes, 12))]);
            case ("box", 25):
                return EffectJson.ObjectText([("min", Vector(bytes, 0)), ("max", Vector(bytes, 12)), ("isValid", bytes[24].ToString(CultureInfo.InvariantCulture))]);
            case ("intpoint", 8):
                return EffectJson.ObjectText([("x", I(bytes, 0)), ("y", I(bytes, 4))]);
            case ("guid", 16):
            {
                var parts = new string[4];
                for (var part = 0; part < 4; part++)
                    parts[part] = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(part * 4, 4)).ToString("X8", CultureInfo.InvariantCulture);
                return EffectJson.Text(string.Join('-', parts));
            }
            default:
                return null;
        }
    }

    private JsonNode List(EffectObject source, ParticleProperty property, EffectReadScope scope, string path)
    {
        var bytes = source.Bytes.AsSpan(property.ValueOffset, property.Size);
        if (property.Size < 4) return Raw(property, bytes, "array " + property.Name);
        var count = BinaryPrimitives.ReadInt32LittleEndian(bytes);
        if (count == 0 && property.Size == 4) return new JsonArray();
        if (count <= 0) return Raw(property, bytes, "array " + property.Name);
        var payload = bytes[4..];
        if (KnownLists.TryGetValue(property.Name, out var known) && Known(source, property, known, count, scope, path) is { } listed) return listed;

        // Tagged structs prove themselves: every element must read as a property list and the list must end exactly.
        // Elements that are all empty could as well be names or numbers, so those are not taken.
        if (ParticlePropertyStream.ReadStructArray(source.Bytes, property, source.Package.Catalog.Names) is { } elements &&
            elements.Any(element => element.Count > 0))
        {
            var array = new JsonArray();
            for (var index = 0; index < elements.Count; index++)
                array.Add(Properties(source, elements[index], scope, $"{path}[{index}]"));
            return array;
        }

        // So does text: a length, that many printable characters and a zero, one after another to the exact end.
        var texts = new List<string>();
        var cursor = 0;
        while (texts.Count < count && ReadText(payload, cursor, out var text, out cursor) && text.Length > 0) texts.Add(text);
        if (texts.Count == count && cursor == payload.Length) return EffectJson.List(texts.Select(EffectJson.Text));

        return Raw(property, bytes, "array " + property.Name);
    }

    private JsonNode? Known(EffectObject source, ParticleProperty property, Elements kind, int count, EffectReadScope scope, string path)
    {
        var payload = source.Bytes.AsSpan(property.ValueOffset + 4, property.Size - 4);
        var size = kind switch { Elements.Names or Elements.Vectors2 => 8, Elements.Vectors => 12, Elements.Text => 0, _ => 4 };
        if (size > 0 && payload.Length != (long)count * size) return null;
        var items = new List<string>(count);
        switch (kind)
        {
            case Elements.Floats:
            {
                var values = new float[count];
                for (var index = 0; index < count; index++) values[index] = BinaryPrimitives.ReadSingleLittleEndian(payload[(index * 4)..]);
                return EffectJson.Floats(values);
            }
            case Elements.Ints:
            {
                var values = new int[count];
                for (var index = 0; index < count; index++) values[index] = BinaryPrimitives.ReadInt32LittleEndian(payload[(index * 4)..]);
                return EffectJson.Ints(values);
            }
            case Elements.Objects:
            {
                var array = new JsonArray();
                for (var index = 0; index < count; index++)
                {
                    if (Reference(source, BinaryPrimitives.ReadInt32LittleEndian(payload[(index * 4)..]), scope, $"{path}[{index}]", null) is not { } item)
                        return null;
                    array.Add(item);
                }
                return array;
            }
            case Elements.Names:
                for (var index = 0; index < count; index++)
                {
                    if (Name(source, property.ValueOffset + 4 + index * 8) is not { } name) return null;
                    items.Add(EffectJson.Text(name));
                }
                return EffectJson.List(items);
            case Elements.Vectors:
                for (var index = 0; index < count; index++) items.Add(PlainStruct("vector", payload.Slice(index * 12, 12))!);
                return EffectJson.List(items);
            case Elements.Vectors2:
                for (var index = 0; index < count; index++) items.Add(PlainStruct("vector2d", payload.Slice(index * 8, 8))!);
                return EffectJson.List(items);
            default:
            {
                var cursor = 0;
                while (items.Count < count && ReadText(payload, cursor, out var text, out cursor)) items.Add(EffectJson.Text(text));
                return items.Count == count && cursor == payload.Length ? EffectJson.List(items) : null;
            }
        }
    }

    private JsonNode Raw(ParticleProperty property, ReadOnlySpan<byte> bytes, string kind)
    {
        counts.Properties--;
        counts.Raw(kind);
        var type = property.Type + (property.StructName is { Length: > 0 } inner && !inner.Equals("none", StringComparison.OrdinalIgnoreCase) ? "/" + inner.ToLowerInvariant() : string.Empty);
        return EffectJson.Object(("raw", EffectJson.Text(Convert.ToHexString(bytes))), ("size", bytes.Length.ToString(CultureInfo.InvariantCulture)),
            ("type", EffectJson.Text(type)));
    }

    /// <summary>A name stored as its number in the package's name list and a counter; null when it is not a name of the package.</summary>
    public static string? Name(EffectObject source, int offset)
    {
        if (offset < 0 || offset + 8 > source.Bytes.Length) return null;
        var index = BinaryPrimitives.ReadInt32LittleEndian(source.Bytes.AsSpan(offset));
        var number = BinaryPrimitives.ReadInt32LittleEndian(source.Bytes.AsSpan(offset + 4));
        var names = source.Package.Catalog.Names;
        return index >= 0 && index < names.Count && number is >= 0 and <= 1_000_000 ? new UnrealNameReference(index, number).Resolve(names) : null;
    }

    // Text is a length, the characters and a zero; a negative length means two bytes a character.
    private static bool ReadText(ReadOnlySpan<byte> bytes, int start, out string text, out int end)
    {
        text = string.Empty;
        end = start;
        if (start < 0 || start + 4 > bytes.Length) return false;
        var length = BinaryPrimitives.ReadInt32LittleEndian(bytes[start..]);
        if (length == 0)
        {
            end = start + 4;
            return true;
        }
        if (length is > 0 and <= 4096 && start + 4 + length <= bytes.Length)
        {
            var characters = bytes.Slice(start + 4, length);
            if (characters[^1] != 0) return false;
            foreach (var character in characters[..^1])
                if (character < 32 || character == 127) return false;
            text = Encoding.Latin1.GetString(characters[..^1]);
            end = start + 4 + length;
            return true;
        }
        if (length is < 0 and >= -4096 && start + 4 - 2L * length <= bytes.Length)
        {
            var characters = bytes.Slice(start + 4, -2 * length);
            if (characters[^1] != 0 || characters[^2] != 0) return false;
            text = Encoding.Unicode.GetString(characters[..^2]);
            if (text.Any(character => character < 32)) return false;
            end = start + 4 - 2 * length;
            return true;
        }
        return false;
    }
}
