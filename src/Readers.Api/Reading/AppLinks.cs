using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using soft.square.net.Readers.Api.Caching;
using soft.square.net.Readers.Api.Hosting;
using soft.square.net.Readers.Api.Tenancy;

namespace soft.square.net.Readers.Api.Reading;

/// <summary>
/// The files that let a site's links open in its app: Android's Digital Asset Links and Apple's app-site association,
/// at the root of each of the site's hosts, from <c>Readers:Apps:{tenant}</c>.
/// </summary>
public static partial class AppLinks
{
    public const string AssetLinksPath = "/.well-known/assetlinks.json";
    public const string AppleAssociationPath = "/.well-known/apple-app-site-association";

    /// <summary>
    /// Paths the apps leave to the browser: the API itself and the crawl files, as Readers and the site (Module.Site with
    /// Module.Seo) name them: sitemaps (<c>sitemap.xml</c>, <c>sitemap-*.xml</c>, <c>news-sitemap.xml</c>), feeds of every
    /// list (<c>{language}/…/feed.xml</c>, <c>atom.xml</c>; <c>*</c> spans folders), <c>robots.txt</c> and <c>llms.txt</c>.
    /// </summary>
    private static readonly string[] BrowserOnly =
        ["/v1/*", "/.well-known/*", "/sitemap*.xml", "/news-sitemap.xml", "/*/feed.xml", "/*/atom.xml", "/robots.txt", "/llms.txt"];

    internal static void Map(IEndpointRouteBuilder app)
    {
        app.MapGet(AssetLinksPath, AssetLinks).WithName("Readers_AssetLinks").CacheOutput(ReadersCachePolicy.Name);
        app.MapGet(AppleAssociationPath, AppleAssociation).WithName("Readers_AppleAppSiteAssociation")
            .CacheOutput(ReadersCachePolicy.Name);
    }

    public static bool IsAndroidPackage(string value) => AndroidPackage().IsMatch(value);
    public static bool IsFingerprint(string value) => Fingerprint().IsMatch(value);
    public static bool IsIosAppId(string value) => IosAppId().IsMatch(value);

    private static IResult AssetLinks(HttpContext context, IOptions<ReadersOptions> options)
    {
        if (Identity(context, options) is not { AndroidPackage: { } package } identity)
            return ApiResponses.NotFound(context, "The site has no Android app.");

        object[] statements =
        [
            new
            {
                relation = new[] { "delegate_permission/common.handle_all_urls" },
                target = new
                {
                    @namespace = "android_app",
                    package_name = package,
                    sha256_cert_fingerprints = identity.AndroidSha256.Select(f => f.ToUpperInvariant()).ToArray()
                }
            }
        ];
        return Json(context, statements);
    }

    private static IResult AppleAssociation(HttpContext context, IOptions<ReadersOptions> options)
    {
        if (Identity(context, options) is not { IosAppIds: [_, ..] } identity)
            return ApiResponses.NotFound(context, "The site has no iOS app.");

        var components = BrowserOnly
            .Select(path => (object)new Dictionary<string, object> { ["/"] = path, ["exclude"] = true })
            .Append(new Dictionary<string, object> { ["/"] = "*" })
            .ToArray();
        var association = new
        {
            applinks = new { details = new[] { new { appIDs = identity.IosAppIds, components } } }
        };
        return Json(context, association);
    }

    private static AppIdentity? Identity(HttpContext context, IOptions<ReadersOptions> options) =>
        options.Value.Apps.GetValueOrDefault(context.Tenant().TenantId);

    /// <summary>Plain JSON (Apple wants <c>application/json</c> with no redirect), cached like the rest of the site.</summary>
    private static IResult Json(HttpContext context, object value)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value);
        return ApiResponses.Cacheable(context, ApiResponses.HashETag(bytes), [],
            () => Results.Bytes(bytes, "application/json"));
    }

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9_]*(\.[A-Za-z][A-Za-z0-9_]*)+$")]
    private static partial Regex AndroidPackage();

    [GeneratedRegex(@"^[0-9A-Fa-f]{2}(:[0-9A-Fa-f]{2}){31}$")]
    private static partial Regex Fingerprint();

    [GeneratedRegex(@"^[A-Z0-9]{10}\.[A-Za-z0-9\-]+(\.[A-Za-z0-9\-]+)+$")]
    private static partial Regex IosAppId();
}
