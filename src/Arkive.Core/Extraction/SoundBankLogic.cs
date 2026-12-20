using System.Buffers.Binary;
using System.Text;

namespace Arkive.Core.Extraction;

/// <summary>What kind of object a node of a sound bank's tree is.</summary>
public enum SoundNodeKind
{
    Sound,
    RandomSequenceContainer,
    SwitchContainer,
    ActorMixer,
    LayerContainer,
    MusicSegment,
    MusicTrack,
    MusicSwitch,
    MusicPlaylist,
}

/// <summary>One thing an event does: its kind (play, stop, ...) and the object it does it to.</summary>
public sealed record SoundAction(uint Id, ushort TypeCode, uint TargetId)
{
    public SoundActionTiming? Timing { get; init; }

    /// <summary>True for "play".</summary>
    public bool IsPlay => TypeCode >> 8 == 0x04;

    /// <summary>The action's kind in words, or its number where this reader has no sure name for it.</summary>
    public string Type => (TypeCode >> 8) switch
    {
        0x01 => "stop",
        0x02 => "pause",
        0x03 => "resume",
        0x04 => "play",
        0x06 => "mute",
        0x07 => "unmute",
        0x08 => "setPitch",
        0x09 => "resetPitch",
        0x0A => "setVolume",
        0x0B => "resetVolume",
        0x0C => "setBusVolume",
        0x0D => "resetBusVolume",
        0x0E => "setLowPass",
        0x0F => "resetLowPass",
        0x12 => "setState",
        0x13 => "setGameParameter",
        0x14 => "resetGameParameter",
        0x19 => "setSwitch",
        0x1C => "break",
        0x1D => "trigger",
        0x1E => "seek",
        _ => $"0x{TypeCode >> 8:X2}",
    };
}

/// <summary>Fixed v134 play/stop settings. Other action layouts are left unplanned.</summary>
public sealed record SoundActionTiming(int DelayMs, int FadeMs, float Probability)
{
    internal static SoundActionTiming? Read(ushort type, ReadOnlySpan<byte> body)
    {
        if (type is not (0x0403 or 0x0102 or 0x0103) || body.Length < 12 || body[6] != 0) return null;
        var count = body[7];
        var end = 8 + count * 5;
        // Property ids, then 32-bit values, then the random ranges, fade curve and bank/stop fields.
        if (body.Length != end + (type == 0x0403 ? 6 : 4) || body[end] != 0) return null;
        var delay = 0;
        var fade = 0;
        var probability = 100f;
        for (var i = 0; i < count; i++)
        {
            var value = body[(8 + count + 4 * i)..];
            switch (body[8 + i])
            {
                case 0x0f: delay = BinaryPrimitives.ReadInt32LittleEndian(value); break;
                case 0x10: fade = BinaryPrimitives.ReadInt32LittleEndian(value); break;
                case 0x11: probability = BinaryPrimitives.ReadSingleLittleEndian(value); break;
                default: return null;
            }
        }
        return delay >= 0 && fade >= 0 && probability is >= 0 and <= 100
            ? new SoundActionTiming(delay, fade, probability) : null;
    }
}

/// <summary>A low and a high bound the game picks a random offset between each time the node plays.</summary>
public sealed record SoundRange(float Min, float Max);

/// <summary>
/// The starting values a node's own property list gives: volume and make-up gain in decibels, pitch in cents, low-pass
/// and high-pass as 0..100. Null where the node does not set one (the game then uses 0). A node also takes the sum of
/// its parents' values.
/// </summary>
public sealed record SoundNodeProperties(
    float? VolumeDb, float? PitchCents, float? LowPass, float? HighPass, float? MakeUpGainDb,
    SoundRange? VolumeRandomDb, SoundRange? PitchRandomCents, SoundRange? LowPassRandom, SoundRange? HighPassRandom)
{
    public bool IsEmpty => this == new SoundNodeProperties(null, null, null, null, null, null, null, null, null);
}

/// <summary>One child of a random or sequence container's play list. Weight 50000 is the default (50).</summary>
public sealed record SoundPlaylistEntry(uint NodeId, int Weight);

