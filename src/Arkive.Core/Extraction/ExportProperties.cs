using System.Buffers.Binary;
using System.Text;
using System.Text.Json.Nodes;
using Arkive.Core.Assets;
using Arkive.Core.Discovery;

namespace Arkive.Core.Extraction;

/// <summary>
/// Writes a game object's properties as JSON exactly as the game stores them: numbers as numbers, names as text,
/// references as the package and object they point at, structs as their parts. A value whose layout the property
/// tags do not give away (an array's element type is not stored) is written with every reading that fits and its
/// raw bytes, never as a guess. Only properties that differ from the class's defaults are stored in a package, so a
/// property that is not listed has its default value.
/// </summary>
public static class ExportProperties
{
    private const int MaximumDepth = 8;
    private const int MaximumRawBytes = 64 * 1024;

    /// <summary>Every property of an object, by name (name[2] for the third element of a fixed array).</summary>
    public static JsonObject ToJson(IReadOnlyList<LevelProperty> properties, ExportPackage package) => ToJson(properties, package, 0);

    private static JsonObject ToJson(IReadOnlyList<LevelProperty> properties, ExportPackage package, int depth)
    {
        var result = new JsonObject();
        foreach (var property in properties)
        {
            var name = property.ArrayIndex > 0 ? $"{property.Name}[{property.ArrayIndex}]" : property.Name;
            result[name] = Value(property, package, depth);
        }
        return result;
    }

    /// <summary>What an object reference points at, or null for "nothing".</summary>
    public static JsonNode? Reference(ExportPackage package, int reference) =>
        package.Reference(reference) is { } found
            ? new JsonObject { ["object"] = $"{found.Package}.{found.Object}", ["class"] = found.Class }
            : null;

    /// <summary>A Color property (stored blue, green, red, alpha) as red, green, blue, alpha from 0 to 1.</summary>
    public static float[]? Colour(IReadOnlyList<LevelProperty> properties, string name) =>
        properties.Find(name) switch
        {
            { StructName: "color", Value.Length: 4 } colour => [colour.Value[2] / 255f, colour.Value[1] / 255f, colour.Value[0] / 255f, colour.Value[3] / 255f],
            { StructName: "linearcolor", Value.Length: 16 } linear =>
                [BitConverter.ToSingle(linear.Value, 0), BitConverter.ToSingle(linear.Value, 4), BitConverter.ToSingle(linear.Value, 8), BitConverter.ToSingle(linear.Value, 12)],
            _ => null,
        };

    private static JsonNode? Value(LevelProperty property, ExportPackage package, int depth)
    {
        var value = property.Value;
        switch (property.Type)
        {
            case "floatproperty" when value.Length == 4:
                return Number(BitConverter.ToSingle(value));
            case "intproperty" when value.Length == 4:
                return BinaryPrimitives.ReadInt32LittleEndian(value);
            case "boolproperty":
                return property.BoolValue != 0;
            case "byteproperty" when value.Length == 1:
                return (int)value[0];
            case "byteproperty" when value.Length == 8:
                return Name(value, 0, package.Catalog.Names) is { } enumName ? enumName : Raw(property);
            case "nameproperty":
                return property.Text is { } nameText ? nameText : Raw(property);
            case "strproperty":
                return Text(value) is { } text ? text : Raw(property);
            case "objectproperty" when value.Length == 4:
                return Reference(package, BinaryPrimitives.ReadInt32LittleEndian(value));
            case "structproperty":
                return Struct(property, package, depth);
            case "arrayproperty":
                return Array(property, package, depth);
            default:
                return Raw(property);
        }
    }

    private static JsonNode Struct(LevelProperty property, ExportPackage package, int depth)
    {
        var value = property.Value;
        switch (property.StructName)
        {
            case "vector" when value.Length == 12:
                return Floats(value, 3);
            case "vector2d" when value.Length == 8:
                return Floats(value, 2);
            case "vector4" or "plane" or "quat" or "linearcolor" when value.Length == 16:
                return Floats(value, 4);
            case "rotator" when value.Length == 12:
                return new JsonObject
                {
                    ["pitch"] = BinaryPrimitives.ReadInt32LittleEndian(value),
                    ["yaw"] = BinaryPrimitives.ReadInt32LittleEndian(value.AsSpan(4)),
                    ["roll"] = BinaryPrimitives.ReadInt32LittleEndian(value.AsSpan(8)),
                    ["unitsPerTurn"] = 65536,
                };
            case "color" when value.Length == 4:
                return new JsonObject { ["r"] = (int)value[2], ["g"] = (int)value[1], ["b"] = (int)value[0], ["a"] = (int)value[3] };
            case "guid" when value.Length == 16:
                return Convert.ToHexString(value);
            case "box" when value.Length == 25:
                return new JsonObject { ["min"] = Floats(value.AsSpan(0, 12), 3), ["max"] = Floats(value.AsSpan(12, 12), 3), ["valid"] = value[24] != 0 };
        }
        if (depth < MaximumDepth && LevelProperties.ReadAt(value, package.Catalog.Names, 0, out var end) is { } nested && end == value.Length)
            return ToJson(nested, package, depth + 1);
        return Raw(property);
    }

