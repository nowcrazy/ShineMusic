using Microsoft.Extensions.Logging.Abstractions;
using ShineMusic.Model.Entities;
using ShineMusic.Repository.Data;
using SqlSugar;
using Xunit;

namespace ShineMusic.Tests.Infrastructure;

public sealed class PlaylistDownloadQueueSchemaTests
{
    private const string QueueIndex = "ix_playlist_download_queue_items_status_created_at_utc";

    [Fact]
    public void Fresh_bootstrap_creates_the_queue_status_index()
    {
        using var database = new PostgresTestDatabase();
        using var db = database.CreateClient();

        SqlSugarSchemaBootstrap.Initialize(db, NullLogger.Instance);

        AssertQueueIndex(db);
    }

    [Fact]
    public void Existing_schema_repairs_a_missing_index_and_restarts_without_changing_queue_rows()
    {
        using var database = new PostgresTestDatabase();
        using var db = database.CreateClient();
        SqlSugarSchemaBootstrap.Initialize(db, NullLogger.Instance);
        db.Ado.ExecuteCommand($"DROP INDEX IF EXISTS {QueueIndex}");
        var row = new PlaylistDownloadQueueItem
        {
            UserId = Guid.NewGuid(),
            Title = "Keep existing queue item",
            ArtistsJson = "[\"Existing artist\"]",
            SourcePlatform = "netease",
            SearchDiagnosticsJson = new string('x', 600),
            CreatedAtUtc = new DateTime(2026, 12, 16, 1, 2, 3, DateTimeKind.Utc),
            UpdatedAtUtc = new DateTime(2026, 12, 16, 4, 5, 6, DateTimeKind.Utc)
        };
        db.Insertable(row).ExecuteCommand();

        SqlSugarSchemaBootstrap.Initialize(db, NullLogger.Instance);
        AssertQueueIndex(db);
        SqlSugarSchemaBootstrap.Initialize(db, NullLogger.Instance);
        AssertQueueIndex(db);

        var retained = Assert.Single(db.Queryable<PlaylistDownloadQueueItem>().ToList());
        Assert.Equal(row.Id, retained.Id);
        Assert.Equal(row.Title, retained.Title);
        Assert.Equal(row.ArtistsJson, retained.ArtistsJson);
        Assert.Equal(row.SearchDiagnosticsJson, retained.SearchDiagnosticsJson);
        Assert.Equal(row.Status, retained.Status);
        Assert.Equal(row.CreatedAtUtc, retained.CreatedAtUtc);
        Assert.Equal(row.UpdatedAtUtc, retained.UpdatedAtUtc);
    }

    [Fact]
    public void Existing_schema_creates_a_missing_queue_table_and_keeps_its_index_on_restart()
    {
        using var database = new PostgresTestDatabase();
        using var db = database.CreateClient();
        SqlSugarSchemaBootstrap.Initialize(db, NullLogger.Instance);
        db.Ado.ExecuteCommand("DROP TABLE playlist_download_queue_items");

        SqlSugarSchemaBootstrap.Initialize(db, NullLogger.Instance);
        AssertQueueIndex(db);
        SqlSugarSchemaBootstrap.Initialize(db, NullLogger.Instance);
        AssertQueueIndex(db);
    }

    private static void AssertQueueIndex(ISqlSugarClient db)
    {
        var definitions = db.Ado.SqlQuery<string>("""
            SELECT indexdef FROM pg_indexes
            WHERE schemaname = current_schema()
              AND tablename = 'playlist_download_queue_items'
              AND indexname = @name
            """, new { name = QueueIndex });
        var definition = Assert.Single(definitions);
        Assert.Contains("USING btree (status, created_at_utc)", definition, StringComparison.Ordinal);
    }
}