/// <summary>How a random or sequence container picks and repeats its children.</summary>
/// <param name="Mode">"random" or "sequence".</param>
/// <param name="RandomMode">"normal" or "shuffle" (a child is not picked again until all have played).</param>
/// <param name="LoopCount">How many times the container plays through: 1 once, 0 without end.</param>
/// <param name="LoopRandomMin">Random change of the loop count, low bound.</param>
/// <param name="LoopRandomMax">Random change of the loop count, high bound.</param>
/// <param name="AvoidRepeatCount">How many of the last played children a random pick leaves out.</param>
/// <param name="Continuous">True when one trigger plays children one after another; false when it plays one (step).</param>
/// <param name="TransitionMode">Between children of a continuous container: "disabled", "crossFadeAmp", "crossFadePower", "delay", "sampleAccurate" or "triggerRate".</param>
/// <param name="TransitionTimeMs">The transition's length in milliseconds.</param>
/// <param name="Global">True when every game object shares one play position.</param>
/// <param name="ResetAtEachPlay">True when a sequence starts again from its first child each time.</param>
/// <param name="RestartBackward">True when a sequence turns round at its end.</param>
/// <param name="UsesWeights">True when the play list's weights are in use.</param>
public sealed record SoundRandomSequence(
    string Mode, string RandomMode, int LoopCount, int LoopRandomMin, int LoopRandomMax, int AvoidRepeatCount,
    bool Continuous, string TransitionMode, float TransitionTimeMs, bool Global, bool ResetAtEachPlay, bool RestartBackward,
    bool UsesWeights, IReadOnlyList<SoundPlaylistEntry> Playlist);

/// <summary>The children a switch container plays for one value of its switch (or state).</summary>
public sealed record SoundSwitchCase(uint SwitchId, IReadOnlyList<uint> NodeIds);

/// <summary>A switch container's choice: the switch or state group it follows, its default value, and each value's children.</summary>
public sealed record SoundSwitch(string GroupType, uint GroupId, uint DefaultSwitchId, bool ContinuousValidation, IReadOnlyList<SoundSwitchCase> Cases);

/// <summary>One layer of a layer container: the game parameter that blends it and the children it plays.</summary>
public sealed record SoundLayer(uint LayerId, uint GameParameterId, IReadOnlyList<uint> NodeIds);

/// <summary>A cue of a music segment: its id, where it is (milliseconds) and its name when it has one.</summary>
public sealed record SoundMusicMarker(uint Id, double PositionMs, string? Name)
{
    /// <summary>The id of every segment's entry cue.</summary>
    public const uint EntryCueId = 43573010;

    /// <summary>The id of every segment's exit cue.</summary>
    public const uint ExitCueId = 1539036744;
}

/// <summary>A music node's meter: tempo in beats per minute, the time signature and the grid (milliseconds).</summary>
public sealed record SoundMusicMeter(float Tempo, int BeatsPerBar, int BeatValue, double GridPeriodMs, double GridOffsetMs);

/// <summary>Where a music track plays one of its clips (milliseconds, in the segment's time).</summary>
public sealed record SoundMusicTrackClip(uint SubTrack, uint SourceId, double PlayAtMs, double BeginTrimMs, double EndTrimMs, double SourceDurationMs);

/// <summary>A music track: its kind ("normal", "randomStep", "sequenceStep" or "switch"), the clips it holds and where it plays them.</summary>
public sealed record SoundMusicTrack(string TrackType, IReadOnlyList<uint> SourceIds, IReadOnlyList<SoundMusicTrackClip> Clips, int LookAheadMs);

/// <summary>
/// An entry of a music playlist: a segment (then <paramref name="SegmentId"/> is not 0) or a group of entries.
/// </summary>
/// <param name="Type">For a group: "sequenceContinuous", "sequenceStep", "randomContinuous" or "randomStep"; null for a segment.</param>
/// <param name="LoopCount">How many times it plays: 1 once, 0 until the music changes.</param>
/// <param name="Weight">Its weight in a random group; 50000 is the default (50).</param>
public sealed record SoundMusicPlaylistEntry(
    uint SegmentId, uint ItemId, string? Type, int LoopCount, int LoopRandomMin, int LoopRandomMax, int Weight, int AvoidRepeatCount,
    bool UsesWeights, bool Shuffle, IReadOnlyList<SoundMusicPlaylistEntry> Children);

/// <summary>Version 134 music transition settings. Keep sync and entry codes in their native form.</summary>
public sealed record SoundMusicTransition(
    uint[] From, uint[] To, int ExitFadeMs, int ExitOffsetMs, uint ExitSync, uint ExitCue, bool PlayPostExit,
    int EntryFadeMs, int EntryOffsetMs, uint EntryCue, uint JumpTo, ushort JumpKind, ushort EntryKind,
    bool PlayPreEntry, bool MatchCue, uint? BridgeSegmentId);

/// <summary>A switch or state group a music switch node chooses by.</summary>
public sealed record SoundMusicSwitchGroup(string GroupType, uint GroupId);

/// <summary>One object of a sound bank's tree, with what bank version 134 lets this reader read for certain.</summary>
public sealed class SoundNode
{
    public required uint Id { get; init; }

    public required SoundNodeKind Kind { get; init; }

