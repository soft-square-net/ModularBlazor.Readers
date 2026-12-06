using Microsoft.AspNetCore.Http.Connections;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using soft.square.net.Readers.Api.Data;
using soft.square.net.Readers.Api.Hosting;
using soft.square.net.Readers.Api.Reading;
using soft.square.net.Readers.Api.Tenancy;
using StackExchange.Redis;

namespace soft.square.net.Readers.Api.Live;

/// <param name="Latest">Send it as <c>after</c> next time.</param>
/// <param name="More">More may be retained after <see cref="Latest"/>: ask again.</param>
internal sealed record MissedResult(IReadOnlyList<LiveMessage> Items, long Latest, bool More);

internal static class LiveEndpoints
{
    private const int DefaultTake = 100;
    private const int MaxTake = 200;
    /// <summary>The most one call reads from the stream, however few of them match.</summary>
    private const int Scan = 500;

    public static void Map(WebApplication app)
    {
        app.MapHub<ReadersHub>(ReadersHub.Path, o =>
        {
            o.Transports = HttpTransportType.WebSockets;
            o.ApplicationMaxBufferSize = 4 * 1024;
            o.TransportMaxBufferSize = 32 * 1024;
        }).RequireRateLimiting(RateLimiting.Live);

        // Outside the output cache: the answer changes by the second.
        app.MapGet(TenantResolution.ApiPrefix + "/live/missed", MissedAsync);
    }

    /// <summary>
    /// What was sent after <paramref name="after"/>, oldest first; <c>follow</c> (repeated, <c>breaking</c> or
    /// <c>{kind}:{id}</c>) keeps only what the reader follows. A post removed since then is left out.
    /// </summary>
    private static async Task<IResult> MissedAsync(
        HttpContext context, LiveStream stream, ReadersDbContext db, IOptions<ReadersOptions> options,
        long? after, string? culture, int? take, CancellationToken ct)
    {
        context.Response.Headers.CacheControl = "no-store";
        var follows = context.Request.Query["follow"];
        if (follows.Count > options.Value.Live.MaxFollows)
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Too many follow values.");
        var parsed = follows.Select(LiveTargets.Parse).ToList();
        if (after < 0 || (culture is not null && !Cultures.IsValid(culture)) || parsed.Contains(null))
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "after, culture or follow is not usable.");
        var wanted = parsed.OfType<string>().ToHashSet(StringComparer.Ordinal);

        var tenant = context.Tenant().TenantId;
        var cursor = after ?? 0;
        IReadOnlyList<LivePush> read;
        try { read = await stream.AfterAsync(tenant, cursor, Scan).WaitAsync(ct); }
        catch (Exception e) when (e is RedisException or RedisTimeoutException)
        {
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Live messages are not available now.");
        }

        var gone = await LiveRemovals.GoneAsync(db, tenant, read.Select(p => p.Message), ct);

        var limit = Math.Clamp(take ?? DefaultTake, 1, MaxTake);
        var cultures = culture is null ? null : Cultures.Chain(culture).ToHashSet(StringComparer.Ordinal);
        var items = new List<LiveMessage>();
        var scanned = 0;
        foreach (var push in read)
        {
            if (items.Count == limit) break;
            scanned++;
            var message = push.Message;
            cursor = message.Seq;
            if (gone(message) || (cultures is not null && !cultures.Contains(Cultures.Key(message.Culture)))
                              || (wanted.Count > 0 && !push.Targets.Any(wanted.Contains))) continue;
            items.Add(message);
        }
        return Results.Json(new MissedResult(items, cursor, scanned < read.Count || read.Count == Scan));
    }
}
