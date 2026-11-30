using System.Buffers.Binary;
using System.Text;
using System.Text.Json.Nodes;
using Arkive.Core.Assets;
using Arkive.Core.Discovery;

namespace Arkive.Core.Extraction;

/// <summary>
/// Turns the tagged properties of a level object into JSON without knowing the object's class. A property's tag says
/// what kind of value it holds, so numbers, names, texts, object references and structs come out as they are stored.
/// An array's tag does not say what its elements are: an array of structs describes itself (each element is a run of
/// tags) and is read; any other array, and any struct that is neither a known fixed layout nor a run of tags, is
/// written as its raw bytes rather than guessed at.
/// </summary>
public sealed class MatineeProperties
{
    // Arrays of object references that tracks and groups hold. An array's tag does not name its element type, so only
    // these, known from the engine's class declarations, are read as references.
    private static readonly HashSet<string> ObjectArrays = new(StringComparer.Ordinal)
    {
        "interptracks", "interpgroups", "groupanimsets", "animsets", "subtracks", "linkedvariables", "materials",
    };

    // The names the game's packages keep in lower case, written back the way the engine declares them.
    private static readonly Dictionary<string, string> Declared = new[]
    {
        "Time", "TransitionTime", "TargetCamGroup", "ShotNumber", "StartTime", "AnimSeqName", "AnimStartOffset", "AnimEndOffset",
        "AnimPlayRate", "bLooping", "bReverse", "bEnableRootMotion", "RootBoneOption", "RootRotationOption", "EventName",
        "ToggleAction", "Action", "ActiveCondition", "Event", "SlotName", "PropertyName", "ParamName", "MorphNodeName",
        "SkelControlName", "TrackTitle", "bDisableTrack", "GroupName", "GroupColor", "GroupAnimSets", "bIsFolder", "bIsParented",
        "bCollapsed", "bVisible", "PlayRate", "bRewindOnPlay", "bNoResetOnRewind", "bRewindIfAlreadyPlaying", "bClientSideOnly",
        "bSkipUpdateIfNotVisible", "bIsSkippable", "bForceStartPos", "ForceStartPosition", "ObjComment", "InterpLength",
        "EdSectionStart", "EdSectionEnd", "PathBuildTime", "LookAtGroupName", "MoveFrame", "RotMode", "bUseQuatInterpolation",
        "bDisableMovement", "bIgnorePitchWhenLookingAtGroup", "LinCurveTension", "AngCurveTension", "CurveTension", "MoveAxis",
        "bShowArrowAtKeys", "bHide3DTrack", "bShowTranslationOnCurveEd", "bShowRotationOnCurveEd", "bFireEventsWhenForwards",
        "bFireEventsWhenBackwards", "bFireEventsWhenJumpingForwards", "bSimulateCameraCutsOnClients", "Materials",
        "FOVAngle", "AspectRatio", "bConstrainAspectRatio", "Tag", "bHidden", "DrawScale", "Physics",
    }.ToDictionary(name => name.ToLowerInvariant(), StringComparer.Ordinal);

    private readonly ExportPackage _package;

    public MatineeProperties(ExportPackage package)
    {
        _package = package;
    }

    /// <summary>True for an array property the engine declares as a list of object references.</summary>
    public static bool IsObjectArray(string name) => ObjectArrays.Contains(name);

    /// <summary>How many values were written as raw bytes since this was made.</summary>
    public int RawValues { get; private set; }

    /// <summary>The package's name table, which every tag is read against.</summary>
    public IReadOnlyList<UnrealNameEntry> Names => _package.Catalog.Names;

    /// <summary>
    /// The properties of a plain object (a track, a group, a Kismet node): they start after one 32-bit number. An
    /// object that stores nothing but its end marker gives an empty list. Null when the bytes do not read as tags.
    /// </summary>
    public static IReadOnlyList<LevelProperty>? ReadPlain(ReadOnlySpan<byte> bytes, IReadOnlyList<UnrealNameEntry> names, out int end)
    {
        if (bytes.Length >= 12 && LevelProperties.ReadAt(bytes, names, 4, out end) is { } direct) return direct;
        return LevelProperties.Read(bytes, names, out end);
    }