    /// <summary>
    /// True when the whole object was read to its exact end. When false only <see cref="Id"/> and
    /// <see cref="Kind"/> are filled in: the layout was not the one this reader knows.
    /// </summary>
    public bool Read { get; set; }

    /// <summary>The node above this one (0 at the top).</summary>
    public uint ParentId { get; set; }

    /// <summary>The bus the node sends to when it names its own; 0 when it uses its parent's.</summary>
    public uint BusId { get; set; }

    public SoundNodeProperties? Properties { get; set; }

    /// <summary>For a sound: how many times it plays (1 once, 0 without end); null when the sound does not say (once).</summary>
    public int? LoopCount { get; set; }
    public float InitialDelay { get; set; }

    /// <summary>How many game-parameter curves change the node's properties while it plays (the curves are not read).</summary>
    public int GameParameterCurves { get; set; }

    /// <summary>The state groups that change the node's properties (what they change is not read).</summary>
    public IReadOnlyList<uint> StateGroupIds { get; set; } = [];

    public IReadOnlyList<uint> Children { get; set; } = [];

    /// <summary>For a sound: the clip it plays, or null when a generator plug-in makes the audio.</summary>
    public uint? SourceId { get; set; }

    /// <summary>For a sound: the id of the codec or generator plug-in.</summary>
    public uint? PluginId { get; set; }

    public SoundRandomSequence? RandomSequence { get; set; }

    public SoundSwitch? Switch { get; set; }

    public IReadOnlyList<SoundLayer>? Layers { get; set; }

    public SoundMusicMeter? Meter { get; set; }

    /// <summary>For a music segment: its length in milliseconds.</summary>
    public double? DurationMs { get; set; }

    public IReadOnlyList<SoundMusicMarker>? Markers { get; set; }

    public SoundMusicTrack? Track { get; set; }

    public IReadOnlyList<SoundMusicPlaylistEntry>? MusicPlaylist { get; set; }

    public IReadOnlyList<SoundMusicTransition> MusicTransitions { get; set; } = [];

    public IReadOnlyList<SoundMusicSwitchGroup>? MusicSwitchGroups { get; set; }
}

/// <summary>
/// The playing rules a sound bank holds (bank version 134): what each event does, and the tree of containers and
/// sounds under it with each one's kind and settings. It reads the same bytes as the bank reader Arkive names and
/// replaces audio with, and adds what an export describes. An object counts as read only when its bytes were used
/// up exactly; anything else is marked as not read rather than guessed.
/// </summary>
public sealed class SoundBankLogic
{
    /// <summary>The bank version this reader knows.</summary>
    public const uint SupportedVersion = 134;

    /// <summary>What this reader leaves out of every node, for the "not read" list of an export.</summary>
    public static IReadOnlyList<string> NotRead { get; } =
    [
        "game-parameter (RTPC) curves: only their number per node is given",
        "what a state changes on a node: only the state group ids are given",
        "positioning, attenuation and 3D paths",
        "effects, auxiliary sends, priority, voice limits and virtual-voice settings",
        "node properties other than volume, pitch, low-pass, high-pass and make-up gain",
        "action settings (delay, fade time, probability) and what set-switch, set-state and set-parameter actions set",
        "per-child fade settings of switch containers and the blend curves of layer containers",
        "music transition rules, stingers and clip automation (fades and volume curves on music clips)",
        "which child a music switch node plays for each switch or state value",
        "names of switches, states, game parameters and buses: the bank holds only their ids",
    ];

    private readonly Dictionary<uint, IReadOnlyList<uint>> _eventActions = [];
    private readonly Dictionary<uint, SoundAction> _actions = [];
    private readonly Dictionary<uint, SoundNode> _nodes = [];

    public uint Version { get; private set; }

    /// <summary>Every node of the bank by its id.</summary>
    public IReadOnlyDictionary<uint, SoundNode> Nodes => _nodes;

    /// <summary>The ids of the bank's events.</summary>
    public IEnumerable<uint> EventIds => _eventActions.Keys;

    /// <summary>What an event does, in order; empty when the bank has no such event.</summary>
    public IReadOnlyList<SoundAction> ActionsOf(uint eventId) =>
        _eventActions.TryGetValue(eventId, out var ids)
            ? ids.Where(_actions.ContainsKey).Select(id => _actions[id]).ToArray()
            : [];

    /// <summary>True when the bank's bytes hold an event with one of these ids; a quick look that reads no node.</summary>
    public static bool HoldsAnyEvent(ReadOnlySpan<byte> bank, IReadOnlySet<uint> eventIds)
    {
        var found = false;
        Walk(bank, out _, (type, id, _) =>
        {
            if (type == 4 && eventIds.Contains(id)) found = true;
        });
        return found;
    }

