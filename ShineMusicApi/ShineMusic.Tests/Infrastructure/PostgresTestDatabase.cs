using System.Text.Json;
using Npgsql;
using SqlSugar;

namespace ShineMusic.Tests.Infrastructure;

/// <summary>Creates an isolated PostgreSQL schema for one test and removes it on disposal.</summary>
internal sealed class PostgresTestDatabase : IDisposable
{
    private readonly string schema;
    private readonly string adminConnectionString;
    private readonly string testConnectionString;
    private bool disposed;

    /// <summary>Schema-scoped connection string for API integration hosts using this isolated test schema.</summary>
    public string ConnectionString => testConnectionString;
    public PostgresTestDatabase()
    {
        AppContext.SetSwitch("Npgsql.EnableLegacyTimestampBehavior", false);
        var configured = TestPostgresServer.GetConnectionString();
        var configuredBuilder = new NpgsqlConnectionStringBuilder(configured);

        schema = "test_" + Guid.NewGuid().ToString("N");
        var adminBuilder = new NpgsqlConnectionStringBuilder(configuredBuilder.ConnectionString)
        {
            Pooling = false,
            SearchPath = "public"
        };
        adminConnectionString = adminBuilder.ConnectionString;

        using (var connection = new NpgsqlConnection(adminConnectionString))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = $"CREATE SCHEMA \"{schema}\"";
            command.ExecuteNonQuery();
        }

        var testBuilder = new NpgsqlConnectionStringBuilder(configuredBuilder.ConnectionString)
        {
            SearchPath = schema,
            Pooling = true
        };
        testConnectionString = testBuilder.ConnectionString;
    }

    public SqlSugarClient CreateClient()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var client = new SqlSugarClient(new ConnectionConfig
        {
            ConnectionString = testConnectionString,
            DbType = DbType.PostgreSQL,
            IsAutoCloseConnection = true,
            InitKeyType = InitKeyType.Attribute,
            ConfigureExternalServices = new ConfigureExternalServices
            {
                EntityNameService = (_, entity) => entity.DbTableName = JsonNamingPolicy.SnakeCaseLower.ConvertName(entity.DbTableName),
                EntityService = (property, column) => column.DbColumnName = JsonNamingPolicy.SnakeCaseLower.ConvertName(property.Name)
            }
        });
        client.Aop.OnLogExecuting = (_, _) => AppContext.SetSwitch("Npgsql.EnableLegacyTimestampBehavior", false);
        return client;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;

        using (var pooledConnection = new NpgsqlConnection(testConnectionString))
            NpgsqlConnection.ClearPool(pooledConnection);

        using var connection = new NpgsqlConnection(adminConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE";
        command.ExecuteNonQuery();
    }
}
