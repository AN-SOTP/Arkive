using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Arkive.Core.Extraction;

/// <summary>
/// How an effect file writes its values. Floats always carry a decimal point (1.0) and whole numbers never do, so a
/// reader can tell them apart; small values such as a vector, a colour, a reference or a list of numbers stay on
/// one line, which keeps a table of a hundred numbers readable.
/// </summary>
internal static class EffectJson
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new LineConverter() },
        TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
    };

    private static readonly JsonTypeInfo<Line> LineInfo = (JsonTypeInfo<Line>)Options.GetTypeInfo(typeof(Line));

    /// <summary>A float as JSON text: the shortest text that reads back as the same float, with a decimal point.</summary>
    public static string Text(float value)
    {
        if (float.IsNaN(value)) return "\"NaN\"";
        if (float.IsInfinity(value)) return value > 0 ? "\"Infinity\"" : "\"-Infinity\"";
        var text = value.ToString("R", CultureInfo.InvariantCulture);
        return text.Contains('.') || text.Contains('E') ? text : text + ".0";
    }

    public static string Text(string value) => "\"" + JsonEncodedText.Encode(value, JavaScriptEncoder.UnsafeRelaxedJsonEscaping) + "\"";

    public static JsonNode Float(float value) => Raw(Text(value));

    public static JsonNode Floats(IEnumerable<float> values) => Raw("[" + string.Join(", ", values.Select(Text)) + "]");

    public static JsonNode Ints(IEnumerable<int> values) =>
        Raw("[" + string.Join(", ", values.Select(value => value.ToString(CultureInfo.InvariantCulture))) + "]");

    /// <summary>An object written on one line; each value is already JSON text.</summary>
    public static JsonNode Object(params (string Name, string Json)[] members) => Raw(ObjectText(members));

    public static string ObjectText(IEnumerable<(string Name, string Json)> members)
    {
        var builder = new StringBuilder("{ ");
        var first = true;
        foreach (var (name, json) in members)
        {
            if (!first) builder.Append(", ");
            first = false;
            builder.Append(Text(name)).Append(": ").Append(json);
        }
        return builder.Append(" }").ToString();
    }

    /// <summary>A list written on one line; each value is already JSON text.</summary>
    public static JsonNode List(IEnumerable<string> json) => Raw("[" + string.Join(", ", json) + "]");

    /// <summary>JSON text put into the file as it is.</summary>
    public static JsonNode Raw(string json) => JsonValue.Create(new Line(json), LineInfo)!;

    public static string Serialize(JsonNode node) => node.ToJsonString(Options);

    /// <summary>Writes a document to a new file first, so a stop halfway never leaves half a file.</summary>
    public static void Write(string path, JsonNode node)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + ".new";
        File.WriteAllText(temporary, Serialize(node), new UTF8Encoding(false));
        File.Move(temporary, path, overwrite: true);
    }

    private readonly record struct Line(string Json);

    private sealed class LineConverter : JsonConverter<Line>
    {
        public override Line Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            throw new NotSupportedException();

        public override void Write(Utf8JsonWriter writer, Line value, JsonSerializerOptions options) =>
            writer.WriteRawValue(value.Json, skipInputValidation: true);
    }
}