    /// <summary>Reads a bank. A bank of another version gives an empty result with its <see cref="Version"/>.</summary>
    public static SoundBankLogic Parse(ReadOnlySpan<byte> bank)
    {
        var logic = new SoundBankLogic();
        Walk(bank, out var version, logic.ReadObject);
        logic.Version = version;
        return logic;
    }

    private delegate void ObjectReader(byte type, uint id, ReadOnlySpan<byte> body);

    private static void Walk(ReadOnlySpan<byte> data, out uint version, ObjectReader read)
    {
        version = 0;
        var at = 0;
        while (at + 8 <= data.Length)
        {
            var tag = data.Slice(at, 4);
            var size = BinaryPrimitives.ReadUInt32LittleEndian(data[(at + 4)..]);
            var body = at + 8;
            if (size > (uint)(data.Length - body)) break;
            if (tag.SequenceEqual("BKHD"u8) && size >= 8)
            {
                version = BinaryPrimitives.ReadUInt32LittleEndian(data[body..]);
                if (version != SupportedVersion) return;
            }
            else if (tag.SequenceEqual("HIRC"u8) && version == SupportedVersion && size >= 4)
            {
                var hirc = data.Slice(body, (int)size);
                var count = BinaryPrimitives.ReadUInt32LittleEndian(hirc);
                var next = 4;
                for (var index = 0u; index < count && next + 9 <= hirc.Length; index++)
                {
                    var length = BinaryPrimitives.ReadUInt32LittleEndian(hirc[(next + 1)..]);
                    if (length < 4 || length > (uint)(hirc.Length - next - 5)) return;
                    read(hirc[next], BinaryPrimitives.ReadUInt32LittleEndian(hirc[(next + 5)..]), hirc.Slice(next + 9, (int)length - 4));
                    next += 5 + (int)length;
                }
            }
            at = body + (int)size;
        }
    }

    private void ReadObject(byte type, uint id, ReadOnlySpan<byte> body)
    {
        if (type == 3)
        {
            if (body.Length >= 6)
            {
                var typeCode = BinaryPrimitives.ReadUInt16LittleEndian(body);
                _actions[id] = new SoundAction(id, typeCode, BinaryPrimitives.ReadUInt32LittleEndian(body[2..]))
                {
                    Timing = SoundActionTiming.Read(typeCode, body)
                };
            }
            return;
        }
        if (type == 4)
        {
            if (body.Length < 1 || body.Length != 1 + body[0] * 4) return;
            var ids = new uint[body[0]];
            for (var index = 0; index < ids.Length; index++) ids[index] = BinaryPrimitives.ReadUInt32LittleEndian(body[(1 + index * 4)..]);
            _eventActions[id] = ids;
            return;
        }
        SoundNodeKind? kind = type switch
        {
            2 => SoundNodeKind.Sound,
            5 => SoundNodeKind.RandomSequenceContainer,
            6 => SoundNodeKind.SwitchContainer,
            7 => SoundNodeKind.ActorMixer,
            9 => SoundNodeKind.LayerContainer,
            10 => SoundNodeKind.MusicSegment,
            11 => SoundNodeKind.MusicTrack,
            12 => SoundNodeKind.MusicSwitch,
            13 => SoundNodeKind.MusicPlaylist,
            _ => null,
        };
        if (kind is not { } nodeKind) return;
        var node = new SoundNode { Id = id, Kind = nodeKind };
        var cursor = new Cursor(body);
        try
        {
            switch (nodeKind)
            {
                case SoundNodeKind.Sound: ReadSound(ref cursor, node); break;
                case SoundNodeKind.RandomSequenceContainer: ReadRandomSequence(ref cursor, node); break;
                case SoundNodeKind.SwitchContainer: ReadSwitch(ref cursor, node); break;
                case SoundNodeKind.ActorMixer:
                    ReadNodeBase(ref cursor, node);
                    node.Children = ReadIds(ref cursor);
                    break;
                case SoundNodeKind.LayerContainer: ReadLayers(ref cursor, node); break;
                case SoundNodeKind.MusicSegment: ReadMusicSegment(ref cursor, node); break;
                case SoundNodeKind.MusicTrack: ReadMusicTrack(ref cursor, node); break;
                case SoundNodeKind.MusicSwitch: ReadMusicSwitch(ref cursor, node); break;
                case SoundNodeKind.MusicPlaylist: ReadMusicPlaylist(ref cursor, node); break;
            }
            node.Read = cursor.AtEnd;
        }
        catch (InvalidDataException)
        {
            node.Read = false;
        }
        // A node that did not read to its exact end keeps nothing: half-read values could be wrong.
        _nodes[id] = node.Read ? node : new SoundNode { Id = id, Kind = nodeKind };
    }

