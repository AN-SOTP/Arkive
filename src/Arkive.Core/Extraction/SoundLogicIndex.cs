using System.Text.Json.Nodes;
using Arkive.Core.Audio;

namespace Arkive.Core.Extraction;

/// <summary>
/// The playing rules of a chosen list of events, gathered from every sound bank of the game: what each event does
/// and the nodes under it. Only banks that hold one of the events are read in full; a node such a bank points at
/// but does not hold is then looked for in the other banks.
/// </summary>
public sealed class SoundLogicIndex
{
    private readonly Dictionary<uint, IReadOnlyList<SoundAction>> _actions = [];
    private readonly Dictionary<uint, SoundNode> _nodes = [];

    /// <summary>How many banks held one of the events.</summary>
    public int BanksRead { get; private set; }

    /// <summary>What an event does, in order; empty when no bank holds the event.</summary>
    public IReadOnlyList<SoundAction> ActionsOf(uint eventId) => _actions.GetValueOrDefault(eventId) ?? [];

    /// <summary>A node by its id, or null when no bank that was read holds it.</summary>
    public SoundNode? Node(uint id) => _nodes.GetValueOrDefault(id);

    /// <summary>Reads the rules of <paramref name="eventIds"/> from the banks under the game's audio folder.</summary>
    public static SoundLogicIndex Read(string audioRoot, IReadOnlySet<uint> eventIds, CancellationToken cancellationToken = default)
    {
        var index = new SoundLogicIndex();
        if (eventIds.Count == 0 || !Directory.Exists(audioRoot)) return index;
        index.ReadBanks(audioRoot, cancellationToken, bank =>
        {
            if (SoundBankLogic.HoldsAnyEvent(bank, eventIds)) index.Take(SoundBankLogic.Parse(bank), eventIds);
        });

        // Nodes the events lead to that their own banks do not hold: look through every bank for them, twice at most
        // (a found node can name further ones).
        for (var round = 0; round < 2; round++)
        {
            var missing = index.Missing(eventIds);
            if (missing.Count == 0) break;
            var found = 0;
            index.ReadBanks(audioRoot, cancellationToken, bank =>
            {
                if (missing.Count == 0) return;
                var logic = SoundBankLogic.Parse(bank);
                if (!missing.Any(logic.Nodes.ContainsKey)) return;
                // Take the bank's whole tree: what the missing nodes lead to is most likely beside them.
                foreach (var (id, node) in logic.Nodes)
                {
                    if (missing.Remove(id)) found++;
                    index.Keep(id, node);
                }
            });
            if (found == 0) break;
        }
        return index;
    }

    /// <summary>The rules of <paramref name="eventIds"/> in banks already read; a node none of them holds stays unknown.</summary>
    public static SoundLogicIndex FromBanks(IEnumerable<SoundBankLogic> banks, IReadOnlySet<uint> eventIds)
    {
        var index = new SoundLogicIndex();
        foreach (var logic in banks) index.Take(logic, eventIds);
        return index;
    }

    private void Take(SoundBankLogic logic, IReadOnlySet<uint> eventIds)
    {
        BanksRead++;
        foreach (var id in logic.EventIds.Where(eventIds.Contains))
            if (!_actions.ContainsKey(id)) _actions[id] = logic.ActionsOf(id);
        foreach (var (id, node) in logic.Nodes) Keep(id, node);
    }

    private void Keep(uint id, SoundNode node)
    {
        if (!_nodes.TryGetValue(id, out var known) || (!known.Read && node.Read)) _nodes[id] = node;
    }

    private void ReadBanks(string audioRoot, CancellationToken cancellationToken, Action<byte[]> read)
    {
        foreach (var path in Directory.EnumerateFiles(audioRoot, "*.pck", SearchOption.AllDirectories).OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var audio = WwiseAudioFile.Open(path);
            WwisePackage package;
            try
            {
                package = WwisePackage.Read(path, audio);
            }
            catch (InvalidDataException)
            {
                continue;
            }
            foreach (var entry in package.Entries)
            {
                if (entry.Section != WwisePackageSection.SoundBank || entry.DataOffset + entry.Size > package.ContentLength) continue;
                read(audio.Read(entry.DataOffset, (int)entry.Size));
            }
        }
    }

    /// <summary>The ids the events' play actions lead to (targets, children and parents) that no bank read so far holds.</summary>
    private HashSet<uint> Missing(IReadOnlySet<uint> eventIds)
    {
        var missing = new HashSet<uint>();
        var seen = new HashSet<uint>();
        var pending = new Stack<uint>();
        foreach (var id in eventIds)
            foreach (var action in ActionsOf(id).Where(action => action.IsPlay))
                pending.Push(action.TargetId);
        while (pending.Count > 0)
        {
            var id = pending.Pop();
            if (id == 0 || !seen.Add(id)) continue;
            if (!_nodes.TryGetValue(id, out var node))
            {
                missing.Add(id);
                continue;
            }
            foreach (var child in node.Children) pending.Push(child);
            pending.Push(node.ParentId);
        }
        return missing;
    }

