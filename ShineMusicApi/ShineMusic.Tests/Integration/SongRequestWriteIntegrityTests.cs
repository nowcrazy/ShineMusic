using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using ShineMusic.Api.Controllers;
using ShineMusic.Model.Contracts;
using ShineMusic.Model.Entities;
using ShineMusic.Model.Options;
using ShineMusic.Repository.Data;
using ShineMusic.Service;
using ShineMusic.Tests.Infrastructure;
using SqlSugar;
using Xunit;

namespace ShineMusic.Tests.Integration;

/// <summary>Exercises the persisted result of competing song-request and social writes.</summary>
public sealed class SongRequestWriteIntegrityTests : IDisposable
{
    private readonly PostgresTestDatabase database = new();
    private readonly SqlSugarClient db;
    private readonly Guid actor = Guid.NewGuid();
    private readonly Guid target = Guid.NewGuid();

    public SongRequestWriteIntegrityTests()
    {
        db = database.CreateClient();
        db.CodeFirst.InitTables(typeof(Track), typeof(TrackArtist), typeof(Artist), typeof(TrackGenre), typeof(MediaAsset),
            typeof(SongRequestRecord), typeof(SongRequestVote), typeof(SongRequestEventRecord),
            typeof(UserNotification), typeof(AdminAuditEntry), typeof(ApplicationUser), typeof(UserFollow));
        SqlSugarSchemaBootstrap.EnsureSongRequestUniqueness(db, NullLogger.Instance);
        db.Insertable(new ApplicationUser
        {
            Id = target, DisplayName = "Follow target", UserName = "target", Email = "target@example.test",
            PasswordHash = "test-only"
        }).ExecuteCommand();
    }

    [Fact]
    public void Active_song_index_rejects_null_and_empty_album_duplicates_but_allows_closed_history()
    {
        var active = SeedRequest(SongRequestStatuses.Open);
        _ = SeedRequest(SongRequestStatuses.Declined, album: "");
        _ = SeedRequest(SongRequestStatuses.Withdrawn);

        var error = Assert.ThrowsAny<Exception>(() => SeedRequest(SongRequestStatuses.Planned, album: ""));

        Assert.Equal(PostgresErrorCodes.UniqueViolation, Assert.IsType<PostgresException>(error.GetBaseException()).SqlState);
        var rows = db.Queryable<SongRequestRecord>().ToList();
        Assert.Equal(3, rows.Count);
        Assert.Equal(active.Id, Assert.Single(rows, row => row.Status == SongRequestStatuses.Open).Id);
    }

