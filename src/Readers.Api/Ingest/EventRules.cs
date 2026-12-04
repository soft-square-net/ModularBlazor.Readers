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

        return d with
        {
            PublishedAt = d.PublishedAt.ToUniversalTime(),
            UpdatedAt = (d.UpdatedAt == default ? d.PublishedAt : d.UpdatedAt).ToUniversalTime(),
            Languages = Clean(d.Languages),
            Categories = categories,
            Keywords = keywords,
            Authors = authors,
            Media = Clean(d.Media),
            RedirectsFrom = Clean(d.RedirectsFrom)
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
        return s with
        {
            Hosts = hosts,
            Cultures = cultures,
            DefaultCulture = Cultures.Key(s.DefaultCulture),
            Name = s.Name ?? new Dictionary<string, string>(),
            Formats = s.Formats is null ? null : Checked(s.Formats)
        };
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