    /// <summary>
    /// The JSON of an event's rules: each action with, for a play action, the node it starts and everything under it,
    /// and the nodes above it (whose volume and pitch add to the node's own).
    /// </summary>
    public JsonObject Describe(uint eventId)
    {
        var actions = new JsonArray();
        foreach (var action in ActionsOf(eventId))
        {
            var item = new JsonObject { ["type"] = action.Type, ["targetId"] = action.TargetId };
            if (action.IsPlay)
            {
                var parents = new JsonArray();
                var seen = new HashSet<uint> { action.TargetId };
                for (var parent = Node(action.TargetId)?.ParentId ?? 0; parent != 0 && seen.Add(parent); parent = Node(parent)?.ParentId ?? 0)
                    parents.Add(DescribeNode(parent, withChildren: false, []));
                item["node"] = DescribeNode(action.TargetId, withChildren: true, []);
                if (parents.Count > 0) item["parents"] = parents;
            }
            actions.Add(item);
        }
        return new JsonObject { ["actions"] = actions };
    }

    /// <summary>Every node under an event's play actions, the started nodes included, each once.</summary>
    public IReadOnlyList<SoundNode> NodesUnder(uint eventId)
    {
        var nodes = new List<SoundNode>();
        var seen = new HashSet<uint>();
        var pending = new Stack<uint>(ActionsOf(eventId).Where(action => action.IsPlay).Select(action => action.TargetId).Reverse());
        while (pending.Count > 0)
        {
            var id = pending.Pop();
            if (!seen.Add(id) || Node(id) is not { } node) continue;
            nodes.Add(node);
            foreach (var child in node.Children.Reverse()) pending.Push(child);
        }
        return nodes;
    }

    private JsonObject DescribeNode(uint id, bool withChildren, HashSet<uint> path)
    {
        var json = new JsonObject { ["id"] = id };
        if (Node(id) is not { } node)
        {
            json["notRead"] = "no sound bank holds this node";
            return json;
        }
        json["type"] = TypeName(node.Kind);
        if (!node.Read)
        {
            json["notRead"] = "the node is not laid out the way this reader knows; only its kind is given";
            return json;
        }
        if (node.BusId != 0) json["busId"] = node.BusId;
        if (node.Properties is { } properties)
        {
            if (properties.VolumeDb is { } volume) json["volumeDb"] = volume;
            if (properties.MakeUpGainDb is { } gain) json["makeUpGainDb"] = gain;
            if (properties.PitchCents is { } pitch) json["pitchCents"] = pitch;
            if (properties.LowPass is { } lowPass) json["lowPass"] = lowPass;
            if (properties.HighPass is { } highPass) json["highPass"] = highPass;
            if (properties.VolumeRandomDb is { } volumeRandom) json["volumeRandomDb"] = Range(volumeRandom);
            if (properties.PitchRandomCents is { } pitchRandom) json["pitchRandomCents"] = Range(pitchRandom);
            if (properties.LowPassRandom is { } lowPassRandom) json["lowPassRandom"] = Range(lowPassRandom);
            if (properties.HighPassRandom is { } highPassRandom) json["highPassRandom"] = Range(highPassRandom);
        }
        if (node.LoopCount is { } loop) json["loopCount"] = loop;
        if (node.GameParameterCurves > 0) json["gameParameterCurves"] = node.GameParameterCurves;
        if (node.StateGroupIds.Count > 0) json["stateGroupIds"] = Ids(node.StateGroupIds);
        if (node.Kind == SoundNodeKind.Sound)
        {
            if (node.SourceId is { } source) json["sourceId"] = source;
            else json["generatorPluginId"] = node.PluginId;
        }
        if (node.RandomSequence is { } container)
        {
            json["mode"] = container.Mode;
            if (container.Mode == "random") json["randomMode"] = container.RandomMode;
            json["play"] = container.Continuous ? "continuous" : "step";
            json["loopCount"] = container.LoopCount;
            if (container.LoopRandomMin != 0 || container.LoopRandomMax != 0)
                json["loopCountRandom"] = new JsonArray(container.LoopRandomMin, container.LoopRandomMax);
            json["avoidRepeatCount"] = container.AvoidRepeatCount;
            json["transition"] = container.TransitionMode;
            if (container.TransitionMode != "disabled") json["transitionTimeMs"] = container.TransitionTimeMs;
            json["global"] = container.Global;
            json["resetAtEachPlay"] = container.ResetAtEachPlay;
            if (container.RestartBackward) json["restartBackward"] = true;
            json["usesWeights"] = container.UsesWeights;
            json["playlist"] = new JsonArray(container.Playlist
                .Select(entry => (JsonNode)new JsonObject { ["nodeId"] = entry.NodeId, ["weight"] = entry.Weight }).ToArray());
        }
        if (node.Switch is { } choice)
        {
            json["groupType"] = choice.GroupType;
            json["groupId"] = choice.GroupId;
            json["defaultSwitchId"] = choice.DefaultSwitchId;
            json["switches"] = new JsonArray(choice.Cases
                .Select(item => (JsonNode)new JsonObject { ["switchId"] = item.SwitchId, ["nodeIds"] = Ids(item.NodeIds) }).ToArray());
        }
        if (node.Layers is { } layers)
        {
            json["layers"] = new JsonArray(layers.Select(layer => (JsonNode)new JsonObject
            {
                ["layerId"] = layer.LayerId, ["gameParameterId"] = layer.GameParameterId, ["nodeIds"] = Ids(layer.NodeIds),
            }).ToArray());
        }
        if (node.Meter is { } meter)
        {
            json["meter"] = new JsonObject
            {
                ["tempo"] = meter.Tempo, ["beatsPerBar"] = meter.BeatsPerBar, ["beatValue"] = meter.BeatValue,
                ["gridPeriodMs"] = meter.GridPeriodMs, ["gridOffsetMs"] = meter.GridOffsetMs,
            };
        }
        if (node.DurationMs is { } duration) json["durationMs"] = duration;
        if (node.Markers is { } markers)
        {
            if (markers.FirstOrDefault(marker => marker.Id == SoundMusicMarker.EntryCueId) is { } entry) json["entryCueMs"] = entry.PositionMs;
            if (markers.FirstOrDefault(marker => marker.Id == SoundMusicMarker.ExitCueId) is { } exit) json["exitCueMs"] = exit.PositionMs;
            var custom = markers.Where(marker => marker.Id is not (SoundMusicMarker.EntryCueId or SoundMusicMarker.ExitCueId)).ToArray();
            if (custom.Length > 0)
            {
                json["cues"] = new JsonArray(custom.Select(marker =>
                {
                    var cue = new JsonObject { ["id"] = marker.Id, ["positionMs"] = marker.PositionMs };
                    if (marker.Name is not null) cue["name"] = marker.Name;
                    return (JsonNode)cue;
                }).ToArray());
            }
        }
        if (node.Track is { } track)
        {
            json["trackType"] = track.TrackType;
            json["lookAheadMs"] = track.LookAheadMs;
            json["clips"] = new JsonArray(track.Clips.Select(clip => (JsonNode)new JsonObject
            {
                ["sourceId"] = clip.SourceId, ["subTrack"] = clip.SubTrack, ["playAtMs"] = clip.PlayAtMs, ["beginTrimMs"] = clip.BeginTrimMs,
                ["endTrimMs"] = clip.EndTrimMs, ["sourceDurationMs"] = clip.SourceDurationMs,
            }).ToArray());
        }
        if (node.MusicPlaylist is { } playlist) json["playlist"] = DescribePlaylist(playlist);
        if (node.MusicSwitchGroups is { Count: > 0 } groups)
        {
            json["groups"] = new JsonArray(groups
                .Select(group => (JsonNode)new JsonObject { ["groupType"] = group.GroupType, ["groupId"] = group.GroupId }).ToArray());
        }
        if (!withChildren || node.Children.Count == 0) return json;
        // A node that turns up under itself would never end; the bank has none, but a damaged one must not hang an export.
        if (path.Count >= 64 || !path.Add(id))
        {
            json["notRead"] = "its children repeat a node above it";
            return json;
        }
        json["children"] = new JsonArray(node.Children.Select(child => (JsonNode)DescribeNode(child, true, path)).ToArray());
        path.Remove(id);
        return json;
    }

