using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using soft.square.net.Readers.Api.Caching;
using soft.square.net.Readers.Api.Data;
using soft.square.net.Readers.Api.Ingest;
using soft.square.net.Readers.Api.Tenancy;
using soft.square.net.Readers.Contracts;

namespace soft.square.net.Readers.Api.Reading;

/// <summary>The site as an app starts it: name, cultures, branding and navigation.</summary>
internal sealed record SiteInfo(
    string Name, IReadOnlyDictionary<string, string> Names, string Culture, string DefaultCulture, IReadOnlyList<string> Cultures,
    SiteBranding? Branding, IReadOnlyList<NavEntry> Navigation);

internal sealed record NavEntry(string Kind, string Id, string Name);

/// <param name="Posts">Live posts of the section in the culture.</param>
/// <param name="InNavigation">The site's navigation names it; those come first, in its order.</param>
internal sealed record SectionEntry(string Id, string Name, int Posts, DateTimeOffset LatestAt, bool InNavigation);

internal sealed record SectionList(IReadOnlyList<SectionEntry> Items);

internal sealed record RelatedList(IReadOnlyList<PostCard> Items);

/// <summary>What native apps need beyond the lists: the site, its sections and a post's related posts.</summary>
internal static class AppEndpoints
{
    public const int MaxSections = 100;
    public const int DefaultRelated = 6;
    public const int MaxRelated = 20;
    /// <summary>How many tag-sharing candidates are scored before the best are loaded.</summary>
    private const int Candidates = 50;

    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/site", Site).WithName("Readers_Site");
        api.MapGet("/sections", SectionsAsync).WithName("Readers_Sections");
        api.MapGet("/posts/{publicId}/related", RelatedAsync).WithName("Readers_RelatedPosts");
    }

    private static IResult Site(HttpContext context, string? culture)
    {
        if (culture is not null && !Cultures.IsValid(culture)) return ApiResponses.BadRequest(context, "culture is not a culture tag.");
        if (context.Tenant().Site?.Settings is not { } settings) return ApiResponses.NotFound(context, "The site has no settings yet.");

        var chosen = ListEndpoints.ListCulture(context, culture)!;
        var names = settings.Name ?? new Dictionary<string, string>();
        var info = new SiteInfo(
            NameIn(names, chosen) ?? "", names, chosen, settings.DefaultCulture, settings.Cultures, settings.Branding,
            (settings.Navigation ?? []).Select(n => new NavEntry(n.Kind, n.Id, NameIn(n.Names, chosen) ?? n.Id)).ToList());
        var etag = ApiResponses.HashETag(JsonSerializer.SerializeToUtf8Bytes(info, ApiResponses.Json));
        return ApiResponses.Cacheable(context, etag, [], () =>
        {
            context.Response.Headers.ContentLanguage = chosen;
            return Results.Json(info, ApiResponses.Json);
        });
    }

    /// <summary>Sections that have live posts in the culture: the navigation's first, then the most recently active.</summary>
    private static async Task<IResult> SectionsAsync(HttpContext context, ReadersDbContext db, string? culture, CancellationToken ct)
    {
        if (culture is not null && !Cultures.IsValid(culture)) return ApiResponses.BadRequest(context, "culture is not a culture tag.");
        if (ListEndpoints.ListCulture(context, culture) is not { } chosen)
            return ApiResponses.BadRequest(context, "culture is required: the tenant has no site settings yet.");

        var tenant = context.Tenant();
        var tenantId = tenant.TenantId;
        var groups = await db.Documents.AsNoTracking()
            .Where(d => d.TenantId == tenantId && d.Culture == chosen && d.SectionId != null)
            .GroupBy(d => d.SectionId!)
            .Select(g => new { Id = g.Key, Posts = g.Count(), LatestAt = g.Max(d => d.PublishedAt) })
            .ToListAsync(ct);

        var navigation = (tenant.Site?.Settings.Navigation ?? [])
            .Where(n => n.Kind == SiteNavItem.Section).Select(n => n.Id).ToList();
        var ordered = groups
            .OrderBy(g => navigation.IndexOf(g.Id) is var i and >= 0 ? i : int.MaxValue)
            .ThenByDescending(g => g.LatestAt)
            .ThenBy(g => g.Id, StringComparer.Ordinal)
            .Take(MaxSections)
            .ToList();

        var items = new List<SectionEntry>(ordered.Count);
        foreach (var group in ordered)
        {
            // The name the newest post carries: renames reach stored documents, so it is the current one.
            var data = await db.Documents.AsNoTracking()
                .Where(d => d.TenantId == tenantId && d.Culture == chosen && d.SectionId == group.Id)
                .OrderByDescending(d => d.PublishedAt)
                .Select(d => d.Data)
                .FirstAsync(ct);
            var name = IngestProcessor.Deserialize(data).Section?.Name ?? group.Id;
            items.Add(new SectionEntry(group.Id, name, group.Posts, group.LatestAt, navigation.Contains(group.Id)));
        }

        var list = new SectionList(items);
        var etag = ApiResponses.HashETag(JsonSerializer.SerializeToUtf8Bytes(list, ApiResponses.Json));
        return ApiResponses.Cacheable(context, etag, [SurrogateKeys.Sections], () =>
        {
            context.Response.Headers.ContentLanguage = chosen;
            return Results.Json(list, ApiResponses.Json);
        });
    }

    /// <summary>
    /// Posts that share the most with this one: 2 points per shared topic (Keywords concept), 1 per shared category, half
    /// a point for the same section; archived posts lose half a point; ties go to the newer. Topped up with the section's
    /// newest posts when too few share anything.
    /// </summary>
    private static async Task<IResult> RelatedAsync(
        HttpContext context, ReadersDbContext db, string publicId, string? culture, int? take, CancellationToken ct)
    {
        if (culture is not null && !Cultures.IsValid(culture)) return ApiResponses.BadRequest(context, "culture is not a culture tag.");
        if (!EventRules.IsPublicId(publicId)) return ApiResponses.NotFound(context);

        var tenantId = context.Tenant().TenantId;
        var available = await db.Documents.AsNoTracking()
            .Where(d => d.TenantId == tenantId && d.PublicId == publicId)
            .Select(d => new { d.Culture, d.SectionId })
            .ToListAsync(ct);
        var chosen = Cultures.Match(PostEndpoints.Wanted(context, culture), available.Select(a => a.Culture).ToList());
        if (chosen is null) return ApiResponses.NotFound(context, "The post was not found.");
        var sectionId = available.First(a => a.Culture == chosen).SectionId;

        var tags = await db.DocumentTags.AsNoTracking()
            .Where(t => t.TenantId == tenantId && t.PublicId == publicId && t.Culture == chosen
                        && (t.Kind == DocumentTagRow.Keyword || t.Kind == DocumentTagRow.Category))
            .Select(t => new { t.Kind, t.RefId })
            .ToListAsync(ct);
        var topics = tags.Where(t => t.Kind == DocumentTagRow.Keyword).Select(t => t.RefId).ToList();
        var categories = tags.Where(t => t.Kind == DocumentTagRow.Category).Select(t => t.RefId).ToList();

        var scored = await db.DocumentTags.AsNoTracking()
            .Where(t => t.TenantId == tenantId && t.Culture == chosen && t.PublicId != publicId
                        && ((t.Kind == DocumentTagRow.Keyword && topics.Contains(t.RefId))
                            || (t.Kind == DocumentTagRow.Category && categories.Contains(t.RefId))))
            .GroupBy(t => t.PublicId)
            .Select(g => new { PublicId = g.Key, Score = g.Sum(t => t.Kind == DocumentTagRow.Keyword ? 2 : 1) })
            .OrderByDescending(g => g.Score)
            .Take(Candidates)
            .ToListAsync(ct);

        var size = Math.Clamp(take ?? DefaultRelated, 1, MaxRelated);
        var ids = scored.Select(s => s.PublicId).ToList();
        var rows = await db.Documents.AsNoTracking()
            .Where(d => d.TenantId == tenantId && d.Culture == chosen && ids.Contains(d.PublicId))
            .Select(d => new { d.PublicId, d.Version, d.Revision, d.SectionId, d.Archived, d.PublishedAt, d.Data })
            .ToListAsync(ct);

        var best = rows
            .Select(r => (Row: r, Score: scored.First(s => s.PublicId == r.PublicId).Score
                                        + (sectionId is not null && r.SectionId == sectionId ? 0.5 : 0)
                                        - (r.Archived ? 0.5 : 0)))
            .OrderByDescending(x => x.Score).ThenByDescending(x => x.Row.PublishedAt).ThenBy(x => x.Row.PublicId, StringComparer.Ordinal)
            .Take(size)
            .Select(x => x.Row)
            .ToList();

        if (best.Count < size && sectionId is not null)
        {
            var have = best.Select(b => b.PublicId).Append(publicId).ToList();
            best.AddRange(await db.Documents.AsNoTracking()
                .Where(d => d.TenantId == tenantId && d.Culture == chosen && d.SectionId == sectionId && !d.Archived
                            && !have.Contains(d.PublicId))
                .OrderByDescending(d => d.PublishedAt).ThenByDescending(d => d.PublicId)
                .Take(size - best.Count)
                .Select(d => new { d.PublicId, d.Version, d.Revision, d.SectionId, d.Archived, d.PublishedAt, d.Data })
                .ToListAsync(ct));
        }

        var keys = new List<string> { SurrogateKeys.Post(publicId) };
        if (sectionId is not null) keys.Add(SurrogateKeys.Section(sectionId));
        keys.AddRange(topics.Select(SurrogateKeys.Topic));
        keys.AddRange(categories.Select(SurrogateKeys.Category));
        keys.AddRange(best.Select(b => SurrogateKeys.Post(b.PublicId)));
        var etag = ApiResponses.HashETag(string.Join('\n',
            best.Select(b => ApiResponses.DocumentETag(b.PublicId, chosen, b.Version, b.Revision)).Prepend($"{publicId}|{chosen}")));

        return ApiResponses.Cacheable(context, etag, keys, () =>
        {
            context.Response.Headers.ContentLanguage = chosen;
            return Results.Json(new RelatedList(best.Select(b => ListEndpoints.Card(IngestProcessor.Deserialize(b.Data))).ToList()),
                ApiResponses.Json);
        });
    }

    private static string? NameIn(IReadOnlyDictionary<string, string> names, string culture) =>
        Cultures.Chain(culture).Select(c => names.TryGetValue(c, out var n) ? n : null).FirstOrDefault(n => n is not null)
        ?? names.Values.FirstOrDefault();
}
