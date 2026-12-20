using System.Text.Json.Nodes;
using Arkive.Core.Discovery;
using Arkive.Core.Extraction;
using static Arkive.Core.Audio.MusicReferenceIndex;

namespace Arkive.Core.Audio;

internal static class MusicLevelReader
{
    private static IReadOnlyList<LevelProperty> Tags(ExportPackage package, int i) =>
        MatineeProperties.ReadPlain(package.Read(i), package.Catalog.Names, out _) ?? [];

    public static IEnumerable<string> StreamedLevels(ExportPackage package)
    {
        var properties = new MatineeProperties(package);
        for (int i = 1; i <= package.Catalog.Exports.Count; ++i)
        {
            if (!package.ClassOf(i).Contains("levelstreaming")) continue;
            var name = properties.Object(Tags(package, i).Where(t => t.Name == "packagename").ToArray())["packagename"];
            if (name is JsonValue value) yield return value.ToString().ToLowerInvariant();
        }
    }

    private static bool IsMusic(string key) => key.StartsWith("s_bgm_", StringComparison.Ordinal) ||
        key.StartsWith("s_music", StringComparison.Ordinal);

    private static bool Listed(ExportPackage package, int owner, string field, int item)
    {
        var bytes = Tags(package, owner).FirstOrDefault(t => t.Name == field)?.Value;
        if (bytes == null || bytes.Length < 8 || bytes.Length % 4 != 0 ||
            BitConverter.ToInt32(bytes) != bytes.Length / 4 - 1) return false;
        for (int i = 4; i < bytes.Length; i += 4)
            if (BitConverter.ToInt32(bytes, i) == item) return true;
        return false;
    }

    public static void Read(ExportPackage package, Zone[] zones, ILookup<int, Replay> replays, Action<MusicReference> add)
    {
        if (!package.Catalog.Names.Any(n => IsMusic(n.Value))) return;
        var properties = new MatineeProperties(package);
        foreach (int i in package.ExportsOfClass("efsoundmusicvolume"))
        {
            var fields = properties.Object(Tags(package, i).Where(t => t.Name is "inakevent" or "volumename").ToArray());
            if (fields["inakevent"]?.ToString().ToLowerInvariant() is not { } key || !IsMusic(key)) continue;
            foreach (var z in zones)
                add(new(z.Id, z.Place, z.Level, package.Alias, key, package.NameOf(i), fields["volumename"]?.ToString()));
        }

        ILookup<int, string>? links = null;
        foreach (int i in package.ExportsOfClass("interptrackakevent"))
        {
            var fields = properties.Object(Tags(package, i).Where(t => t.Name is "akevents" or "bdisabletrack").ToArray());
            if (fields["bDisableTrack"]?.ToString() == "true" || fields["akevents"] is not JsonArray events) continue;
            var group = package.OuterOf(i);
            if (group < 1) continue;
            var data = package.OuterOf(group);
            if (data < 1 || package.ClassOf(data) != "interpdata" ||
                !Listed(package, data, "interpgroups", group) || !Listed(package, group, "interptracks", i)) continue;
            foreach (var point in events.OfType<JsonObject>())
            {
                if (point["event"]?.ToString().ToLowerInvariant() is not { } key || !IsMusic(key)) continue;
                float seconds = 0;
                if (point["time"] is JsonValue time && !time.TryGetValue(out seconds) &&
                    !(time.TryGetValue<double>(out var value) && float.IsFinite(seconds = (float)value))) continue;
                if (!float.IsFinite(seconds) || seconds < 0) continue;
                links ??= Remotes(package, properties);
                foreach (var z in zones)
                {
                    var matches = replays[z.Id].Where(r => links[data].Contains(r.Remote)).Distinct().ToArray();
                    var row = matches is [var single] ? single : null;
                    add(new(z.Id, z.Place, z.Level, package.Alias, key, package.NameOf(data), Track: i,
                        Seconds: seconds, Replay: row?.Id, Scene: row?.Title, Remote: row?.Remote, Trigger: row?.Trigger));
                }
            }
        }
    }

    // Follow enabled Kismet output edges to a Matinee's InterpData input. Ignore
    // ambiguous local names and stop at other remote dispatches or scene boundaries.
    private static ILookup<int, string> Remotes(ExportPackage p, MatineeProperties reader)
    {
        var names = Enumerable.Range(1, p.Catalog.Exports.Count).ToLookup(p.NameOf);
        int Resolve(JsonNode? node) => node is JsonValue value &&
            names[value.ToString().Split('.').Last()].Take(2).ToArray() is [var id] ? id : 0;
        var cache = new Dictionary<int, JsonObject>();
        JsonObject Node(int i)
        {
            if (!cache.TryGetValue(i, out var node))
                cache[i] = node = reader.Object(Tags(p, i).Where(t => t.Name is
                    "eventname" or "outputlinks" or "variablelinks" or "bdisabled").ToArray());
            return node;
        }

        var result = new List<(int Data, string Name)>();
        foreach (var start in p.ExportsOfClass("seqevent_remoteevent"))
        {
            if (Node(start)["eventName"]?.ToString().ToLowerInvariant() is not { } remote) continue;
            var seen = new HashSet<int>();
            var todo = new Queue<(int Id, int Depth)>();
            todo.Enqueue((start, 0));
            while (todo.TryDequeue(out var next))
            {
                int id = next.Id;
                if (id <= 0 || !seen.Add(id) || next.Depth > 5 ||
                    p.ClassOf(id) is "efseqact_endremoteevent" or "seqact_activateremoteevent") continue;
                var node = Node(id);
                if (node["bdisabled"]?.ToString() == "true") continue;
                if (p.ClassOf(id) == "efseqact_matinee")
                {
                    if (node["variablelinks"] is JsonArray variables)
                        foreach (var input in variables.OfType<JsonObject>())
                            if (input["expectedtype"]?.ToString() == "engine.interpdata" &&
                                input["linkedvariables"] is JsonArray { Count: 1 } linked && Resolve(linked[0]) is > 0 and var target)
                                result.Add((target, remote));
                    continue;
                }
                if (node["outputlinks"] is not JsonArray outputs) continue;
                foreach (var output in outputs.OfType<JsonObject>())
                    if (output["bdisabled"]?.ToString() != "true" && output["links"] is JsonArray links)
                        foreach (var link in links.OfType<JsonObject>())
                            todo.Enqueue((Resolve(link["linkedop"]), next.Depth + 1));
            }
        }
        return result.ToLookup(x => x.Data, x => x.Name);
    }
}