    /// <summary>A property's name as the engine declares it when it is a known one, else as the package stores it.</summary>
    public static string NameOf(string stored) => Declared.TryGetValue(stored, out var declared) ? JsonName(declared) : stored;

    /// <summary>Properties as a JSON object. A fixed-size array's elements (same name, rising index) become one JSON array.</summary>
    public JsonObject Object(IReadOnlyList<LevelProperty> properties, IReadOnlySet<string>? leaveOut = null)
    {
        var result = new JsonObject();
        foreach (var group in properties.GroupBy(property => property.Name))
        {
            if (leaveOut is not null && leaveOut.Contains(group.Key)) continue;
            var items = group.OrderBy(property => property.ArrayIndex).ToArray();
            var name = NameOf(group.Key);
            if (result.ContainsKey(name)) continue;
            if (items.Length == 1 && items[0].ArrayIndex == 0) result[name] = Value(items[0]);
            else result[name] = new JsonArray(items.Select(Value).ToArray());
        }
        return result;
    }

    /// <summary>One property's value as JSON.</summary>
    public JsonNode? Value(LevelProperty property)
    {
        var value = property.Value;
        switch (property.Type)
        {
            case "floatproperty" when value.Length == 4:
                return Number(BitConverter.ToSingle(value), value);
            case "intproperty" when value.Length == 4:
                return BinaryPrimitives.ReadInt32LittleEndian(value);
            case "boolproperty":
                return property.BoolValue != 0;
            case "nameproperty" when property.Text is not null:
                return property.Text;
            case "strproperty":
                return Text(value) is { } text ? text : Raw(value);
            case "objectproperty" when value.Length == 4:
                return Reference(BinaryPrimitives.ReadInt32LittleEndian(value));
            case "byteproperty" when value.Length == 8:
                return NameAt(value, 0) is { } enumName ? enumName : Raw(value);
            case "byteproperty" when value.Length == 1:
                return value[0];
            case "structproperty":
                return Struct(property.StructName ?? string.Empty, value);
            case "arrayproperty":
                return Array(property.Name, value);
            default:
                return Raw(value);
        }
    }

    /// <summary>What an object reference points at, as package.object; null for "nothing".</summary>
    public JsonNode? Reference(int reference)
    {
        if (reference == 0) return null;
        return _package.Reference(reference) is { } found ? found.Package + "." + found.Object : new JsonObject { ["unresolvedReference"] = reference };
    }

    /// <summary>The object a reference points at as package.object, or null for "nothing" and for references that lead nowhere.</summary>
    public string? ReferenceName(int reference) =>
        reference != 0 && _package.Reference(reference) is { } found ? found.Package + "." + found.Object : null;

    /// <summary>
    /// The elements of an array of structs, each a run of tags: null unless the array holds exactly the number of
    /// elements it says and they fill it to its last byte.
    /// </summary>
    public IReadOnlyList<IReadOnlyList<LevelProperty>>? StructArray(byte[] value)
    {
        if (value.Length < 4) return null;
        var count = BinaryPrimitives.ReadInt32LittleEndian(value);
        // Every element ends in an 8-byte marker, which bounds how many can be there.
        if (count < 0 || count > (value.Length - 4) / 8) return null;
        var elements = new List<IReadOnlyList<LevelProperty>>(count);
        var cursor = 4;
        for (var index = 0; index < count; index++)
        {
            if (LevelProperties.ReadAt(value, Names, cursor, out var end) is not { } element) return null;
            elements.Add(element);
            cursor = end;
        }
        return cursor == value.Length ? elements : null;
    }

    /// <summary>An array of object references, or null when its size does not fit its count.</summary>
    public static int[]? ReferenceArray(byte[] value)
    {
        if (value.Length < 4) return null;
        var count = BinaryPrimitives.ReadInt32LittleEndian(value);
        if (count < 0 || 4 + count * 4L != value.Length) return null;
        var references = new int[count];
        for (var index = 0; index < count; index++) references[index] = BinaryPrimitives.ReadInt32LittleEndian(value.AsSpan(4 + index * 4));
        return references;
    }

