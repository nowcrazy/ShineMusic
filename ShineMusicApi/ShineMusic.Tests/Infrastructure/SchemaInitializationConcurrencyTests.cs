using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using ShineMusic.Repository.Data;
using Xunit;

namespace ShineMusic.Tests.Infrastructure;

public sealed class SchemaInitializationConcurrencyTests
{
    private const int LockNamespace = 0x534d5343;

    [Fact]
    public async Task Bootstrap_waits_for_other_host_before_inspecting_or_changing_schema()
    {
        using var database = new PostgresTestDatabase();
        using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync();
        await ExecuteAsync(connection, "SELECT pg_advisory_lock(@namespace, hashtext(current_schema()))");
        using var client = database.CreateClient();
        var schemaSqlStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Aop.OnLogExecuting = (_, _) => schemaSqlStarted.TrySetResult();
        var initialization = Task.Run(() => SqlSugarSchemaBootstrap.Initialize(client, NullLogger.Instance));
        try
        {
            var deadline = Stopwatch.StartNew();
            var waiting = false;
            while (!waiting && !schemaSqlStarted.Task.IsCompleted && !initialization.IsCompleted
                   && deadline.Elapsed < TimeSpan.FromSeconds(10))
            {
                using var command = new NpgsqlCommand("""
                    SELECT EXISTS(SELECT 1 FROM pg_locks
                    WHERE locktype = 'advisory' AND NOT granted
                      AND database = (SELECT oid FROM pg_database WHERE datname = current_database())
                      AND classid = @namespace
                      AND objid::bigint = (hashtext(current_schema())::bigint & 4294967295))
                    """, connection);
                command.Parameters.AddWithValue("namespace", LockNamespace);
                waiting = (bool)(await command.ExecuteScalarAsync())!;
                if (!waiting) await Task.Delay(10);
            }
            Assert.False(schemaSqlStarted.Task.IsCompleted,
                "A second host inspected the schema while another host held the initialization lock.");
            Assert.True(waiting, "The second host did not wait on the PostgreSQL initialization lock.");
        }
        finally
        {
            await ExecuteAsync(connection, "SELECT pg_advisory_unlock(@namespace, hashtext(current_schema()))");
            await initialization.WaitAsync(TimeSpan.FromSeconds(60));
        }
        Assert.True(client.DbMaintenance.IsAnyTable("users", false));
    }

    [Fact]
    public async Task Failed_initialization_releases_the_session_lock()
    {
        using var database = new PostgresTestDatabase();
        using var client = database.CreateClient();
        client.Aop.OnLogExecuting = (_, _) => throw new InvalidOperationException("Injected schema failure");

        Assert.ThrowsAny<Exception>(() => SqlSugarSchemaBootstrap.Initialize(client, NullLogger.Instance));

        using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync();
        using var command = new NpgsqlCommand(
            "SELECT pg_try_advisory_lock(@namespace, hashtext(current_schema()))", connection);
        command.Parameters.AddWithValue("namespace", LockNamespace);
        var acquired = (bool)(await command.ExecuteScalarAsync())!;
        try { Assert.True(acquired, "Failed initialization kept its physical session lock."); }
        finally
        {
            if (acquired)
                await ExecuteAsync(connection, "SELECT pg_advisory_unlock(@namespace, hashtext(current_schema()))");
        }
    }

    [Fact]
    public async Task Independent_clients_can_initialize_the_same_fresh_schema_and_restart()
    {
        using var database = new PostgresTestDatabase();
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hosts = Enumerable.Range(0, 2).Select(_ => Task.Run(async () =>
        {
            using var client = database.CreateClient();
            await start.Task;
            SqlSugarSchemaBootstrap.Initialize(client, NullLogger.Instance);
        })).ToArray();
        start.SetResult();
        await Task.WhenAll(hosts).WaitAsync(TimeSpan.FromSeconds(60));
        using var restarted = database.CreateClient();
        SqlSugarSchemaBootstrap.Initialize(restarted, NullLogger.Instance);
        Assert.True(restarted.DbMaintenance.IsAnyTable("users", false));
        Assert.True(restarted.DbMaintenance.IsAnyTable("song_requests", false));
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("namespace", LockNamespace);
        await command.ExecuteNonQueryAsync();
    }
}
