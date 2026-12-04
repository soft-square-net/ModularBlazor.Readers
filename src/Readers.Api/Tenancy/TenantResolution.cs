using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.Extensions.Options;
using soft.square.net.Readers.Api.Hosting;

namespace soft.square.net.Readers.Api.Tenancy;

/// <summary>Whose request this is.</summary>
/// <param name="Site">Null for a server-to-server call of a tenant that has sent no site settings yet.</param>
/// <param name="IsServer">Named by <c>X-Tenant</c> with the shared secret.</param>
public sealed record TenantContext(string TenantId, Site? Site, bool IsServer);

public static class TenantResolution
{
    private static readonly object TenantKey = new();
    private static readonly object RefusalKey = new();

    public const string ApiPrefix = "/v1";

    /// <summary>The tenant of an API request; only call it behind <see cref="RequireTenant"/>.</summary>
    public static TenantContext Tenant(this HttpContext context) => context.TenantOrNull()
        ?? throw new InvalidOperationException("The request has no tenant.");

    public static TenantContext? TenantOrNull(this HttpContext context) => context.Items[TenantKey] as TenantContext;

    /// <summary>
    /// Finds the tenant from the host, or from <c>X-Tenant</c> with the shared secret. It refuses nothing by itself, so
    /// the rate limiter also counts requests that <see cref="RequireTenant"/> turns away.
    /// </summary>
    public static IApplicationBuilder UseTenantResolution(this IApplicationBuilder app) => app.Use(async (context, next) =>
    {
        if (IsTenantPath(context.Request.Path))
        {
            var directory = context.RequestServices.GetRequiredService<SiteDirectory>();
            var secret = context.RequestServices.GetRequiredService<IOptions<ReadersOptions>>().Value.ServerSecret;
            var named = context.Request.Headers[ReadersOptions.TenantHeader].ToString();
            if (named.Length > 0)
            {
                // A tenant named without the secret is refused, never silently answered as the host's tenant.
                if (SecretMatches(secret, context.Request.Headers[ReadersOptions.SecretHeader].ToString()) && Ingest.EventRules.IsId(named))
                    context.Items[TenantKey] = new TenantContext(named, await directory.ByTenantAsync(named, context.RequestAborted), true);
                else
                    context.Items[RefusalKey] = StatusCodes.Status401Unauthorized;
            }
            else if (await directory.ByHostAsync(SiteHost(context), context.RequestAborted) is { } site)
            {
                context.Items[TenantKey] = new TenantContext(site.TenantId, site, false);
            }
            // A beacon is sent by a page of the site to this service's own host name: the page's origin names the site.
            else if (context.Request.Path.StartsWithSegments(Formats.FormatEndpoints.BeaconPath)
                     && Uri.TryCreate(context.Request.Headers.Origin.ToString(), UriKind.Absolute, out var origin)
                     && await directory.ByHostAsync(origin.IdnHost, context.RequestAborted) is { } originSite)
            {
                context.Items[TenantKey] = new TenantContext(originSite.TenantId, originSite, false);
            }
        }
        await next(context);
    });

    /// <summary>The API, and the app-link files a site's host answers at its root.</summary>
    public static bool IsTenantPath(PathString path) =>
        path.StartsWithSegments(ApiPrefix) || path == Reading.AppLinks.AssetLinksPath || path == Reading.AppLinks.AppleAssociationPath;

    /// <summary>The site an app names in <c>X-Readers-Site</c>, else the request's own host.</summary>
    private static string SiteHost(HttpContext context)
    {
        var named = context.Request.Headers[ReadersOptions.SiteHeader].ToString().Trim().TrimEnd('.').ToLowerInvariant();
        return named.Length is > 0 and <= 253 && Uri.CheckHostName(named) != UriHostNameType.Unknown ? named : context.Request.Host.Host;
    }

    public static IApplicationBuilder RequireTenant(this IApplicationBuilder app) => app.Use(async (context, next) =>
    {
        if (IsTenantPath(context.Request.Path) && context.TenantOrNull() is null)
        {
            var status = context.Items[RefusalKey] as int? ?? StatusCodes.Status404NotFound;
            context.Response.Headers.CacheControl = "no-store";
            await Results.Problem(statusCode: status,
                    title: status == StatusCodes.Status401Unauthorized ? "The server credentials were not accepted." : "Unknown site.")
                .ExecuteAsync(context);
            return;
        }
        await next(context);
    });

    private static bool SecretMatches(string expected, string given) =>
        expected.Length >= ReadersOptions.MinSecretLength &&
        CryptographicOperations.FixedTimeEquals(
            SHA256.HashData(Encoding.UTF8.GetBytes(expected)), SHA256.HashData(Encoding.UTF8.GetBytes(given)));
}

/// <summary>CORS only for the hosts of the request's tenant; browsers may only read.</summary>
public sealed class TenantCorsPolicyProvider(IOptions<ReadersOptions> options) : ICorsPolicyProvider
{
    public Task<CorsPolicy?> GetPolicyAsync(HttpContext context, string? policyName)
    {
        var hosts = context.TenantOrNull()?.Site?.Settings.Hosts;
        if (hosts is null) return Task.FromResult<CorsPolicy?>(null);

        var allowHttp = options.Value.Cors.AllowHttpOrigins;
        var policy = new CorsPolicyBuilder()
            .SetIsOriginAllowed(origin =>
                Uri.TryCreate(origin, UriKind.Absolute, out var uri)
                && (uri.Scheme == Uri.UriSchemeHttps || (allowHttp && uri.Scheme == Uri.UriSchemeHttp))
                && hosts.Contains(uri.IdnHost.ToLowerInvariant()))
            .WithMethods(HttpMethods.Get, HttpMethods.Head)
            .WithHeaders("Accept", "Accept-Language", "If-None-Match", "Content-Type", ReadersOptions.SiteHeader)
            .WithExposedHeaders("ETag", "Location")
            .SetPreflightMaxAge(TimeSpan.FromMinutes(10))
            .Build();
        return Task.FromResult<CorsPolicy?>(policy);
    }
}
