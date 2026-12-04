using soft.square.net.Readers.Contracts;

namespace soft.square.net.Readers.Search;

/// <summary>A concept a query names, and the labels it adds to the query.</summary>
/// <param name="Exact">The whole query is one of its labels (a topic search), not just a part of it.</param>
public sealed record ConceptMatch(int Id, string Label, IReadOnlyList<string> Synonyms, IReadOnlyList<int> Related, bool Exact);

/// <summary>
/// Finds the Keywords concepts a query names, by any of their labels (preferred, alternate, hidden) in the query's
/// culture, folded the same way. A concept matches when the folded query is one of its labels, or contains one as whole
/// words. Built once per tenant and culture from the concepts table, then kept for a short while.
/// </summary>
public sealed class ConceptMatcher
{
    /// <summary>The longest label, in words, looked for inside a query.</summary>
    public const int MaxLabelWords = 6;

    private readonly Dictionary<string, List<int>> _byLabel = new(StringComparer.Ordinal);
    private readonly Dictionary<int, (string Preferred, List<string> Labels, IReadOnlyList<int> Related)> _concepts = [];
    private readonly List<(string Key, int Id)> _sorted;

    public ConceptMatcher(IEnumerable<ReaderConcept> concepts, string culture)
    {
        foreach (var concept in concepts)
        {
            if (concept.Retired) continue;
            var labels = LabelsIn(concept, culture);
            if (labels is null) continue;
            var all = (labels.Preferred ?? []).Concat(labels.Alternate ?? []).Concat(labels.Hidden ?? [])
                .Where(l => !string.IsNullOrWhiteSpace(l)).Distinct().ToList();
            if (all.Count == 0) continue;
            var preferred = labels.Preferred?.FirstOrDefault(l => !string.IsNullOrWhiteSpace(l)) ?? all[0];
            _concepts[concept.Id] = (preferred, all, concept.Related ?? []);
            foreach (var label in all)
            {
                var key = TextFold.For(label);
                if (key.Length == 0) continue;
                if (!_byLabel.TryGetValue(key, out var ids)) _byLabel[key] = ids = [];
                if (!ids.Contains(concept.Id)) ids.Add(concept.Id);
            }
        }
        _sorted = _byLabel.SelectMany(p => p.Value.Select(id => (p.Key, id))).OrderBy(p => p.Key, StringComparer.Ordinal).ToList();
    }

    public int Count => _concepts.Count;

    /// <summary>The concept's label in this culture, if it has one.</summary>
    public string? LabelOf(int id) => _concepts.TryGetValue(id, out var c) ? c.Preferred : null;

    /// <summary>Concepts the query names, whole-query matches first, longest labels first.</summary>
    public IReadOnlyList<ConceptMatch> Match(string query, int max = 5)
    {
        var words = TextFold.Words(query);
        if (words.Length == 0) return [];
        var whole = string.Join(' ', words);
        var found = new List<ConceptMatch>();
        var seen = new HashSet<int>();

        void Add(string key, bool exact)
        {
            if (!_byLabel.TryGetValue(key, out var ids)) return;
            foreach (var id in ids)
            {
                if (!seen.Add(id)) continue;
                var concept = _concepts[id];
                var synonyms = concept.Labels.Where(l => TextFold.For(l) != key).ToList();
                found.Add(new ConceptMatch(id, concept.Preferred, synonyms, concept.Related, exact));
            }
        }

        Add(whole, exact: true);
        for (var length = Math.Min(MaxLabelWords, words.Length); length >= 1; length--)
            for (var start = 0; start + length <= words.Length; start++)
                Add(string.Join(' ', words, start, length), exact: false);
        return found.Take(max).ToList();
    }

    /// <summary>Concepts with a label that starts with the typed text, for suggestions.</summary>
    public IReadOnlyList<(int Id, string Label)> Prefix(string typed, int max = 5)
    {
        var key = TextFold.For(typed);
        if (key.Length < 2) return [];
        var first = _sorted.BinarySearch((key, int.MinValue), Comparer<(string Key, int Id)>.Create((a, b) =>
        {
            var c = string.CompareOrdinal(a.Key, b.Key);
            return c != 0 ? c : a.Id.CompareTo(b.Id);
        }));
        if (first < 0) first = ~first;
        var result = new List<(int, string)>();
        var seen = new HashSet<int>();
        for (var i = first; i < _sorted.Count && result.Count < max && _sorted[i].Key.StartsWith(key, StringComparison.Ordinal); i++)
            if (seen.Add(_sorted[i].Id)) result.Add((_sorted[i].Id, _concepts[_sorted[i].Id].Preferred));
        return result;
    }

    private static ConceptLabels? LabelsIn(ReaderConcept concept, string culture)
    {
        if (concept.Labels.TryGetValue(culture, out var exact)) return exact;
        var language = culture.Split('-')[0];
        return concept.Labels.FirstOrDefault(p => string.Equals(p.Key.Split('-')[0], language, StringComparison.OrdinalIgnoreCase)).Value;
    }
}