    private static void ReadSound(ref Cursor cursor, SoundNode node)
    {
        var (plugin, source) = ReadSource(ref cursor);
        node.PluginId = plugin;
        if ((plugin & 0xF) == 1) node.SourceId = source;
        ReadNodeBase(ref cursor, node);
    }

    /// <summary>A source record: plug-in id, stream type, clip id, stored size, flags; a generator's settings follow.</summary>
    private static (uint Plugin, uint Source) ReadSource(ref Cursor cursor)
    {
        var plugin = cursor.U32();
        cursor.Skip(1);
        var source = cursor.U32();
        cursor.Skip(5);
        if ((plugin & 0xF) == 2) cursor.Skip(cursor.Count(1));
        return (plugin, source);
    }

    private static void ReadRandomSequence(ref Cursor cursor, SoundNode node)
    {
        ReadNodeBase(ref cursor, node);
        var loop = cursor.U16();
        var loopMin = cursor.U16();
        var loopMax = cursor.U16();
        var transitionTime = cursor.F32();
        cursor.Skip(8); // the transition time's random range
        var avoidRepeat = cursor.U16();
        var transitionMode = cursor.U8();
        var randomMode = cursor.U8();
        var mode = cursor.U8();
        var bits = cursor.U8();
        if (transitionMode > 5 || randomMode > 1 || mode > 1 || !float.IsFinite(transitionTime))
            throw new InvalidDataException("A random or sequence container has settings outside their range.");
        node.Children = ReadIds(ref cursor);
        var count = cursor.U16();
        var playlist = new SoundPlaylistEntry[count];
        for (var index = 0; index < count; index++) playlist[index] = new SoundPlaylistEntry(cursor.U32(), cursor.S32());
        node.RandomSequence = new SoundRandomSequence(
            mode == 0 ? "random" : "sequence",
            randomMode == 0 ? "normal" : "shuffle",
            loop, loopMin, loopMax, avoidRepeat,
            (bits & 0x08) != 0,
            transitionMode switch { 0 => "disabled", 1 => "crossFadeAmp", 2 => "crossFadePower", 3 => "delay", 4 => "sampleAccurate", _ => "triggerRate" },
            transitionTime,
            (bits & 0x10) != 0, (bits & 0x02) != 0, (bits & 0x04) != 0, (bits & 0x01) != 0,
            playlist);
    }

    private static void ReadSwitch(ref Cursor cursor, SoundNode node)
    {
        ReadNodeBase(ref cursor, node);
        var groupType = cursor.U8();
        var group = cursor.U32();
        var defaultSwitch = cursor.U32();
        var continuous = cursor.U8();
        if (groupType > 1 || continuous > 1) throw new InvalidDataException("A switch container has settings outside their range.");
        node.Children = ReadIds(ref cursor);
        var cases = new SoundSwitchCase[cursor.Count(8)];
        for (var index = 0; index < cases.Length; index++) cases[index] = new SoundSwitchCase(cursor.U32(), ReadIds(ref cursor));
        cursor.Skip(cursor.Count(14) * 14); // per child: play-first-only, continue, mode, fade out and in
        node.Switch = new SoundSwitch(groupType == 0 ? "switch" : "state", group, defaultSwitch, continuous != 0, cases);
    }

    private static void ReadLayers(ref Cursor cursor, SoundNode node)
    {
        ReadNodeBase(ref cursor, node);
        node.Children = ReadIds(ref cursor);
        var layers = new SoundLayer[cursor.Count(14)];
        for (var index = 0; index < layers.Length; index++)
        {
            var layerId = cursor.U32();
            ReadCurves(ref cursor);
            var parameter = cursor.U32();
            cursor.Skip(1); // the parameter's kind
            var children = new uint[cursor.Count(8)];
            for (var child = 0; child < children.Length; child++)
            {
                children[child] = cursor.U32();
                cursor.Skip(cursor.Count(12) * 12); // the child's blend curve
            }
            layers[index] = new SoundLayer(layerId, parameter, children);
        }
        cursor.Skip(1); // continuous validation
        node.Layers = layers;
    }

    private static void ReadMusicNode(ref Cursor cursor, SoundNode node)
    {
        cursor.Skip(1); // flags
        ReadNodeBase(ref cursor, node);
        node.Children = ReadIds(ref cursor);
        var gridPeriod = cursor.F64();
        var gridOffset = cursor.F64();
        var tempo = cursor.F32();
        var beats = cursor.U8();
        var beatValue = cursor.U8();
        cursor.Skip(1); // whether the meter is the node's own
        cursor.Skip(cursor.Count(24) * 24); // stingers
        if (!double.IsFinite(gridPeriod) || !double.IsFinite(gridOffset) || !float.IsFinite(tempo))
            throw new InvalidDataException("A music node's meter is not a number.");
        node.Meter = new SoundMusicMeter(tempo, beats, beatValue, gridPeriod, gridOffset);
    }

