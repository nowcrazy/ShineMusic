using Npgsql;
using ShineMusic.Model.Domain;
using ShineMusic.Model.Entities;
using ShineMusic.Model.Options;
using ShineMusic.Model.Ports;
using ShineMusic.Repository.Data;
using ShineMusic.Repository.Persistence;
using SqlSugar;

namespace ShineMusic.Service;

/// <summary>Owns song-request write rules and their transactional timeline, audit and notifications.</summary>
public static class SongRequestWrites
{
    public const string ActiveKeyIndex = SqlSugarSchemaBootstrap.ActiveSongRequestKeyIndex;
    private const string DuplicateMessage = "An active request for this song already exists.";

    public sealed record Result(SongRequestRecord? Request = null, string? Conflict = null, bool NotFound = false,
        string? ValidationField = null, string? ValidationMessage = null);

    public sealed class WriteConflictException(string message) : InvalidOperationException(message) { }

    public static async Task<Result> WithdrawAsync(ISqlSugarClient db, Guid requestId, Guid userId,
        bool isAdmin, AdminAuditContext? actor, CancellationToken cancellationToken)
    {
        await db.Ado.BeginTranAsync();
        try
        {
            var request = await db.Queryable<SongRequestRecord>().FirstAsync(row => row.Id == requestId, cancellationToken);
            Result result;
            if (request is null || (!isAdmin && request.CreatedByUserId != userId))
                result = new(NotFound: true);
            else if (request.Status is SongRequestStatuses.Fulfilled or SongRequestStatuses.Declined or SongRequestStatuses.Withdrawn)
                result = new(Conflict: "This request can no longer be withdrawn.");
            else if (!isAdmin && request.Status != SongRequestStatuses.Open)
                result = new(Conflict: "Only open requests can be withdrawn by the submitter.");
            else if (isAdmin && request.Status is not (SongRequestStatuses.Open or SongRequestStatuses.Planned))
                result = new(Conflict: "Only open or planned requests can be withdrawn.");
            else
            {
                var previousStatus = request.Status;
                var previousUpdatedAt = request.UpdatedAtUtc;
                request.Status = SongRequestStatuses.Withdrawn;
                request.UpdatedAtUtc = DateTime.UtcNow;
                if (!await SaveChangeAsync(db, request, previousStatus, previousUpdatedAt, cancellationToken))
                    result = new(Conflict: "The request changed. Reload it before withdrawing.");
                else
                {
                    SongRequestEvents.Add(db, request, SongRequestEventKinds.Withdrawn, previousStatus, request.Status,
                        userId, isAdmin ? SongRequestActorKinds.Admin : SongRequestActorKinds.User);
                    if (isAdmin)
                    {
                        AdminAuditWriter.Add(actor!, db, "song_request.withdrawn", "song_request", request.Id, new { byAdmin = true });
                        NotificationWriter.Push(db, request.CreatedByUserId, NotificationKinds.SongRequestWithdrawn,
                            $"需求《{request.Title}》已被管理员撤回", "如需继续，可在需求池重新提交。",
                            NotificationWriter.RequestsPageUrl, "song_request", request.Id.ToString());
                    }
                    result = new(request);
                }
            }
            if (result.Request is null) await db.Ado.RollbackTranAsync();
            else await db.Ado.CommitTranAsync();
            return result;
        }
        catch
        {
            await db.Ado.RollbackTranAsync();
            throw;
        }
    }

    public static async Task<Result> UpdateAsync(ISqlSugarClient db, Guid requestId, string status,
        string? adminNote, Guid? matchedTrackId, SongRequestFulfillmentOptions options,
        AdminAuditContext actor, CancellationToken cancellationToken)
    {
        // A PATCH reopen is the same command as the dedicated route, including its retry semantics.
        var request = await db.Queryable<SongRequestRecord>().FirstAsync(row => row.Id == requestId, cancellationToken);
        if (request is null) return new(NotFound: true);
        if (status == SongRequestStatuses.Open &&
            await IsReopenReplayAsync(db, request, actor.ActorUserId, adminNote, cancellationToken))
            return new(Conflict: "This request has already been reopened.");
        if (status == SongRequestStatuses.Open && request.Status is SongRequestStatuses.Declined or SongRequestStatuses.Withdrawn)
        {
            if (string.IsNullOrWhiteSpace(adminNote))
                return Invalid("adminNote", "A reason is required when reopening a request.");
            if (matchedTrackId is not null)
                return Invalid("matchedTrackId", "A track cannot be linked when reopening a request.");
            return await ReopenAsync(db, requestId, adminNote, actor, cancellationToken);
        }

        await db.Ado.BeginTranAsync();
        try
        {
            var result = await UpdateCoreAsync(db, request, status, adminNote, matchedTrackId, options, actor, cancellationToken);
            if (result.Request is null) await db.Ado.RollbackTranAsync();
            else await db.Ado.CommitTranAsync();
            return result;
        }
        catch (Exception error)
        {
            await db.Ado.RollbackTranAsync();
            if (IsActiveKeyConflict(error)) return new(Conflict: DuplicateMessage);
            throw;
        }
    }