    /// <summary>A text property's value: a length, then one byte per character, or two when the length is negative.</summary>
    public static string? Text(byte[] value)
    {
        if (value.Length < 4) return null;
        var length = BinaryPrimitives.ReadInt32LittleEndian(value);
        if (length == 0) return value.Length == 4 ? string.Empty : null;
        if (length > 0)
            return 4 + (long)length == value.Length ? Encoding.Latin1.GetString(value, 4, length).TrimEnd('\0') : null;
        return length != int.MinValue && 4 + -2L * length == value.Length ? Encoding.Unicode.GetString(value, 4, -2 * length).TrimEnd('\0') : null;
    }

    private JsonNode Struct(string type, byte[] value)
    {
        switch (type)
        {
            case "vector" when value.Length == 12:
            case "vector2d" when value.Length == 8:
            case "vector4" or "quat" or "plane" when value.Length == 16:
            case "twovectors" when value.Length == 24:
            case "matrix" when value.Length == 64:
                return Floats(value) is { } floats ? floats : Raw(value);
            case "linearcolor" when value.Length == 16:
                if (Floats(value) is not { } colour) return Raw(value);
                return new JsonObject { ["r"] = colour[0]!.DeepClone(), ["g"] = colour[1]!.DeepClone(), ["b"] = colour[2]!.DeepClone(), ["a"] = colour[3]!.DeepClone() };
            case "rotator" when value.Length == 12:
                return new JsonObject
                {
                    ["pitch"] = BinaryPrimitives.ReadInt32LittleEndian(value),
                    ["yaw"] = BinaryPrimitives.ReadInt32LittleEndian(value.AsSpan(4)),
                    ["roll"] = BinaryPrimitives.ReadInt32LittleEndian(value.AsSpan(8)),
                };
            case "color" when value.Length == 4:
                // Stored blue, green, red, alpha.
                return new JsonObject { ["r"] = value[2], ["g"] = value[1], ["b"] = value[0], ["a"] = value[3] };
            case "intpoint" when value.Length == 8:
                return new JsonArray(BinaryPrimitives.ReadInt32LittleEndian(value), BinaryPrimitives.ReadInt32LittleEndian(value.AsSpan(4)));
            case "guid" when value.Length == 16:
                return Convert.ToHexString(value);
        }
        if (MatineeCurve.WidthOf(type) > 0 && Curve(type, value) is { } curve) return curve.ToJson();
        if (value.Length >= 8 && LevelProperties.ReadAt(value, Names, 0, out var end) is { } inner && end == value.Length) return Object(inner);
        return Raw(value);
    }

    /// <summary>
    /// A curve struct (InterpCurveFloat or InterpCurveVector): its points with their in value, out value, tangents
    /// and mode. A point stores only what differs from zero and from linear, so the rest is filled in. Null when the
    /// struct does not read as one.
    /// </summary>
    public MatineeCurve? Curve(string type, byte[] value)
    {
        var width = MatineeCurve.WidthOf(type);
        if (width == 0 || value.Length < 8) return null;
        if (LevelProperties.ReadAt(value, Names, 0, out var end) is not { } fields || end != value.Length) return null;
        if (fields.Any(field => field.Name is not ("points" or "interpmethod"))) return null;
        var method = MatineeCurve.DefaultMethod;
        if (fields.Find("interpmethod") is { } stored)
        {
            if (stored.Value.Length != 8 || NameAt(stored.Value, 0) is not { } name || MatineeCurve.MethodName(name) is not { } known) return null;
            method = known;
        }
        var points = new List<MatineeCurvePoint>();
        if (fields.Find("points") is { } array)
        {
            if (StructArray(array.Value) is not { } elements) return null;
            foreach (var element in elements)
            {
                if (element.Any(field => field.Name is not ("inval" or "outval" or "arrivetangent" or "leavetangent" or "interpmode") || field.ArrayIndex != 0)) return null;
                var mode = MatineeCurve.Linear;
                if (element.Find("interpmode") is { } storedMode)
                {
                    if (storedMode.Value.Length != 8 || NameAt(storedMode.Value, 0) is not { } name || MatineeCurve.ModeName(name) is not { } known) return null;
                    mode = known;
                }
                var time = 0f;
                if (element.Find("inval") is { } inValue)
                {
                    if (inValue is not { Type: "floatproperty", Value.Length: 4 }) return null;
                    time = BitConverter.ToSingle(inValue.Value);
                }
                if (Component(element, "outval", width) is not { } outValue || Component(element, "arrivetangent", width) is not { } arrive ||
                    Component(element, "leavetangent", width) is not { } leave) return null;
                if (!float.IsFinite(time) || outValue.Concat(arrive).Concat(leave).Any(number => !float.IsFinite(number))) return null;
                points.Add(new MatineeCurvePoint(time, outValue, arrive, leave, mode));
            }
        }
        return new MatineeCurve(width, method, points);
    }

