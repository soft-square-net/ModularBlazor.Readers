using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using soft.square.net.Readers.Api.Data;
using soft.square.net.Readers.Api.Ingest;
using StackExchange.Redis;

namespace soft.square.net.Readers.Api.Hosting;

/// <summary>
/// <c>/health/live</c>: the process answers. <c>/health/ready</c>: Postgres and Redis answer; a broker that is away
/// only degrades, because reads still work.
/// </summary>
internal static class ReadersHealth
{
    private const string Ready = "ready";

    public static IServiceCollection AddReadersHealth(this IServiceCollection services, bool ingest)
    {
        var checks = services.AddHealthChecks()
            .AddCheck<PostgresCheck>("postgres", tags: [Ready])
            .AddCheck<RedisCheck>("redis", tags: [Ready]);
        if (ingest) checks.AddCheck<IngestCheck>("ingest", failureStatus: HealthStatus.Degraded, tags: [Ready]);
        return services;
    }

    public static void MapReadersHealth(this IEndpointRouteBuilder app)
    {
        app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false });
        app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = check => check.Tags.Contains(Ready) });
    }

    private sealed class PostgresCheck(ReadersDbContext db) : IHealthCheck
    {
        public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct) =>
            await db.Database.CanConnectAsync(ct) ? HealthCheckResult.Healthy() : HealthCheckResult.Unhealthy();
    }

    private sealed class RedisCheck(IConnectionMultiplexer redis) : IHealthCheck
    {
        public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct)
        {
            await redis.GetDatabase().PingAsync().WaitAsync(ct);
            return HealthCheckResult.Healthy();
        }
    }

    private sealed class IngestCheck(IngestState state) : IHealthCheck
    {
        public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct) =>
            Task.FromResult(state.Consuming
                ? HealthCheckResult.Healthy()
                : new HealthCheckResult(context.Registration.FailureStatus, "The ingest consumer is not connected."));
    }
}
