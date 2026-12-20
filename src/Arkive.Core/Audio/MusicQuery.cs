using System.Text.RegularExpressions;
using Arkive.Core.Discovery;

namespace Arkive.Core.Audio;

/// <summary>Match standalone gate terms against the encounter, even when a source ID contains the same digits.</summary>
public sealed class MusicQuery
{
    private static readonly Regex GateTerm = new(@"(?<!\S)(-?)(?:g|gate:?\s*)([0-9]{1,2})(?!\S)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private readonly AssetQuery _text;
    private readonly List<(int Gate, bool Exclude)> _gates = [];
    private readonly int? _section;
    private readonly bool _legacy;
    public bool? HardRoute { get; }

    public bool HasGate => _gates.Any(g => !g.Exclude);

    public MusicQuery(string search)
    {
        _legacy = search.Contains("legacy", StringComparison.OrdinalIgnoreCase) ||
            search.Contains("Prokel", StringComparison.OrdinalIgnoreCase) ||
            search.Contains("Morphe", StringComparison.OrdinalIgnoreCase) ||
            search.Contains("Nelasia", StringComparison.OrdinalIgnoreCase) ||
            search.Contains("Firmament", StringComparison.OrdinalIgnoreCase) ||
            search.Contains("Firehorn", StringComparison.OrdinalIgnoreCase);
        // Keep words like "normal" and "hard" as ordinary title searches elsewhere.
        if (search.Contains("denouement", StringComparison.OrdinalIgnoreCase))
        {
            var difficulty = Regex.Match(search, @"(?<!\S)(solo|normal|hard\+?|hidden)(?!\S)", RegexOptions.IgnoreCase);
            var section = Regex.Match(search, @"(?<!\S)(?:g|gate:?\s*)?2-([123])(?!\S)", RegexOptions.IgnoreCase);
            if (section.Success)
            {
                _section = 3 + (section.Groups[1].Value[0] - '0');
                if (_section > 4) HardRoute = true;
                search = search.Replace(section.Value, " ");
            }
            if (difficulty.Success)
            {
                HardRoute = difficulty.Value.ToLowerInvariant() is "hidden" or "hard" or "hard+";
                search = search.Replace(difficulty.Value, " ");
            }
            if (difficulty.Success || section.Success) _gates.Add((2, false));
        }
        _text = new AssetQuery(GateTerm.Replace(search, match =>
        {
            var gate = int.Parse(match.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture);
            if (gate == 0) return match.Value;
            _gates.Add((gate, match.Groups[1].Length != 0));
            return " ";
        }));
    }

    public bool Matches(MusicEntry entry, bool hiddenRoute = false, MusicReference? location = null, bool legacyAlbum = false)
    {
        // These original numbers were reused. Original Brelshaza G5 has no current counterpart.
        if (entry.Raid is { Legacy: true, Gate: <= 3 } && HasGate && !legacyAlbum && !_legacy) return false;
        if (_section.HasValue && _section != entry.Raid.Section) return false;
        foreach (var (gate, exclude) in _gates)
        {
            if ((entry.Raid.Gate == gate) == exclude) return false;
            if (!exclude && !RaidMusic.InRoute(entry, HardRoute ?? hiddenRoute)) return false;
        }
        return _text.Matches(location == null ? entry.SearchText : entry.SearchAt(location));
    }
}
