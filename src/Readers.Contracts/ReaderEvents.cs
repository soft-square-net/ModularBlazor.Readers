using System.Text.Json;

namespace soft.square.net.Readers.Contracts;

/// <summary>The <c>readers.*</c> events that cross from on-prem to the cloud.</summary>
public static class ReaderEventTypes
{
    public const string Source = "readers";

    public const string DocumentUpserted = "readers.document-upserted.v1";
    public const string DocumentRemoved = "readers.document-removed.v1";
    public const string TaxonomyChanged = "readers.taxonomy-changed.v1";
    public const string SiteSettingsChanged = "readers.site-settings-changed.v1";
    /// <summary>Used from phase R3; R1 accepts and ignores it.</summary>
    public const string Breaking = "readers.breaking.v1";

    public const string SiteSubject = "site";
    public static string PostSubject(string publicId) => $"post:{publicId}";
    public static string BreakingSubject(string id) => $"breaking:{id}";
}

/// <summary>
/// One published post in one culture, without its rendered views: what <c>GET /v1/posts/{publicId}</c> serves.
/// <see cref="Version"/> is assigned by the exporter and strictly increases per post, across its cultures and removals
/// (about Unix milliseconds); it is not Content's post version.
/// </summary>
public record ReaderDocument
{
    public string PublicId { get; init; } = "";
    public int PostId { get; init; }
    public string Culture { get; init; } = "";
    public long Version { get; init; }
    public string Kind { get; init; } = "";
    public string Permalink { get; init; } = "";
    public string? Slug { get; init; }
    public string? Prefix { get; init; }
    public string Title { get; init; } = "";
    public string? Summary { get; init; }
    public DateTimeOffset PublishedAt { get; init; }
    public DateTimeOffset UpdatedAt { get; init; }
    /// <summary>The cultures of the post, as the exporter saw them.</summary>
    public IReadOnlyList<string> Languages { get; init; } = [];
    public ReaderRef? Section { get; init; }
    public IReadOnlyList<ReaderCategory> Categories { get; init; } = [];
    public IReadOnlyList<ReaderKeyword> Keywords { get; init; } = [];
    /// <summary>Display names only, never user ids or emails.</summary>
    public IReadOnlyList<ReaderRef> Authors { get; init; } = [];
    public IReadOnlyList<ReaderMedia> Media { get; init; } = [];
    /// <summary>Content's published PostDocument JSON for this culture; opaque here.</summary>
    public JsonElement? Document { get; init; }
    public ReaderSeo? Seo { get; init; }
    /// <summary>Earlier addresses of this post in this culture; they answer 301.</summary>
    public IReadOnlyList<string> RedirectsFrom { get; init; } = [];
}

/// <summary>Data of <c>readers.document-upserted.v1</c>.</summary>
public sealed record DocumentUpserted : ReaderDocument
{
    public ReaderViews? Views { get; init; }
}

public sealed record ReaderRef(string Id, string Name);

public sealed record ReaderCategory(string Id, string Name, bool Primary);

public sealed record ReaderKeyword(int ConceptId, string Label);

public sealed record ReaderMedia(string Id, string Url, string? Alt, int? Width, int? Height, string? Role)
{
    public const string LeadRole = "lead";
}

/// <summary>ContentDesigner's rendered views; null (or a null member) when there is none.</summary>
public sealed record ReaderViews(string? Html, string? Amp);

public sealed record ReaderSeo(string? Description, string? Canonical, JsonElement? JsonLd);

/// <summary>
/// Data of <c>readers.document-removed.v1</c>. <see cref="Culture"/> null removes every culture. With <see cref="Gone"/>
/// the API answers 410, otherwise 404.
/// </summary>
public sealed record DocumentRemoved(string PublicId, string? Culture, long Version, string Reason, bool Gone = true)
{
    public const string Unpublished = "unpublished";
    public const string Takedown = "takedown";
    public const string Deleted = "deleted";
}

/// <summary>Data of <c>readers.taxonomy-changed.v1</c>: new display names by culture.</summary>
public sealed record TaxonomyChanged(string Kind, string Id, IReadOnlyDictionary<string, string> Names)
{
    public const string Section = "section";
    public const string Category = "category";
    public const string Keyword = "keyword";
    public const string Author = "author";
}

/// <summary>
/// Data of <c>readers.site-settings-changed.v1</c>. Secrets never travel in it. <see cref="Formats"/> (formatter F3) is
/// optional: without it the site is <see cref="SiteFormats.Contextual"/>.
/// </summary>
public sealed record SiteSettingsChanged(
    IReadOnlyList<string> Hosts,
    string DefaultCulture,
    IReadOnlyList<string> Cultures,
    IReadOnlyDictionary<string, string>? Name,
    SiteCdn? Cdn,
    SiteFormats? Formats = null);

public sealed record SiteCdn(string PurgeKind);

/// <summary>
/// How the site chooses a post's format for a reader (formatter F3). <see cref="Consent"/>: <c>off</c>,
/// <c>contextual</c> (device, language and the post only; nothing stored or sent), <c>personalized</c> (a profile kept
/// in the reader's browser after consent) or <c>measure</c> (also anonymous counts sent here, after consent).
/// <see cref="Exploration"/>: the percent of consented readers shown another allowed format. <see cref="Allowed"/>: the
/// format keys (<c>full</c>, <c>full-{name}</c>) the site may show.
/// </summary>
public sealed record SiteFormats(string Consent, int Exploration, IReadOnlyList<string>? Allowed)
{
    public const string Off = "off";
    public const string Contextual = "contextual";
    public const string Personalized = "personalized";
    public const string Measure = "measure";

    public static IReadOnlyList<string> Modes { get; } = [Off, Contextual, Personalized, Measure];
}

/// <summary>Data of <c>readers.breaking.v1</c> (phase R3).</summary>
public sealed record BreakingNews(string Id, string PublicId, string Culture, string Title, string Url, DateTimeOffset SentAt, string SentBy);
