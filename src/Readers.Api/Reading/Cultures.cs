using System.Text.RegularExpressions;

namespace soft.square.net.Readers.Api.Reading;

/// <summary>Culture tags are compared lowercase.</summary>
public static partial class Cultures
{
    private const int MaxPreferred = 5;

    public static bool IsValid(string? culture) => culture is { Length: <= 35 } && Tag().IsMatch(culture);

    public static string Key(string culture) => culture.ToLowerInvariant();

    /// <summary>A culture and its parents: ar-eg, then ar.</summary>
    public static IEnumerable<string> Chain(string culture)
    {
        for (var c = Key(culture); c.Length > 0; c = c.LastIndexOf('-') is var dash and > 0 ? c[..dash] : "")
            yield return c;
    }

    /// <summary>The valid tags of <c>Accept-Language</c>, best first (at most five).</summary>
    public static IReadOnlyList<string> Preferred(HttpRequest request) =>
        request.GetTypedHeaders().AcceptLanguage
            .Where(v => (v.Quality ?? 1) > 0)
            .OrderByDescending(v => v.Quality ?? 1)
            .Select(v => v.Value.ToString())
            .Where(IsValid)
            .Select(Key)
            .Distinct()
            .Take(MaxPreferred)
            .ToList();

    /// <summary>The first of the wanted cultures (or their parents) that is available.</summary>
    public static string? Match(IEnumerable<string> wanted, IReadOnlyCollection<string> available) =>
        wanted.SelectMany(Chain).FirstOrDefault(available.Contains);

    [GeneratedRegex("^[A-Za-z]{2,3}(-[A-Za-z0-9]{2,8})*\\z")]
    private static partial Regex Tag();
}
