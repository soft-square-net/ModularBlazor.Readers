namespace soft.square.net.Readers.Api.Data;

/// <summary>A published post in one culture. Only live documents have a row.</summary>
public sealed class DocumentRow
{
    public required string TenantId { get; set; }
    public required string PublicId { get; set; }
    /// <summary>Lowercase.</summary>
    public required string Culture { get; set; }
    public long Version { get; set; }
    /// <summary>Counts the changes made here without a new version (a taxonomy rename); part of the ETag.</summary>
    public int Revision { get; set; }
    public required string Title { get; set; }
    public required string Permalink { get; set; }
    public string? SectionId { get; set; }
    public DateTimeOffset PublishedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    /// <summary>The <c>ReaderDocument</c> JSON.</summary>
    public required string Data { get; set; }
    public string? Html { get; set; }
    public string? Amp { get; set; }
    /// <summary>The body as structured blocks for apps (JSON), when the exporter sent them.</summary>
    public string? Blocks { get; set; }
    /// <summary>Public but frozen; listed and searched in the Archive scope.</summary>
    public bool Archived { get; set; }
}

/// <summary>What a live document is listed under.</summary>
public sealed class DocumentTagRow
{
    public const string Category = "category";
    public const string Keyword = "keyword";
    public const string Author = "author";

    public required string TenantId { get; set; }
    public required string PublicId { get; set; }
    public required string Culture { get; set; }
    public required string Kind { get; set; }
    public required string RefId { get; set; }
}

/// <summary>
/// A removal, kept for good: an upsert that is not newer than it is stale, and the post's addresses answer 410. Nothing
/// of the document itself is kept.
/// </summary>
public sealed class RemovalRow
{
    public const string AllCultures = "*";

    public required string TenantId { get; set; }
    public required string PublicId { get; set; }
    public required string Culture { get; set; }
    public long Version { get; set; }
    public bool Gone { get; set; }
    public required string Reason { get; set; }
    public DateTimeOffset RemovedAt { get; set; }
}

/// <summary>An address a document has or had.</summary>
public sealed class AddressRow
{
    public required string TenantId { get; set; }
    public required string PathKey { get; set; }
    public required string PublicId { get; set; }
    public required string Culture { get; set; }
    /// <summary>The document's current permalink; otherwise it redirects there.</summary>
    public bool IsCurrent { get; set; }
    public DateTimeOffset ChangedAt { get; set; }
}

public sealed class InboxRow
{
    public Guid Id { get; set; }
    public required string TenantId { get; set; }
    public required string Type { get; set; }
    public DateTimeOffset ReceivedAt { get; set; }
}

public sealed class SiteRow
{
    public required string TenantId { get; set; }
    /// <summary>The <c>SiteSettingsChanged</c> JSON.</summary>
    public required string Settings { get; set; }
    public DateTimeOffset OccurredAt { get; set; }
}

public sealed class SiteHostRow
{
    public required string Host { get; set; }
    public required string TenantId { get; set; }
}

/// <summary>The latest names of a section, category, keyword or author, for upserts built before the rename.</summary>
public sealed class LabelRow
{
    public required string TenantId { get; set; }
    public required string Kind { get; set; }
    public required string RefId { get; set; }
    /// <summary>JSON object: culture to name.</summary>
    public required string Names { get; set; }
    public DateTimeOffset OccurredAt { get; set; }
}

/// <summary>
/// An author's public record (newest envelope wins). A withdrawn one keeps its row, empty, so an older event does not bring
/// it back.
/// </summary>
public sealed class AuthorRow
{
    public required string TenantId { get; set; }
    public required string Key { get; set; }
    /// <summary>The ids documents name the author by; empty when withdrawn.</summary>
    public required string[] Ids { get; set; }
    /// <summary>The <c>AuthorChanged</c> JSON; an empty object when withdrawn.</summary>
    public required string Data { get; set; }
    public DateTimeOffset OccurredAt { get; set; }
}

/// <summary>A cache purge still to run, written with the change that needs it.</summary>
public sealed class PendingPurgeRow
{
    public long Id { get; set; }
    public required string TenantId { get; set; }
    public required string[] Keys { get; set; }
    public DateTimeOffset DueAt { get; set; }
    public int Attempts { get; set; }
}

/// <summary>A live message still to send, committed with the event that made it.</summary>
public sealed class LiveQueueRow
{
    public long Id { get; set; }
    public required string TenantId { get; set; }
    /// <summary>The <c>LivePush</c> JSON.</summary>
    public required string Data { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset DueAt { get; set; }
    public int Attempts { get; set; }
}

/// <summary>
/// Consented, anonymous reading counts of one format (formatter F3): per tenant, UTC day, post kind, primary category,
/// device class and format. Nothing names a reader, a post or an address.
/// </summary>
public sealed class FormatStatRow
{
    public required string TenantId { get; set; }
    public DateOnly Day { get; set; }
    public required string Kind { get; set; }
    /// <summary>The post's primary category id, or empty.</summary>
    public required string Category { get; set; }
    /// <summary><c>mobile</c>, <c>tablet</c> or <c>desktop</c>.</summary>
    public required string Device { get; set; }
    public required string Format { get; set; }
    public long Impressions { get; set; }
    /// <summary>Views that reached 75 percent of the post.</summary>
    public long Completions { get; set; }
    /// <summary>Views by the depth they reached: under 25, 50, 75 and 100 percent, and the end.</summary>
    public long Depth0 { get; set; }
    public long Depth1 { get; set; }
    public long Depth2 { get; set; }
    public long Depth3 { get; set; }
    public long Depth4 { get; set; }
}

/// <summary>A Keywords concept's labels, for search expansion. Newest envelope wins.</summary>
public sealed class ConceptRow
{
    public required string TenantId { get; set; }
    public int ConceptId { get; set; }
    /// <summary>JSON object: culture to <c>ConceptLabels</c>.</summary>
    public required string Labels { get; set; }
    /// <summary>JSON array of related concept ids.</summary>
    public required string Related { get; set; }
    public bool Retired { get; set; }
    public DateTimeOffset OccurredAt { get; set; }
}

/// <summary>A post whose search documents must be written again (all its cultures), committed with the change.</summary>
public sealed class SearchQueueRow
{
    public long Id { get; set; }
    public required string TenantId { get; set; }
    public required string PublicId { get; set; }
    public DateTimeOffset DueAt { get; set; }
    public int Attempts { get; set; }
}