    private static async Task<Result> UpdateCoreAsync(ISqlSugarClient db, SongRequestRecord request, string status,
        string? adminNote, Guid? matchedTrackId, SongRequestFulfillmentOptions options,
        AdminAuditContext actor, CancellationToken cancellationToken)
    {
        if (status != request.Status && !SongRequestStateMachine.IsTransitionAllowed(request.Status, status))
            return Invalid("status", $"Cannot transition from {request.Status} to {status}.");
        if (status != request.Status && status == SongRequestStatuses.Declined && string.IsNullOrWhiteSpace(adminNote))
            return Invalid("adminNote", "An admin note (reason) is required when declining a request.");
        if (status == SongRequestStatuses.Fulfilled && matchedTrackId is null)
            return Invalid("matchedTrackId", "A published track must be linked when fulfilling a request.");
        if (request.Status == SongRequestStatuses.Fulfilled && request.MatchedTrackId != matchedTrackId)
            return new(Conflict: "A fulfilled request cannot be linked to another track.");
        if (matchedTrackId is Guid trackId)
        {
            var track = await CatalogQueries.PublishedTracks(db).FirstAsync(candidate => candidate.Id == trackId, cancellationToken);
            if (track is null) return new(NotFound: true);
            await CatalogQueries.HydrateTracksAsync(db, [track], cancellationToken);
            var check = options.Check("TitleArtistMatch");
            if (check.IsEnabled && status == SongRequestStatuses.Fulfilled && request.Status != SongRequestStatuses.Fulfilled)
            {
                var verdict = SongRequestMatchValidator.Validate(track.Title,
                    track.TrackArtists.Select(link => link.Artist.Name).ToList(), request, options.TitleArtistMatch);
                if (verdict.Kind == MatchVerdictKind.Mismatch && !check.AllowAdminOverride)
                    return Invalid("matchedTrackId", $"曲目《{verdict.TrackDisplay}》与需求《{verdict.RequestDisplay}》不一致，无法关联。");
            }
        }

        var nextNote = adminNote is null ? request.AdminNote : Optional(adminNote);
        if (request.Status == status && request.AdminNote == nextNote && request.MatchedTrackId == matchedTrackId)
            return new(request);
        var previousStatus = request.Status;
        var previousUpdatedAt = request.UpdatedAtUtc;
        request.Status = status;
        request.AdminNote = nextNote;
        request.MatchedTrackId = matchedTrackId;
        request.UpdatedAtUtc = DateTime.UtcNow;
        if (!await SaveChangeAsync(db, request, previousStatus, previousUpdatedAt, cancellationToken))
            return new(Conflict: "The request changed. Reload it before updating.");
        if (status != previousStatus)
            RecordStatusChange(db, request, previousStatus, actor.ActorUserId, SongRequestActorKinds.Admin,
                status == SongRequestStatuses.Declined ? request.AdminNote : null);
        AdminAuditWriter.Add(actor, db, "song_request.updated", "song_request", request.Id, new { status, matchedTrackId });
        return new(request);
    }

    /// <summary>Participates in the publisher's transaction so the track and request commit together.</summary>
    public static async Task FulfillFromPublicationAsync(ISqlSugarClient db, Guid requestId, Guid trackId,
        string trackTitle, Guid? actorId, string actorKind, CancellationToken cancellationToken)
    {
        if (db.Ado.Transaction is null)
            throw new InvalidOperationException("Publication fulfillment requires the publisher's transaction.");
        var request = await db.Queryable<SongRequestRecord>().FirstAsync(row => row.Id == requestId, cancellationToken)
            ?? throw new WriteConflictException("The linked song request no longer exists.");
        if (request.Status == SongRequestStatuses.Fulfilled && request.MatchedTrackId == trackId) return;
        if (!SongRequestStateMachine.IsTransitionAllowed(request.Status, SongRequestStatuses.Fulfilled))
            throw new WriteConflictException("The linked song request can no longer be fulfilled.");
        var previousStatus = request.Status;
        var previousUpdatedAt = request.UpdatedAtUtc;
        request.Status = SongRequestStatuses.Fulfilled;
        request.MatchedTrackId = trackId;
        request.UpdatedAtUtc = DateTime.UtcNow;
        if (!await SaveChangeAsync(db, request, previousStatus, previousUpdatedAt, cancellationToken))
            throw new WriteConflictException("The linked song request changed. Reload it before publishing.");
        RecordStatusChange(db, request, previousStatus, actorId, actorKind, $"通过发布《{trackTitle}》满足");
    }

