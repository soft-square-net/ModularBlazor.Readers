using System.Text.Json;
using System.Text.RegularExpressions;
using soft.square.net.Readers.Api.Formats;
using soft.square.net.Readers.Api.Reading;
using soft.square.net.Readers.Contracts;

namespace soft.square.net.Readers.Api.Ingest;

/// <summary>An event that can never be applied: it goes to the dead-letter queue at once.</summary>
public sealed class InvalidEventException(string message) : Exception(message);

/// <summary>
/// Checks and tidies the data of an incoming event. Ids end up in headers and cache tags, and permalinks in
/// <c>Location</c>, so both are held to a safe form.
/// </summary>
internal static partial class EventRules
{
    public static T Read<T>(IntegrationEnvelope envelope) where T : class
    {
        try
        {
            return envelope.Data.Deserialize<T>(IntegrationEnvelope.JsonOptions)
                   ?? throw new InvalidEventException("The event has no data.");
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            throw new InvalidEventException($"The event data cannot be read: {e.Message}");
        }
    }

    public static void CheckEnvelope(IntegrationEnvelope envelope)
    {
        Require(envelope.Id != Guid.Empty, "The envelope has no id.");
        Require(IsId(envelope.TenantId), "The envelope has no usable tenantId.");
        Require(!string.IsNullOrWhiteSpace(envelope.Type), "The envelope has no type.");
        Require(envelope.Data.ValueKind == JsonValueKind.Object, "The envelope's data is not an object.");
    }

    /// <summary>The upsert with missing lists made empty, and what cannot be used dropped.</summary>
    public static DocumentUpserted Checked(DocumentUpserted d)
    {
        Require(IsPublicId(d.PublicId), "publicId is missing or not usable.");
        Require(Cultures.IsValid(d.Culture), "culture is missing or not a culture tag.");
        Require(d.Version > 0, "version must be positive.");
        Require(!string.IsNullOrWhiteSpace(d.Title), "title is missing.");
        Require(PathKeys.Of(d.Permalink) is not null, "permalink must be a path of the site.");
        Require(d.PublishedAt != default, "publishedAt is missing.");
        Require(d.Section is null || IsId(d.Section.Id), "section.id is not usable.");
        var categories = Clean(d.Categories);
        var keywords = Clean(d.Keywords);
        var authors = Clean(d.Authors);
        Require(categories.All(c => IsId(c.Id)) && authors.All(a => IsId(a.Id)), "A category or author id is not usable.");
        if (d.Views?.Blocks is { } blocks)
        {
            Require(blocks.ValueKind is JsonValueKind.Object or JsonValueKind.Null or JsonValueKind.Undefined,
                "views.blocks must be an object.");
            Require(blocks.ValueKind != JsonValueKind.Object || blocks.GetRawText().Length <= MaxBlocksLength,
                "views.blocks is too large.");
        }
        Require(d.ReadingMinutes is null or >= 0 and <= 1000, "readingMinutes is out of range.");

        return d with
        {
            PublishedAt = d.PublishedAt.ToUniversalTime(),
            UpdatedAt = (d.UpdatedAt == default ? d.PublishedAt : d.UpdatedAt).ToUniversalTime(),
            Languages = Clean(d.Languages),
            Categories = categories,
            Keywords = keywords,
            Authors = authors,
            // A withdrawn file is never given an address, whatever the event carries.
            Media = Clean(d.Media).Select(m => m.Withdrawn is not null
                ? m with { Url = null, Alt = null, Sizes = [] }
                : m with
                {
                    Sizes = Clean(m.Sizes).Where(z => z.Width > 0 && z.Height > 0 && IsWebUrl(z.Url)).OrderBy(z => z.Width).ToList()
                }).ToList(),
            RedirectsFrom = Clean(d.RedirectsFrom),
            ArchivedAt = d.Archived ? (d.ArchivedAt ?? d.UpdatedAt).ToUniversalTime() : null
        };
    }

    public static DocumentRemoved Checked(DocumentRemoved d)
    {
        Require(IsPublicId(d.PublicId), "publicId is missing or not usable.");
        Require(d.Culture is null || Cultures.IsValid(d.Culture), "culture is not a culture tag.");
        Require(d.Version > 0, "version must be positive.");
        return d with { Reason = string.IsNullOrWhiteSpace(d.Reason) ? DocumentRemoved.Unpublished : d.Reason };
    }