    private static JsonNode Array(LevelProperty property, ExportPackage package, int depth)
    {
        var value = property.Value;
        if (value.Length < 4) return Raw(property);
        var count = BinaryPrimitives.ReadInt32LittleEndian(value);
        if (count == 0 && value.Length == 4) return new JsonArray();
        if (count < 0) return Raw(property);

        // Elements that are structs with their own tagged properties read back exactly, one after another.
        if (depth < MaximumDepth && count <= 100_000)
        {
            var elements = new JsonArray();
            var cursor = 4;
            for (var index = 0; index < count; index++)
            {
                if (LevelProperties.ReadAt(value, package.Catalog.Names, cursor, out var end) is not { } element) break;
                elements.Add(ToJson(element, package, depth + 1));
                cursor = end;
            }
            if (elements.Count == count && cursor == value.Length) return elements;
        }

        var result = new JsonObject { ["count"] = count };
        var elementBytes = count > 0 && (value.Length - 4) % count == 0 ? (value.Length - 4) / count : 0;
        if (elementBytes > 0) result["elementBytes"] = elementBytes;
        if (elementBytes == 4 && count <= 4096)
        {
            // Four bytes an element: whole numbers, fractions or object references. The tag does not say which.
            var integers = new JsonArray();
            var fractions = new JsonArray();
            var objects = new JsonArray();
            var allObjects = true;
            for (var index = 0; index < count; index++)
            {
                var number = BinaryPrimitives.ReadInt32LittleEndian(value.AsSpan(4 + index * 4));
                integers.Add(number);
                fractions.Add(Number(BitConverter.ToSingle(value, 4 + index * 4)));
                if (allObjects && Reference(package, number) is { } reference) objects.Add(reference);
                else allObjects = false;
            }
            result["asWholeNumbers"] = integers;
            result["asFractions"] = fractions;
            if (allObjects) result["asObjects"] = objects;
        }
        else if (elementBytes == 8 && count <= 4096)
        {
            var names = new JsonArray();
            for (var index = 0; index < count; index++)
            {
                if (Name(value, 4 + index * 8, package.Catalog.Names) is not { } name) { names = null; break; }
                names.Add(name);
            }
            if (names is not null) result["asNames"] = names;
        }
        else if (elementBytes == 12 && count <= 4096)
        {
            var vectors = new JsonArray();
            for (var index = 0; index < count; index++) vectors.Add(Floats(value.AsSpan(4 + index * 12, 12), 3));
            result["asVectors"] = vectors;
        }
        AddRaw(result, value.AsSpan(4));
        return result;
    }

    private static JsonObject Raw(LevelProperty property)
    {
        var result = new JsonObject { ["type"] = property.Type };
        if (property.StructName is not null) result["struct"] = property.StructName;
        AddRaw(result, property.Value);
        return result;
    }

    private static void AddRaw(JsonObject target, ReadOnlySpan<byte> bytes)
    {
        target["size"] = bytes.Length;
        if (bytes.Length <= MaximumRawBytes) target["raw"] = Convert.ToHexString(bytes);
        else target["rawLeftOut"] = "more than 64 KB";
    }

    private static JsonArray Floats(ReadOnlySpan<byte> bytes, int count)
    {
        var result = new JsonArray();
        for (var index = 0; index < count; index++) result.Add(Number(BitConverter.ToSingle(bytes[(index * 4)..])));
        return result;
    }

    // JSON has no infinity or not-a-number; such a value is written as text so nothing is lost.
    private static JsonNode Number(float value) => float.IsFinite(value) ? value : JsonValue.Create(value.ToString(System.Globalization.CultureInfo.InvariantCulture));

    private static string? Name(byte[] bytes, int offset, IReadOnlyList<UnrealNameEntry> names)
    {
        if (offset < 0 || offset > bytes.Length - 8) return null;
        var index = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(offset));
        var number = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(offset + 4));
        return index < 0 || index >= names.Count || number < 0 ? null : new UnrealNameReference(index, number).Resolve(names);
    }

    private static string? Text(byte[] bytes)
    {
        if (bytes.Length < 4) return null;
        var length = BinaryPrimitives.ReadInt32LittleEndian(bytes);
        if (length == 0) return string.Empty;
        if (length > 0 && 4 + length == bytes.Length) return Encoding.Latin1.GetString(bytes, 4, length).TrimEnd('\0');
        if (length < 0 && 4 + -length * 2L == bytes.Length) return Encoding.Unicode.GetString(bytes, 4, -length * 2).TrimEnd('\0');
        return null;
    }
}