    private static float[]? Component(IReadOnlyList<LevelProperty> element, string name, int width)
    {
        if (element.Find(name) is not { } property) return new float[width];
        if (width == 1)
            return property is { Type: "floatproperty", Value.Length: 4 } ? [BitConverter.ToSingle(property.Value)] : null;
        if (property is not { Type: "structproperty", StructName: "vector", Value.Length: 12 }) return null;
        return [BitConverter.ToSingle(property.Value, 0), BitConverter.ToSingle(property.Value, 4), BitConverter.ToSingle(property.Value, 8)];
    }

    private JsonNode Array(string name, byte[] value)
    {
        if (value.Length < 4) return Raw(value);
        var count = BinaryPrimitives.ReadInt32LittleEndian(value);
        if (count == 0 && value.Length == 4) return new JsonArray();
        if (StructArray(value) is { } elements) return new JsonArray(elements.Select(element => (JsonNode)Object(element)).ToArray());
        if (ObjectArrays.Contains(name) && ReferenceArray(value) is { } references)
            return new JsonArray(references.Select(Reference).ToArray());
        // The lists of bone controller names of the game's own controller tracks: eight bytes a name.
        if (name.StartsWith("skelcontrolnamelist", StringComparison.Ordinal) && count > 0 && 4 + count * 8L == value.Length)
        {
            var list = new JsonArray();
            for (var index = 0; index < count; index++)
            {
                if (NameAt(value, 4 + index * 8) is not { } element) return Raw(value, count);
                list.Add(element);
            }
            return list;
        }
        return Raw(value, count);
    }

    private JsonObject Raw(byte[] value, int? count = null)
    {
        RawValues++;
        var raw = new JsonObject { ["raw"] = Convert.ToHexString(value), ["size"] = value.Length };
        if (count is { } elements) raw["count"] = elements;
        return raw;
    }

    private JsonNode Number(float number, byte[] value) => float.IsFinite(number) ? number : Raw(value);

    private JsonArray? Floats(byte[] value)
    {
        var array = new JsonArray();
        for (var offset = 0; offset < value.Length; offset += 4)
        {
            var number = BitConverter.ToSingle(value, offset);
            if (!float.IsFinite(number)) return null;
            array.Add(number);
        }
        return array;
    }

    private string? NameAt(byte[] value, int offset)
    {
        var index = BinaryPrimitives.ReadInt32LittleEndian(value.AsSpan(offset));
        var number = BinaryPrimitives.ReadInt32LittleEndian(value.AsSpan(offset + 4));
        return index >= 0 && index < Names.Count && number >= 0 ? new UnrealNameReference(index, number).Resolve(Names) : null;
    }

    // bLooping -> looping, AnimSeqName -> animSeqName, FOVAngle -> fovAngle.
    private static string JsonName(string declared)
    {
        if (declared.Length > 1 && declared[0] == 'b' && char.IsUpper(declared[1])) declared = declared[1..];
        var upper = 0;
        while (upper < declared.Length && char.IsUpper(declared[upper])) upper++;
        if (upper == 0) return declared;
        // A run of capitals is an abbreviation: all of it goes to lower case but the capital that starts the next word.
        var lower = upper == 1 || upper == declared.Length ? upper : upper - 1;
        return declared[..lower].ToLowerInvariant() + declared[lower..];
    }
}
