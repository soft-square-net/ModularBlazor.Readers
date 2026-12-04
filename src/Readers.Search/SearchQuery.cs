using System.Buffers.Text;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace soft.square.net.Readers.Search;

/// <summary>Which posts a search looks at: all of them, current ones only, or the archive only.</summary>
public enum SearchScope { All, Current, Archive }

/// <summary>A reader's search, already checked.</summary>
public sealed record SearchRequest(
    string Query,
    string Culture,
    SearchScope Scope = SearchScope.All,
    string? Section = null,
    string? Kind = null,
    int? Year = null,
    int? Topic = null,
    int Take = 20,
    SearchCursor? After = null);

/// <summary>Where the next page starts: the last hit's sort values, and whether typos were allowed.</summary>
public sealed record SearchCursor(double Score, string DocId, bool Fuzzy)
{
    public string Encode() => Base64Url.EncodeToString(Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture,
        $"{Score:R}|{(Fuzzy ? 1 : 0)}|{DocId}")));

    public static SearchCursor? Decode(string? text)
    {
        if (string.IsNullOrEmpty(text) || text.Length > 400 || !Base64Url.IsValid(text)) return null;
        var parts = Encoding.UTF8.GetString(Base64Url.DecodeFromChars(text)).Split('|', 3);
        return parts.Length == 3
               && double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var score)
               && double.IsFinite(score)
               && parts[1] is "0" or "1"
               && parts[2].Length is > 0 and <= 200
            ? new SearchCursor(score, parts[2], parts[1] == "1")
            : null;
    }
}

/// <summary>
/// Builds the OpenSearch query. Ranking (v1): BM25 over the culture's stemmed fields (title^3, keywords^2, summary^2,
/// body) with the folded fields boosted for phrases; concepts the query names (by any label) boost posts tagged with them
/// and add their synonyms as phrases, related concepts a little; a recency factor; archived posts count half. Typos are
/// allowed (fuzziness on words of 4+ letters) only on a second try, when the exact query finds few posts. Filters other
/// than culture are post-filters, so facets count what the other filters would give.
/// </summary>
public static class SearchQuery
{
    public const string HitStart = "";
    public const string HitEnd = "";

    /// <summary>Fewer exact hits than this and the search runs again allowing typos.</summary>
    public const int FewHits = 3;

    public static string StemField(string culture) => culture.Split('-')[0] switch
    {
        "ar" => ".stem",
        "en" => ".en",
        _ => ""
    };

    public static JsonObject Build(SearchRequest request, IReadOnlyList<ConceptMatch> concepts, bool fuzzy, bool facets)
    {
        var stem = StemField(request.Culture);
        var should = new JsonArray();

        JsonArray Fields(params (string Name, int Boost)[] fields) =>
            new(fields.Select(f => (JsonNode)(f.Boost == 1 ? f.Name : $"{f.Name}^{f.Boost}")).ToArray());

        var words = Fields(($"title{stem}", 3), ($"keywords{stem}", 2), ($"summary{stem}", 2), ($"body{stem}", 1));
        should.Add(fuzzy
            ? new JsonObject
            {
                ["multi_match"] = new JsonObject
                {
                    ["query"] = request.Query, ["type"] = "best_fields", ["fields"] = words, ["fuzziness"] = "AUTO:4,8",
                    ["prefix_length"] = 1, ["minimum_should_match"] = "3<75%"
                }
            }
            : new JsonObject
            {
                ["multi_match"] = new JsonObject
                {
                    ["query"] = request.Query, ["type"] = "cross_fields", ["fields"] = words, ["minimum_should_match"] = "3<75%"
                }
            });
        should.Add(Phrase(request.Query, 2));

        var direct = concepts.Select(c => c.Id).ToList();
        if (direct.Count > 0)
            should.Add(new JsonObject { ["terms"] = new JsonObject { ["conceptIds"] = Ints(direct), ["boost"] = 3 } });
        var related = concepts.SelectMany(c => c.Related).Distinct().Where(id => !direct.Contains(id)).Take(20).ToList();
        if (related.Count > 0)
            should.Add(new JsonObject { ["terms"] = new JsonObject { ["conceptIds"] = Ints(related), ["boost"] = 0.5 } });
        foreach (var synonym in concepts.SelectMany(c => c.Synonyms).Distinct().Take(10))
            should.Add(Phrase(synonym, 1.5));

        var matched = new JsonObject
        {
            ["bool"] = new JsonObject
            {
                ["filter"] = new JsonArray(Term("culture", request.Culture)),
                ["should"] = should,
                ["minimum_should_match"] = 1
            }
        };

        var ranked = new JsonObject
        {
            ["function_score"] = new JsonObject
            {
                ["query"] = new JsonObject
                {
                    ["function_score"] = new JsonObject
                    {
                        ["query"] = matched,
                        // 1 to 1.5: newer posts win ties, old ones are not buried.
                        ["functions"] = new JsonArray(
                            new JsonObject { ["weight"] = 1 },
                            new JsonObject
                            {
                                ["gauss"] = new JsonObject
                                {
                                    ["publishedAt"] = new JsonObject { ["origin"] = "now", ["offset"] = "7d", ["scale"] = "180d", ["decay"] = 0.5 }
                                },
                                ["weight"] = 0.5
                            }),
                        ["score_mode"] = "sum",
                        ["boost_mode"] = "multiply"
                    }
                },
                ["functions"] = new JsonArray(new JsonObject { ["filter"] = Term("archived", true), ["weight"] = 0.5 }),
                ["score_mode"] = "multiply",
                ["boost_mode"] = "multiply"
            }
        };

        var body = new JsonObject
        {
            ["size"] = request.Take,
            ["track_total_hits"] = 1000,
            ["query"] = ranked,
            ["_source"] = new JsonArray("publicId", "culture"),
            ["sort"] = new JsonArray(new JsonObject { ["_score"] = "desc" }, new JsonObject { ["docId"] = "asc" }),
            ["highlight"] = new JsonObject
            {
                ["pre_tags"] = new JsonArray(HitStart),
                ["post_tags"] = new JsonArray(HitEnd),
                ["require_field_match"] = false,
                ["fields"] = new JsonObject
                {
                    ["title"] = new JsonObject { ["number_of_fragments"] = 0 },
                    [$"title{stem}"] = new JsonObject { ["number_of_fragments"] = 0 },
                    ["body"] = new JsonObject { ["fragment_size"] = 160, ["number_of_fragments"] = 1 },
                    [$"body{stem}"] = new JsonObject { ["fragment_size"] = 160, ["number_of_fragments"] = 1 }
                }
            }
        };
        if (request.After is { } after) body["search_after"] = new JsonArray(after.Score, after.DocId);

        var post = PostFilters(request);
        if (post.Count > 0) body["post_filter"] = new JsonObject { ["bool"] = new JsonObject { ["filter"] = post } };
        if (facets) body["aggs"] = Facets();
        return body;
    }