    [Fact]
    public void Unique_index_migration_fails_closed_without_rewriting_existing_active_duplicates()
    {
        // This schema belongs only to this test; remove the newly introduced business-key index
        // to model an existing installation from before the migration.
        var indexes = db.Ado.GetDataTable("""
            SELECT indexname FROM pg_indexes
            WHERE schemaname = current_schema() AND tablename = 'song_requests'
              AND indexdef LIKE '%normalized_title%' AND indexdef LIKE '%normalized_artist_name%'
            """);
        Assert.NotEmpty(indexes.Rows.Cast<System.Data.DataRow>());
        foreach (System.Data.DataRow row in indexes.Rows)
        {
            var name = row["indexname"].ToString()!.Replace("\"", "\"\"");
            db.Ado.ExecuteCommand($"DROP INDEX \"{name}\"");
        }
        var first = SeedRequest(SongRequestStatuses.Open);
        var second = SeedRequest(SongRequestStatuses.Planned, album: "");

        Assert.ThrowsAny<Exception>(() => SqlSugarSchemaBootstrap.EnsureSongRequestUniqueness(db, NullLogger.Instance));

        var unchanged = db.Queryable<SongRequestRecord>().ToList();
        Assert.Equal(2, unchanged.Count);
        Assert.Equal(SongRequestStatuses.Open, unchanged.Single(row => row.Id == first.Id).Status);
        Assert.Equal(SongRequestStatuses.Planned, unchanged.Single(row => row.Id == second.Id).Status);
        Assert.Empty(db.Queryable<SongRequestEventRecord>().ToList());
        Assert.Empty(db.Queryable<UserNotification>().ToList());
        Assert.Empty(db.Queryable<AdminAuditEntry>().ToList());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Both_reopen_routes_reject_a_song_already_published_in_the_library(bool patch)
    {
        var closed = SeedRequest(SongRequestStatuses.Declined, adminNote: "Original decision");
        var artist = new Artist { Name = "Singer" };
        var track = new Track { Title = "Song", PublishedAt = DateTimeOffset.UtcNow };
        db.Insertable(artist).ExecuteCommand();
        db.Insertable(track).ExecuteCommand();
        db.Insertable(new TrackArtist { TrackId = track.Id, ArtistId = artist.Id }).ExecuteCommand();

        Assert.Equal(409, Status(await Reopen(closed.Id, patch, "New source found", db)));

        var persisted = db.Queryable<SongRequestRecord>().Single(row => row.Id == closed.Id);
        Assert.Equal(SongRequestStatuses.Declined, persisted.Status);
        Assert.Equal("Original decision", persisted.AdminNote);
        Assert.Empty(db.Queryable<SongRequestEventRecord>().ToList());
        Assert.Empty(db.Queryable<UserNotification>().ToList());
        Assert.Empty(db.Queryable<AdminAuditEntry>().ToList());
    }

    [Theory]
    [InlineData(false, SongRequestStatuses.Withdrawn)]
    [InlineData(true, SongRequestStatuses.Withdrawn)]
    [InlineData(false, SongRequestStatuses.Declined)]
    [InlineData(true, SongRequestStatuses.Declined)]
    public async Task Both_reopen_routes_reject_a_song_with_an_existing_active_request(bool patch, string status)
    {
        var closed = SeedRequest(status, adminNote: "Original decision");
        var active = SeedRequest(SongRequestStatuses.Open);

        Assert.Equal(409, Status(await Reopen(closed.Id, patch, "New source found", db)));

        var persisted = db.Queryable<SongRequestRecord>().Single(row => row.Id == closed.Id);
        Assert.Equal(status, persisted.Status);
        Assert.Equal("Original decision", persisted.AdminNote);
        Assert.Equal(active.Id, Assert.Single(db.Queryable<SongRequestRecord>()
            .Where(row => row.Status == SongRequestStatuses.Open).ToList()).Id);
        Assert.Empty(db.Queryable<SongRequestEventRecord>().ToList());
        Assert.Empty(db.Queryable<UserNotification>().ToList());
        Assert.Empty(db.Queryable<AdminAuditEntry>().ToList());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Patch_reopen_requires_a_reason_without_changing_the_closed_request(string? reason)
    {
        var closed = SeedRequest(SongRequestStatuses.Declined, adminNote: "Original decision");

        Assert.Equal(400, Status(await Reopen(closed.Id, true, reason, db)));

        var persisted = db.Queryable<SongRequestRecord>().Single(row => row.Id == closed.Id);
        Assert.Equal(SongRequestStatuses.Declined, persisted.Status);
        Assert.Equal("Original decision", persisted.AdminNote);
        Assert.Empty(db.Queryable<SongRequestEventRecord>().ToList());
        Assert.Empty(db.Queryable<UserNotification>().ToList());
        Assert.Empty(db.Queryable<AdminAuditEntry>().ToList());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Both_reopen_routes_clear_the_old_note_and_record_one_reason_notification_and_audit(bool patch)
    {
        var closed = SeedRequest(SongRequestStatuses.Declined, adminNote: "Original decision");

        Assert.Equal(200, Status(await Reopen(closed.Id, patch, "  New source found  ", db)));
        var retry = Status(await Reopen(closed.Id, patch, "New source found", db));
        Assert.Contains(retry, new int?[] { 200, 409 });

        var persisted = db.Queryable<SongRequestRecord>().Single(row => row.Id == closed.Id);
        Assert.Equal(SongRequestStatuses.Open, persisted.Status);
        Assert.Null(persisted.AdminNote);
        var change = Assert.Single(db.Queryable<SongRequestEventRecord>().ToList());
        Assert.Equal(closed.Id, change.RequestId);
        Assert.Equal(SongRequestEventKinds.Reopened, change.EventKind);
        Assert.Equal(SongRequestStatuses.Declined, change.FromStatus);
        Assert.Equal(SongRequestStatuses.Open, change.ToStatus);
        Assert.Equal("New source found", change.Note);
        var notification = Assert.Single(db.Queryable<UserNotification>().ToList());
        Assert.Equal(closed.CreatedByUserId, notification.UserId);
        Assert.Equal(NotificationKinds.SongRequestReopened, notification.NotificationKind);
        Assert.Contains("New source found", notification.Body);
        Assert.Single(db.Queryable<AdminAuditEntry>().ToList());
    }

    [Fact]
    public async Task Concurrent_creates_with_null_or_blank_album_produce_one_request_and_submission_event()
    {
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<IResult> Submit(int index)
        {
            using var client = database.CreateClient();
            await start.Task;
            return await Requests().CreateRequest(new(" Song ", " singer ", index % 2 == 0 ? null : "  ", null),
                client, default);
        }

        var pending = Enumerable.Range(0, 6).Select(Submit).ToArray();
        start.SetResult();
        var statuses = (await Task.WhenAll(pending)).Select(Status).ToArray();

        Assert.Equal(1, statuses.Count(status => status == 201));
        Assert.Equal(5, statuses.Count(status => status == 409));
        var saved = Assert.Single(db.Queryable<SongRequestRecord>().ToList());
        Assert.Null(saved.NormalizedAlbumTitle);
        Assert.Equal(saved.Id, Assert.Single(db.Queryable<SongRequestEventRecord>().ToList()).RequestId);
        Assert.Empty(db.Queryable<UserNotification>().ToList());
    }

    [Fact]
    public async Task Concurrent_reopens_of_different_closed_requests_for_the_same_song_have_one_winner()
    {
        var first = SeedRequest(SongRequestStatuses.Withdrawn);
        var second = SeedRequest(SongRequestStatuses.Declined);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<IResult> Submit(Guid id, bool patch)
        {
            using var client = database.CreateClient();
            await start.Task;
            return await Reopen(id, patch, "Source available", client);
        }

        var pending = new[] { Submit(first.Id, false), Submit(second.Id, true) };
        start.SetResult();
        var statuses = (await Task.WhenAll(pending)).Select(Status).Order().ToArray();

        Assert.Equal(new int?[] { 200, 409 }, statuses);
        Assert.Single(db.Queryable<SongRequestRecord>().Where(row => row.Status == SongRequestStatuses.Open).ToList());
        Assert.Single(db.Queryable<SongRequestEventRecord>().ToList());
        Assert.Single(db.Queryable<UserNotification>().ToList());
        Assert.Single(db.Queryable<AdminAuditEntry>().ToList());
    }

    [Fact]
    public async Task Concurrent_retries_of_the_same_reopen_do_not_duplicate_events_notifications_or_audits()
    {
        var closed = SeedRequest(SongRequestStatuses.Withdrawn);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<IResult> Submit(bool patch)
        {
            using var client = database.CreateClient();
            await start.Task;
            return await Reopen(closed.Id, patch, "Source available", client);
        }

        var pending = new[] { Submit(false), Submit(true) };
        start.SetResult();
        var statuses = (await Task.WhenAll(pending)).Select(Status).ToArray();

        Assert.Contains((int?)200, statuses);
        Assert.All(statuses, status => Assert.Contains(status, new int?[] { 200, 409 }));
        Assert.Single(db.Queryable<SongRequestEventRecord>().ToList());
        Assert.Single(db.Queryable<UserNotification>().ToList());
        Assert.Single(db.Queryable<AdminAuditEntry>().ToList());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Vote_and_follow_replays_are_idempotent(bool follow)
    {
        var request = SeedRequest(SongRequestStatuses.Open);

        Assert.Equal(204, Status(await SocialWrite(follow, request.Id, db)));
        Assert.Equal(204, Status(await SocialWrite(follow, request.Id, db)));

        Assert.Equal(1, follow ? db.Queryable<UserFollow>().Count() : db.Queryable<SongRequestVote>().Count());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Only_the_target_composite_key_race_is_treated_as_idempotent(bool follow)
    {
        var request = SeedRequest(SongRequestStatuses.Open);
        using var concurrent = database.CreateClient();
        var inserted = false;
        db.Aop.OnLogExecuting = (sql, _) =>
        {
            if (!inserted && IsSocialInsert(sql, follow))
            {
                inserted = true;
                if (follow)
                    concurrent.Insertable(new UserFollow { FollowerId = actor, FolloweeId = target }).ExecuteCommand();
                else
                    concurrent.Insertable(new SongRequestVote { RequestId = request.Id, UserId = actor }).ExecuteCommand();
            }
        };
        try { Assert.Equal(204, Status(await SocialWrite(follow, request.Id, db))); }
        finally { db.Aop.OnLogExecuting = null; }

        Assert.True(inserted);
        Assert.Equal(1, follow ? db.Queryable<UserFollow>().Count() : db.Queryable<SongRequestVote>().Count());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Vote_and_follow_check_constraint_failures_propagate_without_reporting_success(bool follow)
    {
        var request = SeedRequest(SongRequestStatuses.Open);
        var table = follow ? "user_follows" : "song_request_votes";
        db.Ado.ExecuteCommand($"ALTER TABLE {table} ADD CONSTRAINT test_reject_social_write CHECK (false)");

        var error = await Assert.ThrowsAnyAsync<Exception>(() => SocialWrite(follow, request.Id, db));

        Assert.Equal(PostgresErrorCodes.CheckViolation, Assert.IsType<PostgresException>(error.GetBaseException()).SqlState);
        Assert.Equal(0, follow ? db.Queryable<UserFollow>().Count() : db.Queryable<SongRequestVote>().Count());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Vote_and_follow_unrelated_unique_constraints_propagate(bool follow)
    {
        var request = SeedRequest(SongRequestStatuses.Open);
        if (follow)
        {
            db.Insertable(new UserFollow { FollowerId = actor, FolloweeId = Guid.NewGuid() }).ExecuteCommand();
            db.Ado.ExecuteCommand("CREATE UNIQUE INDEX test_unrelated_social_unique ON user_follows (follower_id)");
        }
        else
        {
            db.Insertable(new SongRequestVote { RequestId = Guid.NewGuid(), UserId = actor }).ExecuteCommand();
            db.Ado.ExecuteCommand("CREATE UNIQUE INDEX test_unrelated_social_unique ON song_request_votes (user_id)");
        }

        var error = await Assert.ThrowsAnyAsync<Exception>(() => SocialWrite(follow, request.Id, db));

        var postgres = Assert.IsType<PostgresException>(error.GetBaseException());
        Assert.Equal(PostgresErrorCodes.UniqueViolation, postgres.SqlState);
        Assert.Equal("test_unrelated_social_unique", postgres.ConstraintName);
        Assert.Equal(1, follow ? db.Queryable<UserFollow>().Count() : db.Queryable<SongRequestVote>().Count());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Vote_and_follow_cancellation_during_insert_propagates(bool follow)
    {
        var request = SeedRequest(SongRequestStatuses.Open);
        using var cancellation = new CancellationTokenSource();
        db.Aop.OnLogExecuting = (sql, _) =>
        {
            if (IsSocialInsert(sql, follow))
            {
                cancellation.Cancel();
                throw new OperationCanceledException(cancellation.Token);
            }
        };
        try
        {
            var error = await Assert.ThrowsAnyAsync<Exception>(() => SocialWrite(follow, request.Id, db, cancellation.Token));
            Assert.IsAssignableFrom<OperationCanceledException>(error.GetBaseException());
        }
        finally { db.Aop.OnLogExecuting = null; }

        Assert.True(cancellation.IsCancellationRequested);
        Assert.Equal(0, follow ? db.Queryable<UserFollow>().Count() : db.Queryable<SongRequestVote>().Count());
    }

    [Theory]
    [InlineData(SongRequestStatuses.Planned)]
    [InlineData(SongRequestStatuses.Declined)]
    [InlineData(SongRequestStatuses.Fulfilled)]
    public async Task Administrative_transition_retries_do_not_repeat_timeline_notification_or_audit(string status)
    {
        var request = SeedRequest(SongRequestStatuses.Open);
        var trackId = status == SongRequestStatuses.Fulfilled ? SeedPublishedTrack().Id : (Guid?)null;
        var note = status == SongRequestStatuses.Declined ? "No usable source" : null;

        Assert.Equal(200, Status(await Update(request.Id, status, note, trackId, db)));
        Assert.Equal(200, Status(await Update(request.Id, status, note, trackId, db)));

        var saved = db.Queryable<SongRequestRecord>().Single(row => row.Id == request.Id);
        Assert.Equal(status, saved.Status);
        Assert.Equal(trackId, saved.MatchedTrackId);
        Assert.Equal(note, saved.AdminNote);
        Assert.Single(db.Queryable<SongRequestEventRecord>().ToList());
        Assert.Equal(status == SongRequestStatuses.Planned ? 0 : 1, db.Queryable<UserNotification>().Count());
        Assert.Single(db.Queryable<AdminAuditEntry>().ToList());
    }

    [Theory]
    [InlineData(SongRequestStatuses.Declined)]
    [InlineData(SongRequestStatuses.Fulfilled)]
    public async Task Concurrent_administrative_transition_retries_commit_one_set_of_side_effects(string status)
    {
        var request = SeedRequest(SongRequestStatuses.Open);
        var trackId = status == SongRequestStatuses.Fulfilled ? SeedPublishedTrack().Id : (Guid?)null;
        var note = status == SongRequestStatuses.Declined ? "No usable source" : null;
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var competingWrites = new Barrier(2);
        async Task<IResult> Submit()
        {
            using var client = database.CreateClient();
            WaitForCompetingRequestWrite(client, competingWrites);
            await start.Task;
            return await Update(request.Id, status, note, trackId, client);
        }
        var pending = Enumerable.Range(0, 2).Select(_ => Submit()).ToArray();
        start.SetResult();
        var statuses = (await Task.WhenAll(pending)).Select(Status).ToArray();

        Assert.Contains((int?)200, statuses);
        Assert.All(statuses, code => Assert.Contains(code, new int?[] { 200, 409 }));
        var saved = db.Queryable<SongRequestRecord>().Single(row => row.Id == request.Id);
        Assert.Equal(status, saved.Status);
        Assert.Equal(trackId, saved.MatchedTrackId);
        Assert.Single(db.Queryable<SongRequestEventRecord>().ToList());
        Assert.Single(db.Queryable<UserNotification>().ToList());
        Assert.Single(db.Queryable<AdminAuditEntry>().ToList());
    }

    [Fact]
    public async Task Administrative_withdrawal_retries_do_not_repeat_side_effects()
    {
        var request = SeedRequest(SongRequestStatuses.Planned);

        Assert.Equal(204, Status(await Requests().WithdrawRequest(request.Id, db, default)));
        Assert.Contains(Status(await Requests().WithdrawRequest(request.Id, db, default)), new int?[] { 204, 409 });

        Assert.Equal(SongRequestStatuses.Withdrawn, db.Queryable<SongRequestRecord>().Single(row => row.Id == request.Id).Status);
        Assert.Equal(SongRequestEventKinds.Withdrawn, Assert.Single(db.Queryable<SongRequestEventRecord>().ToList()).EventKind);
        Assert.Equal(NotificationKinds.SongRequestWithdrawn, Assert.Single(db.Queryable<UserNotification>().ToList()).NotificationKind);
        Assert.Single(db.Queryable<AdminAuditEntry>().ToList());
    }

    [Fact]
    public async Task Concurrent_administrative_withdrawals_commit_one_set_of_side_effects()
    {
        var request = SeedRequest(SongRequestStatuses.Open);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var competingWrites = new Barrier(2);
        async Task<IResult> Submit()
        {
            using var client = database.CreateClient();
            WaitForCompetingRequestWrite(client, competingWrites);
            await start.Task;
            return await Requests().WithdrawRequest(request.Id, client, default);
        }
        var pending = Enumerable.Range(0, 2).Select(_ => Submit()).ToArray();
        start.SetResult();
        var statuses = (await Task.WhenAll(pending)).Select(Status).ToArray();

        Assert.Contains((int?)204, statuses);
        Assert.All(statuses, code => Assert.Contains(code, new int?[] { 204, 409 }));
        Assert.Equal(SongRequestStatuses.Withdrawn, db.Queryable<SongRequestRecord>().Single(row => row.Id == request.Id).Status);
        Assert.Single(db.Queryable<SongRequestEventRecord>().ToList());
        Assert.Single(db.Queryable<UserNotification>().ToList());
        Assert.Single(db.Queryable<AdminAuditEntry>().ToList());
    }

    [Theory]
    [InlineData(SongRequestActorKinds.Admin)]
    [InlineData(SongRequestActorKinds.System)]
    public async Task Publication_fulfillment_joins_the_publication_transaction_and_retries_without_duplicate_side_effects(string actorKind)
    {
        var request = SeedRequest(SongRequestStatuses.InProgress);
        var track = SeedPublishedTrack();
        var actorId = actorKind == SongRequestActorKinds.Admin ? actor : (Guid?)null;

        await db.Ado.BeginTranAsync();
        try
        {
            await SongRequestWrites.FulfillFromPublicationAsync(db, request.Id, track.Id, track.Title, actorId, actorKind, default);
            Assert.Equal(SongRequestStatuses.Fulfilled, db.Queryable<SongRequestRecord>().Single(row => row.Id == request.Id).Status);
            Assert.Single(db.Queryable<SongRequestEventRecord>().ToList());
            Assert.Single(db.Queryable<UserNotification>().ToList());
        }
        finally { await db.Ado.RollbackTranAsync(); }

        Assert.Equal(SongRequestStatuses.InProgress, db.Queryable<SongRequestRecord>().Single(row => row.Id == request.Id).Status);
        Assert.Empty(db.Queryable<SongRequestEventRecord>().ToList());
        Assert.Empty(db.Queryable<UserNotification>().ToList());
        for (var attempt = 0; attempt < 2; attempt++)
        {
            await db.Ado.BeginTranAsync();
            try
            {
                await SongRequestWrites.FulfillFromPublicationAsync(db, request.Id, track.Id, track.Title, actorId, actorKind, default);
                await db.Ado.CommitTranAsync();
            }
            catch
            {
                await db.Ado.RollbackTranAsync();
                throw;
            }
        }

        var saved = db.Queryable<SongRequestRecord>().Single(row => row.Id == request.Id);
        Assert.Equal(SongRequestStatuses.Fulfilled, saved.Status);
        Assert.Equal(track.Id, saved.MatchedTrackId);
        var change = Assert.Single(db.Queryable<SongRequestEventRecord>().ToList());
        Assert.Equal(SongRequestEventKinds.Fulfilled, change.EventKind);
        Assert.Equal(actorKind, change.ActorKind);
        Assert.Equal(actorId, change.ActorUserId);
        Assert.Equal(NotificationKinds.SongRequestFulfilled, Assert.Single(db.Queryable<UserNotification>().ToList()).NotificationKind);
        // The publication workflow owns its existing track audit in the same outer transaction.
        Assert.Empty(db.Queryable<AdminAuditEntry>().ToList());
    }

    [Fact]
    public async Task Publication_fulfillment_requires_an_existing_transaction()
    {
        var request = SeedRequest(SongRequestStatuses.Open);
        var track = SeedPublishedTrack();

        await Assert.ThrowsAsync<InvalidOperationException>(() => SongRequestWrites.FulfillFromPublicationAsync(
            db, request.Id, track.Id, track.Title, actor, SongRequestActorKinds.Admin, default));

        Assert.Equal(SongRequestStatuses.Open, db.Queryable<SongRequestRecord>().Single(row => row.Id == request.Id).Status);
        Assert.Empty(db.Queryable<SongRequestEventRecord>().ToList());
        Assert.Empty(db.Queryable<UserNotification>().ToList());
    }

    [Fact]
    public async Task Administrative_and_publication_fulfillment_compete_without_duplicate_side_effects()
    {
        var request = SeedRequest(SongRequestStatuses.InProgress);
        var track = SeedPublishedTrack();
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var competingWrites = new Barrier(2);
        async Task<int?> AdministrativeWrite()
        {
            using var client = database.CreateClient();
            WaitForCompetingRequestWrite(client, competingWrites);
            await start.Task;
            return Status(await Update(request.Id, SongRequestStatuses.Fulfilled, null, track.Id, client));
        }
        async Task<int?> PublicationWrite()
        {
            using var client = database.CreateClient();
            WaitForCompetingRequestWrite(client, competingWrites);
            await start.Task;
            await client.Ado.BeginTranAsync();
            try
            {
                await SongRequestWrites.FulfillFromPublicationAsync(client, request.Id, track.Id, track.Title,
                    null, SongRequestActorKinds.System, default);
                await client.Ado.CommitTranAsync();
                return 200;
            }
            catch (SongRequestWrites.WriteConflictException)
            {
                await client.Ado.RollbackTranAsync();
                return 409;
            }
            catch
            {
                await client.Ado.RollbackTranAsync();
                throw;
            }
        }
        var administrative = AdministrativeWrite();
        var publication = PublicationWrite();
        start.SetResult();
        var statuses = await Task.WhenAll(administrative, publication);

        Assert.Equal(new int?[] { 200, 409 }, statuses.Order().ToArray());
        var saved = db.Queryable<SongRequestRecord>().Single(row => row.Id == request.Id);
        Assert.Equal(SongRequestStatuses.Fulfilled, saved.Status);
        Assert.Equal(track.Id, saved.MatchedTrackId);
        Assert.Single(db.Queryable<SongRequestEventRecord>().ToList());
        Assert.Single(db.Queryable<UserNotification>().ToList());
        Assert.Equal(statuses[0] == 200 ? 1 : 0, db.Queryable<AdminAuditEntry>().Count());
    }

    [Theory]
    [InlineData(SongRequestStatuses.Declined)]
    [InlineData(SongRequestStatuses.Withdrawn)]
    [InlineData(SongRequestStatuses.Fulfilled)]
    public async Task Publication_cannot_override_closed_requests_or_a_different_fulfillment(string status)
    {
        var request = SeedRequest(status);
        var track = SeedPublishedTrack();
        var originalMatch = status == SongRequestStatuses.Fulfilled ? Guid.NewGuid() : (Guid?)null;
        if (originalMatch is not null)
            db.Updateable<SongRequestRecord>().SetColumns(row => row.MatchedTrackId == originalMatch)
                .Where(row => row.Id == request.Id).ExecuteCommand();

        await db.Ado.BeginTranAsync();
        try
        {
            await Assert.ThrowsAsync<SongRequestWrites.WriteConflictException>(() => SongRequestWrites.FulfillFromPublicationAsync(
                db, request.Id, track.Id, track.Title, actor, SongRequestActorKinds.Admin, default));
        }
        finally { await db.Ado.RollbackTranAsync(); }

        var saved = db.Queryable<SongRequestRecord>().Single(row => row.Id == request.Id);
        Assert.Equal(status, saved.Status);
        Assert.Equal(originalMatch, saved.MatchedTrackId);
        Assert.Empty(db.Queryable<SongRequestEventRecord>().ToList());
        Assert.Empty(db.Queryable<UserNotification>().ToList());
    }

    private static void WaitForCompetingRequestWrite(SqlSugarClient client, Barrier competingWrites)
    {
        var reached = false;
        client.Aop.OnLogExecuting = (sql, _) =>
        {
            if (reached || !sql.TrimStart().StartsWith("UPDATE", StringComparison.OrdinalIgnoreCase)
                || !sql.Contains("song_requests", StringComparison.OrdinalIgnoreCase)) return;
            reached = true;
            if (!competingWrites.SignalAndWait(TimeSpan.FromSeconds(15)))
                throw new TimeoutException("Both requests must reach their competing status write.");
        };
    }

    private Track SeedPublishedTrack()
    {
        var artist = new Artist { Name = "Singer" };
        var track = new Track { Title = "Song", PublishedAt = DateTimeOffset.UtcNow };
        db.Insertable(artist).ExecuteCommand();
        db.Insertable(track).ExecuteCommand();
        db.Insertable(new TrackArtist { TrackId = track.Id, ArtistId = artist.Id }).ExecuteCommand();
        return track;
    }

    private Task<IResult> Update(Guid requestId, string status, string? note, Guid? trackId, ISqlSugarClient client) =>
        Requests().UpdateRequest(requestId, new(status, note, trackId), client,
            Options.Create(new SongRequestFulfillmentOptions()), default);

    private SongRequestRecord SeedRequest(string status, string? adminNote = null, string? album = null)
    {
        var request = new SongRequestRecord
        {
            Title = "Song", NormalizedTitle = "SONG", ArtistName = "Singer", NormalizedArtistName = "SINGER",
            CreatedByUserId = actor, Status = status, AdminNote = adminNote, AlbumTitle = album, NormalizedAlbumTitle = album
        };
        db.Insertable(request).ExecuteCommand();
        return request;
    }

    private Task<IResult> Reopen(Guid id, bool patch, string? reason, ISqlSugarClient client) => patch
        ? Requests().UpdateRequest(id, new(SongRequestStatuses.Open, reason, null), client,
            Options.Create(new SongRequestFulfillmentOptions()), default)
        : Requests().ReopenRequest(id, new(reason), client, default);

    private Task<IResult> SocialWrite(bool follow, Guid requestId, ISqlSugarClient client, CancellationToken token = default) => follow
        ? Following().Follow(target, client, token)
        : Requests().AddVote(requestId, client, token);

    private SongRequestController Requests() => new() { ControllerContext = new() { HttpContext = Context() } };
    private FollowController Following() => new() { ControllerContext = new() { HttpContext = Context() } };
    private DefaultHttpContext Context() => new()
    {
        User = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim("sub", actor.ToString()), new Claim(ClaimTypes.Role, "admin")], "test"))
    };

    private static bool IsSocialInsert(string sql, bool follow) =>
        sql.TrimStart().StartsWith("INSERT", StringComparison.OrdinalIgnoreCase)
        && sql.Contains(follow ? "user_follows" : "song_request_votes", StringComparison.OrdinalIgnoreCase);

    private static int? Status(IResult result) => Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode;

    public void Dispose()
    {
        db.Dispose();
        database.Dispose();
    }
}