    private static async Task<bool> SaveChangeAsync(ISqlSugarClient db, SongRequestRecord request,
        string previousStatus, DateTime previousUpdatedAt, CancellationToken cancellationToken) =>
        await db.Updateable(request).UpdateColumns(row => new { row.Status, row.AdminNote, row.MatchedTrackId, row.UpdatedAtUtc })
            .Where(row => row.Id == request.Id && row.Status == previousStatus && row.UpdatedAtUtc == previousUpdatedAt)
            .ExecuteCommandAsync(cancellationToken) == 1;

    private static void RecordStatusChange(ISqlSugarClient db, SongRequestRecord request, string previousStatus,
        Guid? actorId, string actorKind, string? note)
    {
        SongRequestEvents.Add(db, request, SongRequestEvents.KindForStatus(request.Status), previousStatus,
            request.Status, actorId, actorKind, note);
        if (request.Status == SongRequestStatuses.Declined)
            NotificationWriter.Push(db, request.CreatedByUserId, NotificationKinds.SongRequestDeclined,
                $"需求《{request.Title}》暂不收录", string.IsNullOrWhiteSpace(request.AdminNote) ? "管理员暂未收录这首歌。" : $"原因：{request.AdminNote}",
                NotificationWriter.RequestsPageUrl, "song_request", request.Id.ToString());
        else if (request.Status == SongRequestStatuses.Fulfilled)
            NotificationWriter.Push(db, request.CreatedByUserId, NotificationKinds.SongRequestFulfilled,
                $"你想要的《{request.Title}》已入库", "现在可以在曲库里找到并播放了。",
                NotificationWriter.RequestsPageUrl, "song_request", request.Id.ToString());
    }

    private static Result Invalid(string field, string message) => new(ValidationField: field, ValidationMessage: message);

    /// <summary>Recognize the generic PATCH replay after its reopen command has already committed.</summary>
    public static async Task<bool> IsReopenReplayAsync(ISqlSugarClient db, SongRequestRecord request,
        Guid actorId, string? reason, CancellationToken cancellationToken)
    {
        if (request.Status != SongRequestStatuses.Open || request.AdminNote is not null || string.IsNullOrWhiteSpace(reason))
            return false;
        var latest = await db.Queryable<SongRequestEventRecord>().Where(row => row.RequestId == request.Id)
            .OrderByDescending(row => row.CreatedAtUtc).OrderByDescending(row => row.Id).FirstAsync(cancellationToken);
        return latest is { EventKind: SongRequestEventKinds.Reopened } && latest.ActorUserId == actorId && latest.Note == reason.Trim();
    }

    public static async Task<Result> CreateAsync(ISqlSugarClient db, Guid userId, string title,
        string artist, string? album, string? note, CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        var request = new SongRequestRecord
        {
            Title = title.Trim(), ArtistName = artist.Trim(), AlbumTitle = Optional(album),
            NormalizedTitle = Normalize(title), NormalizedArtistName = Normalize(artist),
            NormalizedAlbumTitle = Optional(album) is { } albumTitle ? Normalize(albumTitle) : null,
            Note = Optional(note), CreatedByUserId = userId, CreatedAtUtc = now, UpdatedAtUtc = now
        };
        await db.Ado.BeginTranAsync();
        try
        {
            var conflict = await CheckAvailabilityAsync(db, request, cancellationToken);
            if (conflict is not null)
            {
                await db.Ado.RollbackTranAsync();
                return new(Conflict: conflict);
            }
            await db.Insertable(request).ExecuteCommandAsync(cancellationToken);
            SongRequestEvents.Add(db, request, SongRequestEventKinds.Submitted, null,
                SongRequestStatuses.Open, userId, SongRequestActorKinds.User);
            await db.Ado.CommitTranAsync();
            return new(request);
        }
        catch (Exception error)
        {
            await db.Ado.RollbackTranAsync();
            if (IsActiveKeyConflict(error)) return new(Conflict: DuplicateMessage);
            throw;
        }
    }