    private static void ReadMusicSegment(ref Cursor cursor, SoundNode node)
    {
        ReadMusicNode(ref cursor, node);
        var duration = cursor.F64();
        if (!double.IsFinite(duration) || duration < 0) throw new InvalidDataException("A music segment's length is not a number.");
        var markers = new SoundMusicMarker[cursor.Count(16)];
        for (var index = 0; index < markers.Length; index++)
        {
            var id = cursor.U32();
            var position = cursor.F64();
            var name = cursor.Bytes(cursor.Count(1));
            if (!double.IsFinite(position)) throw new InvalidDataException("A music cue's position is not a number.");
            var text = Encoding.UTF8.GetString(name).TrimEnd('\0');
            markers[index] = new SoundMusicMarker(id, position, text.Length > 0 ? text : null);
        }
        node.DurationMs = duration;
        node.Markers = markers;
    }

    private static void ReadMusicTrack(ref Cursor cursor, SoundNode node)
    {
        cursor.Skip(1); // flags
        var sources = new uint[cursor.Count(14)];
        for (var index = 0; index < sources.Length; index++) sources[index] = ReadSource(ref cursor).Source;
        var clips = new SoundMusicTrackClip[cursor.Count(44)];
        for (var index = 0; index < clips.Length; index++)
        {
            var subTrack = cursor.U32();
            var source = cursor.U32();
            cursor.Skip(4); // an event the clip posts
            clips[index] = new SoundMusicTrackClip(subTrack, source, cursor.F64(), cursor.F64(), cursor.F64(), cursor.F64());
            if (!double.IsFinite(clips[index].PlayAtMs) || !double.IsFinite(clips[index].BeginTrimMs) ||
                !double.IsFinite(clips[index].EndTrimMs) || !double.IsFinite(clips[index].SourceDurationMs))
                throw new InvalidDataException("A music clip's timing is not a number.");
        }
        if (clips.Length > 0) cursor.Skip(4); // number of sub-tracks
        var automations = cursor.Count(12);
        for (var index = 0; index < automations; index++)
        {
            cursor.Skip(8);
            cursor.Skip(cursor.Count(12) * 12);
        }
        ReadNodeBase(ref cursor, node);
        var trackType = cursor.U8();
        if (trackType > 3) throw new InvalidDataException("A music track has a kind outside its range.");
        if (trackType == 3)
        {
            cursor.Skip(9); // group kind, group, default switch
            cursor.Skip(cursor.Count(4) * 4); // the switch each sub-track plays for
            cursor.Skip(32); // the transition between sub-tracks
        }
        var lookAhead = cursor.S32();
        node.Track = new SoundMusicTrack(
            trackType switch { 0 => "normal", 1 => "randomStep", 2 => "sequenceStep", _ => "switch" },
            sources, clips, lookAhead);
    }

    private static SoundMusicTransition[] ReadTransitionRules(ref Cursor cursor)
    {
        var rules = new SoundMusicTransition[cursor.Count(55)];
        for (var index = 0; index < rules.Length; index++)
        {
            var from = ReadIds(ref cursor);
            var to = ReadIds(ref cursor);
            var exitFade = cursor.S32();
            cursor.Skip(4); // curve
            var exitOffset = cursor.S32();
            var sync = cursor.U32();
            var exitCue = cursor.U32();
            var post = cursor.U8();
            var entryFade = cursor.S32();
            cursor.Skip(4); // curve
            var entryOffset = cursor.S32();
            var entryCue = cursor.U32();
            var jumpTo = cursor.U32();
            var jumpKind = cursor.U16();
            var entryKind = cursor.U16();
            var pre = cursor.U8();
            var match = cursor.U8();
            var bridge = cursor.U8();
            if (bridge > 1)
                throw new InvalidDataException("A music transition rule is not laid out as expected.");
            uint? segment = null;
            if (bridge == 1)
            {
                segment = cursor.U32();
                cursor.Skip(26); // bridge fades and flags
            }
            // Enabled pre/post flags are stored as 0xff in the Lost Ark banks.
            rules[index] = new(from, to, exitFade, exitOffset, sync, exitCue, post != 0,
                entryFade, entryOffset, entryCue, jumpTo, jumpKind, entryKind, pre != 0, match != 0, segment);
        }
        return rules;
    }

