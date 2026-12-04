using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using soft.square.net.Readers.Api.Caching;
using soft.square.net.Readers.Api.Data;
using soft.square.net.Readers.Api.Ingest;
using soft.square.net.Readers.Api.Search;
using soft.square.net.Readers.Api.Tenancy;
using soft.square.net.Readers.Search;

namespace soft.square.net.Readers.Api.Reading;

/// <summary>The body of <c>POST /v1/search</c>.</summary>
internal sealed record SearchBody(
    string? Q, string? Culture, string? Scope, string? Section, string? Kind, int? Year, int? Topic, int? Take, string? Cursor);

/// <summary>One result: the post's card, and its title and a snippet with the matched words marked.</summary>
internal sealed record SearchItem(PostCard Post, IReadOnlyList<Run> Title, IReadOnlyList<Run>? Snippet);

internal sealed record FacetValue(string Id, string Name, int Count);

internal sealed record SearchFacets(
    IReadOnlyList<FacetValue> Sections, IReadOnlyList<FacetValue> Kinds, IReadOnlyList<FacetValue> Topics,
    IReadOnlyList<FacetValue> Years, int Current, int Archive);

/// <param name="Fuzzy">Few posts matched exactly, so words with a typo matched too.</param>
/// <param name="Topics">Keywords concepts the query names; an app can offer their topic lists.</param>
/// <param name="Facets">On the first page only.</param>
internal sealed record SearchResult(
    string Query, string Culture, int Total, bool Fuzzy, IReadOnlyList<SearchItem> Items, string? Next,
    IReadOnlyList<SuggestTopic> Topics, SearchFacets? Facets);

internal sealed record SuggestTopic(int Id, string Label);

internal sealed record SuggestPost(string PublicId, string Title);

internal sealed record SuggestResult(IReadOnlyList<SuggestTopic> Topics, IReadOnlyList<SuggestPost> Posts);

/// <summary>
/// One federated search over the site's published posts, current and archived (a scope of the same query, ranked
/// lower), with Arabic-aware matching, concept expansion, typo tolerance, facets and suggestions. Readers never talk to
/// OpenSearch; results are the read model's cards, so a removed post never shows even if the index lags.
/// </summary>
internal static class SearchEndpoints
{
    public const int MaxQuery = 200;
    public const int MaxSuggest = 100;
    public const int DefaultTake = 20;
    public const int MaxTake = 50;
    public const int SuggestTake = 5;

    public static void Map(RouteGroupBuilder api)
    {
        api.MapPost("/search", SearchAsync).WithName("Readers_Search");
        api.MapGet("/search/suggest", SuggestAsync).WithName("Readers_SearchSuggest");
    }

