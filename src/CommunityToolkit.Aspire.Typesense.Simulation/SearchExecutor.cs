using System.Globalization;
using System.Text.Json.Nodes;
using Typesense;

namespace CommunityToolkit.Aspire.Typesense.Simulation;

/// <summary>Executes a search against a simulated collection with Typesense-compatible semantics.</summary>
internal static class SearchExecutor
{
    internal sealed record SimHit(IReadOnlyList<Highlight> Highlights, JsonObject Document);

    internal sealed record SimResult(
        IReadOnlyCollection<FacetCount> FacetCounts,
        int Found,
        int OutOf,
        int Page,
        int SearchTimeMs,
        List<SimHit> Hits);

    public static SimResult Execute(SimulatedCollection collection, SearchParameters parameters, bool untyped)
    {
        var query = parameters.Text ?? string.Empty;
        var queryBy = SplitCsv(parameters.QueryBy);
        var prefix = parameters.Prefix ?? true;

        // 1. Text matching (any query_by field contains any query token, case-insensitive prefix match).
        var queryTokens = query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var matched = new List<SimHit>();
        foreach (var doc in collection.Documents.Values)
        {
            if (queryTokens.Length == 0 || queryBy.Length == 0)
            {
                matched.Add(new SimHit([], doc));
                continue;
            }

            var isMatch = false;
            var highlights = new List<Highlight>();
            foreach (var field in queryBy)
            {
                if (!doc.TryGetPropertyValue(field, out var value) || value is null)
                {
                    continue;
                }

                var fieldText = value is JsonValue jv && jv.TryGetValue<string>(out var jvs)
                    ? jvs
                    : value.ToJsonString().Trim('"');

                foreach (var token in queryTokens)
                {
                    var idx = fieldText.IndexOf(token, StringComparison.OrdinalIgnoreCase);
                    var isPrefix = idx >= 0 && (prefix || idx == 0);
                    if (!isMatch && idx >= 0 && (prefix || idx == 0))
                    {
                        isMatch = true;
                    }

                    if (idx >= 0 && (prefix || idx == 0))
                    {
                        highlights.Add(new Highlight(
                            field,
                            TruncateSnippet(fieldText, idx, token.Length),
                            [token],
                            [TruncateSnippet(fieldText, idx, token.Length)],
                            [idx],
                            fieldText));
                    }
                }
            }

            if (isMatch)
            {
                matched.Add(new SimHit(highlights, doc));
            }
        }

        // 2. Filter.
        var filter = FilterParser.Parse(parameters.FilterBy);
        if (filter is not null)
        {
            matched = matched.Where(h => filter.Matches(h.Document)).ToList();
        }

        // 3. Facets (computed over the filtered set before pagination).
        var facetCounts = ComputeFacets(matched, SplitCsv(parameters.FacetBy));

        // 4. Sorting.
        var sortBy = SplitCsv(parameters.SortBy);
        IEnumerable<SimHit> ordered = sortBy.Length > 0
            ? Sort(matched, sortBy)
            : matched.ToList(); // relevance ordering is best-effort: insertion order

        // 5. Pagination — Typesense uses Page/PerPage (or Limit/Offset).
        var page = parameters.Page ?? 1;
        var perPage = parameters.PerPage ?? parameters.Limit ?? 10;
        var offset = parameters.Offset ?? (page - 1) * perPage;
        var found = ordered.Count();
        var window = ordered.Skip(offset).Take(perPage).ToList();

        // 6. Include/exclude fields.
        var includeFields = SplitCsv(parameters.IncludeFields);
        var excludeFields = SplitCsv(parameters.ExcludeFields);
        if (includeFields.Length > 0 || excludeFields.Length > 0)
        {
            foreach (var hit in window)
            {
                var projected = new JsonObject();
                foreach (var kv in hit.Document)
                {
                    if (excludeFields.Contains(kv.Key) || (includeFields.Length > 0 && !includeFields.Contains(kv.Key)))
                    {
                        continue;
                    }
                    projected[kv.Key] = kv.Value?.DeepClone();
                }
            }
        }

        return new SimResult(facetCounts, found, found, page, 1, window);
    }

    private static IEnumerable<SimHit> Sort(List<SimHit> hits, string[] sortBy)
    {
        IOrderedEnumerable<SimHit>? ordered = null;
        foreach (var clause in sortBy)
        {
            var parts = clause.Split(':', 2);
            var field = parts[0].Trim();
            var descending = parts.Length > 1 && parts[1].Trim().Equals("desc", StringComparison.OrdinalIgnoreCase);
            var textMatch = field.Equals("_text_match", StringComparison.OrdinalIgnoreCase);

            Func<SimHit, string> key = textMatch
                ? _ => string.Empty
                : h => h.Document[field] is { } v
                    ? (v is JsonValue jv && jv.TryGetValue<string>(out var jvs) ? jvs : v.ToJsonString().Trim('"'))
                    : string.Empty;

            ordered = ordered is null
                ? SortExtensions.Apply(hits, key, descending)
                : SortExtensions.Apply(ordered, key, descending);
        }

        return ordered ?? (IEnumerable<SimHit>)hits;
    }

    private static IReadOnlyCollection<FacetCount> ComputeFacets(List<SimHit> hits, string[] facetBy)
    {
        var result = new List<FacetCount>();
        foreach (var field in facetBy)
        {
            var counts = hits
                .Select(h => h.Document[field] is { } v
                    ? (v is JsonValue jv && jv.TryGetValue<string>(out var jvs) ? jvs : v.ToJsonString().Trim('"'))
                    : null)
                .Where(v => v is not null)
                .GroupBy(v => v!)
                .Select(g => new FacetCountHit(g.Key, g.Count(), g.Key, new Dictionary<string, object>()))
                .OrderByDescending(c => c.Count)
                .Take(10)
                .ToList();

            if (counts.Count > 0)
            {
                result.Add(new FacetCount(field, counts, new FacetStats(0, 0, 0, 0, counts.Count)));
            }
        }

        return result;
    }

    private static string AsString(JsonNode node) =>
        node is JsonValue jv && jv.TryGetValue<string>(out var s) ? s : node.ToJsonString().Trim('"');

    private static string[] SplitCsv(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? []
            : value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string TruncateSnippet(string text, int index, int length)
    {
        var start = Math.Max(0, index - 20);
        var end = Math.Min(text.Length, index + length + 20);
        return text[start..end];
    }
}

internal static class SortExtensions
{
    public static IOrderedEnumerable<T> Apply<T>(
        this IEnumerable<T> source,
        Func<T, string> keySelector,
        bool descending)
        => descending ? source.OrderByDescending(keySelector, StringComparer.Ordinal) : source.OrderBy(keySelector, StringComparer.Ordinal);
}
