namespace soft.square.net.Readers.Api.Caching;

/// <summary>
/// Purges the CDN by surrogate key. It may be called again for the same keys, and it throws to be retried. R1 has only
/// <see cref="NoCdnPurger"/>; a CDN's keys belong to this service's configuration, never to an event.
/// </summary>
public interface ICdnPurger
{
    Task PurgeAsync(string tenantId, IReadOnlyCollection<string> keys, CancellationToken ct);
}

public sealed class NoCdnPurger(ILogger<NoCdnPurger> log) : ICdnPurger
{
    public Task PurgeAsync(string tenantId, IReadOnlyCollection<string> keys, CancellationToken ct)
    {
        log.LogDebug("No CDN configured; not purging {Count} keys of tenant {Tenant}", keys.Count, tenantId);
        return Task.CompletedTask;
    }
}
