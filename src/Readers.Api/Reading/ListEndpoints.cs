using System.Buffers.Text;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using soft.square.net.Readers.Api.Caching;
using soft.square.net.Readers.Api.Data;
using soft.square.net.Readers.Api.Ingest;
using soft.square.net.Readers.Api.Tenancy;
using soft.square.net.Readers.Contracts;

namespace soft.square.net.Readers.Api.Reading;

/// <summary>One post in a list.</summary>
internal sealed record PostCard(
    string PublicId, string Title, string? Summary, string Permalink, ReaderMedia? LeadMedia, DateTimeOffset PublishedAt,
    ReaderRef? Section, string Kind, int? ReadingMinutes, bool Archived);

/// <param name="Next">The cursor of the next page; null on the last one.</param>
internal sealed record PostPage(IReadOnlyList<PostCard> Items, string? Next);

/// <summary>An author's page without its posts (<c>/v1/authors/{id}/posts</c>).</summary>
/// <param name="Slug">Their address on the site, when a record says who they are.</param>
internal sealed record AuthorPage(string Id, string Name, string? Bio, string? PhotoUrl, IReadOnlyList<AuthorLink> Links, string? Slug);

/// <summary>The lists, newest first, paged by a keyset cursor.</summary>
internal static class ListEndpoints
{
    public const int DefaultTake = 20;
    public const int MaxTake = 50;

    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/home", (HttpContext context, ReadersDbContext db, string? culture, string? cursor, int? take, CancellationToken ct) =>
            PageAsync(context, db, SurrogateKeys.Home, documents => documents, culture, cursor, take, ct)).WithName("Readers_Home");

        api.MapGet("/sections/{id}/posts", (HttpContext context, ReadersDbContext db, string id, string? culture, string? cursor,
            int? take, CancellationToken ct) =>
            !EventRules.IsId(id)
                ? Task.FromResult(ApiResponses.NotFound(context))
                : PageAsync(context, db, SurrogateKeys.Section(id), documents => documents.Where(d => d.SectionId == id),
                    culture, cursor, take, ct)).WithName("Readers_SectionPosts");

        api.MapGet("/topics/{conceptId:int}/posts", (HttpContext context, ReadersDbContext db, int conceptId, string? culture,
            string? cursor, int? take, CancellationToken ct) =>
        {
            var id = conceptId.ToString(CultureInfo.InvariantCulture);
            return PageAsync(context, db, SurrogateKeys.Topic(id), documents => Tagged(db, documents, DocumentTagRow.Keyword, id),
                culture, cursor, take, ct);
        }).WithName("Readers_TopicPosts");

        api.MapGet("/authors/{id}", AuthorAsync).WithName("Readers_Author");

        api.MapGet("/authors/{id}/posts", async (HttpContext context, ReadersDbContext db, string id, string? culture, string? cursor,
            int? take, CancellationToken ct) =>
        {
            if (!EventRules.IsId(id)) return ApiResponses.NotFound(context);
            // A record joins the author's names: their posts are those of every one of them.
            var tenantId = context.Tenant().TenantId;
            var ids = await db.Authors.AsNoTracking().Where(a => a.TenantId == tenantId && a.Ids.Contains(id))
                .OrderBy(a => a.Key).Select(a => a.Ids).FirstOrDefaultAsync(ct) ?? [id];
            return await PageAsync(context, db, [.. ids.Append(id).Distinct().Select(SurrogateKeys.Author)],
                documents => documents.Where(d => db.DocumentTags.Any(t => t.TenantId == d.TenantId && t.PublicId == d.PublicId
                    && t.Culture == d.Culture && t.Kind == DocumentTagRow.Author && ids.Contains(t.RefId))),
                culture, cursor, take, ct);
        }).WithName("Readers_AuthorPosts");

        api.MapGet("/categories/{id}/posts", (HttpContext context, ReadersDbContext db, string id, string? culture, string? cursor,
            int? take, CancellationToken ct) =>
            !EventRules.IsId(id)
                ? Task.FromResult(ApiResponses.NotFound(context))
                : PageAsync(context, db, SurrogateKeys.Category(id), documents => Tagged(db, documents, DocumentTagRow.Category, id),
                    culture, cursor, take, ct)).WithName("Readers_CategoryPosts");
    }

    /// <summary>
    /// Who an author is, in one culture: the record's name, biography, photo and links, or, without a record, only the name
    /// their live posts show.
    /// </summary>
    private static async Task<IResult> AuthorAsync(HttpContext context, ReadersDbContext db, string id, string? culture, CancellationToken ct)
    {
        if (!EventRules.IsId(id)) return ApiResponses.NotFound(context);
        if (culture is not null && !Cultures.IsValid(culture)) return ApiResponses.BadRequest(context, "culture is not a culture tag.");
        if (ListCulture(context, culture) is not { } chosen)
            return ApiResponses.BadRequest(context, "culture is required: the tenant has no site settings yet.");

        var tenantId = context.Tenant().TenantId;
        var data = await db.Authors.AsNoTracking().Where(a => a.TenantId == tenantId && a.Ids.Contains(id))
            .OrderBy(a => a.Key).Select(a => a.Data).FirstOrDefaultAsync(ct);
        AuthorPage? author = null;
        if (data is not null)
        {
            var record = JsonSerializer.Deserialize<AuthorChanged>(data, IntegrationEnvelope.JsonOptions)!;
            author = new AuthorPage(id, In(record.Names, chosen) ?? record.Names.First().Value, In(record.Bios, chosen), record.PhotoUrl,
                record.Links ?? [], record.Slug);
        }
        else if (await NameInPostsAsync(db, tenantId, id, chosen, ct) is { } name)
            author = new AuthorPage(id, name, null, null, [], null);
        if (author is null) return ApiResponses.NotFound(context);

        var body = JsonSerializer.Serialize(author, ApiResponses.Json);
        return ApiResponses.Cacheable(context, ApiResponses.HashETag($"{chosen}|{body}"), [SurrogateKeys.Author(id)], () =>
        {
            context.Response.Headers.ContentLanguage = chosen;
            return Results.Json(author, ApiResponses.Json);
        });

        static string? In(IReadOnlyDictionary<string, string>? texts, string culture) =>
            texts is null ? null : Cultures.Chain(culture).Select(c => texts.GetValueOrDefault(c)).FirstOrDefault(t => t is not null);
    }

    /// <summary>The name as the newest live post shows it, one in this culture first.</summary>
    private static async Task<string?> NameInPostsAsync(ReadersDbContext db, string tenantId, string id, string culture, CancellationToken ct)
    {
        var data = await Tagged(db, db.Documents.AsNoTracking().Where(d => d.TenantId == tenantId), DocumentTagRow.Author, id)
            .OrderByDescending(d => d.Culture == culture).ThenByDescending(d => d.PublishedAt).Select(d => d.Data).FirstOrDefaultAsync(ct);
        return data is null ? null : IngestProcessor.Deserialize(data).Authors.FirstOrDefault(a => a.Id == id)?.Name;
    }

    private static IQueryable<DocumentRow> Tagged(ReadersDbContext db, IQueryable<DocumentRow> documents, string kind, string refId) =>
        documents.Where(d => db.DocumentTags.Any(t =>
            t.TenantId == d.TenantId && t.PublicId == d.PublicId && t.Culture == d.Culture && t.Kind == kind && t.RefId == refId));

    private static Task<IResult> PageAsync(
        HttpContext context, ReadersDbContext db, string listKey, Func<IQueryable<DocumentRow>, IQueryable<DocumentRow>> filter,
        string? culture, string? cursor, int? take, CancellationToken ct) => PageAsync(context, db, [listKey], filter, culture, cursor, take, ct);

    private static async Task<IResult> PageAsync(
        HttpContext context, ReadersDbContext db, IReadOnlyList<string> listKeys, Func<IQueryable<DocumentRow>, IQueryable<DocumentRow>> filter,
        string? culture, string? cursor, int? take, CancellationToken ct)
    {
        if (culture is not null && !Cultures.IsValid(culture)) return ApiResponses.BadRequest(context, "culture is not a culture tag.");
        var tenant = context.Tenant();
        if (ListCulture(context, culture) is not { } chosen)
            return ApiResponses.BadRequest(context, "culture is required: the tenant has no site settings yet.");

        var tenantId = tenant.TenantId;
        var query = filter(db.Documents.AsNoTracking().Where(d => d.TenantId == tenantId && d.Culture == chosen));
        if (!string.IsNullOrEmpty(cursor))
        {
            if (ReadCursor(cursor) is not var (published, after)) return ApiResponses.BadRequest(context, "cursor is not valid.");
            query = query.Where(d => d.PublishedAt < published || (d.PublishedAt == published && string.Compare(d.PublicId, after) < 0));
        }

        var size = Math.Clamp(take ?? DefaultTake, 1, MaxTake);
        var rows = await query
            .OrderByDescending(d => d.PublishedAt).ThenByDescending(d => d.PublicId)
            .Take(size + 1)
            .Select(d => new { d.PublicId, d.Version, d.Revision, d.PublishedAt, d.Data })
            .ToListAsync(ct);

        var page = rows.Take(size).ToList();
        var next = rows.Count > size ? WriteCursor(page[^1].PublishedAt, page[^1].PublicId) : null;
        var etag = ApiResponses.HashETag(string.Join('\n',
            page.Select(r => ApiResponses.DocumentETag(r.PublicId, chosen, r.Version, r.Revision)).Prepend($"{chosen}|{next}")));
        var keys = listKeys.Concat(page.Select(r => SurrogateKeys.Post(r.PublicId)));

        return ApiResponses.Cacheable(context, etag, keys, () =>
        {
            context.Response.Headers.ContentLanguage = chosen;
            return Results.Json(new PostPage(page.Select(r => Card(IngestProcessor.Deserialize(r.Data))).ToList(), next),
                ApiResponses.Json);
        });
    }

    /// <summary>A list is in one culture: the one asked for, or the best of the browser's among the site's, or the site's.</summary>
    internal static string? ListCulture(HttpContext context, string? culture)
    {
        var settings = context.Tenant().Site?.Settings;
        if (culture is not null)
            return settings is null ? Cultures.Key(culture) : Cultures.Match([culture], settings.Cultures.ToList()) ?? Cultures.Key(culture);
        var preferred = Cultures.Preferred(context.Request);
        return settings is null ? null : Cultures.Match(preferred, settings.Cultures.ToList()) ?? settings.DefaultCulture;
    }

    internal static PostCard Card(ReaderDocument document) => new(
        document.PublicId, document.Title, document.Summary, document.Permalink,
        document.Media.FirstOrDefault(m => string.Equals(m.Role, ReaderMedia.LeadRole, StringComparison.OrdinalIgnoreCase)),
        document.PublishedAt, document.Section, document.Kind, document.ReadingMinutes, document.Archived);

    private static string WriteCursor(DateTimeOffset published, string publicId) =>
        Base64Url.EncodeToString(Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{published.UtcTicks}|{publicId}")));

    private static (DateTimeOffset, string)? ReadCursor(string cursor)
    {
        if (cursor.Length > 200 || !Base64Url.IsValid(cursor)) return null;
        var parts = Encoding.UTF8.GetString(Base64Url.DecodeFromChars(cursor)).Split('|');
        return parts.Length == 2
               && long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
               && ticks <= DateTimeOffset.MaxValue.UtcTicks
               && EventRules.IsPublicId(parts[1])
            ? (new DateTimeOffset(ticks, TimeSpan.Zero), parts[1])
            : null;
    }
}