    /// <summary>The JSON of a music playlist's entries, in playing order.</summary>
    public static JsonArray DescribePlaylist(IReadOnlyList<SoundMusicPlaylistEntry> entries) =>
        new(entries.Select(entry =>
        {
            var json = new JsonObject();
            if (entry.SegmentId != 0) json["segmentId"] = entry.SegmentId;
            else json["group"] = entry.Type;
            json["loopCount"] = entry.LoopCount;
            if (entry.LoopRandomMin != 0 || entry.LoopRandomMax != 0) json["loopCountRandom"] = new JsonArray(entry.LoopRandomMin, entry.LoopRandomMax);
            json["weight"] = entry.Weight;
            if (entry.SegmentId == 0)
            {
                json["avoidRepeatCount"] = entry.AvoidRepeatCount;
                json["usesWeights"] = entry.UsesWeights;
                json["shuffle"] = entry.Shuffle;
                json["entries"] = DescribePlaylist(entry.Children);
            }
            return (JsonNode)json;
        }).ToArray());

    /// <summary>A node kind as the export's JSON writes it.</summary>
    public static string TypeName(SoundNodeKind kind) => kind switch
    {
        SoundNodeKind.Sound => "sound",
        SoundNodeKind.RandomSequenceContainer => "randomSequenceContainer",
        SoundNodeKind.SwitchContainer => "switchContainer",
        SoundNodeKind.ActorMixer => "actorMixer",
        SoundNodeKind.LayerContainer => "layerContainer",
        SoundNodeKind.MusicSegment => "musicSegment",
        SoundNodeKind.MusicTrack => "musicTrack",
        SoundNodeKind.MusicSwitch => "musicSwitch",
        _ => "musicPlaylist",
    };

    private static JsonArray Range(SoundRange range) => new(range.Min, range.Max);

    private static JsonArray Ids(IEnumerable<uint> ids) => new(ids.Select(id => (JsonNode)id).ToArray());
}