    public static async Task<Result> ReopenAsync(ISqlSugarClient db, Guid requestId, string reason,
        AdminAuditContext actor, CancellationToken cancellationToken)
    {
        // Both HTTP entry points use this command. The reason becomes history, never the current note.
        if (string.IsNullOrWhiteSpace(reason) || reason.Trim().Length > 2000)
            throw new ArgumentException("A reason is required and must be at most 2000 characters.", nameof(reason));
        reason = reason.Trim();
        await db.Ado.BeginTranAsync();
        try
        {
            var request = await db.Queryable<SongRequestRecord>().FirstAsync(row => row.Id == requestId, cancellationToken);
            if (request is null)
            {
                await db.Ado.RollbackTranAsync();
                return new(NotFound: true);
            }
            if (request.Status is not (SongRequestStatuses.Declined or SongRequestStatuses.Withdrawn))
            {
                await db.Ado.RollbackTranAsync();
                return new(Conflict: "Only declined or withdrawn requests can be reopened.");
            }
            var conflict = await CheckAvailabilityAsync(db, request, cancellationToken);
            if (conflict is not null)
            {
                await db.Ado.RollbackTranAsync();
                return new(Conflict: conflict);
            }

            var previousStatus = request.Status;
            var previousNote = request.AdminNote;
            var previousUpdatedAt = request.UpdatedAtUtc;
            request.Status = SongRequestStatuses.Open;
            request.AdminNote = null;
            request.UpdatedAtUtc = DateTime.UtcNow;
            var changed = await db.Updateable(request)
                .UpdateColumns(row => new { row.Status, row.AdminNote, row.UpdatedAtUtc })
                .Where(row => row.Id == requestId && row.Status == previousStatus && row.UpdatedAtUtc == previousUpdatedAt)
                .ExecuteCommandAsync(cancellationToken);
            if (changed != 1)
            {
                await db.Ado.RollbackTranAsync();
                return new(Conflict: "The request changed. Reload it before reopening.");
            }
            SongRequestEvents.Add(db, request, SongRequestEventKinds.Reopened, previousStatus,
                SongRequestStatuses.Open, actor.ActorUserId, SongRequestActorKinds.Admin, reason);
            AdminAuditWriter.Add(actor, db, "song_request.reopened", "song_request", request.Id, new { reason, previousNote });
            NotificationWriter.Push(db, request.CreatedByUserId, NotificationKinds.SongRequestReopened,
                $"需求《{request.Title}》已重新开启", $"管理员重新受理了这条需求：{reason}",
                NotificationWriter.RequestsPageUrl, "song_request", request.Id.ToString());
            await db.Ado.CommitTranAsync();
            return new(request);
        }
        catch (Exception error)
        {
            await db.Ado.RollbackTranAsync();
            if (IsActiveKeyConflict(error)) return new(Conflict: DuplicateMessage);
            throw;
        }
    }

    private static async Task<string?> CheckAvailabilityAsync(ISqlSugarClient db, SongRequestRecord request,
        CancellationToken cancellationToken)
    {
        var title = request.NormalizedTitle;
        var artist = request.NormalizedArtistName;
        var album = request.NormalizedAlbumTitle ?? string.Empty;
        if (await CatalogQueries.PublishedTracks(db).AnyAsync(track =>
            SqlFunc.ToUpper(track.Title) == title &&
            SqlFunc.Subqueryable<TrackArtist>().LeftJoin<Artist>((link, linkArtist) => link.ArtistId == linkArtist.Id)
                .Where((link, linkArtist) => link.TrackId == track.Id && SqlFunc.ToUpper(linkArtist.Name) == artist)
                .Any(), cancellationToken))
            return "This song is already in the library.";
        return await db.Queryable<SongRequestRecord>().AnyAsync(row => row.Id != request.Id &&
            row.NormalizedTitle == title && row.NormalizedArtistName == artist &&
            (row.NormalizedAlbumTitle ?? string.Empty) == album &&
            row.Status != SongRequestStatuses.Declined && row.Status != SongRequestStatuses.Withdrawn, cancellationToken)
            ? DuplicateMessage : null;
    }

    private static bool IsActiveKeyConflict(Exception error) => error.GetBaseException() is PostgresException
        { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: ActiveKeyIndex };

    private static string Normalize(string value) => value.Trim().ToUpperInvariant();
    private static string? Optional(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
