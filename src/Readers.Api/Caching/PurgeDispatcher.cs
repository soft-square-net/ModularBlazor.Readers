using Microsoft.AspNetCore.OutputCaching;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using soft.square.net.Readers.Api.Data;
using soft.square.net.Readers.Api.Hosting;

namespace soft.square.net.Readers.Api.Caching;

/// <summary>
/// Runs the pending purges: evicts the output-cache tags, then purges the CDN. A row is deleted only when both worked, so
/// a change is never left cached because Redis or the CDN was away.
/// </summary>
public sealed class PurgeDispatcher(
    IServiceScopeFactory scopes, IOutputCacheStore cache, ICdnPurger cdn, TimeProvider time, ILogger<PurgeDispatcher> log)
{
    private const int Batch = 100;

    /// <summary>Runs what is due now. Safe on several replicas at once: each takes rows the others have not locked.</summary>
    public async Task<int> FlushDueAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReadersDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var now = time.GetUtcNow();
        var due = await db.PendingPurges
            .FromSql($"SELECT * FROM pending_purges WHERE due_at <= {now} ORDER BY due_at LIMIT {Batch} FOR UPDATE SKIP LOCKED")
            .ToListAsync(ct);
        var done = 0;
        foreach (var purge in due)
        {
            try
            {
                foreach (var key in purge.Keys)
                    await cache.EvictByTagAsync(SurrogateKeys.CacheTag(purge.TenantId, key), ct);
                await cdn.PurgeAsync(purge.TenantId, purge.Keys, ct);
                db.PendingPurges.Remove(purge);
                done++;
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                purge.Attempts++;
                purge.DueAt = now + TimeSpan.FromSeconds(Math.Min(300, 1 << Math.Min(purge.Attempts, 9)));
                log.LogWarning(e, "Purge {Id} of tenant {Tenant} failed (attempt {Attempt}); retried later",
                    purge.Id, purge.TenantId, purge.Attempts);
            }
        }
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return done;
    }
}

/// <summary>Retries what ingest could not finish, runs the second pass, and trims the inbox.</summary>
public sealed class PurgeWorker(
    PurgeDispatcher dispatcher, IServiceScopeFactory scopes, TimeProvider time, IOptions<ReadersOptions> options,
    ILogger<PurgeWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var trimmed = DateTimeOffset.MinValue;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2), time);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await dispatcher.FlushDueAsync(stoppingToken);
                if (time.GetUtcNow() - trimmed < TimeSpan.FromHours(1)) continue;

                await using var scope = scopes.CreateAsyncScope();
                var before = time.GetUtcNow().AddDays(-options.Value.Ingest.InboxRetentionDays);
                await scope.ServiceProvider.GetRequiredService<ReadersDbContext>()
                    .Inbox.Where(m => m.ReceivedAt < before).ExecuteDeleteAsync(stoppingToken);
                var oldest = DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime.AddDays(-options.Value.Formats.RetentionDays));
                await scope.ServiceProvider.GetRequiredService<ReadersDbContext>()
                    .FormatStats.Where(s => s.Day < oldest).ExecuteDeleteAsync(stoppingToken);
                trimmed = time.GetUtcNow();
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                log.LogWarning(e, "Running the pending purges failed; retried");
            }
        }
    }
}
