using System.Text.Json;
using System.Text.Json.Serialization;

namespace soft.square.net.Readers.Contracts;

/// <summary>The <c>readers.*</c> events that cross from on-prem to the cloud.</summary>
public static class ReaderEventTypes
{
    public const string Source = "readers";

    public const string DocumentUpserted = "readers.document-upserted.v1";
    public const string DocumentRemoved = "readers.document-removed.v1";
    public const string TaxonomyChanged = "readers.taxonomy-changed.v1";
    public const string SiteSettingsChanged = "readers.site-settings-changed.v1";
    /// <summary>"Send as breaking": the readers following breaking news are told at once.</summary>
    public const string Breaking = "readers.breaking.v1";
    /// <summary>The labels of Keywords concepts, for search (M0): synonyms and concept expansion.</summary>
    public const string ConceptsChanged = "readers.concepts-changed.v1";
    /// <summary>An author's public record: photo, biography and links, beside the names documents carry.</summary>
    public const string AuthorChanged = "readers.author-changed.v1";

    public const string SiteSubject = "site";
    public static string PostSubject(string publicId) => $"post:{publicId}";
    public static string BreakingSubject(string id) => $"breaking:{id}";
    public static string AuthorSubject(string key) => $"author:{key}";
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
    /// <summary>An archived post is public but frozen: it stays readable and searchable, in the Archive scope.</summary>
    public bool Archived { get; init; }
    public DateTimeOffset? ArchivedAt { get; init; }
    /// <summary>Estimated minutes to read the body in this culture; null when unknown.</summary>
    public int? ReadingMinutes { get; init; }
}

/// <summary>Data of <c>readers.document-upserted.v1</c>.</summary>
public sealed record DocumentUpserted : ReaderDocument
{
    public ReaderViews? Views { get; init; }
}

public sealed record ReaderRef(string Id, string Name);

public sealed record ReaderCategory(string Id, string Name, bool Primary);

public sealed record ReaderKeyword(int ConceptId, string Label);

/// <param name="Url">The file's public address; null when it was withdrawn.</param>
/// <param name="Sizes">Resized copies (Storage renditions), smallest first; null or empty when there are none.</param>
/// <param name="Withdrawn">
/// Set when the file was withdrawn: no address and no text; apps drop their cached copies of this id and show a
/// placeholder of the given size.
/// </param>
public sealed record ReaderMedia(
    string Id, string? Url, string? Alt, int? Width, int? Height, string? Role, IReadOnlyList<ReaderImageSize>? Sizes = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ReaderWithdrawn? Withdrawn = null)
{
    public const string LeadRole = "lead";
}

/// <summary>Why and when a file was withdrawn: <c>legal</c>, <c>rights</c> or <c>editorial</c>.</summary>
public sealed record ReaderWithdrawn(string Reason, DateTimeOffset At);

/// <summary>One rendition of an image: its own immutable URL.</summary>
public sealed record ReaderImageSize(int Width, int Height, string Url);

/// <summary>
/// The rendered views; null (or a null member) when there is none. <see cref="Blocks"/> is the post body as structured
/// blocks for native apps (<c>{"v":1,"blocks":[...]}</c>, see README "Blocks"); the cloud stores it as it comes.
/// </summary>
public sealed record ReaderViews(string? Html, string? Amp, JsonElement? Blocks = null);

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
/// Data of <c>readers.author-changed.v1</c>: an author's whole public record, or its withdrawal (<see cref="Removed"/>).
/// The newest envelope of a <see cref="Key"/> wins.
/// </summary>
/// <param name="Key">The record's own id; it stays when a name changes.</param>
/// <param name="Ids">The ids documents name the author by (<see cref="ReaderDocument.Authors"/>): one for each of their
/// names, as a byline is written in one language or another.</param>
/// <param name="Names">The name by culture.</param>
/// <param name="Bios">The biography by culture, plain text.</param>
/// <param name="PhotoUrl">A public https address.</param>
/// <param name="Slug">The author's address on the site (<c>/{language}/authors/{slug}</c>).</param>
public sealed record AuthorChanged(string Key, IReadOnlyList<string> Ids, IReadOnlyDictionary<string, string> Names,
    IReadOnlyDictionary<string, string>? Bios = null, string? PhotoUrl = null, IReadOnlyList<AuthorLink>? Links = null,
    string? Slug = null, bool Removed = false);

public sealed record AuthorLink(string Label, string Url);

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
    SiteBranding? Branding = null,
    IReadOnlyList<SiteNavItem>? Navigation = null,
    SiteFormats? Formats = null);

public sealed record SiteCdn(string PurgeKind);

/// <summary>What apps and frontends draw the site with. Colors are <c>#RRGGBB</c>; the logo an https URL.</summary>
public sealed record SiteBranding(string? LogoUrl, string? PrimaryColor, string? AccentColor);

/// <summary>One entry of the site's main navigation, in order: a section or a category, with its names by culture.</summary>
public sealed record SiteNavItem(string Kind, string Id, IReadOnlyDictionary<string, string> Names)
{
    public const string Section = "section";
    public const string Category = "category";
}

/// <summary>Data of <c>readers.concepts-changed.v1</c>: the current state of some concepts (a batch, newest wins).</summary>
public sealed record ConceptsChanged(IReadOnlyList<ReaderConcept> Concepts);

/// <summary>
/// One Keywords concept as search needs it: labels by culture, related concept ids, and whether it is retired (a retired
/// concept is dropped from search expansion; posts keep their tags).
/// </summary>
public sealed record ReaderConcept(int Id, IReadOnlyDictionary<string, ConceptLabels> Labels, IReadOnlyList<int>? Related, bool Retired = false);

/// <summary>Preferred names, synonyms (alternate) and search-only misspellings (hidden) in one culture.</summary>
public sealed record ConceptLabels(IReadOnlyList<string>? Preferred, IReadOnlyList<string>? Alternate, IReadOnlyList<string>? Hidden);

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

/// <summary>Data of <c>readers.breaking.v1</c>. <see cref="SentBy"/> is never passed on to readers.</summary>
public sealed record BreakingNews(string Id, string PublicId, string Culture, string Title, string Url, DateTimeOffset SentAt, string SentBy);