    public static TaxonomyChanged Checked(TaxonomyChanged t)
    {
        Require(t.Kind is TaxonomyChanged.Section or TaxonomyChanged.Category or TaxonomyChanged.Keyword or TaxonomyChanged.Author,
            "kind must be section, category, keyword or author.");
        Require(IsId(t.Id), "id is missing or not usable.");
        var names = (t.Names ?? new Dictionary<string, string>())
            .Where(n => Cultures.IsValid(n.Key) && !string.IsNullOrWhiteSpace(n.Value))
            .GroupBy(n => Cultures.Key(n.Key))
            .ToDictionary(g => g.Key, g => g.First().Value);
        Require(names.Count > 0, "names is empty.");
        return t with { Names = names };
    }

    /// <summary>The record with names, texts and links cleaned; what is not a web address is dropped, not the event.</summary>
    public static AuthorChanged Checked(AuthorChanged a)
    {
        Require(IsId(a.Key), "key is missing or not usable.");
        var ids = Clean(a.Ids).Where(IsId).Distinct(StringComparer.Ordinal).Take(MaxAuthorIds).ToList();
        if (a.Removed) return new AuthorChanged(a.Key, ids, new Dictionary<string, string>(), Removed: true);
        var names = CleanNames(a.Names);
        Require(names.Count > 0, "names is empty.");
        Require(ids.Count > 0, "ids is empty.");
        return a with
        {
            Ids = ids,
            Names = names,
            Bios = CleanNames(a.Bios),
            PhotoUrl = IsWebUrl(a.PhotoUrl) ? a.PhotoUrl : null,
            Links = Clean(a.Links).Where(l => !string.IsNullOrWhiteSpace(l.Label) && IsLink(l.Url)).Take(MaxAuthorLinks).ToList(),
            Slug = string.IsNullOrWhiteSpace(a.Slug) ? null : a.Slug.Trim()
        };
    }

