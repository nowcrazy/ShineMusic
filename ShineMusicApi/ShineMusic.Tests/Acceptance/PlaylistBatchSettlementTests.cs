using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ShineMusic.Model.Contracts;
using ShineMusic.Model.Entities;
using ShineMusic.Service.PlaylistImport;
using ShineMusic.Service.SourceDownload;
using SqlSugar;
using Xunit;

namespace ShineMusic.Tests.Acceptance;

[Collection("Source download database acceptance")]
public sealed class PlaylistBatchSettlementTests
{
    private static PlaylistImportService Service(SourceDownloadAcceptanceFixture fixture, ISqlSugarClient? client = null)
    {
        client ??= fixture.Db;
        return new(client, [], fixture.Legacy, fixture.Aggregator(),
            new SourceDownloadService(client, fixture.Legacy, fixture.Bus, fixture.Access()),
            new PlaylistParseCache(), Options.Create(fixture.Options), NullLogger<PlaylistImportService>.Instance,
            audioStorage: PlaylistBatchTestData.Storage(fixture));
    }

    private static UserPlaylist Playlist(SourceDownloadAcceptanceFixture fixture)
    {
        fixture.Db.CodeFirst.InitTables<UserPlaylist, UserPlaylistPendingTrack, UserPlaylistTrack>();
        fixture.Db.CodeFirst.InitTables<Track, Artist, TrackArtist, Album>();
        var playlist = new UserPlaylist { Name = "batch settlement", UserId = Guid.NewGuid() };
        fixture.Db.Insertable(playlist).ExecuteCommand();
        return playlist;
    }

    private static UserPlaylistPendingTrack Pending(Guid playlistId, int order, string status = "downloading", Guid? taskId = null) =>
        new()
        {
            PlaylistId = playlistId, Title = "pending " + order, ArtistsJson = "[]", SourcePlatform = "test",
            SortOrder = order, Status = status, DownloadTaskId = taskId,
            CreatedAtUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            // Keep sub-second precision so parameterized updates compare against the same PostgreSQL timestamp value.
            // This exercises exact snapshot fencing without relying on timestamp truncation.
            UpdatedAtUtc = new DateTime(2026, 1, 1, 0, 0, 0, 123, DateTimeKind.Utc)
        };

    private static ExternalDownloadTask TaskRow(string status, Guid? importId = null) => new()
    {
        SourceProvider = "test", ProviderTrackId = Guid.NewGuid().ToString("N"),
        Status = status, ImportItemId = importId, CreatedByUserId = Guid.NewGuid()
    };

    private static LibraryImportItem Import(string status, Guid? publishedTrackId = null) => new()
    {
        DisplayName = "settlement.flac", SourceStorageKey = "settlement.flac", ContentHash = Guid.NewGuid().ToString("N"),
        Status = status, PublishedTrackId = publishedTrackId
    };

    private static void SeedPlayableTarget(SourceDownloadAcceptanceFixture fixture, Guid trackId,
        params UserPlaylistPendingTrack[] rows)
    {
        var title = "Settlement song " + trackId.ToString("N");
        if (!fixture.Db.Queryable<Track>().Any(track => track.Id == trackId))
        {
            var track = new Track { Id = trackId, Title = title, DurationMs = 180000, PublishedAt = DateTimeOffset.UtcNow };
            var artist = new Artist { Name = "Settlement artist" };
            fixture.Db.Insertable(track).ExecuteCommand();
            fixture.Db.Insertable(artist).ExecuteCommand();
            fixture.Db.Insertable(new TrackArtist { ArtistId = artist.Id, TrackId = trackId }).ExecuteCommand();
            PlaylistBatchTestData.SeedAudio(fixture, [track]);
        }
        foreach (var row in rows)
        {
            row.Title = title;
            row.ArtistsJson = "[\"Settlement artist\"]";
            row.DurationMs = 180000;
        }
    }

    private static UserPlaylistPendingTrack SeedPublished(SourceDownloadAcceptanceFixture fixture, Guid playlistId, int order, Guid trackId)
    {
        var import = Import(LibraryImportItemStatuses.Published, trackId);
        var task = TaskRow(ExternalDownloadTaskStatuses.Completed, import.Id);
        var pending = Pending(playlistId, order, taskId: task.Id);
        SeedPlayableTarget(fixture, trackId, pending);
        fixture.Db.Insertable(import).ExecuteCommand();
        fixture.Db.Insertable(task).ExecuteCommand();
        fixture.Db.Insertable(pending).ExecuteCommand();
        return pending;
    }

