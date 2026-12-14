namespace Arkive.Core.Discovery;

public static class AssetSearch
{
    /// <summary>
    /// Matches every whitespace-separated term against any supplied field.
    /// Prefix a term with '-' to exclude it.
    /// </summary>
    public static bool Matches(string query, params string?[] fields) =>
        string.IsNullOrWhiteSpace(query) || new AssetQuery(query).Matches(fields);

    /// <summary>
    /// Matches display-name terms at a token boundary while retaining prefix
    /// searches (for example, "Kazer" matches "Kazeros"). This prevents a set
    /// query such as "Romantic Wear" from treating the suffix of "Facewear" as
    /// the separate word "Wear".
    /// </summary>
    public static bool MatchesDisplayNames(string query, IEnumerable<string?> fields) =>
        string.IsNullOrWhiteSpace(query) || new AssetQuery(query).MatchesDisplayNames(fields.ToArray());

    public static bool ContainsAtTokenStart(string value, string term)
    {
        if (string.IsNullOrEmpty(term))
        {
            return true;
        }

        var offset = 0;
        while (offset <= value.Length - term.Length)
        {
            var index = value.IndexOf(term, offset, StringComparison.OrdinalIgnoreCase);
            if (index < 0)
            {
                return false;
            }

            if (index == 0 || !char.IsLetterOrDigit(value[index - 1]))
            {
                return true;
            }

            offset = index + 1;
        }

        return false;
    }
}

/// <summary>One immutable query shared by every row and package worker in a search.</summary>
public sealed class AssetQuery
{
    private readonly record struct Term(string Value, bool Excluded);
    private readonly Term[] _terms;
    internal bool IsEmpty => _terms.Length == 0;
    internal bool SearchesNumbers { get; }

    public AssetQuery(string query)
    {
        _terms = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(raw => raw.Length > 1 && raw[0] == '-' ? new Term(raw[1..], true) : new Term(raw, false))
            .ToArray();
        // A numeric ID is formatted invariantly. Avoid formatting millions of IDs for text-only searches.
        SearchesNumbers = _terms.Any(term => term.Value.All(c => char.IsAsciiDigit(c) || c == '-'));
    }

    public bool Matches(params ReadOnlySpan<string?> fields) => MatchesFields(fields, tokenStart: false);

    public bool MatchesDisplayNames(params ReadOnlySpan<string?> fields) => MatchesFields(fields, tokenStart: true);

    private bool MatchesFields(ReadOnlySpan<string?> fields, bool tokenStart)
    {
        foreach (var term in _terms)
        {
            var found = false;
            foreach (var field in fields)
            {
                if (string.IsNullOrEmpty(field)) continue;
                if (tokenStart ? AssetSearch.ContainsAtTokenStart(field, term.Value)
                               : field.Contains(term.Value, StringComparison.OrdinalIgnoreCase))
                {
                    found = true;
                    break;
                }
            }
            if (term.Excluded == found) return false;
        }
        return true;
    }

    // An object-and-name search accepts substrings. Name-only searches require word prefixes.
    internal bool MatchesNames(IReadOnlyList<GameAssetAssociation> metadata, string? objectName = null)
    {
        foreach (var term in _terms)
        {
            var found = objectName?.Contains(term.Value, StringComparison.OrdinalIgnoreCase) == true;
            for (var i = 0; !found && i < metadata.Count; i++)
            {
                var name = metadata[i].DisplayName;
                if (string.IsNullOrEmpty(name)) continue;
                found = objectName is null
                    ? AssetSearch.ContainsAtTokenStart(name, term.Value)
                    : name.Contains(term.Value, StringComparison.OrdinalIgnoreCase);
            }
            if (term.Excluded == found) return false;
        }
        return true;
    }
}
