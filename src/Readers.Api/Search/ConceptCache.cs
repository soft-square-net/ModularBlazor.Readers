using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using soft.square.net.Readers.Api.Data;
using soft.square.net.Readers.Api.Hosting;
using soft.square.net.Readers.Contracts;
using soft.square.net.Readers.Search;

namespace soft.square.net.Readers.Api.Search;

/// <summary>
/// A tenant's concept labels as a <see cref="ConceptMatcher"/> per culture, kept in memory for a short while: a label
/// edited in Keywords reaches search within that time, with nothing to reindex.
/// </summary>
public sealed class ConceptCache(IMemoryCache cache, IServiceScopeFactory scopes, IOptions<ReadersOptions> options)
{
    private static readonly JsonSerializerOptions Json = IntegrationEnvelope.JsonOptions;

    public async Task<ConceptMatcher> ForAsync(string tenantId, string culture, CancellationToken ct) =>
        (await cache.GetOrCreateAsync(("concepts", tenantId, culture), async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = options.Value.Search.ConceptCacheDuration;
            await using var scope = scopes.CreateAsyncScope();
            var rows = await scope.ServiceProvider.GetRequiredService<ReadersDbContext>().Concepts.AsNoTracking()
                .Where(c => c.TenantId == tenantId && !c.Retired)
                .Select(c => new { c.ConceptId, c.Labels, c.Related })
                .ToListAsync(ct);
            var concepts = rows.Select(r => new ReaderConcept(
                r.ConceptId,
                JsonSerializer.Deserialize<Dictionary<string, ConceptLabels>>(r.Labels, Json) ?? [],
                JsonSerializer.Deserialize<List<int>>(r.Related, Json) ?? []));
            return new ConceptMatcher(concepts, culture);
        }))!;
}
