using System.Text.RegularExpressions;

namespace Arkive.Core.Proportions;

public static partial class BodyProportionPairs
{
    [GeneratedRegex(@"^(?<base>pc_.+?)(?:-\d+)?_upper\d*_sk$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Upper();

    public static IEnumerable<IGrouping<int, int>> Group(IReadOnlyList<BodyProportionPieceRequest> pieces)
    {
        var lower = Enumerable.Range(0, pieces.Count)
            .Where(i => pieces[i].ObjectName.Contains("_lower", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var named = lower.ToLookup(i => pieces[i].ObjectName, StringComparer.OrdinalIgnoreCase);
        var siblings = lower.ToLookup(i => pieces[i].CleanPackagePath, StringComparer.OrdinalIgnoreCase);

        int Anchor(int index)
        {
            var piece = pieces[index];
            var name = piece.ObjectName;
            var match = Upper().Match(name);
            if (!match.Success) return index;
            var stem = name[..name.LastIndexOf("_upper", StringComparison.OrdinalIgnoreCase)];
            foreach (var candidate in new[] { name.Replace("_upper", "_lower", StringComparison.OrdinalIgnoreCase),
                         stem + "_lower_sk", match.Groups["base"].Value + "_lower_sk" })
            {
                var found = named[candidate].Take(2).ToArray();
                if (found.Length == 1) return found[0];
            }
            var local = siblings[piece.CleanPackagePath].Take(2).ToArray();
            return local.Length == 1 ? local[0] : index;
        }

        return Enumerable.Range(0, pieces.Count).GroupBy(Anchor);
    }
}
