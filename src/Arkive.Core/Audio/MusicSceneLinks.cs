using System.Buffers.Binary;
using System.Text;
using Arkive.Core.Skills;
using static Arkive.Core.Audio.MusicReferenceIndex;

namespace Arkive.Core.Audio;

// A title needs a zone, an exact trigger unit and a SceneEvent remote name. Never align
// SceneReplay rows and filenames numerically. One trigger can call more than one scene.
internal static class MusicSceneLinks
{
    internal static ILookup<int, Replay> Read(string map, string database, Dictionary<string, string> titles,
        CancellationToken token)
    {
        using var db = JukeboxSong.Open(database);
        using var command = db.CreateCommand();
        command.CommandText = "SELECT [PrimaryKey], ZoneId, TriggerUnitIndex, SceneName FROM SceneReplay";
        var records = new List<(int Zone, int Trigger, int Id, string Title)>();
        using var rows = command.ExecuteReader();
        while (rows.Read())
            if (!rows.IsDBNull(1) && !rows.IsDBNull(2) && titles.TryGetValue(rows.GetValue(3).ToString() ?? "", out var title))
                records.Add((rows.GetInt32(1), rows.GetInt32(2), rows.GetInt32(0), title));
        var byZone = records.ToLookup(r => r.Zone);
        var matches = new List<(int Zone, Replay Row)>();
        using var stream = File.OpenRead(map);
        foreach (var entry in LostArkDataArchive.ReadEntries(stream))
        {
            token.ThrowIfCancellationRequested();
            var parts = entry.Path.Split('/');
            if (parts.Length < 3 || parts[^1] != "TriggerMapData.loa" ||
                !int.TryParse(parts[^2], out int zone) || !byZone.Contains(zone)) continue;
            var units = TriggerEvents(LostArkDataArchive.Read(stream, entry), zone);
            foreach (var record in byZone[zone])
                foreach (var remote in units[record.Trigger])
                    matches.Add((zone, new(record.Id, record.Title, record.Trigger, remote)));
        }
        return matches.Distinct().ToLookup(x => x.Zone, x => x.Row);
    }

    // Only accept bounded, length-prefixed strings in the observed layouts. Unknown
    // layouts leave the track and its timing intact without attaching a replay title.
    internal static ILookup<int, string> TriggerEvents(ReadOnlySpan<byte> data, int zone)
    {
        var result = new List<(int Id, string Remote)>();
        var marker = "CEFSequenceTriggerUnit\0"u8;
        var action = "CEFSeqTN_Action_SceneEvent\0"u8;
        if (data.Length >= 12 && BinaryPrimitives.ReadInt32LittleEndian(data[8..]) == zone)
        {
            while (data.IndexOf(marker) is >= 0 and var offset)
            {
                data = data[(offset + marker.Length)..];
                int end = data.IndexOf(marker);
                var unit = end < 0 ? data : data[..end];
                if (unit.Length < 8) continue;
                long length = BinaryPrimitives.ReadInt32LittleEndian(unit);
                long bytes = length < 0 ? -2 * length : length;
                if (bytes > unit.Length - 8) continue;
                int id = BinaryPrimitives.ReadInt32LittleEndian(unit[(4 + (int)bytes)..]);
                while (unit.IndexOf(action) is >= 0 and var at)
                {
                    var call = unit[at..];
                    unit = call[action.Length..];
                    foreach (int start in new[] { 119, 123, 127 })
                    {
                        if (start >= call.Length) break;
                        int count = BinaryPrimitives.ReadInt32LittleEndian(call[(start - 4)..]);
                        if (count is < 2 or > 256 || count > call.Length - start || call[start + count - 1] != 0) continue;
                        var remote = call.Slice(start, count - 1);
                        if (remote.ContainsAnyExceptInRange((byte)32, (byte)126)) continue;
                        result.Add((id, Encoding.ASCII.GetString(remote).ToLowerInvariant()));
                        break;
                    }
                }
            }
        }
        return result.ToLookup(x => x.Id, x => x.Remote);
    }
}
