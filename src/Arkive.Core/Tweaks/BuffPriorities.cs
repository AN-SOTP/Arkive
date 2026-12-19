using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace Arkive.Core.Tweaks;

/// <summary>Desktop choices. Only the numeric IDs and support switch travel to the buff bar.</summary>
public sealed record BuffPriorities(bool KeepSupport, int[] Ids)
{
    public const string Tweak = "buffstack";
    internal const string Selection = "priorityIds";
    internal const string Support = "keepSupport";

    // The original BuffStack.hx list, shared by the picker and the built movie.
    public static IReadOnlyList<int> SupportIds { get; } = Array.AsReadOnly<int>(
    [
        211606, 211607, 211749, 211750, 361708, 361710, 362006, 362008, 314004, 314010, 314181, 314184, 480030, 480031, 480033,
        480034, 210230, 210241, 210615, 211476, 212610, 212906, 310526, 312002, 314260, 314650, 360506, 360804, 361004, 361207,
        361505, 480010, 480011, 480012, 2360110, 2360111, 2360112, 2360113, 2360114, 3367601, 362600, 212305, 319503, 319504,
        485100, 362601, 212306, 319506, 485101, 211400, 211410, 211420, 310501, 310502, 310504, 310505, 310506, 310507, 310508,
        310509, 313010, 313011, 313012, 480018, 480019, 480020, 214020, 214021, 214022, 214023, 214024, 214025, 214026, 214027,
        214028, 360102, 500131, 500149, 500153, 2360031, 2360034, 2360037, 2360101, 2360104, 2360107, 2360121, 2360123, 2360125,
        480024, 480025, 480026,
    ]);

    public static BuffPriorities Read(TweakState state)
    {
        var options = state.Settings.Enabled.GetValueOrDefault(Tweak) ?? state.Kept.GetValueOrDefault(Tweak);
        if (options is null) return new(true, []);
        var ids = options.GetValueOrDefault(Selection);
        return new(options.GetValueOrDefault(Support).ValueKind != JsonValueKind.False,
            ids.ValueKind == JsonValueKind.Array
                ? [.. ids.EnumerateArray().Where(value => value.ValueKind == JsonValueKind.Number &&
                    value.TryGetInt32(out var id) && id > 0).Select(value => value.GetInt32()).Distinct().Order()]
                : []);
    }

    internal void Write(TweakState state)
    {
        var options = state.Settings.Enabled.GetValueOrDefault(Tweak);
        if (options is null && !state.Kept.TryGetValue(Tweak, out options))
            state.Kept[Tweak] = options = [];
        options[Support] = JsonSerializer.SerializeToElement(KeepSupport);
        // Always write an empty array on reset so Options.get doesn't fall back to the baked selection.
        options[Selection] = JsonSerializer.SerializeToElement(Ids.Where(id => id > 0).Distinct().Order());
    }
}

/// <summary>A family of variants that share the same display properties. Never identify a buff by name alone.</summary>
public sealed record BuffGroup(string Name, string Icon, int Category, int Duration, bool Support, int[] Ids)
{
    public bool Matches(string query) => query.Length == 0 || Name.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
        (char.IsAsciiDigit(query[0]) && Ids.Any(id => id.ToString(System.Globalization.CultureInfo.InvariantCulture)
            .Contains(query, StringComparison.Ordinal)));
}

public static partial class BuffPriorityTable
{
    // Like the other table readers, use the client's current English slot (including Arkive language overrides).
    public static BuffGroup[] Read(string data2Path, string cacheDirectory, CancellationToken token) =>
        CombatPowerTable.WithDatabases(data2Path, cacheDirectory, ["EFTable_SkillBuff.db", "EFTable_GameMsg.db"],
            db => Read(db, token));

    internal static BuffGroup[] Read(SqliteConnection db, CancellationToken token)
    {
        using var command = db.CreateCommand();
        command.CommandText = """
            SELECT b.PrimaryKey, m.MSG, b.Icon, b.IconIndex, b.BuffIconCategory, b.Duration
            FROM SkillBuff b JOIN db1.GameMsg_English m ON m.KEY = b.Name
            WHERE b.Category = 0 AND b.IconShow > 0 AND b.Icon <> '' AND trim(m.MSG) <> ''
              AND b.PrimaryKey BETWEEN 1 AND 2147483647
            ORDER BY b.PrimaryKey, b.SecondaryKey
            """;
        using var reader = command.ExecuteReader();
        var rows = new List<(int Id, string Name, string Icon, int Category, int Duration, bool Support)>();
        var previous = 0;
        while (reader.Read())
        {
            token.ThrowIfCancellationRequested();
            var id = reader.GetInt32(0);
            if (id == previous) continue;
            var name = Markup().Replace(reader.GetString(1), "").Trim();
            if (name.Length == 0) continue;
            previous = id;
            var icon = $"{reader.GetString(2).ToLowerInvariant()}_{reader.GetInt32(3)}";
            rows.Add((id, name, icon, reader.GetInt32(4), reader.GetInt32(5), BuffPriorities.SupportIds.Contains(id)));
        }
        return [.. rows.GroupBy(r => (r.Name, r.Icon, r.Category, r.Duration, r.Support))
            .Select(g => new BuffGroup(g.Key.Name, g.Key.Icon, g.Key.Category, g.Key.Duration, g.Key.Support,
                [.. g.Select(r => r.Id)]))
            .OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(g => g.Ids[0])];
    }

    [GeneratedRegex("<[^>]*>")]
    private static partial Regex Markup();
}
