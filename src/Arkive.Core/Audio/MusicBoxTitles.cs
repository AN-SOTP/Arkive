using Arkive.Core.GameData;

namespace Arkive.Core.Audio;

/// <summary>Resolve an interaction's own English title through the prop that plays the event.</summary>
public static class MusicBoxTitles
{
    public static async Task<IReadOnlyDictionary<string, string>> ReadAsync(GameDataArchive archive, CancellationToken token)
    {
        var music = await archive.GameDatabaseAsync("EFTable_CumulativePointMusic.db", token).ConfigureAwait(false);
        var props = await archive.GameDatabaseAsync("EFTable_Prop.db", token).ConfigureAwait(false);
        var messages = await archive.GameDatabaseAsync("EFTable_GameMsg.db", token).ConfigureAwait(false);
        using var musicDb = JukeboxSong.Open(music);
        using var propsDb = JukeboxSong.Open(props);
        using var messagesDb = JukeboxSong.Open(messages);
        using var events = musicDb.CreateCommand();
        events.CommandText = "SELECT [PrimaryKey], ClassifyType, ClassifyIndex, AkEvent FROM CumulativePointMusic";
        using var prop = propsDb.CreateCommand();
        prop.CommandText = """
            SELECT CommonActionDesc FROM Prop
            WHERE [PrimaryKey]=$id AND ClassifyType=$type AND ClassifyIndex=$index
            """;
        using var label = messagesDb.CreateCommand();
        label.CommandText = "SELECT MSG FROM GameMsg_English WHERE KEY=$key";
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var ambiguous = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var rows = events.ExecuteReader();
        while (rows.Read())
        {
            token.ThrowIfCancellationRequested();
            if (rows.IsDBNull(3) || string.IsNullOrWhiteSpace(rows.GetString(3))) continue;
            var path = rows.GetString(3);
            prop.Parameters.Clear();
            prop.Parameters.AddWithValue("$id", rows.GetInt64(0));
            prop.Parameters.AddWithValue("$type", rows.GetInt64(1));
            prop.Parameters.AddWithValue("$index", rows.GetInt64(2));
            if (prop.ExecuteScalar() is not string key || string.IsNullOrWhiteSpace(key)) continue;
            label.Parameters.Clear();
            label.Parameters.AddWithValue("$key", key.ToLowerInvariant());
            if (label.ExecuteScalar() is not string text || Parse(text) is not { } title) continue;
            if (!names.TryAdd(path, title) && names[path] != title) ambiguous.Add(path);
        }
        foreach (var path in ambiguous) names.Remove(path);
        return names;
    }

    internal static string? Parse(string text)
    {
        // Accept only the game's explicit "play this song" prompts.
        foreach (var (start, end) in new[] { ("Listen to \"", ".\""), ("Playing \"", "\"."), ("", " will play.") })
        {
            if (text.Length <= start.Length + end.Length || !text.StartsWith(start, StringComparison.Ordinal) ||
                !text.EndsWith(end, StringComparison.Ordinal)) continue;
            string title = text[start.Length..^end.Length].Trim();
            if (title.Length > 0 && title.IndexOfAny(['"', '\r', '\n', '<', '>']) < 0) return title;
        }
        return null;
    }
}
