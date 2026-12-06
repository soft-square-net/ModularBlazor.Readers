using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Threading.RateLimiting;
using Microsoft.Extensions.Options;
using soft.square.net.Readers.Api.Tenancy;

namespace soft.square.net.Readers.Api.Hosting;

/// <summary>
/// A token bucket per client address and one per tenant. A server-to-server caller (one address for a whole site) is
/// held only by its tenant's bucket.
/// </summary>
internal static class RateLimiting
{
    /// <summary>The policy of the formats beacon: a fixed window per client address, on top of the global buckets.</summary>
    public const string Beacon = "beacon";

    /// <summary>
    /// The policy of the hub: open WebSockets per client address (a lease lasts as long as the connection). How fast
    /// they may be opened is the global buckets' work.
    /// </summary>
    public const string Live = "live";

    public static IServiceCollection AddReadersRateLimiting(this IServiceCollection services) => services.AddRateLimiter(limiter =>
    {
        limiter.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
        limiter.OnRejected = (context, _) =>
        {
            var wait = context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retry) ? retry : TimeSpan.FromSeconds(1);
            context.HttpContext.Response.Headers.RetryAfter =
                Math.Max(1, (int)Math.Ceiling(wait.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            return ValueTask.CompletedTask;
        };
        // The address first: a client it refuses takes nothing from the tenant's bucket.
        limiter.GlobalLimiter = PartitionedRateLimiter.CreateChained(
            PartitionedRateLimiter.Create<HttpContext, string>(context =>
                Limits(context) is not { } limits || context.TenantOrNull() is { IsServer: true }
                    ? RateLimitPartition.GetNoLimiter("")
                    : Bucket("ip:" + Client(context.Connection.RemoteIpAddress), limits.IpBurst, limits.IpPerSecond)),
            PartitionedRateLimiter.Create<HttpContext, string>(context =>
                Limits(context) is not { } limits || context.TenantOrNull() is not { } tenant
                    ? RateLimitPartition.GetNoLimiter("")
                    : Bucket("tenant:" + tenant.TenantId, limits.TenantBurst, limits.TenantPerSecond)));
        limiter.AddPolicy(Live, context =>
        {
            var options = context.RequestServices.GetRequiredService<IOptions<ReadersOptions>>().Value;
            return !options.RateLimit.Enabled || !context.WebSockets.IsWebSocketRequest
                ? RateLimitPartition.GetNoLimiter("")
                : RateLimitPartition.GetConcurrencyLimiter("live:" + Client(context.Connection.RemoteIpAddress),
                    _ => new ConcurrencyLimiterOptions { PermitLimit = Math.Max(1, options.Live.ConnectionsPerIp), QueueLimit = 0 });
        });
        limiter.AddPolicy(Beacon, context =>
        {
            var options = context.RequestServices.GetRequiredService<IOptions<ReadersOptions>>().Value;
            return !options.RateLimit.Enabled
                ? RateLimitPartition.GetNoLimiter("")
                : RateLimitPartition.GetFixedWindowLimiter("beacon:" + Client(context.Connection.RemoteIpAddress), _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = Math.Max(1, options.Formats.BeaconsPerMinute),
                    Window = TimeSpan.FromMinutes(1),
                    QueueLimit = 0
                });
        });
    });

    /// <summary>Null where nothing is limited: switched off, or not the API (health).</summary>
    private static RateLimitOptions? Limits(HttpContext context)
    {
        if (!TenantResolution.IsTenantPath(context.Request.Path)) return null;
        var limits = context.RequestServices.GetRequiredService<IOptions<ReadersOptions>>().Value.RateLimit;
        return limits.Enabled ? limits : null;
    }

    private static RateLimitPartition<string> Bucket(string key, int burst, int perSecond) =>
        RateLimitPartition.GetTokenBucketLimiter(key, _ => new TokenBucketRateLimiterOptions
        {
            TokenLimit = burst,
            TokensPerPeriod = perSecond,
            ReplenishmentPeriod = TimeSpan.FromSeconds(1),
            QueueLimit = 0,
            AutoReplenishment = true
        });

    /// <summary>An IPv6 client has a whole /64 to itself, so that is what is limited.</summary>
    private static string Client(IPAddress? address)
    {
        if (address is null) return "unknown";
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        return address.AddressFamily == AddressFamily.InterNetworkV6
            ? Convert.ToHexString(address.GetAddressBytes(), 0, 8)
            : address.ToString();
    }
}
