using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using soft.square.net.Readers.Api.Data;
using soft.square.net.Readers.Api.Hosting;
using soft.square.net.Readers.Api.Ingest;
using soft.square.net.Readers.Search;

namespace soft.square.net.Readers.Api.Search;

/// <summary>Whether search is configured; ingest queues index work only then.</summary>
public sealed record SearchSwitch(bool Enabled);

/// <summary>
/// Brings the index in line with the read model, post by post: every live culture of a queued post is written again
/// (with its version, so an older write cannot win) and the cultures that are gone are deleted. It reads the current
/// rows, not the event, so order and retries cannot leave a removed post searchable.
/// </summary>
public sealed class SearchIndexer(
    IServiceScopeFactory scopes, OpenSearchClient client, TimeProvider time, IOptions<ReadersOptions> options,
    ILogger<SearchIndexer> log)
{
    private readonly ConcurrentDictionary<string, bool> _ready = new(StringComparer.Ordinal);

    private SearchOptions Settings => options.Value.Search;

    public string Alias(string tenantId) => SearchIndex.Alias(Settings.IndexPrefix, tenantId);

    /// <summary>Makes the tenant's index if it is missing, and then queues every live post of the tenant for it.</summary>
    public async Task EnsureIndexAsync(string tenantId, CancellationToken ct)
    {
        if (_ready.ContainsKey(tenantId)) return;
        if (await client.EnsureIndexAsync(Alias(tenantId), ct))
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ReadersDbContext>();
            var now = time.GetUtcNow();
            var queued = await db.Database.ExecuteSqlAsync(
                $"INSERT INTO search_queue (tenant_id, public_id, due_at, attempts) SELECT DISTINCT tenant_id, public_id, {now}, 0 FROM documents WHERE tenant_id = {tenantId}",
                ct);
            log.LogInformation("Created the search index of tenant {Tenant}; {Count} posts queued", tenantId, queued);
        }
        _ready[tenantId] = true;
    }

    /// <summary>Indexes what is due. Safe on several replicas: each takes rows the others have not locked.</summary>
    public async Task<int> FlushDueAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReadersDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var now = time.GetUtcNow();
        var due = await db.SearchQueue
            .FromSql($"SELECT * FROM search_queue WHERE due_at <= {now} ORDER BY due_at LIMIT {Settings.BatchSize} FOR UPDATE SKIP LOCKED")
            .ToListAsync(ct);
        var done = 0;
        foreach (var tenant in due.GroupBy(q => q.TenantId))
        {
            var rows = tenant.ToList();
            try
            {
                await EnsureIndexAsync(tenant.Key, ct);
                await IndexPostsAsync(db, tenant.Key, rows.Select(r => r.PublicId).ToHashSet(StringComparer.Ordinal), ct);
                db.SearchQueue.RemoveRange(rows);
                done += rows.Count;
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                _ready.TryRemove(tenant.Key, out _);
                foreach (var row in rows)
                {
                    row.Attempts++;
                    row.DueAt = now + TimeSpan.FromSeconds(Math.Min(300, 1 << Math.Min(row.Attempts, 9)));
                }
                log.LogWarning(e, "Indexing {Count} posts of tenant {Tenant} failed (attempt {Attempt}); retried later",
                    rows.Count, tenant.Key, rows.Max(r => r.Attempts));
            }
        }
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return done;
    }

    private async Task IndexPostsAsync(ReadersDbContext db, string tenantId, HashSet<string> posts, CancellationToken ct)
    {
        var live = await db.Documents.AsNoTracking()
            .Where(d => d.TenantId == tenantId && posts.Contains(d.PublicId))
            .Select(d => new { d.PublicId, d.Culture, d.Data, d.Html })
            .ToListAsync(ct);
        var alias = Alias(tenantId);
        var documents = live.Select(d => SearchDocument.From(IngestProcessor.Deserialize(d.Data), d.Culture, d.Html)).ToList();
        await client.BulkAsync(alias, documents, [], Settings.Refresh, ct);
        foreach (var post in posts)
            await client.DeleteCulturesAsync(alias, post, live.Where(d => d.PublicId == post).Select(d => d.Culture).ToList(),
                Settings.Refresh, ct);
    }
}

/// <summary>Makes the indexes of known tenants at start (queuing their posts), then runs the queue.</summary>
public sealed class SearchWorker(SearchIndexer indexer, IServiceScopeFactory scopes, TimeProvider time, ILogger<SearchWorker> log)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var prepared = false;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1), time);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                if (!prepared)
                {
                    await using var scope = scopes.CreateAsyncScope();
                    var tenants = await scope.ServiceProvider.GetRequiredService<ReadersDbContext>()
                        .Sites.Select(s => s.TenantId).ToListAsync(stoppingToken);
                    foreach (var tenant in tenants) await indexer.EnsureIndexAsync(tenant, stoppingToken);
                    prepared = true;
                }
                while (await indexer.FlushDueAsync(stoppingToken) > 0) { }
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                log.LogWarning(e, "Running the search queue failed; retried");
            }
        }
    }
}
