using Npgsql;

namespace ShineMusic.Repository.Data;

/// <summary>Serializes schema initialization across API and Worker processes.</summary>
public static class PostgresSchemaInitializationLock
{
    // Separate advisory-lock namespace for schema startup, scoped by the effective PostgreSQL schema.
    private const int LockNamespace = 0x534d5343;

    /// <summary>
    /// Acquires the schema lock on a dedicated physical session. Disposing the returned session
    /// releases the lock even when schema initialization throws; it is never returned to a pool.
    /// </summary>
    public static IDisposable Acquire(string connectionString)
    {
        var configuration = new NpgsqlConnectionStringBuilder(connectionString)
        {
            Pooling = false,
            Multiplexing = false
        };
        var connection = new NpgsqlConnection(configuration.ConnectionString);
        try
        {
            connection.Open();
            using var command = new NpgsqlCommand(
                "SELECT pg_advisory_lock(@namespace, hashtext(current_schema()))", connection)
            {
                // Cold initialization may take longer than a normal query. The other host must
                // finish before this host inspects tables; process/session termination releases it.
                CommandTimeout = 0
            };
            command.Parameters.AddWithValue("namespace", LockNamespace);
            command.ExecuteNonQuery();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }
}
