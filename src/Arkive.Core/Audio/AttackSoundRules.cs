using Arkive.Core.Extraction;

namespace Arkive.Core.Audio;

/// <summary>Only the selected event's reachable nodes go to the attack viewer. Parents supply inherited gain and pitch.</summary>
public sealed record AttackSoundNode(uint Parent, SoundNodeProperties? Properties, float Delay,
    uint? Source, SoundRandomSequence? Pick, SoundSwitch? Switch, IReadOnlyList<uint>? Layers);

public sealed record AttackSoundRules(IReadOnlyList<SoundAction> Actions, Dictionary<uint, AttackSoundNode> Nodes);

public sealed partial class SoundCatalog
{
    private sealed record BankLocation(string Path, WwisePackageEntry Entry, uint BankId, string Language);
    private Dictionary<uint, List<BankLocation>> Banks { get; init; } = [];
    private Dictionary<uint, BankLocation> EventBanks { get; init; } = [];

    /// <summary>Read only the banks for this path, once each, without retaining the full game's playback trees.</summary>
    public Dictionary<uint, AttackSoundRules> AttackRules(IEnumerable<uint> events, CancellationToken token = default)
    {
        var result = new Dictionary<uint, AttackSoundRules>();
        foreach (var group in events.Distinct().Where(EventBanks.ContainsKey).GroupBy(id => EventBanks[id]))
        {
            token.ThrowIfCancellationRequested();
            var pending = group.Select(id => (id, sources: ResolveSources(id)))
                .Where(pair => pair.sources.Missing == 0).ToArray();
            // A localized copy may ship a blank sound node. Try complete copies of the same bank,
            // accepting only the same event and the exact set of locally available sources.
            foreach (var (path, entry, _, _) in Banks[group.Key.BankId])
            {
                if (pending.All(pair => result.ContainsKey(pair.id))) break;
                token.ThrowIfCancellationRequested();
                using var audio = WwiseAudioFile.Open(path);
                var current = ReadCurrentEntry(audio, entry);
                var bank = SoundBankLogic.Parse(audio.Read(current.DataOffset, checked((int)current.Size)));
                foreach (var (id, sources) in pending)
                {
                    token.ThrowIfCancellationRequested();
                    if (!result.ContainsKey(id) && MakeRules(bank, id, sources.Available) is { } rules)
                        result.Add(id, rules);
                }
            }
        }
        return result;
    }

    // Keep the source IDs in the playback tree stable. A translated take can have a different
    // media ID, but must be the same reachable sound node in a copy of the same event bank.
    public Dictionary<uint, Dictionary<string, SoundClip>> AttackVoices(IEnumerable<uint> events, CancellationToken token = default)
    {
        var variants = new Dictionary<uint, Dictionary<string, SoundClip>>();
        var ambiguous = new HashSet<(uint, string)>();
        foreach (var group in events.Distinct().Where(EventBanks.ContainsKey).GroupBy(id => EventBanks[id].BankId))
        {
            token.ThrowIfCancellationRequested();
            var nodes = new HashSet<uint>();
            foreach (var id in group) ResolveSources(id, nodes);
            nodes.RemoveWhere(n => Clip(_soundSources[n]) is not { } clip ||
                clip.Files.All(f => f.Language.Equals("sfx", StringComparison.OrdinalIgnoreCase)));
            if (nodes.Count == 0) continue;
            var originals = new HashSet<uint>();
            var copies = new List<(uint Node, string Language, SoundClip Clip)>();
            foreach (var (path, entry, _, language) in Banks[group.Key])
            {
                token.ThrowIfCancellationRequested();
                var locale = language.ToLowerInvariant();
                using var audio = WwiseAudioFile.Open(path);
                var current = ReadCurrentEntry(audio, entry);
                var bank = WwiseBank.Parse(audio.Read(current.DataOffset, checked((int)current.Size)));
                if (bank.BankId != group.Key || !group.Any(bank.EventTargets.ContainsKey)) continue;
                foreach (var node in nodes)
                {
                    if (!bank.Sounds.TryGetValue(node, out var source) || !source.IsCodec ||
                        bank.EmbeddedMedia.Contains(source.SourceId)) continue;
                    if (source.SourceId == _soundSources[node]) originals.Add(node);
                    if (locale is not ("english(us)" or "korean") || Clip(source.SourceId) is not { } clip) continue;
                    var file = clip.Files.FirstOrDefault(f => f.Language.Equals(locale, StringComparison.OrdinalIgnoreCase));
                    if (file != null) copies.Add((node, locale, clip with { Files = [file] }));
                }
            }
            foreach (var (node, locale, clip) in copies)
            {
                var id = _soundSources[node];
                if (!originals.Contains(node) || ambiguous.Contains((id, locale))) continue;
                if (!variants.TryGetValue(id, out var choices)) variants[id] = choices = [];
                if (choices.TryGetValue(locale, out var other) && other.SourceId != clip.SourceId)
                {
                    // Two different translations for a reused media ID cannot be selected safely.
                    choices.Remove(locale);
                    ambiguous.Add((id, locale));
                }
                else choices[locale] = clip;
            }
        }
        return variants;
    }

