namespace soft.square.net.Readers.Api.Caching;

/// <summary>
/// The keys responses are tagged with. In the <c>Surrogate-Key</c> header they are as here; output-cache tags add the
/// tenant, so one tenant's change never evicts another's entries.
/// </summary>
public static class SurrogateKeys
{
    public const string Home = "home";
    public const string Sitemap = "sitemap";
    /// <summary>On every response; purging it purges the tenant.</summary>
    public const string Site = "site";

    public static string Post(string publicId) => $"post:{publicId}";
    public static string Section(string id) => $"section:{id}";
    public static string Topic(string conceptId) => $"topic:{conceptId}";
    public static string Author(string id) => $"author:{id}";

    public static string CacheTag(string tenantId, string key) => key == Site ? $"t:{tenantId}" : $"t:{tenantId}:{key}";
}
