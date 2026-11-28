using System.Globalization;
using System.Text;
using System.Xml;
using Microsoft.EntityFrameworkCore;
using soft.square.net.Readers.Api.Caching;
using soft.square.net.Readers.Api.Data;
using soft.square.net.Readers.Api.Tenancy;

namespace soft.square.net.Readers.Api.Reading;

/// <summary>The sitemap and the news sitemap, with addresses on the site's first host.</summary>
internal static class SitemapEndpoints
{
    /// <summary>The most a sitemap may hold; the newest are kept.</summary>
    private const int MaxUrls = 50_000;
    private const int MaxNewsUrls = 1_000;
    private static readonly TimeSpan NewsAge = TimeSpan.FromHours(48);

    private const string SitemapNs = "http://www.sitemaps.org/schemas/sitemap/0.9";
    private const string NewsNs = "http://www.google.com/schemas/sitemap-news/0.9";

    private sealed record Entry(string Culture, string Permalink, string Title, DateTimeOffset PublishedAt, DateTimeOffset UpdatedAt);

    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/sitemap.xml", (HttpContext context, ReadersDbContext db, CancellationToken ct) =>
            SitemapAsync(context, db, news: false, null, ct)).WithName("Readers_Sitemap");
        api.MapGet("/news-sitemap.xml", (HttpContext context, ReadersDbContext db, TimeProvider time, CancellationToken ct) =>
            SitemapAsync(context, db, news: true, time.GetUtcNow() - NewsAge, ct)).WithName("Readers_NewsSitemap");
    }

    private static async Task<IResult> SitemapAsync(
        HttpContext context, ReadersDbContext db, bool news, DateTimeOffset? since, CancellationToken ct)
    {
        var tenant = context.Tenant();
        if (tenant.Site is not { Settings.Hosts: [var host, ..] } site)
            return ApiResponses.NotFound(context, "The site has no host yet.");

        var query = db.Documents.AsNoTracking().Where(d => d.TenantId == tenant.TenantId);
        if (since is { } after) query = query.Where(d => d.PublishedAt >= after);
        var entries = await query
            .OrderByDescending(d => d.PublishedAt).ThenBy(d => d.PublicId).ThenBy(d => d.Culture)
            .Take(news ? MaxNewsUrls : MaxUrls)
            .Select(d => new Entry(d.Culture, d.Permalink, d.Title, d.PublishedAt, d.UpdatedAt))
            .ToListAsync(ct);

        var xml = Write(entries, "https://" + host, news ? culture => SiteName(site, culture, host) : null);
        return ApiResponses.Cacheable(context, ApiResponses.HashETag(xml), [SurrogateKeys.Sitemap],
            () => Results.Bytes(xml, "application/xml; charset=utf-8"));
    }

    private static string SiteName(Site site, string culture, string fallback)
    {
        var names = (site.Settings.Name ?? new Dictionary<string, string>())
            .ToDictionary(n => n.Key.ToLowerInvariant(), n => n.Value);
        var match = Cultures.Match([culture, site.Settings.DefaultCulture], names.Keys);
        return match is null ? fallback : names[match];
    }

    private static byte[] Write(IReadOnlyList<Entry> entries, string origin, Func<string, string>? publication)
    {
        using var buffer = new MemoryStream();
        using (var writer = XmlWriter.Create(buffer, new XmlWriterSettings { Encoding = new UTF8Encoding(false) }))
        {
            writer.WriteStartElement("urlset", SitemapNs);
            if (publication is not null) writer.WriteAttributeString("xmlns", "news", null, NewsNs);
            foreach (var entry in entries)
            {
                writer.WriteStartElement("url", SitemapNs);
                writer.WriteElementString("loc", SitemapNs, origin + PathKeys.Encode(entry.Permalink));
                if (publication is null)
                {
                    writer.WriteElementString("lastmod", SitemapNs, Date(entry.UpdatedAt));
                }
                else
                {
                    writer.WriteStartElement("news", "news", NewsNs);
                    writer.WriteStartElement("news", "publication", NewsNs);
                    writer.WriteElementString("news", "name", NewsNs, Clean(publication(entry.Culture)));
                    writer.WriteElementString("news", "language", NewsNs, entry.Culture.Split('-')[0]);
                    writer.WriteEndElement();
                    writer.WriteElementString("news", "publication_date", NewsNs, Date(entry.PublishedAt));
                    writer.WriteElementString("news", "title", NewsNs, Clean(entry.Title));
                    writer.WriteEndElement();
                }
                writer.WriteEndElement();
            }
            writer.WriteEndElement();
        }
        return buffer.ToArray();
    }

    private static string Date(DateTimeOffset date) => date.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    /// <summary>Without the characters XML cannot hold.</summary>
    private static string Clean(string text) =>
        string.Concat(text.Where(c => XmlConvert.IsXmlChar(c) || char.IsSurrogate(c)));
}