    internal static AttackSoundRules? MakeRules(SoundBankLogic bank, uint id, IReadOnlyList<uint> available)
    {
        var actions = bank.ActionsOf(id);
        if (actions.Count == 0 || actions.Any(a => a.Timing == null || a.TargetId == 0)) return null;
        var nodes = new Dictionary<uint, AttackSoundNode>();
        var path = new HashSet<uint>();
        var used = new HashSet<uint>();
        var budget = 512;
        bool Visit(uint key, bool parentOnly = false)
        {
            if (--budget < 0 || path.Count >= 24 || !path.Add(key) ||
                !bank.Nodes.TryGetValue(key, out var node) || !node.Read || node.InitialDelay < 0) return false;
            var item = new AttackSoundNode(node.ParentId, node.Properties, node.InitialDelay, node.SourceId,
                node.RandomSequence, node.Switch, node.Kind == SoundNodeKind.LayerContainer ? node.Children : null);
            nodes[key] = item;
            if (!parentOnly)
            {
                if (node.SourceId is { } source)
                {
                    if (!available.Contains(source) || node.LoopCount is not (null or 1)) return false;
                    used.Add(source);
                }
                else
                {
                    if (node.Children.Count == 0) return false;
                    // Continuous playlists and parameter-driven blends need runtime timing or blend curves.
                    if (node.RandomSequence is { Continuous: false } pick)
                    {
                        if (pick.Playlist.Count == 0 || pick.Playlist.Any(p => !node.Children.Contains(p.NodeId)) ||
                            pick.UsesWeights && !pick.Playlist.Any(p => p.Weight > 0)) return false;
                    }
                    else if (node.Switch is { } sw)
                    {
                        if (!sw.Cases.Any(c => c.SwitchId == sw.DefaultSwitchId && c.NodeIds.Count > 0) ||
                            sw.Cases.Any(c => c.NodeIds.Any(child => !node.Children.Contains(child)))) return false;
                    }
                    else if (node.Layers is not { Count: 0 }) return false;
                    foreach (var child in node.Children)
                        if (!Visit(child)) return false;
                }
            }
            path.Remove(key);
            return true;
        }

        foreach (var action in actions.Where(a => a.IsPlay))
        {
            if (!Visit(action.TargetId)) return null;
            var seen = new HashSet<uint> { action.TargetId };
            for (var parent = nodes[action.TargetId].Parent; parent != 0; parent = nodes[parent].Parent)
                if (!seen.Add(parent) || !Visit(parent, true)) return null;
        }
        return used.SetEquals(available) ? new AttackSoundRules(actions, nodes) : null;
    }
}