    /// <summary>Search-as-you-type over titles in the culture, newest first among equals.</summary>
    public static JsonObject Suggest(string typed, string culture, int take) => new()
    {
        ["size"] = take,
        ["_source"] = new JsonArray("publicId", "title"),
        ["query"] = new JsonObject
        {
            ["bool"] = new JsonObject
            {
                ["filter"] = new JsonArray(Term("culture", culture)),
                ["must"] = new JsonObject
                {
                    ["multi_match"] = new JsonObject
                    {
                        ["query"] = typed,
                        ["type"] = "bool_prefix",
                        ["operator"] = "and",
                        ["fields"] = new JsonArray("title.prefix", "title.prefix._2gram", "title.prefix._3gram")
                    }
                }
            }
        },
        ["sort"] = new JsonArray(new JsonObject { ["_score"] = "desc" }, new JsonObject { ["publishedAt"] = "desc" })
    };

    private static JsonArray PostFilters(SearchRequest request)
    {
        var filters = new JsonArray();
        if (request.Scope != SearchScope.All) filters.Add(Term("archived", request.Scope == SearchScope.Archive));
        if (request.Section is { } section) filters.Add(Term("sectionId", section));
        if (request.Kind is { } kind) filters.Add(Term("kind", kind));
        if (request.Topic is { } topic) filters.Add(Term("conceptIds", topic));
        if (request.Year is { } year)
            filters.Add(new JsonObject
            {
                ["range"] = new JsonObject
                {
                    ["publishedAt"] = new JsonObject
                    {
                        ["gte"] = $"{year:D4}-01-01T00:00:00Z", ["lt"] = $"{year + 1:D4}-01-01T00:00:00Z"
                    }
                }
            });
        return filters;
    }

    private static JsonObject Facets() => new()
    {
        ["sections"] = new JsonObject
        {
            ["terms"] = new JsonObject { ["field"] = "sectionId", ["size"] = 20 },
            ["aggs"] = new JsonObject { ["name"] = new JsonObject { ["terms"] = new JsonObject { ["field"] = "sectionName", ["size"] = 1 } } }
        },
        ["kinds"] = new JsonObject { ["terms"] = new JsonObject { ["field"] = "kind", ["size"] = 10 } },
        ["topics"] = new JsonObject { ["terms"] = new JsonObject { ["field"] = "conceptIds", ["size"] = 10 } },
        ["years"] = new JsonObject
        {
            ["date_histogram"] = new JsonObject
            {
                ["field"] = "publishedAt", ["calendar_interval"] = "year", ["format"] = "yyyy", ["min_doc_count"] = 1,
                ["order"] = new JsonObject { ["_key"] = "desc" }
            }
        },
        ["scope"] = new JsonObject
        {
            ["filters"] = new JsonObject
            {
                ["filters"] = new JsonObject { ["current"] = Term("archived", false), ["archive"] = Term("archived", true) }
            }
        }
    };

    private static JsonObject Phrase(string text, double boost) => new()
    {
        ["multi_match"] = new JsonObject
        {
            ["query"] = text,
            ["type"] = "phrase",
            ["fields"] = new JsonArray("title^4", "keywords^2", "summary^2", "body"),
            ["boost"] = boost
        }
    };

    private static JsonObject Term(string field, JsonNode? value) =>
        new() { ["term"] = new JsonObject { [field] = value } };

    private static JsonArray Ints(IEnumerable<int> values) => new(values.Select(v => (JsonNode)v).ToArray());

    /// <summary>A highlighted fragment as runs of text, the matched ones marked.</summary>
    public static IReadOnlyList<Run> Runs(string highlighted)
    {
        var runs = new List<Run>();
        var hit = false;
        foreach (var part in highlighted.Split([HitStart, HitEnd], StringSplitOptions.None))
        {
            if (part.Length > 0) runs.Add(new Run(part, hit));
            hit = !hit;
        }
        // Split alternates only if marks pair up; they always do, as OpenSearch writes them.
        return runs;
    }

    /// <summary>The best highlight among the fields given (stemmed first), or null.</summary>
    public static string? Highlight(JsonElement hit, params string[] fields)
    {
        if (!hit.TryGetProperty("highlight", out var highlight)) return null;
        foreach (var field in fields)
            if (highlight.TryGetProperty(field, out var values) && values.GetArrayLength() > 0) return values[0].GetString();
        return null;
    }
}

/// <summary>A piece of a title or snippet; <see cref="Hit"/> when it matched the query.</summary>
public sealed record Run(string Text, bool Hit);
