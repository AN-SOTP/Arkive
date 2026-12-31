using System.Buffers.Binary;
using Arkive.Core.Assets;

namespace Arkive.Core.Discovery;

/// <summary>A direct Kismet remote event connection to a layer visibility input in the same level.</summary>
public sealed record ZoneLayerCommand(string Event, string Layer, bool Show);

public sealed record ZoneVolumeSwitch(string Event, bool Enabled);

internal static class ZoneLayerVisibility
{
    private const string Prefix = "lv_kismet_layer_hidden_";
    private const string Alternate = "lv_layer_hidden_";

    // Actor.Layer can include unrelated editor groups alongside the scripted layer names.
    public static string? Groups(string? value)
    {
        if (value is null || !value.Contains("_layer_hidden", StringComparison.OrdinalIgnoreCase)) return null;
        var groups = value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(s => s.ToLowerInvariant())
            .Where(s => s is "lv_kismet_layer_hidden" or "lv_layer_hidden" ||
                        s.StartsWith(Prefix, StringComparison.Ordinal) || s.StartsWith(Alternate, StringComparison.Ordinal))
            .Distinct().Order(StringComparer.Ordinal);
        var result = string.Join(',', groups);
        return result.Length > 0 ? result : null;
    }

    private static IEnumerable<(string Event, int Target, int Input)> Connections(IReadOnlyList<UnrealNameEntry> names,
        IReadOnlyList<LevelProperty> trigger)
    {
        if (trigger.Text("eventname") is not { Length: > 0 } name || trigger.Bool("bdisabled") ||
            trigger.Find("benabled") is { BoolValue: 0 }) yield break;
        foreach (var output in Entries(trigger, "outputlinks", names, 64))
        {
            if (output.Bool("bdisabled")) continue;
            foreach (var link in Entries(output, "links", names, 4096))
            {
                var target = link.Object("linkedop");
                var input = link.Int("inputlinkidx") ?? -1;
                if (target > 0 && input is 0 or 1)
                    yield return (name.ToLowerInvariant(), target, input);
            }
        }
    }

    public static IEnumerable<ZoneLayerCommand> Commands(IReadOnlyList<UnrealNameEntry> names,
        IReadOnlyList<LevelProperty> trigger, IReadOnlyDictionary<int, IReadOnlyList<LevelProperty>> actions)
    {
        foreach (var (name, target, index) in Connections(names, trigger))
        {
            if (!actions.TryGetValue(target, out var action) || action.Bool("bdisabled") ||
                Groups(action.Text("layer")) is not { } layer || layer.Contains(',')) continue;
            var inputs = Entries(action, "inputlinks", names, 2);
            if (inputs.Count != 2 || !Pin(inputs[0], "Show"u8) || !Pin(inputs[1], "Hide"u8)) continue;
            if (!inputs[index].Bool("bdisabled")) yield return new(name, layer, index == 0);
        }
    }

    // SeqEvent_RemoteEvent → SeqAct_Toggle → SeqVar_Object. Only follow the
    // explicit On/Off pins. 'Toggle' cannot establish a state without a timeline.
    public static IEnumerable<(int Volume, ZoneVolumeSwitch Command)> VolumeSwitches(IReadOnlyList<UnrealNameEntry> names,
        IReadOnlyList<LevelProperty> trigger, IReadOnlyDictionary<int, IReadOnlyList<LevelProperty>> toggles,
        IReadOnlyDictionary<int, int> variables)
    {
        foreach (var (name, target, index) in Connections(names, trigger))
        {
            if (!toggles.TryGetValue(target, out var action) || action.Bool("bdisabled")) continue;
            var inputs = Entries(action, "inputlinks", names, 3);
            if (inputs.Count != 3 || !Pin(inputs[0], "Turn On"u8) || !Pin(inputs[1], "Turn Off"u8) ||
                !Pin(inputs[2], "Toggle"u8) || inputs[index].Bool("bdisabled")) continue;
            foreach (var pin in Entries(action, "variablelinks", names, 32))
            {
                if (!Pin(pin, "Target"u8)) continue;
                foreach (int reference in pin.Objects("linkedvariables"))
                    if (reference > 0 && variables.TryGetValue(reference, out int volume) && volume > 0)
                        yield return (volume, new(name, index == 0));
            }
        }
    }

    private static bool Pin(IReadOnlyList<LevelProperty> fields, ReadOnlySpan<byte> label) =>
        fields.Find("linkdesc") is { Type: "strproperty" } p && p.Value.Length == 5 + label.Length &&
        BinaryPrimitives.ReadInt32LittleEndian(p.Value) == label.Length + 1 && p.Value[^1] == 0 &&
        p.Value.AsSpan(4, label.Length).SequenceEqual(label);

    // Unlike a partial list of decoration, partial links can invert the state of an entire stage.
    private static IReadOnlyList<IReadOnlyList<LevelProperty>> Entries(IReadOnlyList<LevelProperty> fields,
        string key, IReadOnlyList<UnrealNameEntry> names, int limit)
    {
        if (fields.Find(key) is not { Type: "arrayproperty", Value.Length: >= 4 } p) return [];
        var count = BinaryPrimitives.ReadInt32LittleEndian(p.Value);
        if (count <= 0 || count > limit) return [];
        var rows = new List<IReadOnlyList<LevelProperty>>(count);
        var cursor = 4;
        while (rows.Count < count)
        {
            if (LevelProperties.ReadAt(p.Value, names, cursor, out var end) is not { } row) return [];
            rows.Add(row);
            cursor = end;
        }
        return cursor == p.Value.Length ? rows : [];
    }
}
