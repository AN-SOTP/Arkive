using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Arkive.Core.BossAttacks;

/// <summary>
/// boss-attacks: the bosses the game data names, or one boss action file's attacks as JSON: each stage's hits with
/// their areas, warnings, projectiles and moves to other stages.
/// </summary>
internal static class BossAttacksCommand
{
    public const string Name = "boss-attacks";
    public const string Usage = "boss-attacks <Packages-directory> [--class ACTION] [--cache DIR] [--out FILE]" +
                                "   (without --class, lists the bosses and their action files)";

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public static int Run(string packagesRoot, string? actionFile, string? cache, string? output)
    {
        cache ??= Path.Combine(Path.GetTempPath(), "Arkive", "boss-attacks");
        using var data = BossAttackGameData.Open(packagesRoot, cache);
        object result = actionFile is null ? data.Bosses() : data.Attacks(actionFile);
        var text = JsonSerializer.Serialize(result, Json);
        if (output is null) Console.WriteLine(text);
        else File.WriteAllText(output, text);
        return 0;
    }
}
