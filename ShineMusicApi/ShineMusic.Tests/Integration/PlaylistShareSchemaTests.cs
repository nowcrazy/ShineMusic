using Microsoft.Extensions.Logging.Abstractions;
using ShineMusic.Repository.Data;
using ShineMusic.Tests.Infrastructure;
using Xunit;

namespace ShineMusic.Tests.Integration;

public sealed class PlaylistShareSchemaTests
{
    [Fact]
    public void Existing_playlist_schema_gets_nullable_token_and_unique_index_without_changing_old_columns_or_rows()
    {
        using var database = new PostgresTestDatabase();
        using var db = database.CreateClient();
        db.Ado.ExecuteCommand("CREATE TABLE user_playlists (id uuid PRIMARY KEY, name text NOT NULL, description text NULL)");
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var description = new string('x', 600);
        db.Ado.ExecuteCommand("INSERT INTO user_playlists (id, name, description) VALUES (@id, @name, @description)",
            new { id = first, name = "Existing playlist", description });
        db.Ado.ExecuteCommand("INSERT INTO user_playlists (id, name) VALUES (@id, @name)",
            new { id = second, name = "Second playlist" });

        SqlSugarSchemaBootstrap.EnsurePlaylistShareColumn(db, NullLogger.Instance);
        SqlSugarSchemaBootstrap.EnsurePlaylistShareColumn(db, NullLogger.Instance);

        Assert.Equal(2, Convert.ToInt32(db.Ado.GetScalar("SELECT count(*) FROM user_playlists WHERE share_token IS NULL")));
        Assert.Equal(description, db.Ado.GetScalar("SELECT description FROM user_playlists WHERE id = @id", new { id = first }));
        Assert.Equal("text", db.Ado.GetScalar("SELECT data_type FROM information_schema.columns WHERE table_schema = current_schema() AND table_name = 'user_playlists' AND column_name = 'description'"));
        Assert.Equal("YES", db.Ado.GetScalar("SELECT is_nullable FROM information_schema.columns WHERE table_schema = current_schema() AND table_name = 'user_playlists' AND column_name = 'share_token'"));
        var token = new string('a', 43);
        db.Ado.ExecuteCommand("UPDATE user_playlists SET share_token = @token WHERE id = @id", new { token, id = first });
        Assert.ThrowsAny<Exception>(() => db.Ado.ExecuteCommand(
            "UPDATE user_playlists SET share_token = @token WHERE id = @id", new { token, id = second }));
        SqlSugarSchemaBootstrap.EnsurePlaylistShareColumn(db, NullLogger.Instance);
        Assert.Equal(token, db.Ado.GetScalar("SELECT share_token FROM user_playlists WHERE id = @id", new { id = first }));
        Assert.Equal(1, Convert.ToInt32(db.Ado.GetScalar("SELECT count(*) FROM pg_indexes WHERE schemaname = current_schema() AND indexname = 'ux_user_playlists_share_token'")));
    }
}