    private static void ReadMusicSwitch(ref Cursor cursor, SoundNode node)
    {
        ReadMusicNode(ref cursor, node);
        node.MusicTransitions = ReadTransitionRules(ref cursor);
        cursor.Skip(1); // continue playing on a switch change
        var depth = cursor.Count(5);
        var groups = new uint[depth];
        for (var index = 0; index < depth; index++) groups[index] = cursor.U32();
        var result = new SoundMusicSwitchGroup[depth];
        for (var index = 0; index < depth; index++)
        {
            var groupType = cursor.U8();
            if (groupType > 1) throw new InvalidDataException("A music switch node has a group kind outside its range.");
            result[index] = new SoundMusicSwitchGroup(groupType == 0 ? "switch" : "state", groups[index]);
        }
        var treeSize = cursor.Count(1);
        cursor.Skip(1); // mode
        cursor.Skip(treeSize); // the decision tree
        node.MusicSwitchGroups = result;
    }

    private static void ReadMusicPlaylist(ref Cursor cursor, SoundNode node)
    {
        ReadMusicNode(ref cursor, node);
        node.MusicTransitions = ReadTransitionRules(ref cursor);
        var total = cursor.Count(30);
        var read = 0;
        var top = new List<SoundMusicPlaylistEntry>();
        while (read < total) top.Add(ReadPlaylistEntry(ref cursor, ref read, total, 0));
        node.MusicPlaylist = top;
    }

    private static SoundMusicPlaylistEntry ReadPlaylistEntry(ref Cursor cursor, ref int read, int total, int depth)
    {
        if (read >= total || depth > 32) throw new InvalidDataException("A music playlist's entries do not add up.");
        read++;
        var segment = cursor.U32();
        var item = cursor.U32();
        var childCount = cursor.U32();
        var type = cursor.S32();
        var loop = cursor.S16();
        var loopMin = cursor.S16();
        var loopMax = cursor.S16();
        var weight = cursor.S32();
        var avoidRepeat = cursor.U16();
        var usesWeights = cursor.U8();
        var shuffle = cursor.U8();
        if (type is < -1 or > 3 || usesWeights > 1 || shuffle > 1 || childCount > (uint)(total - read))
            throw new InvalidDataException("A music playlist entry has settings outside their range.");
        var children = new List<SoundMusicPlaylistEntry>();
        for (var index = 0u; index < childCount; index++) children.Add(ReadPlaylistEntry(ref cursor, ref read, total, depth + 1));
        return new SoundMusicPlaylistEntry(segment, item,
            segment != 0 ? null : type switch { 0 => "sequenceContinuous", 1 => "sequenceStep", 2 => "randomContinuous", 3 => "randomStep", _ => null },
            loop, loopMin, loopMax, weight, avoidRepeat, usesWeights != 0, shuffle != 0, children);
    }

    private static uint[] ReadIds(ref Cursor cursor)
    {
        var ids = new uint[cursor.Count(4)];
        for (var index = 0; index < ids.Length; index++) ids[index] = cursor.U32();
        return ids;
    }

    /// <summary>
    /// The settings every node starts with: effects, bus, parent, the property lists, positioning, auxiliary sends,
    /// voice settings, states and game-parameter curves. Each part is walked so the reader ends exactly where the
    /// node's own fields begin.
    /// </summary>
    private static void ReadNodeBase(ref Cursor cursor, SoundNode node)
    {
        cursor.Skip(1); // override the parent's effects
        var effects = cursor.U8();
        if (effects > 0) cursor.Skip(1 + effects * 7);
        cursor.Skip(1); // override attachment settings
        node.BusId = cursor.U32();
        node.ParentId = cursor.U32();
        cursor.Skip(1); // priority and MIDI flags

        var count = cursor.U8();
        var ids = cursor.Bytes(count);
        var values = cursor.Bytes(count * 4);
        node.InitialDelay = Value(ids, values, 0x3B) ?? 0;
        var loopIndex = ids.IndexOf(LoopProperty);
        if (loopIndex >= 0) node.LoopCount = BinaryPrimitives.ReadInt32LittleEndian(values[(loopIndex * 4)..]);

        var rangeCount = cursor.U8();
        var rangeIds = cursor.Bytes(rangeCount);
        var ranges = cursor.Bytes(rangeCount * 8);
        var properties = new SoundNodeProperties(
            Value(ids, values, VolumeProperty), Value(ids, values, PitchProperty), Value(ids, values, LowPassProperty),
            Value(ids, values, HighPassProperty), Value(ids, values, MakeUpGainProperty),
            Range(rangeIds, ranges, VolumeProperty), Range(rangeIds, ranges, PitchProperty),
            Range(rangeIds, ranges, LowPassProperty), Range(rangeIds, ranges, HighPassProperty));
        node.Properties = properties.IsEmpty ? null : properties;

        var positioning = cursor.U8();
        if ((positioning & 0x01) != 0 && (positioning & 0x02) != 0)
        {
            cursor.Skip(1); // 3D flags
            if (((positioning >> 5) & 3) != 0)
            {
                cursor.Skip(5); // path mode and transition time
                cursor.Skip(cursor.Count(16) * 16); // path points
                var paths = cursor.Count(20);
                cursor.Skip(paths * 20); // each path's points and its random range
            }
        }

        var auxiliary = cursor.U8();
        if ((auxiliary & 0x08) != 0) cursor.Skip(16);
        cursor.Skip(6); // voice limits and virtual-voice behaviour

        var stateProperties = cursor.Variable();
        for (var index = 0; index < stateProperties; index++)
        {
            cursor.Variable();
            cursor.Skip(2);
        }
        var stateGroups = new uint[cursor.Variable()];
        for (var index = 0; index < stateGroups.Length; index++)
        {
            stateGroups[index] = cursor.U32();
            cursor.Skip(1);
            cursor.Skip(cursor.Variable() * 8);
        }
        node.StateGroupIds = stateGroups;
        node.GameParameterCurves = ReadCurves(ref cursor);
    }

