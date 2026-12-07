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
    public const string Usage = "boss-attacks <Packages-directory> [--class ACTION | --check] [--cache DIR] [--out FILE]" +
                                "   (without --class, lists the bosses and their action files; --check reads every boss and counts what was and was not read)";

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public static int Run(string packagesRoot, string? actionFile, string? cache, string? output, bool check = false)
    {
        cache ??= Path.Combine(Path.GetTempPath(), "Arkive", "boss-attacks");
        using var data = BossAttackGameData.Open(packagesRoot, cache);
        if (check) return Check(data);
        object result = actionFile is null ? data.Bosses() : BossAttackSet.Of(data.Attacks(actionFile));
        var text = JsonSerializer.Serialize(result, Json);
        if (output is null) Console.WriteLine(text);
        else File.WriteAllText(output, text);
        return 0;
    }

    // Reads every boss's attacks and counts the events by kind, the stage moves by condition (and how many name no
    // stage Arkive could read) and the projectiles by kind: after a game update, a jump in what was not read shows
    // which layout changed.
    private static int Check(BossAttackGameData data)
    {
        var events = new SortedDictionary<string, int>();
        var moves = new SortedDictionary<string, (int Total, int Unread)>();
        var projectiles = new SortedDictionary<string, (int Total, int NoHits, int Uncertain, int Flight)>();
        var seen = new HashSet<long>();
        int bosses = 0, attacks = 0, stages = 0, repeats = 0;
        foreach (var boss in data.Bosses())
        {
            bosses++;
            foreach (var attack in data.Attacks(boss.ActionFile))
            {
                attacks++;
                foreach (var stage in attack.Stages)
                {
                    stages++;
                    foreach (var item in stage.Events)
                    {
                        events[item.Kind] = events.GetValueOrDefault(item.Kind) + 1;
                        if (item.Kind == "move" && item.Condition is { } condition)
                        {
                            var (total, unread) = moves.GetValueOrDefault(condition);
                            moves[condition] = (total + 1, unread + (condition != "Next" && item.Stages is not { Count: > 0 } ? 1 : 0));
                        }
                        if (item.Projectile is not { } projectile || !seen.Add(projectile.Id)) continue;
                        var count = projectiles.GetValueOrDefault(projectile.Kind);
                        projectiles[projectile.Kind] = (count.Total + 1, count.NoHits + (projectile.Hits.Count == 0 ? 1 : 0),
                            count.Uncertain + (projectile.Certain ? 0 : 1), count.Flight + (projectile.Speed is > 0 ? 1 : 0));
                        repeats += projectile.Hits.Count(hit => hit.Repeats > 1);
                    }
                }
            }
        }
        Console.WriteLine($"{bosses:N0} bosses, {attacks:N0} attacks, {stages:N0} stages");
        Console.WriteLine("events: " + string.Join(", ", events.Select(pair => $"{pair.Key} {pair.Value:N0}")));
        Console.WriteLine("stage moves (not read):");
        foreach (var (condition, count) in moves) Console.WriteLine($"  {condition}: {count.Total:N0} ({count.Unread:N0})");
        Console.WriteLine("projectiles (without hits, with an unread timer, with a flight speed):");
        foreach (var (kind, count) in projectiles) Console.WriteLine($"  {kind}: {count.Total:N0} ({count.NoHits:N0}, {count.Uncertain:N0}, {count.Flight:N0})");
        Console.WriteLine($"repeating projectile hits: {repeats:N0}");
        return 0;
    }
}
