using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using soft.square.net.Readers.Api.Caching;
using soft.square.net.Readers.Api.Hosting;
using soft.square.net.Readers.Api.Tenancy;

namespace soft.square.net.Readers.Api.Reading;

/// <summary>The caching headers of every answer.</summary>
internal static class ApiResponses
{
    /// <summary>Web defaults, with Arabic (and every other script) as itself instead of six bytes of escape a letter.</summary>
    public static JsonSerializerOptions Json { get; } = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All)
    };

    /// <summary>A document's strong ETag; a rename here adds the revision.</summary>
    public static string DocumentETag(string publicId, string culture, long version, int revision) =>
        revision == 0 ? $"\"{publicId}-{culture}-{version}\"" : $"\"{publicId}-{culture}-{version}.{revision}\"";

    public static string HashETag(string text) => HashETag(Encoding.UTF8.GetBytes(text));

    public static string HashETag(byte[] bytes) => $"\"{Convert.ToHexStringLower(SHA256.HashData(bytes).AsSpan(0, 16))}\"";

    /// <summary>
    /// Writes ETag, Cache-Control, Surrogate-Key and Vary, tags the output-cache entry with the same keys, and answers
    /// 304 when the caller already has this version.
    /// </summary>
    public static IResult Cacheable(HttpContext context, string etag, IEnumerable<string> keys, Func<IResult> body)
    {
        WriteHeaders(context, keys);
        context.Response.Headers.ETag = etag;

        var tag = new EntityTagHeaderValue(etag);
        var known = context.Request.GetTypedHeaders().IfNoneMatch;
        return known.Any(k => k.Equals(EntityTagHeaderValue.Any) || k.Compare(tag, useStrongComparison: false))
            ? Results.StatusCode(StatusCodes.Status304NotModified)
            : body();
    }

    /// <summary>Headers of an answer a cache may keep (200, 301, 410).</summary>
    public static void WriteHeaders(HttpContext context, IEnumerable<string> keys)
    {
        var tenant = context.Tenant();
        var cache = context.RequestServices.GetRequiredService<IOptions<ReadersOptions>>().Value.Cache;
        var all = keys.Append(SurrogateKeys.Site).Distinct(StringComparer.Ordinal).ToList();

        var headers = context.Response.Headers;
        headers.CacheControl = tenant.IsServer ? cache.ServerCacheControl : cache.CacheControl;
        headers["Surrogate-Key"] = string.Join(' ', all);
        headers.Append(HeaderNames.Vary, "Origin");
        headers.Append(HeaderNames.Vary, ReadersOptions.TenantHeader);
        headers.Append(HeaderNames.Vary, ReadersOptions.SiteHeader);
        if (!context.Request.Query.ContainsKey("culture")) headers.Append(HeaderNames.Vary, HeaderNames.AcceptLanguage);

        if (context.Features.Get<IOutputCacheFeature>()?.Context is { } output)
            foreach (var key in all)
                output.Tags.Add(SurrogateKeys.CacheTag(tenant.TenantId, key));
    }

    public static IResult NotFound(HttpContext context, string title = "Not found.")
    {
        context.Response.Headers.CacheControl = "no-store";
        return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: title);
    }

    public static IResult BadRequest(HttpContext context, string title)
    {
        context.Response.Headers.CacheControl = "no-store";
        return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: title);
    }

    public static IResult Gone(HttpContext context, string publicId)
    {
        WriteHeaders(context, [SurrogateKeys.Post(publicId)]);
        return Results.Problem(statusCode: StatusCodes.Status410Gone, title: "This post was removed.");
    }
}