    [Fact]
    public async Task Published_rows_use_batched_reads_and_preserve_first_occurrence_and_existing_link_position()
    {
        using var fixture = new SourceDownloadAcceptanceFixture();
        var playlist = Playlist(fixture);
        var trackIds = Enumerable.Range(0, 12).Select(_ => Guid.NewGuid()).ToArray();
        fixture.Db.Insertable(new UserPlaylistTrack
        {
            PlaylistId = playlist.Id, TrackId = trackIds[0], SortOrder = 999, AddedAtUtc = DateTime.UtcNow
        }).ExecuteCommand();
        // Reversed physical insertion order must not change which duplicate occurrence supplies SortOrder.
        foreach (var order in Enumerable.Range(0, 120).Reverse())
            SeedPublished(fixture, playlist.Id, order, trackIds[order % trackIds.Length]);
        var selects = 0;
        fixture.Db.Aop.OnLogExecuting = (sql, _) =>
        {
            if (sql.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)) selects++;
        };
        await Service(fixture).ResolvePendingAsync(playlist.Id, default);
        fixture.Db.Aop.OnLogExecuting = null;

        Assert.Equal(7, selects); // pending, tasks, imports, titles, artists, assets and existing links.
        Assert.Empty(fixture.Db.Queryable<UserPlaylistPendingTrack>().ToList());
        var links = fixture.Db.Queryable<UserPlaylistTrack>().ToList();
        Assert.Equal(trackIds.Length, links.Count);
        Assert.Equal(999, Assert.Single(links, link => link.TrackId == trackIds[0]).SortOrder);
        for (var index = 1; index < trackIds.Length; index++)
            Assert.Equal(index, Assert.Single(links, link => link.TrackId == trackIds[index]).SortOrder);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Failed_pending_follows_same_task_recovery_and_settles_once_without_reordering(
        bool needsReview, bool alreadyLinked)
    {
        using var fixture = new SourceDownloadAcceptanceFixture();
        var playlist = Playlist(fixture);
        var task = TaskRow(ExternalDownloadTaskStatuses.Failed);
        var trackId = Guid.NewGuid();
        var addedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var before = new UserPlaylistTrack { PlaylistId = playlist.Id, TrackId = Guid.NewGuid(), SortOrder = 0, AddedAtUtc = addedAt };
        var after = new UserPlaylistTrack { PlaylistId = playlist.Id, TrackId = Guid.NewGuid(), SortOrder = 20, AddedAtUtc = addedAt };
        fixture.Db.Insertable(new[] { before, after }).ExecuteCommand();
        if (alreadyLinked)
            fixture.Db.Insertable(new UserPlaylistTrack
            {
                PlaylistId = playlist.Id, TrackId = trackId, SortOrder = 2
            }).ExecuteCommand();
        fixture.Db.Insertable(task).ExecuteCommand();
        var rows = new[] { Pending(playlist.Id, 7, "failed", task.Id), Pending(playlist.Id, 9, "failed", task.Id) };
        SeedPlayableTarget(fixture, trackId, rows);
        fixture.Db.Insertable(rows).ExecuteCommand();
        var service = Service(fixture);

        async Task AssertPendingAfterSettlementAsync(string expectedStatus)
        {
            // Exercise the background selector too: a failed row must be revisited without rematching
            // or creating a replacement task. Repeated delivery must preserve the original links.
            for (var repeat = 0; repeat < 2; repeat++)
            {
                var outcome = await service.BackfillPendingAsync(1, TimeSpan.FromSeconds(10), default);
                Assert.Equal(0, outcome.Processed);
            }
            var saved = fixture.Db.Queryable<UserPlaylistPendingTrack>().OrderBy(item => item.SortOrder).ToList();
            Assert.Equal(rows.Length, saved.Count);
            for (var index = 0; index < rows.Length; index++)
            {
                Assert.Equal(rows[index].Id, saved[index].Id);
                Assert.Equal(task.Id, saved[index].DownloadTaskId);
                Assert.Equal(rows[index].PlaylistId, saved[index].PlaylistId);
                Assert.Equal(rows[index].SortOrder, saved[index].SortOrder);
                Assert.Equal(rows[index].Title, saved[index].Title);
                Assert.Equal(expectedStatus, saved[index].Status);
            }
            Assert.Equal(task.Id, Assert.Single(fixture.Db.Queryable<ExternalDownloadTask>().ToList()).Id);
            Assert.Equal(alreadyLinked ? 3 : 2, fixture.Db.Queryable<UserPlaylistTrack>().Count());
            Assert.Empty(fixture.Bus.Messages);
        }

        await AssertPendingAfterSettlementAsync("failed");
        // These isolated database transitions model retry/download/import outcomes. This test
        // verifies settlement, not the retry endpoint or real provider availability.
        foreach (var status in new[] { ExternalDownloadTaskStatuses.Queued, ExternalDownloadTaskStatuses.Downloading,
                     ExternalDownloadTaskStatuses.ImportQueued })
        {
            fixture.Db.Updateable<ExternalDownloadTask>().SetColumns(item => item.Status == status)
                .Where(item => item.Id == task.Id).ExecuteCommand();
            await AssertPendingAfterSettlementAsync("downloading");
        }

        var import = Import(needsReview ? LibraryImportItemStatuses.PendingReview : LibraryImportItemStatuses.Published,
            needsReview ? null : trackId);
        fixture.Db.Insertable(import).ExecuteCommand();
        fixture.Db.Updateable<ExternalDownloadTask>()
            .SetColumns(item => item.Status == ExternalDownloadTaskStatuses.Completed)
            .SetColumns(item => item.ImportItemId == import.Id)
            .Where(item => item.Id == task.Id).ExecuteCommand();
        if (needsReview)
        {
            await AssertPendingAfterSettlementAsync("needs_review");
            import.Status = LibraryImportItemStatuses.Published;
            import.PublishedTrackId = trackId;
            fixture.Db.Updateable(import).ExecuteCommand();
        }

        for (var repeat = 0; repeat < 2; repeat++)
            await service.BackfillPendingAsync(1, TimeSpan.FromSeconds(10), default);

        Assert.Empty(fixture.Db.Queryable<UserPlaylistPendingTrack>().ToList());
        var links = fixture.Db.Queryable<UserPlaylistTrack>().OrderBy(item => item.SortOrder).ToList();
        Assert.Equal(new[] { before.TrackId, trackId, after.TrackId }, links.Select(item => item.TrackId).ToArray());
        Assert.Equal(new[] { 0, alreadyLinked ? 2 : 7, 20 }, links.Select(item => item.SortOrder).ToArray());
        Assert.Equal((before.PlaylistId, before.TrackId), (links[0].PlaylistId, links[0].TrackId));
        Assert.Equal((after.PlaylistId, after.TrackId), (links[2].PlaylistId, links[2].TrackId));
        Assert.Equal(before.AddedAtUtc, links[0].AddedAtUtc);
        Assert.Equal(after.AddedAtUtc, links[2].AddedAtUtc);
        var savedTask = Assert.Single(fixture.Db.Queryable<ExternalDownloadTask>().ToList());
        Assert.Equal(task.Id, savedTask.Id);
        Assert.Equal(import.Id, savedTask.ImportItemId);
        Assert.Empty(fixture.Bus.Messages);
    }