    private static float? Value(ReadOnlySpan<byte> ids, ReadOnlySpan<byte> values, byte id)
    {
        var index = ids.IndexOf(id);
        if (index < 0) return null;
        var value = BinaryPrimitives.ReadSingleLittleEndian(values[(index * 4)..]);
        return float.IsFinite(value) ? value : throw new InvalidDataException("A node property is not a number.");
    }

    private static SoundRange? Range(ReadOnlySpan<byte> ids, ReadOnlySpan<byte> ranges, byte id)
    {
        var index = ids.IndexOf(id);
        if (index < 0) return null;
        var min = BinaryPrimitives.ReadSingleLittleEndian(ranges[(index * 8)..]);
        var max = BinaryPrimitives.ReadSingleLittleEndian(ranges[(index * 8 + 4)..]);
        return float.IsFinite(min) && float.IsFinite(max) ? new SoundRange(min, max) : throw new InvalidDataException("A node property is not a number.");
    }

    /// <summary>Walks a list of game-parameter curves and returns how many there are.</summary>
    private static int ReadCurves(ref Cursor cursor)
    {
        var count = cursor.U16();
        for (var index = 0; index < count; index++)
        {
            cursor.Skip(6); // parameter id, its kind, how it adds up
            cursor.Variable(); // the property it drives
            cursor.Skip(5); // curve id and scaling
            cursor.Skip(cursor.U16() * 12);
        }
        return count;
    }

    private const byte VolumeProperty = 0x00, PitchProperty = 0x02, LowPassProperty = 0x03, HighPassProperty = 0x04,
        MakeUpGainProperty = 0x06, LoopProperty = 0x3A;

    /// <summary>Reads forward through an object's bytes; any read past the end is an error, never a guess.</summary>
    private ref struct Cursor(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        private int _at;

        public readonly bool AtEnd => _at == _data.Length;

        public ReadOnlySpan<byte> Bytes(int count)
        {
            if (count < 0 || count > _data.Length - _at) throw new InvalidDataException("A bank object ends before its fields do.");
            var bytes = _data.Slice(_at, count);
            _at += count;
            return bytes;
        }

        public void Skip(int count) => Bytes(count);

        public byte U8() => Bytes(1)[0];

        public ushort U16() => BinaryPrimitives.ReadUInt16LittleEndian(Bytes(2));

        public short S16() => BinaryPrimitives.ReadInt16LittleEndian(Bytes(2));

        public uint U32() => BinaryPrimitives.ReadUInt32LittleEndian(Bytes(4));

        public int S32() => BinaryPrimitives.ReadInt32LittleEndian(Bytes(4));

        public float F32() => BinaryPrimitives.ReadSingleLittleEndian(Bytes(4));

        public double F64() => BinaryPrimitives.ReadDoubleLittleEndian(Bytes(8));

        /// <summary>A 32-bit count of things at least <paramref name="itemSize"/> bytes each; more than fit is an error.</summary>
        public int Count(int itemSize)
        {
            var count = U32();
            if (count > (uint)((_data.Length - _at) / itemSize)) throw new InvalidDataException("A bank object's list is longer than the object.");
            return (int)count;
        }

        /// <summary>A number stored seven bits to a byte, most significant first.</summary>
        public int Variable()
        {
            var value = 0;
            for (var index = 0; index < 5; index++)
            {
                var part = U8();
                value = (value << 7) | (part & 0x7F);
                if ((part & 0x80) == 0) return value;
            }
            throw new InvalidDataException("A bank object's variable-length number does not end.");
        }
    }
}
