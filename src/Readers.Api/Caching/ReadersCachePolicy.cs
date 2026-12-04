using Microsoft.AspNetCore.OutputCaching;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using soft.square.net.Readers.Api.Hosting;
using soft.square.net.Readers.Api.Reading;
using soft.square.net.Readers.Api.Tenancy;

namespace soft.square.net.Readers.Api.Caching;

/// <summary>
/// The output cache of the API. An entry is keyed by tenant (never by host alone), kind of caller and the query values
/// the API reads; only 200 answers are kept.
/// </summary>
public sealed class ReadersCachePolicy(IOptions<ReadersOptions> options) : IOutputCachePolicy
{
    public const string Name = "readers";

    ValueTask IOutputCachePolicy.CacheRequestAsync(OutputCacheContext context, CancellationToken ct)
    {
        var tenant = context.HttpContext.TenantOrNull();
        var request = context.HttpContext.Request;
        var enabled = tenant is not null && HttpMethods.IsGet(request.Method);
        context.EnableOutputCaching = enabled;
        context.AllowCacheLookup = enabled;
        context.AllowCacheStorage = enabled;
        context.AllowLocking = true;
        if (!enabled) return ValueTask.CompletedTask;

        context.ResponseExpirationTimeSpan = options.Value.Cache.OutputCacheDuration;
        context.CacheVaryByRules.VaryByHost = false;
        context.CacheVaryByRules.QueryKeys = new StringValues(["culture", "cursor", "take", "path", "q"]);
        context.CacheVaryByRules.VaryByValues["tenant"] = tenant!.TenantId;
        context.CacheVaryByRules.VaryByValues["caller"] = tenant.IsServer ? "server" : "host";
        if (!request.Query.ContainsKey("culture"))
            context.CacheVaryByRules.VaryByValues["language"] = string.Join(',', Cultures.Preferred(request));
        context.Tags.Add(SurrogateKeys.CacheTag(tenant.TenantId, SurrogateKeys.Site));
        return ValueTask.CompletedTask;
    }

    ValueTask IOutputCachePolicy.ServeFromCacheAsync(OutputCacheContext context, CancellationToken ct) => ValueTask.CompletedTask;

    ValueTask IOutputCachePolicy.ServeResponseAsync(OutputCacheContext context, CancellationToken ct)
    {
        if (context.HttpContext.Response.StatusCode != StatusCodes.Status200OK) context.AllowCacheStorage = false;
        return ValueTask.CompletedTask;
    }
}
