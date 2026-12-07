using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using soft.square.net.Readers.Api.Data;

namespace soft.square.net.Readers.Api.Tests;

/// <summary>Replicas that start together: each migrates, against a database none of them has made yet.</summary>
public sealed class MigrationTests(Containers containers)
{
    private const int Replicas = 6;

    [Fact]
    public async Task Concurrent_starts_apply_the_schema_once()
    {
        var ct = TestContext.Current.CancellationToken;
        var database = "migrate_" + Guid.NewGuid().ToString("n")[..12];
        var connectionString = new NpgsqlConnectionStringBuilder(containers.Postgres) { Database = database }.ConnectionString;

        using var start = new Barrier(Replicas);
        var replicas = Enumerable.Range(0, Replicas).Select(_ => Task.Run(async () =>
        {
            await using var db = Context(connectionString);
            start.SignalAndWait(ct);
            await DatabaseMigration.MigrateAsync(db, NullLogger.Instance, ct);
        }, ct)).ToArray();
        await Task.WhenAll(replicas);

        await using var check = Context(connectionString);
        var all = check.Database.GetMigrations().ToList();
        Assert.Empty(await check.Database.GetPendingMigrationsAsync(ct));
        Assert.Equal(all, await check.Database.GetAppliedMigrationsAsync(ct));
        var rows = await check.Database.SqlQuery<int>($"SELECT count(*)::int AS \"Value\" FROM \"__EFMigrationsHistory\"").SingleAsync(ct);
        Assert.Equal(all.Count, rows);
        // The schema is usable: a table of the latest migration answers.
        Assert.Equal(0, await check.LiveQueue.CountAsync(ct));

        // A later start has nothing to do.
        await using (var again = Context(connectionString)) await DatabaseMigration.MigrateAsync(again, NullLogger.Instance, ct);
        Assert.Equal(all.Count,
            await check.Database.SqlQuery<int>($"SELECT count(*)::int AS \"Value\" FROM \"__EFMigrationsHistory\"").SingleAsync(ct));
    }

    private static ReadersDbContext Context(string connectionString) =>
        new(new DbContextOptionsBuilder<ReadersDbContext>().UseNpgsql(connectionString).Options);
}
