using System.Net;
using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using soft.square.net.Readers.Contracts;

namespace soft.square.net.Readers.Search;

/// <summary>What the index keeps of one post in one culture: text to match and fields to filter, facet and rank.</summary>
public sealed record SearchDocument(
    [property: JsonPropertyName("docId")] string DocId,
    [property: JsonPropertyName("publicId")] string PublicId,
    [property: JsonPropertyName("culture")] string Culture,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("sectionId")] string? SectionId,
    [property: JsonPropertyName("sectionName")] string? SectionName,
    [property: JsonPropertyName("categoryIds")] IReadOnlyList<string> CategoryIds,
    [property: JsonPropertyName("authorIds")] IReadOnlyList<string> AuthorIds,
    [property: JsonPropertyName("conceptIds")] IReadOnlyList<int> ConceptIds,
    [property: JsonPropertyName("archived")] bool Archived,
    [property: JsonPropertyName("publishedAt")] DateTimeOffset PublishedAt,
    [property: JsonPropertyName("version")] long Version,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("summary")] string? Summary,
    [property: JsonPropertyName("keywords")] IReadOnlyList<string> Keywords,
    [property: JsonPropertyName("body")] string Body)
{
    /// <summary>Body text kept in the index; the rest of a long post adds little to ranking.</summary>
    public const int MaxBody = 30_000;

    /// <param name="culture">The read model's culture key (lowercase).</param>
    /// <param name="html">The rendered body, made plain text here.</param>
    public static SearchDocument From(ReaderDocument document, string culture, string? html) => new(
        SearchIndex.DocumentId(document.PublicId, culture),
        document.PublicId,
        culture,
        document.Kind,
        document.Section?.Id,
        document.Section?.Name,
        document.Categories.Select(c => c.Id).ToList(),
        document.Authors.Select(a => a.Id).ToList(),
        document.Keywords.Select(k => k.ConceptId).Distinct().ToList(),
        document.Archived,
        document.PublishedAt,
        document.Version,
        document.Title,
        document.Summary,
        document.Keywords.Select(k => k.Label).Where(l => l.Length > 0).ToList(),
        PlainText(html, MaxBody));

    private static readonly Regex Dropped = new(@"<(script|style|template|noscript|svg|math)\b[^>]*>.*?</\1\s*>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex Tag = new(@"<[^>]*>", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex Space = new(@"\s+", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    /// <summary>The words of an HTML body: no markup, scripts or styles, entities decoded, spaces collapsed.</summary>
    public static string PlainText(string? html, int max)
    {
        if (string.IsNullOrWhiteSpace(html)) return "";
        var text = Dropped.Replace(html, " ");
        text = Tag.Replace(text, " ");
        text = Space.Replace(WebUtility.HtmlDecode(text), " ").Trim();
        if (text.Length <= max) return text;
        var cut = text.LastIndexOf(' ', max);
        return text[..(cut > max / 2 ? cut : max)];
    }
}