    private static async Task<IResult> SearchAsync(
        HttpContext context, SearchBody? body, SearchSwitch search, ConceptCache concepts, CancellationToken ct)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!search.Enabled) return Unavailable(context);
        if (body is null) return ApiResponses.BadRequest(context, "A JSON body is required.");

        var q = body.Q?.Trim() ?? "";
        if (q.Length is 0 or > MaxQuery || TextFold.For(q).Length == 0)
            return ApiResponses.BadRequest(context, $"q must have 1 to {MaxQuery} characters, with a letter or digit.");
        if (body.Culture is not null && !Cultures.IsValid(body.Culture)) return ApiResponses.BadRequest(context, "culture is not a culture tag.");
        SearchScope scope;
        switch (body.Scope?.ToLowerInvariant())
        {
            case null or "all": scope = SearchScope.All; break;
            case "current": scope = SearchScope.Current; break;
            case "archive": scope = SearchScope.Archive; break;
            default: return ApiResponses.BadRequest(context, "scope is all, current or archive.");
        }
        if (body.Section is { Length: 0 or > 100 } || body.Kind is { Length: 0 or > 100 })
            return ApiResponses.BadRequest(context, "section and kind have 1 to 100 characters.");
        if (body.Year is < 1900 or > 2200) return ApiResponses.BadRequest(context, "year is out of range.");
        if (body.Topic is <= 0) return ApiResponses.BadRequest(context, "topic is a concept id.");
        if (body.Take is < 1 or > MaxTake) return ApiResponses.BadRequest(context, $"take is 1 to {MaxTake}.");
        var after = SearchCursor.Decode(body.Cursor);
        if (body.Cursor is not null && after is null) return ApiResponses.BadRequest(context, "cursor is not valid.");

        var tenant = context.Tenant().TenantId;
        var culture = ListEndpoints.ListCulture(context, body.Culture) ?? "ar";
        var request = new SearchRequest(q, culture, scope, body.Section, body.Kind, body.Year, body.Topic, body.Take ?? DefaultTake, after);
        var services = context.RequestServices;
        var client = services.GetRequiredService<OpenSearchClient>();
        var alias = services.GetRequiredService<SearchIndexer>().Alias(tenant);

        try
        {
            var matcher = await concepts.ForAsync(tenant, culture, ct);
            var named = matcher.Match(q);
            var first = after is null;
            var fuzzy = after?.Fuzzy ?? false;
            var answer = await client.SearchAsync(alias, SearchQuery.Build(request, named, fuzzy, facets: first), ct);
            // Few exact hits: try again allowing typos, and keep that if it finds more.
            if (first && Total(answer) < SearchQuery.FewHits && TextFold.Words(q).Any(w => w.Length >= 4))
            {
                var loose = await client.SearchAsync(alias, SearchQuery.Build(request, named, fuzzy: true, facets: true), ct);
                if (Total(loose) > Total(answer))
                {
                    answer.Dispose();
                    answer = loose;
                    fuzzy = true;
                }
                else loose.Dispose();
            }

            using (answer)
            {
                var root = answer.RootElement;
                var hits = root.GetProperty("hits").GetProperty("hits").EnumerateArray().ToList();
                var cards = await CardsAsync(services, tenant, culture, hits.Select(h => h.GetProperty("_source").GetProperty("publicId").GetString()!).ToList(), ct);
                var stem = SearchQuery.StemField(culture);
                var items = new List<SearchItem>();
                foreach (var hit in hits)
                {
                    if (!cards.TryGetValue(hit.GetProperty("_source").GetProperty("publicId").GetString()!, out var card)) continue;
                    var title = SearchQuery.Highlight(hit, $"title{stem}", "title");
                    var snippet = SearchQuery.Highlight(hit, $"body{stem}", "body");
                    items.Add(new SearchItem(card, title is null ? [new Run(card.Title, false)] : SearchQuery.Runs(title),
                        snippet is null ? null : SearchQuery.Runs(snippet)));
                }
                string? next = null;
                if (hits.Count == request.Take)
                {
                    var sort = hits[^1].GetProperty("sort");
                    next = new SearchCursor(sort[0].GetDouble(), sort[1].GetString()!, fuzzy).Encode();
                }
                var topics = named.Select(c => new SuggestTopic(c.Id, c.Label)).ToList();
                var facets = root.TryGetProperty("aggregations", out var aggs) ? Facets(aggs, matcher) : null;

                context.Response.Headers.ContentLanguage = culture;
                return Results.Json(new SearchResult(q, culture, Total(root), fuzzy, items, next, topics, facets), ApiResponses.Json);
            }
        }
        catch (SearchUnavailableException e)
        {
            services.GetRequiredService<ILogger<SearchIndexer>>().LogWarning(e, "Search of tenant {Tenant} failed", tenant);
            return Unavailable(context);
        }
    }

    private static async Task<IResult> SuggestAsync(
        HttpContext context, string? q, string? culture, SearchSwitch search, ConceptCache concepts, CancellationToken ct)
    {
        if (!search.Enabled)
        {
            context.Response.Headers.CacheControl = "no-store";
            return Unavailable(context);
        }
        q = q?.Trim() ?? "";
        if (q.Length is 0 or > MaxSuggest) return ApiResponses.BadRequest(context, $"q must have 1 to {MaxSuggest} characters.");
        if (culture is not null && !Cultures.IsValid(culture)) return ApiResponses.BadRequest(context, "culture is not a culture tag.");

        var tenant = context.Tenant().TenantId;
        var chosen = ListEndpoints.ListCulture(context, culture) ?? "ar";
        var services = context.RequestServices;
        try
        {
            var matcher = await concepts.ForAsync(tenant, chosen, ct);
            var topics = matcher.Prefix(q, SuggestTake).Select(t => new SuggestTopic(t.Id, t.Label)).ToList();
            var posts = new List<SuggestPost>();
            if (TextFold.For(q).Length > 0)
            {
                var alias = services.GetRequiredService<SearchIndexer>().Alias(tenant);
                using var answer = await services.GetRequiredService<OpenSearchClient>()
                    .SearchAsync(alias, SearchQuery.Suggest(q, chosen, SuggestTake), ct);
                foreach (var hit in answer.RootElement.GetProperty("hits").GetProperty("hits").EnumerateArray())
                {
                    var source = hit.GetProperty("_source");
                    posts.Add(new SuggestPost(source.GetProperty("publicId").GetString()!, source.GetProperty("title").GetString()!));
                }
            }
            // Short-lived like the lists; new posts purge it with the home page.
            ApiResponses.WriteHeaders(context, [SurrogateKeys.Home]);
            context.Response.Headers.ContentLanguage = chosen;
            return Results.Json(new SuggestResult(topics, posts), ApiResponses.Json);
        }
        catch (SearchUnavailableException e)
        {
            context.Response.Headers.CacheControl = "no-store";
            services.GetRequiredService<ILogger<SearchIndexer>>().LogWarning(e, "Suggest of tenant {Tenant} failed", tenant);
            return Unavailable(context);
        }
    }

    private static int Total(JsonDocument answer) => Total(answer.RootElement);

    private static int Total(JsonElement root) => root.GetProperty("hits").GetProperty("total").GetProperty("value").GetInt32();

    /// <summary>The current cards of the hits, from the read model.</summary>
    private static async Task<Dictionary<string, PostCard>> CardsAsync(
        IServiceProvider services, string tenant, string culture, List<string> ids, CancellationToken ct)
    {
        if (ids.Count == 0) return [];
        var db = services.GetRequiredService<ReadersDbContext>();
        var rows = await db.Documents.AsNoTracking()
            .Where(d => d.TenantId == tenant && d.Culture == culture && ids.Contains(d.PublicId))
            .Select(d => d.Data)
            .ToListAsync(ct);
        return rows.Select(IngestProcessor.Deserialize).ToDictionary(d => d.PublicId, ListEndpoints.Card, StringComparer.Ordinal);
    }

    private static SearchFacets Facets(JsonElement aggs, ConceptMatcher matcher)
    {
        static IEnumerable<JsonElement> Buckets(JsonElement aggs, string name) =>
            aggs.GetProperty(name).GetProperty("buckets").EnumerateArray();

        var sections = Buckets(aggs, "sections").Select(b =>
        {
            var id = b.GetProperty("key").GetString()!;
            var name = b.GetProperty("name").GetProperty("buckets").EnumerateArray().Select(n => n.GetProperty("key").GetString()).FirstOrDefault();
            return new FacetValue(id, name ?? id, b.GetProperty("doc_count").GetInt32());
        }).ToList();
        var kinds = Buckets(aggs, "kinds")
            .Select(b => new FacetValue(b.GetProperty("key").GetString()!, b.GetProperty("key").GetString()!, b.GetProperty("doc_count").GetInt32()))
            .ToList();
        var topics = Buckets(aggs, "topics")
            .Select(b => (Id: b.GetProperty("key").GetInt32(), Count: b.GetProperty("doc_count").GetInt32()))
            .Select(t => (t.Id, t.Count, Label: matcher.LabelOf(t.Id)))
            .Where(t => t.Label is not null)
            .Select(t => new FacetValue(t.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), t.Label!, t.Count))
            .ToList();
        var years = Buckets(aggs, "years")
            .Select(b => new FacetValue(b.GetProperty("key_as_string").GetString()!, b.GetProperty("key_as_string").GetString()!, b.GetProperty("doc_count").GetInt32()))
            .ToList();
        var scope = aggs.GetProperty("scope").GetProperty("buckets");
        return new SearchFacets(sections, kinds, topics, years,
            scope.GetProperty("current").GetProperty("doc_count").GetInt32(), scope.GetProperty("archive").GetProperty("doc_count").GetInt32());
    }

    private static IResult Unavailable(HttpContext context) =>
        Results.Problem(title: "Search is not available.", statusCode: StatusCodes.Status503ServiceUnavailable);
}
