using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using soft.square.net.Readers.Api.Data;
using soft.square.net.Readers.Contracts;

namespace soft.square.net.Readers.Api.Tenancy;

/// <summary>A tenant's site settings as last received.</summary>
public sealed record Site(string TenantId, SiteSettingsChanged Settings);

/// <summary>
/// The sites and their hosts, loaded as one snapshot (there are few), so a request with an unknown host costs no query.
/// A replica sees its own changes at once and another's within <see cref="MaxAge"/>.
/// </summary>
public sealed class SiteDirectory(IServiceScopeFactory scopes, TimeProvider time)
{
    public static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(15);

    private sealed record Snapshot(Dictionary<string, Site> ByHost, Dictionary<string, Site> ByTenant, DateTimeOffset LoadedAt, int Epoch);

    private readonly SemaphoreSlim _loading = new(1, 1);
    private volatile Snapshot? _snapshot;
    private int _epoch;

    public void Invalidate() => Interlocked.Increment(ref _epoch);

    public async ValueTask<Site?> ByHostAsync(string host, CancellationToken ct) =>
        (await GetAsync(ct)).ByHost.GetValueOrDefault(host.TrimEnd('.').ToLowerInvariant());

    public async ValueTask<Site?> ByTenantAsync(string tenantId, CancellationToken ct) =>
        (await GetAsync(ct)).ByTenant.GetValueOrDefault(tenantId);

    private async ValueTask<Snapshot> GetAsync(CancellationToken ct)
    {
        if (Fresh(_snapshot) is { } current) return current;
        await _loading.WaitAsync(ct);
        try
        {
            if (Fresh(_snapshot) is { } loaded) return loaded;
            var epoch = Volatile.Read(ref _epoch);
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ReadersDbContext>();
            var sites = (await db.Sites.AsNoTracking().ToListAsync(ct)).ToDictionary(s => s.TenantId,
                s => new Site(s.TenantId, JsonSerializer.Deserialize<SiteSettingsChanged>(s.Settings, IntegrationEnvelope.JsonOptions)!),
                StringComparer.Ordinal);
            var hosts = (await db.SiteHosts.AsNoTracking().ToListAsync(ct))
                .Where(h => sites.ContainsKey(h.TenantId))
                .ToDictionary(h => h.Host, h => sites[h.TenantId], StringComparer.Ordinal);
            return _snapshot = new Snapshot(hosts, sites, time.GetUtcNow(), epoch);
        }
        finally { _loading.Release(); }
    }

    private Snapshot? Fresh(Snapshot? snapshot) =>
        snapshot is not null && snapshot.Epoch == Volatile.Read(ref _epoch) && time.GetUtcNow() - snapshot.LoadedAt < MaxAge
            ? snapshot
            : null;
}
