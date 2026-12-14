using ShineMusic.Model.Entities;
using ShineMusic.Service.PlaylistImport;
using Xunit;

namespace ShineMusic.Tests.Acceptance;

[Collection("Source download database acceptance")]
public sealed class PlaylistBatchBoundaryTests
{
    [Fact]
    public async Task Matching_crosses_400_keys_and_import_crosses_50_row_writes_without_per_row_roundtrips()
    {
        using var fixture = PlaylistBatchTestData.Fixture();
        var catalog = PlaylistBatchTestData.SeedCatalog(fixture,
            Enumerable.Range(0, 401).Select(index => "Boundary song " + index).ToArray());
        var previewPlaylist = new ParsedPlaylist("matching boundary", null, null,
            catalog.Select((track, index) => PlaylistBatchTestData.Input(track.Title, "known-" + index)).ToArray());
        var selects = 0;
        fixture.Db.Aop.OnLogExecuting = (sql, _) =>
        {
            if (sql.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)) selects++;
        };

        var preview = await PlaylistBatchTestData.Service(fixture, previewPlaylist)
            .ParsePreviewAsync(PlaylistBatchTestData.Url, Guid.Empty, default);
        fixture.Db.Aop.OnLogExecuting = null;
        Assert.Equal(catalog.Select(track => (Guid?)track.Id), preview.Tracks.Select(track => track.MatchedTrackId));
        // 401 distinct titles and candidate IDs require two queries each;
        // the shared album requires one. No legacy per-row comparison runs.
        Assert.Equal(5 + 2 + 2, selects); // two mapping batches, two published-asset batches.

        var importPlaylist = new ParsedPlaylist("write boundary", null, null,
            catalog.Take(51).Select((track, index) => PlaylistBatchTestData.Input(track.Title, "known-" + index))
                .Concat(Enumerable.Range(0, 51).Select(index => PlaylistBatchTestData.Input("Missing boundary " + index, "missing-" + index)))
                .ToArray());
        var linkInserts = 0;
        var pendingInserts = 0;
        fixture.Db.Aop.OnLogExecuting = (sql, _) =>
        {
            if (!sql.TrimStart().StartsWith("INSERT", StringComparison.OrdinalIgnoreCase)) return;
            if (sql.Contains("user_playlist_tracks", StringComparison.OrdinalIgnoreCase)) linkInserts++;
            if (sql.Contains("user_playlist_pending_tracks", StringComparison.OrdinalIgnoreCase)) pendingInserts++;
        };
        var imported = await PlaylistBatchTestData.Service(fixture, importPlaylist)
            .ImportAsync(PlaylistBatchTestData.Url, null, Guid.Empty, false, default);
        fixture.Db.Aop.OnLogExecuting = null;

        Assert.Equal(102, imported.Total);
        Assert.Equal(51, imported.Matched);
        Assert.Equal(51, imported.Pending);
        Assert.Equal(2, linkInserts);
        Assert.Equal(2, pendingInserts);
        var links = fixture.Db.Queryable<UserPlaylistTrack>().Where(row => row.PlaylistId == imported.PlaylistId)
            .OrderBy(row => row.SortOrder).ToList();
        var pending = fixture.Db.Queryable<UserPlaylistPendingTrack>().Where(row => row.PlaylistId == imported.PlaylistId)
            .OrderBy(row => row.SortOrder).ToList();
        Assert.Equal(catalog.Take(51).Select(track => track.Id), links.Select(row => row.TrackId));
        Assert.Equal(Enumerable.Range(0, 51), links.Select(row => row.SortOrder));
        Assert.Equal(Enumerable.Range(51, 51), pending.Select(row => row.SortOrder));
        Assert.Empty(fixture.Bus.Messages);
        Assert.Equal(0, fixture.Db.Queryable<ExternalDownloadTask>().Count());
    }
}