    /// <summary>An address a reader may be sent to: http or https, nothing that runs.</summary>
    private static bool IsLink(string? url) =>
        url is { Length: <= 2048 } && Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp);

    public static SiteSettingsChanged Checked(SiteSettingsChanged s)
    {
        Require(Cultures.IsValid(s.DefaultCulture), "defaultCulture is missing or not a culture tag.");
        var hosts = Clean(s.Hosts)
            .Select(h => h.Trim().TrimEnd('.').ToLowerInvariant())
            .Where(h => h.Length is > 0 and <= 253 && Uri.CheckHostName(h) != UriHostNameType.Unknown)
            .Distinct()
            .ToList();
        var cultures = Clean(s.Cultures).Append(s.DefaultCulture)
            .Where(Cultures.IsValid).Select(Cultures.Key).Distinct().ToList();
        var branding = s.Branding is { } b
            ? new SiteBranding(
                IsWebUrl(b.LogoUrl) ? b.LogoUrl : null,
                IsColor(b.PrimaryColor) ? b.PrimaryColor!.ToUpperInvariant() : null,
                IsColor(b.AccentColor) ? b.AccentColor!.ToUpperInvariant() : null)
            : null;
        var navigation = Clean(s.Navigation)
            .Where(n => n.Kind is SiteNavItem.Section or SiteNavItem.Category && IsId(n.Id))
            .Select(n => n with { Names = CleanNames(n.Names) })
            .DistinctBy(n => (n.Kind, n.Id))
            .Take(MaxNavigation)
            .ToList();
        return s with
        {
            Hosts = hosts,
            Cultures = cultures,
            DefaultCulture = Cultures.Key(s.DefaultCulture),
            Name = s.Name ?? new Dictionary<string, string>(),
            Branding = branding,
            Navigation = navigation,
            Formats = s.Formats is null ? null : Checked(s.Formats)
        };
    }

    public static BreakingNews Checked(BreakingNews n)
    {
        Require(IsPublicId(n.PublicId), "publicId is missing or not usable.");
        Require(Cultures.IsValid(n.Culture), "culture is missing or not a culture tag.");
        Require(!string.IsNullOrWhiteSpace(n.Title), "title is missing.");
        Require(IsWebUrl(n.Url), "url must be an https address.");
        Require(n.SentAt != default, "sentAt is missing.");
        return n with { Title = ShortTitle(n.Title), SentAt = n.SentAt.ToUniversalTime() };
    }

    /// <summary>Live messages stay small; a cut never splits a surrogate pair.</summary>
    public static string ShortTitle(string title)
    {
        title = title.Trim();
        return title.Length <= MaxTitleLength
            ? title
            : title[..(char.IsHighSurrogate(title[MaxTitleLength - 1]) ? MaxTitleLength - 1 : MaxTitleLength)];
    }

    /// <summary>A known mode; the exploration share within 0 to 50 percent; only well-formed format keys.</summary>
    public static SiteFormats Checked(SiteFormats f)
    {
        var consent = (f.Consent ?? "").Trim().ToLowerInvariant();
        Require(SiteFormats.Modes.Contains(consent), "formats.consent is not off, contextual, personalized or measure.");
        var allowed = Clean(f.Allowed).Select(k => k.Trim()).Where(FormatKeys.IsKey).Distinct(StringComparer.Ordinal)
            .Take(FormatKeys.MaxAllowed).ToList();
        return new SiteFormats(consent, Math.Clamp(f.Exploration, 0, FormatKeys.MaxExploration), allowed);
    }

    /// <summary>The concepts with usable labels; empty label lists dropped, each label trimmed and capped.</summary>
    public static ConceptsChanged Checked(ConceptsChanged c)
    {
        var concepts = Clean(c.Concepts);
        Require(concepts.Count is > 0 and <= MaxConceptsPerEvent, $"concepts must hold 1 to {MaxConceptsPerEvent} items.");
        Require(concepts.All(x => x.Id > 0), "A concept id must be positive.");
        return new ConceptsChanged(concepts
            .GroupBy(x => x.Id).Select(g => g.Last())
            .Select(x => x with
            {
                Labels = (x.Labels ?? new Dictionary<string, ConceptLabels>())
                    .Where(l => Cultures.IsValid(l.Key) && l.Value is not null)
                    .GroupBy(l => Cultures.Key(l.Key))
                    .ToDictionary(g => g.Key, g => new ConceptLabels(
                        Labels(g.First().Value.Preferred), Labels(g.First().Value.Alternate), Labels(g.First().Value.Hidden))),
                Related = Clean(x.Related).Where(r => r > 0 && r != x.Id).Distinct().Take(MaxRelated).ToList()
            })
            .ToList());

        static List<string> Labels(IReadOnlyList<string>? labels) => Clean(labels)
            .Select(l => l.Trim()).Where(l => l.Length is > 0 and <= MaxLabelLength).Distinct().Take(MaxLabels).ToList();
    }

    private static Dictionary<string, string> CleanNames(IReadOnlyDictionary<string, string>? names) =>
        (names ?? new Dictionary<string, string>())
        .Where(n => Cultures.IsValid(n.Key) && !string.IsNullOrWhiteSpace(n.Value))
        .GroupBy(n => Cultures.Key(n.Key))
        .ToDictionary(g => g.Key, g => g.First().Value.Trim());

    /// <summary>An absolute https URL (http only for localhost, as in playgrounds).</summary>
    public static bool IsWebUrl(string? url) =>
        url is { Length: <= 2048 } && Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback));

    private static bool IsColor(string? color) => color is not null && ColorText().IsMatch(color);

    public const int MaxBlocksLength = 2 * 1024 * 1024;
    public const int MaxNavigation = 50;
    public const int MaxTitleLength = 300;
    public const int MaxConceptsPerEvent = 500;
    public const int MaxLabels = 50;
    public const int MaxLabelLength = 200;
    public const int MaxRelated = 50;
    public const int MaxAuthorIds = 50;
    public const int MaxAuthorLinks = 20;

    [GeneratedRegex("^#[0-9A-Fa-f]{6}\\z")]
    private static partial Regex ColorText();

    private static List<T> Clean<T>(IReadOnlyList<T>? items) => items?.Where(i => i is not null).ToList() ?? [];

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidEventException(message);
    }

    public static bool IsPublicId(string? id) => id is not null && PublicIdText().IsMatch(id);

    /// <summary>Printable ASCII without spaces or commas.</summary>
    public static bool IsId(string? id) => id is not null && IdText().IsMatch(id);

    [GeneratedRegex("^[A-Za-z0-9_.-]{1,64}\\z")]
    private static partial Regex PublicIdText();

    [GeneratedRegex(@"^[\x21-\x2B\x2D-\x7E]{1,128}\z")]
    private static partial Regex IdText();
}
