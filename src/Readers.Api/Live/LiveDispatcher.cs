using System.Text.Json;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using soft.square.net.Readers.Api.Data;
using soft.square.net.Readers.Api.Hosting;
using soft.square.net.Readers.Contracts;

namespace soft.square.net.Readers.Api.Live;

/// <summary>
/// Sends the queued messages: into the tenant's stream, then to the hub groups (the Redis backplane carries them to the
/// clients of every replica). A row is deleted only when both worked, so a message can arrive twice but is not lost
/// while Redis is away.
/// </summary>
public sealed class LiveDispatcher(
    IServiceScopeFactory scopes, LiveStream stream, IHubContext<ReadersHub> hub, TimeProvider time,
    IOptions<ReadersOptions> options, ILogger<LiveDispatcher> log)
{
    private const int Batch = 100;

    /// <summary>Runs what is due now. Safe on several replicas at once.</summary>
    public async Task<int> FlushDueAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReadersDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var now = time.GetUtcNow();
        var due = await db.LiveQueue
            .FromSql($"SELECT * FROM live_queue WHERE due_at <= {now} ORDER BY id LIMIT {Batch} FOR UPDATE SKIP LOCKED")
            .ToListAsync(ct);
        var sent = 0;
        foreach (var row in due.OrderBy(r => r.Id))
        {
            try
            {
                var push = JsonSerializer.Deserialize<LivePush>(row.Data, IntegrationEnvelope.JsonOptions)!;
                // News that waited longer than it would be kept is not news.
                // Nor is a post that was removed while the message waited.
                if (now - row.CreatedAt <= options.Value.Live.Retention
                    && !(await LiveRemovals.GoneAsync(db, row.TenantId, [push.Message], ct))(push.Message))
                {
                    var message = await stream.AddAsync(row.TenantId, push).WaitAsync(ct);
                    await hub.Clients.Groups(push.Targets.Select(t => LiveTargets.Group(row.TenantId, t)).ToList())
                        .SendAsync(LiveMessage.ClientMethod, message, ct);
                    sent++;
                }
                db.LiveQueue.Remove(row);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                row.Attempts++;
                row.DueAt = now + TimeSpan.FromSeconds(Math.Min(60, 1 << Math.Min(row.Attempts, 6)));
                log.LogWarning(e, "Live message {Id} of tenant {Tenant} failed (attempt {Attempt}); retried later",
                    row.Id, row.TenantId, row.Attempts);
            }
        }
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return sent;
    }
}

/// <summary>Retries what ingest could not send.</summary>
public sealed class LiveWorker(LiveDispatcher dispatcher, TimeProvider time, ILogger<LiveWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2), time);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try { await dispatcher.FlushDueAsync(stoppingToken); }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                log.LogWarning(e, "Sending the queued live messages failed; retried");
            }
        }
    }
}
