using System.Text;

namespace soft.square.net.Readers.Api.Reading;

/// <summary>Site addresses (permalinks): how they are compared and written in <c>Location</c>.</summary>
public static class PathKeys
{
    /// <summary>The longest key; a longer one would not fit the index.</summary>
    public const int MaxLength = 900;

    /// <summary>
    /// The comparison key of a path: percent-decoded, NFC, lowercase, one leading slash, no trailing slash, query or
    /// fragment. Null when it is not a path of the site.
    /// </summary>
    public static string? Of(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var text = path.Trim();
        if (text.IndexOfAny(['?', '#']) is var end and >= 0) text = text[..end];
        text = Uri.UnescapeDataString(text);
        try { text = text.Normalize(NormalizationForm.FormC); }
        catch (ArgumentException) { return null; }
        if (!IsLocal(text)) return null;
        if (text.Length > 1) text = text.TrimEnd('/');
        if (text.Length == 0) text = "/";
        return text.Length > MaxLength ? null : text.ToLowerInvariant();
    }

    /// <summary>A path on the same site: never another host (<c>//host</c>), no backslashes or control characters.</summary>
    private static bool IsLocal(string path) =>
        path.StartsWith('/') && !path.StartsWith("//", StringComparison.Ordinal) && !path.Contains('\\') && !path.Any(char.IsControl);

    /// <summary>The path percent-encoded, for a header or a URL.</summary>
    public static string Encode(string permalink) => new PathString(Uri.UnescapeDataString(permalink)).ToUriComponent();
}
