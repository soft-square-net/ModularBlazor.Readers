using System.Text;
using Microsoft.EntityFrameworkCore;
using soft.square.net.Readers.Api.Caching;
using soft.square.net.Readers.Api.Data;
using soft.square.net.Readers.Api.Ingest;
using soft.square.net.Readers.Api.Tenancy;

namespace soft.square.net.Readers.Api.Reading;

/// <summary>Resolving an address, and one post as JSON, HTML or AMP.</summary>
internal static class PostEndpoints
{
    private enum View { Json, Html, Amp, Blocks }

    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/resolve", ResolveAsync).WithName("Readers_Resolve");
        api.MapGet("/posts/{publicId}", (HttpContext context, ReadersDbContext db, string publicId, string? culture, CancellationToken ct) =>
            PostAsync(context, db, publicId, culture, View.Json, ct)).WithName("Readers_GetPost");
        api.MapGet("/posts/{publicId}/html", (HttpContext context, ReadersDbContext db, string publicId, string? culture, CancellationToken ct) =>
            PostAsync(context, db, publicId, culture, View.Html, ct)).WithName("Readers_GetPostHtml");
        api.MapGet("/posts/{publicId}/amp", (HttpContext context, ReadersDbContext db, string publicId, string? culture, CancellationToken ct) =>
            PostAsync(context, db, publicId, culture, View.Amp, ct)).WithName("Readers_GetPostAmp");
        api.MapGet("/posts/{publicId}/blocks", (HttpContext context, ReadersDbContext db, string publicId, string? culture, CancellationToken ct) =>
            PostAsync(context, db, publicId, culture, View.Blocks, ct)).WithName("Readers_GetPostBlocks");
    }

    /// <summary>
    /// 200 for a live post's current address, 301 for an earlier one, 410 for a removed post's. When posts compete for an
    /// address, a live current one wins over a live redirect, and either over a removed one; then the wanted culture.
    /// </summary>
    private static async Task<IResult> ResolveAsync(HttpContext context, ReadersDbContext db, string? path, string? culture, CancellationToken ct)
    {
        if (culture is not null && !Cultures.IsValid(culture)) return ApiResponses.BadRequest(context, "culture is not a culture tag.");
        if (PathKeys.Of(path) is not { } key) return ApiResponses.BadRequest(context, "path must be a path of the site.");

        var tenant = context.Tenant();
        var addresses = await db.Addresses.AsNoTracking().Where(a => a.TenantId == tenant.TenantId && a.PathKey == key).ToListAsync(ct);
        if (addresses.Count == 0) return ApiResponses.NotFound(context);

        var ids = addresses.Select(a => a.PublicId).Distinct().ToList();
        var live = await db.Documents.AsNoTracking()
            .Where(d => d.TenantId == tenant.TenantId && ids.Contains(d.PublicId))
            .Select(d => new { d.PublicId, d.Culture, d.Version, d.Revision, d.Permalink })
            .ToListAsync(ct);

        var wanted = Wanted(context, culture).SelectMany(Cultures.Chain).Distinct().ToList();
        int Rank(string candidate) => wanted.IndexOf(candidate) is var i and >= 0 ? i : int.MaxValue;

        var best = addresses
            .Select(a => (Address: a, Document: live.FirstOrDefault(d => d.PublicId == a.PublicId && d.Culture == a.Culture)))
            .Where(c => c.Document is not null)
            .OrderByDescending(c => c.Address.IsCurrent)
            .ThenBy(c => Rank(c.Address.Culture))
            .ThenByDescending(c => c.Address.ChangedAt)
            .FirstOrDefault();

        if (best.Document is { } document)
        {
            var keys = new[] { SurrogateKeys.Post(document.PublicId) };
            if (best.Address.IsCurrent || PathKeys.Of(document.Permalink) == key)
            {
                var etag = ApiResponses.DocumentETag(document.PublicId, document.Culture, document.Version, document.Revision);
                return ApiResponses.Cacheable(context, etag, keys,
                    () => Results.Ok(new Resolution(document.PublicId, document.Culture)));
            }
            ApiResponses.WriteHeaders(context, keys);
            context.Response.Headers.Location = PathKeys.Encode(document.Permalink);
            return Results.StatusCode(StatusCodes.Status301MovedPermanently);
        }

        var removals = await db.Removals.AsNoTracking()
            .Where(r => r.TenantId == tenant.TenantId && ids.Contains(r.PublicId) && r.Gone)
            .ToListAsync(ct);
        var gone = addresses
            .Where(a => removals.Any(r => r.PublicId == a.PublicId && (r.Culture == a.Culture || r.Culture == RemovalRow.AllCultures)))
            .OrderBy(a => Rank(a.Culture))
            .ThenByDescending(a => a.ChangedAt)
            .FirstOrDefault();
        return gone is null ? ApiResponses.NotFound(context) : ApiResponses.Gone(context, gone.PublicId);
    }

    private static async Task<IResult> PostAsync(
        HttpContext context, ReadersDbContext db, string publicId, string? culture, View view, CancellationToken ct)
    {
        if (culture is not null && !Cultures.IsValid(culture)) return ApiResponses.BadRequest(context, "culture is not a culture tag.");
        if (!EventRules.IsPublicId(publicId)) return ApiResponses.NotFound(context);

        var tenant = context.Tenant();
        var available = await db.Documents.AsNoTracking()
            .Where(d => d.TenantId == tenant.TenantId && d.PublicId == publicId)
            .Select(d => d.Culture)
            .ToListAsync(ct);

        var chosen = Cultures.Match(Wanted(context, culture), available);
        // A reader who asked for no culture gets the post in whatever it has.
        if (culture is null) chosen ??= available.Order(StringComparer.Ordinal).FirstOrDefault();

        if (chosen is null)
        {
            var asked = culture is null ? [] : Cultures.Chain(culture).Append(RemovalRow.AllCultures).ToList();
            var anyCulture = available.Count == 0;
            var removed = await db.Removals.AsNoTracking().AnyAsync(r =>
                r.TenantId == tenant.TenantId && r.PublicId == publicId && r.Gone && (anyCulture || asked.Contains(r.Culture)), ct);
            return removed ? ApiResponses.Gone(context, publicId) : ApiResponses.NotFound(context, "The post was not found.");
        }

        var row = await db.Documents.AsNoTracking()
            .Where(d => d.TenantId == tenant.TenantId && d.PublicId == publicId && d.Culture == chosen)
            .Select(d => new
            {
                d.Version,
                d.Revision,
                Data = view == View.Json ? d.Data : null,
                Markup = view == View.Html ? d.Html : view == View.Amp ? d.Amp : view == View.Blocks ? d.Blocks : null
            })
            .FirstOrDefaultAsync(ct);
        if (row is null) return ApiResponses.NotFound(context, "The post was not found.");
        if (view != View.Json && row.Markup is null) return ApiResponses.NotFound(context, "The post has no such view.");

        var etag = ApiResponses.DocumentETag(publicId, chosen, row.Version, row.Revision);
        return ApiResponses.Cacheable(context, etag, [SurrogateKeys.Post(publicId)], () =>
        {
            context.Response.Headers.ContentLanguage = chosen;
            if (view == View.Json)
                return Results.Json(IngestProcessor.Deserialize(row.Data!), ApiResponses.Json);
            if (view == View.Blocks)
                return Results.Text(row.Markup, "application/json", Encoding.UTF8);
            // The fragment is for the site to place in its page; opened here by a browser it must run nothing.
            if (view == View.Html) context.Response.Headers.ContentSecurityPolicy = "sandbox; script-src 'none'";
            return Results.Text(row.Markup, "text/html", Encoding.UTF8);
        });
    }

    /// <summary>The cultures to try, best first: the one asked for, or the browser's and then the site's.</summary>
    internal static IEnumerable<string> Wanted(HttpContext context, string? culture)
    {
        if (culture is not null) return [culture];
        var preferred = Cultures.Preferred(context.Request);
        return context.Tenant().Site is { } site ? preferred.Append(site.Settings.DefaultCulture) : preferred;
    }

    private sealed record Resolution(string PublicId, string Culture);
}
