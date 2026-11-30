using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Arkive.Core.Extraction;

/// <summary>
/// How exports write JSON meant to be read by people: indented, names in camelCase, and plain characters left as
/// they are (an apostrophe stays an apostrophe).
/// </summary>
public static class ExportJson
{
    public static readonly JsonSerializerOptions Indented = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static readonly JsonWriterOptions Writer = new() { Indented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>Writes a JSON tree to a file as UTF-8 without a byte-order mark.</summary>
    public static void Write(string path, JsonNode node) => File.WriteAllText(path, node.ToJsonString(Indented), new UTF8Encoding(false));

    /// <summary>Writes any value to a file as JSON.</summary>
    public static void Write<T>(string path, T value) => File.WriteAllText(path, JsonSerializer.Serialize(value, Indented), new UTF8Encoding(false));
}