    [Fact]
    public async Task Duplicate_download_failure_rematches_in_one_batch_before_promotion()
    {
        using var fixture = new SourceDownloadAcceptanceFixture();
        var playlist = Playlist(fixture);
        fixture.Db.CodeFirst.InitTables<Track, Artist, TrackArtist, Album>();
        var track = new Track { Title = "shared song", DurationMs = 120000, PublishedAt = DateTimeOffset.UtcNow };
        var artist = new Artist { Name = "shared artist" };
        fixture.Db.Insertable(track).ExecuteCommand();
        fixture.Db.Insertable(artist).ExecuteCommand();
        fixture.Db.Insertable(new TrackArtist { TrackId = track.Id, ArtistId = artist.Id }).ExecuteCommand();
        PlaylistBatchTestData.SeedAudio(fixture, [track]);
        for (var order = 0; order < 30; order++)
        {
            var task = TaskRow(ExternalDownloadTaskStatuses.Failed);
            task.ErrorCode = ErrorCodes.SourceDuplicate;
            fixture.Db.Insertable(task).ExecuteCommand();
            var pending = Pending(playlist.Id, order, "failed", task.Id);
            pending.Title = track.Title;
            pending.ArtistsJson = "[\"shared artist\"]";
            pending.DurationMs = 120000;
            fixture.Db.Insertable(pending).ExecuteCommand();
        }
        var selects = 0;
        fixture.Db.Aop.OnLogExecuting = (sql, _) =>
        {
            if (sql.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)) selects++;
        };
        await Service(fixture).ResolvePendingAsync(playlist.Id, default);
        fixture.Db.Aop.OnLogExecuting = null;
        Assert.InRange(selects, 1, 7);
        Assert.Empty(fixture.Db.Queryable<UserPlaylistPendingTrack>().ToList());
        var link = Assert.Single(fixture.Db.Queryable<UserPlaylistTrack>().ToList());
        Assert.Equal(track.Id, link.TrackId);
        Assert.Equal(0, link.SortOrder);
    }

    [Fact]
    public async Task Rematch_keeps_active_downloads_and_review_while_requeuing_other_unmatched_rows()
    {
        using var fixture = new SourceDownloadAcceptanceFixture();
        var playlist = Playlist(fixture);
        var active = TaskRow(ExternalDownloadTaskStatuses.Queued);
        var reviewImport = Import(LibraryImportItemStatuses.PendingReview);
        var review = TaskRow(ExternalDownloadTaskStatuses.Completed, reviewImport.Id);
        var rejectedImport = Import(LibraryImportItemStatuses.Rejected);
        var rejected = TaskRow(ExternalDownloadTaskStatuses.Completed, rejectedImport.Id);
        fixture.Db.Insertable(new[] { active, review, rejected }).ExecuteCommand();
        fixture.Db.Insertable(new[] { reviewImport, rejectedImport }).ExecuteCommand();
        var rows = new[]
        {
            Pending(playlist.Id, 0, "downloading", active.Id), Pending(playlist.Id, 1, "needs_review", review.Id),
            Pending(playlist.Id, 2, "rejected", rejected.Id), Pending(playlist.Id, 3, "skipped"),
            Pending(playlist.Id, 4, "no_source")
        };
        fixture.Db.Insertable(rows).ExecuteCommand();
        var result = await Service(fixture).RematchPendingAsync(playlist.Id, default);
        Assert.Equal(5, result.Total);
        Assert.Equal(0, result.Promoted);
        Assert.Equal(3, result.Retried);
        Assert.Equal(2, result.Unchanged);
        var saved = fixture.Db.Queryable<UserPlaylistPendingTrack>().OrderBy(item => item.SortOrder).ToList();
        Assert.Equal("downloading", saved[0].Status);
        Assert.Equal("needs_review", saved[1].Status);
        Assert.All(saved.Skip(2), row => { Assert.Equal("pending", row.Status); Assert.Null(row.DownloadTaskId); });
        Assert.Empty(fixture.Bus.Messages);
    }

    [Fact]
    public async Task Requeue_fence_does_not_overwrite_a_task_attached_after_the_matching_snapshot()
    {
        using var fixture = new SourceDownloadAcceptanceFixture();
        var playlist = Playlist(fixture);
        var pending = Pending(playlist.Id, 0, "no_source");
        fixture.Db.Insertable(pending).ExecuteCommand();
        var newTask = Guid.NewGuid();
        var changed = false;
        fixture.Db.Aop.OnLogExecuting = (sql, _) =>
        {
            if (changed || !sql.TrimStart().StartsWith("UPDATE", StringComparison.OrdinalIgnoreCase)
                || !sql.Contains("user_playlist_pending_tracks", StringComparison.OrdinalIgnoreCase)) return;
            changed = true;
            using var concurrent = new SqlSugarClient(fixture.Db.CurrentConnectionConfig);
            concurrent.Updateable<UserPlaylistPendingTrack>()
                .SetColumns(item => item.Status == "downloading")
                .SetColumns(item => item.DownloadTaskId == newTask)
                .SetColumns(item => item.UpdatedAtUtc == pending.UpdatedAtUtc.AddSeconds(5))
                .Where(item => item.Id == pending.Id).ExecuteCommand();
        };
        var result = await Service(fixture).RematchPendingAsync(playlist.Id, default);
        fixture.Db.Aop.OnLogExecuting = null;
        Assert.True(changed);
        Assert.Equal(0, result.Retried);
        Assert.Equal(1, result.Unchanged);
        var saved = fixture.Db.Queryable<UserPlaylistPendingTrack>().Single(item => item.Id == pending.Id);
        Assert.Equal("downloading", saved.Status);
        Assert.Equal(newTask, saved.DownloadTaskId);
    }

    [Fact]
    public async Task Promotion_fence_rejects_an_edited_pending_and_does_not_create_its_link()
    {
        using var fixture = new SourceDownloadAcceptanceFixture();
        var playlist = Playlist(fixture);
        var pending = SeedPublished(fixture, playlist.Id, 0, Guid.NewGuid());
        var changed = false;
        fixture.Db.Aop.OnLogExecuting = (sql, _) =>
        {
            // Pending rows have already been read; change them before the import snapshot read,
            // while no promotion write transaction has begun; PostgreSQL can observe the concurrent edit before mutation.
            if (changed || !sql.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)
                || !sql.Contains("library_import_items", StringComparison.OrdinalIgnoreCase)) return;
            changed = true;
            using var concurrent = new SqlSugarClient(fixture.Db.CurrentConnectionConfig);
            concurrent.Updateable<UserPlaylistPendingTrack>()
                .SetColumns(item => item.Status == "skipped")
                .SetColumns(item => item.UpdatedAtUtc == pending.UpdatedAtUtc.AddSeconds(5))
                .Where(item => item.Id == pending.Id).ExecuteCommand();
        };
        await Service(fixture).ResolvePendingAsync(playlist.Id, default);
        fixture.Db.Aop.OnLogExecuting = null;
        Assert.True(changed);
        Assert.Equal("skipped", fixture.Db.Queryable<UserPlaylistPendingTrack>().Single(item => item.Id == pending.Id).Status);
        Assert.Empty(fixture.Db.Queryable<UserPlaylistTrack>().ToList());
    }

    [Theory]
    [InlineData("processing_failed", true)]
    [InlineData("published", false)]
    public async Task Association_alone_does_not_promote_failed_or_unplayable_targets(string status, bool keepAudio)
    {
        using var fixture = new SourceDownloadAcceptanceFixture();
        var playlist = Playlist(fixture);
        var trackId = Guid.NewGuid();
        var pending = SeedPublished(fixture, playlist.Id, 0, trackId);
        fixture.Db.Updateable<LibraryImportItem>().SetColumns(row => row.Status == status)
            .Where(row => row.PublishedTrackId == trackId).ExecuteCommand();
        if (!keepAudio)
            File.Delete(Path.Combine(fixture.Root, trackId.ToString("N") + ".flac"));

        await Service(fixture).ResolvePendingAsync(playlist.Id, default);

        Assert.Equal(pending.Id, Assert.Single(fixture.Db.Queryable<UserPlaylistPendingTrack>().ToList()).Id);
        Assert.Empty(fixture.Db.Queryable<UserPlaylistTrack>().ToList());
    }

    [Fact]
    public async Task Failed_link_insert_rolls_back_all_claimed_pending_deletions()
    {
        using var fixture = new SourceDownloadAcceptanceFixture();
        var playlist = Playlist(fixture);
        var first = SeedPublished(fixture, playlist.Id, 0, Guid.NewGuid());
        var second = SeedPublished(fixture, playlist.Id, 1, Guid.NewGuid());
        fixture.Db.Ado.ExecuteCommand("""
            CREATE OR REPLACE FUNCTION fail_settlement_link() RETURNS trigger
            LANGUAGE plpgsql AS $function$
            BEGIN
                RAISE EXCEPTION 'injected link failure';
            END;
            $function$
            """);
        fixture.Db.Ado.ExecuteCommand("""
            CREATE TRIGGER fail_settlement_link
            BEFORE INSERT ON user_playlist_tracks
            FOR EACH ROW EXECUTE FUNCTION fail_settlement_link()
            """);
        await Assert.ThrowsAnyAsync<Exception>(() => Service(fixture).ResolvePendingAsync(playlist.Id, default));
        var remaining = fixture.Db.Queryable<UserPlaylistPendingTrack>().ToList();
        Assert.Equal(2, remaining.Count);
        Assert.Contains(remaining, item => item.Id == first.Id);
        Assert.Contains(remaining, item => item.Id == second.Id);
        Assert.Empty(fixture.Db.Queryable<UserPlaylistTrack>().ToList());
    }

    [Fact]
    public async Task Concurrent_settlers_do_not_duplicate_links_or_drop_pending_rows()
    {
        using var fixture = new SourceDownloadAcceptanceFixture();
        var playlist = Playlist(fixture);
        var trackId = Guid.NewGuid();
        SeedPublished(fixture, playlist.Id, 0, trackId);
        SeedPublished(fixture, playlist.Id, 1, trackId);
        using var secondClient = new SqlSugarClient(fixture.Db.CurrentConnectionConfig);
        await Task.WhenAll(
            Task.Run(() => Service(fixture).ResolvePendingAsync(playlist.Id, default)),
            Task.Run(() => Service(fixture, secondClient).ResolvePendingAsync(playlist.Id, default)))
            .WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Empty(fixture.Db.Queryable<UserPlaylistPendingTrack>().ToList());
        var link = Assert.Single(fixture.Db.Queryable<UserPlaylistTrack>().ToList());
        Assert.Equal(trackId, link.TrackId);
        Assert.Equal(0, link.SortOrder);
    }

    [Fact]
    public async Task A_deleted_playlist_does_not_acquire_orphan_links()
    {
        using var fixture = new SourceDownloadAcceptanceFixture();
        Playlist(fixture);
        var missingPlaylist = Guid.NewGuid();
        var pending = SeedPublished(fixture, missingPlaylist, 0, Guid.NewGuid());
        await Service(fixture).ResolvePendingAsync(missingPlaylist, default);
        Assert.Equal(pending.Id, Assert.Single(fixture.Db.Queryable<UserPlaylistPendingTrack>().ToList()).Id);
        Assert.Empty(fixture.Db.Queryable<UserPlaylistTrack>().ToList());
    }

    [Fact]
    public async Task Requeue_updates_multiple_fenced_chunks_with_each_rows_own_snapshot()
    {
        using var fixture = new SourceDownloadAcceptanceFixture();
        var playlist = Playlist(fixture);
        var rows = Enumerable.Range(0, 205).Select(index =>
        {
            var row = Pending(playlist.Id, index, index % 2 == 0 ? "no_source" : "skipped",
                index % 3 == 0 ? Guid.NewGuid() : null);
            row.UpdatedAtUtc = row.UpdatedAtUtc.AddSeconds(index);
            return row;
        }).ToArray();
        foreach (var batch in rows.Chunk(50)) fixture.Db.Insertable(batch).ExecuteCommand();
        var updates = 0;
        fixture.Db.Aop.OnLogExecuting = (sql, _) =>
        {
            if (sql.TrimStart().StartsWith("UPDATE", StringComparison.OrdinalIgnoreCase)
                && sql.Contains("user_playlist_pending_tracks", StringComparison.OrdinalIgnoreCase)) updates++;
        };
        var result = await Service(fixture).RematchPendingAsync(playlist.Id, default);
        fixture.Db.Aop.OnLogExecuting = null;

        Assert.Equal(rows.Length, result.Total);
        Assert.Equal(rows.Length, result.Retried);
        Assert.Equal(0, result.Unchanged);
        Assert.Equal(3, updates);
        var saved = fixture.Db.Queryable<UserPlaylistPendingTrack>().ToList();
        Assert.Equal(rows.Length, saved.Count);
        Assert.All(saved, row =>
        {
            Assert.Equal("pending", row.Status);
            Assert.Null(row.DownloadTaskId);
        });
    }

    [Fact]
    public async Task Settlement_inside_existing_transaction_leaves_commit_and_rollback_to_the_caller()
    {
        using var fixture = new SourceDownloadAcceptanceFixture();
        var playlist = Playlist(fixture);
        var pending = SeedPublished(fixture, playlist.Id, 0, Guid.NewGuid());
        await fixture.Db.Ado.BeginTranAsync();
        try
        {
            await Service(fixture).ResolvePendingAsync(playlist.Id, default);
            Assert.NotNull(fixture.Db.Ado.Transaction);
            Assert.Empty(fixture.Db.Queryable<UserPlaylistPendingTrack>().ToList());
            Assert.Single(fixture.Db.Queryable<UserPlaylistTrack>().ToList());
            await fixture.Db.Ado.RollbackTranAsync();
        }
        finally
        {
            if (fixture.Db.Ado.Transaction is not null) await fixture.Db.Ado.RollbackTranAsync();
        }

        Assert.Equal(pending.Id, Assert.Single(fixture.Db.Queryable<UserPlaylistPendingTrack>().ToList()).Id);
        Assert.Empty(fixture.Db.Queryable<UserPlaylistTrack>().ToList());
    }
}
