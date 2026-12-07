using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace soft.square.net.Readers.Api.Data;

/// <summary>
/// Applies the migrations at start-up, one replica at a time. A Postgres advisory lock, held on its own connection, is
/// taken before EF looks at the database, so the replica that waits finds nothing left to do. It also covers what EF's
/// own lock (a lock on the history table) does not: creating the database and the history table.
/// </summary>
public static class DatabaseMigration
{
    /// <summary>Any fixed number, the same on every replica: "READERS1".</summary>
    internal const long LockKey = 0x5245_4144_4552_5331;

    public static async Task MigrateAsync(ReadersDbContext db, ILogger log, CancellationToken ct = default)
    {
        var connectionString = db.Database.GetConnectionString()
            ?? throw new InvalidOperationException("The readers database has no connection string.");
        await using var lockConnection = await OpenLockConnectionAsync(db, connectionString, log, ct);

        await using (var take = new NpgsqlCommand("SELECT pg_try_advisory_lock(@key)", lockConnection))
        {
            take.Parameters.AddWithValue("key", LockKey);
            if (!(bool)(await take.ExecuteScalarAsync(ct))!)
            {
                log.LogInformation("Another replica is migrating the database; waiting for it");
                // No timeout: the lock goes when the other replica finishes or its connection closes.
                await using var wait = new NpgsqlCommand("SELECT pg_advisory_lock(@key)", lockConnection) { CommandTimeout = 0 };
                wait.Parameters.AddWithValue("key", LockKey);
                await wait.ExecuteNonQueryAsync(ct);
            }
        }

        try
        {
            var pending = (await db.Database.GetPendingMigrationsAsync(ct)).ToList();
            if (pending.Count == 0)
            {
                log.LogInformation("The database is up to date");
                return;
            }
            log.LogInformation("Applying {Count} migrations: {Migrations}", pending.Count, pending);
            await db.Database.MigrateAsync(ct);
        }
        finally
        {
            // Closing the (unpooled) connection releases it too; this only makes it prompt.
            await using var release = new NpgsqlCommand("SELECT pg_advisory_unlock(@key)", lockConnection);
            release.Parameters.AddWithValue("key", LockKey);
            try { await release.ExecuteNonQueryAsync(CancellationToken.None); }
            catch (NpgsqlException e) { log.LogWarning(e, "Releasing the migration lock failed; closing its connection releases it"); }
        }
    }

    /// <summary>A connection to the readers database, made first when it is missing (two replicas may race to make it).</summary>
    private static async Task<NpgsqlConnection> OpenLockConnectionAsync(
        ReadersDbContext db, string connectionString, ILogger log, CancellationToken ct)
    {
        // Unpooled, so the session (and its lock) ends with the connection.
        var unpooled = new NpgsqlConnectionStringBuilder(connectionString) { Pooling = false }.ConnectionString;
        for (var attempt = 0; ; attempt++)
        {
            var connection = new NpgsqlConnection(unpooled);
            try
            {
                await connection.OpenAsync(ct);
                return connection;
            }
            catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.InvalidCatalogName && attempt == 0)
            {
                await connection.DisposeAsync();
                log.LogInformation("The readers database does not exist; creating it");
                try
                {
                    await db.GetService<IRelationalDatabaseCreator>().CreateAsync(ct);
                }
                // Another replica made it first.
                catch (PostgresException made) when (made.SqlState is PostgresErrorCodes.DuplicateDatabase or PostgresErrorCodes.UniqueViolation)
                {
                }
            }
            catch
            {
                await connection.DisposeAsync();
                throw;
            }
        }
    }
}
