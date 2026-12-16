using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using ShineMusic.Model.Contracts;
using ShineMusic.Model.Entities;
using ShineMusic.Model.Options;
using ShineMusic.Service;
using SqlSugar;

namespace ShineMusic.Api.Controllers;

/// <summary>Serves public song requests and authenticated voting and moderation operations.</summary>
[ApiController]
[Route("api/v1")]
[FeatureGate(nameof(FeatureOptions.SongRequests))]
[ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
[ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
[ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status409Conflict)]
public sealed class SongRequestController : ControllerBase
{
    [HttpGet("song-requests", Name = "GetSongRequests")]
    [Tags("Song Requests")]
    public async Task<IResult> GetRequests(
        ISqlSugarClient db,
        string? sort,
        int? page,
        int? pageSize,
        CancellationToken cancellationToken)
    {
        if (!TryGetPaging(HttpContext, page, pageSize, out var error, out var pageNumber, out var size))
            return error!;
        if (!TryGetSort(sort, out var sortBy))
            return ApiResults.ValidationError(HttpContext, "sort", "sort must be votes or createdAt.");

        var userId = TryGetUserId(HttpContext.User, out var authenticatedUserId) ? authenticatedUserId : (Guid?)null;
        // 公共需求池保留已满足/已归档的需求，但沉到列表底部；被拒绝/撤回的记录不展示。
        var query = db.Queryable<SongRequestRecord>()
            .Where(request =>
                request.Status != SongRequestStatuses.Declined &&
                request.Status != SongRequestStatuses.Withdrawn);
        var total = await query.CountAsync(cancellationToken);
        // 排序优先级：进行中 > 已满足 > 已归档（false 排在 true 前），再按用户选择的票数/时间排序。
        // 票数排序使用子查询计数（SqlSugar 无导航属性，Votes.Count 改由 Subqueryable 表达）。
        var ordered = sortBy == "createdat"
            ? query
                .OrderBy(request => request.ArchivedAtUtc != null)
                .OrderBy(request => request.Status == SongRequestStatuses.Fulfilled)
                .OrderByDescending(request => request.CreatedAtUtc)
                .OrderBy(request => request.Id)
            : query
                .OrderBy(request => request.ArchivedAtUtc != null)
                .OrderBy(request => request.Status == SongRequestStatuses.Fulfilled)
                .OrderByDescending(request => SqlFunc.Subqueryable<SongRequestVote>().Where(vote => vote.RequestId == request.Id).Count())
                .OrderByDescending(request => request.CreatedAtUtc);
        var requests = await ordered.Skip((pageNumber - 1) * size).Take(size).ToListAsync(cancellationToken);
        var items = await ToDtosAsync(db, requests, userId, cancellationToken);
        return Results.Ok(new PageResult<SongRequestDto>(items, pageNumber, size, total));
    }

    [HttpGet("song-requests/{requestId:guid}", Name = "GetSongRequest")]
    [Tags("Song Requests")]
    public async Task<IResult> GetRequest(
        Guid requestId,
        ISqlSugarClient db,
        CancellationToken cancellationToken)
    {
        var userId = TryGetUserId(HttpContext.User, out var authenticatedUserId) ? authenticatedUserId : (Guid?)null;
        var request = await db.Queryable<SongRequestRecord>().FirstAsync(item => item.Id == requestId, cancellationToken);
        if (request is null)
            return ApiResults.NotFound(HttpContext);
        var items = await ToDtosAsync(db, [request], userId, cancellationToken);
        return Results.Ok(items[0]);
    }

    [HttpPost("song-requests", Name = "CreateSongRequest")]
    [Authorize]
    [Tags("Song Requests")]
    public async Task<IResult> CreateRequest(
        CreateSongRequestRequest request,
        ISqlSugarClient db,
        CancellationToken cancellationToken)
    {
        if (!TryGetUserId(HttpContext.User, out var userId))
            return Results.Unauthorized();
        if (string.IsNullOrWhiteSpace(request.Title) || request.Title.Trim().Length > 200)
            return ApiResults.ValidationError(HttpContext, "title", "Title is required and must be at most 200 characters.");
        if (string.IsNullOrWhiteSpace(request.ArtistName) || request.ArtistName.Trim().Length > 200)
            return ApiResults.ValidationError(HttpContext, "artistName", "Artist name is required and must be at most 200 characters.");
        if (request.AlbumTitle?.Length > 200 || request.Note?.Length > 1000)
            return ApiResults.ValidationError(HttpContext, "details", "Album title must be at most 200 characters and note at most 1000 characters.");

        var result = await SongRequestWrites.CreateAsync(db, userId, request.Title, request.ArtistName,
            request.AlbumTitle, request.Note, cancellationToken);
        if (result.Conflict is { } conflict)
            return RequestConflict(conflict);
        var entity = result.Request!;
        return Results.Created($"/api/v1/song-requests/{entity.Id}", ToDto(entity, 0, false, true));
    }

    /// <summary>
    /// 为需求点赞。产品规则：一人一条需求只能点一次，且**不可取消**，
    /// 因此没有对应的取消投票端点；重复调用幂等（已点过直接返回 204，不重复计数）。
    /// </summary>
    [HttpPut("song-requests/{requestId:guid}/votes/me", Name = "VoteForSongRequest")]
    [Authorize]
    [Tags("Song Requests")]
    public async Task<IResult> AddVote(
        Guid requestId,
        ISqlSugarClient db,
        CancellationToken cancellationToken)
    {
        if (!TryGetUserId(HttpContext.User, out var userId))
            return Results.Unauthorized();
        var request = await db.Queryable<SongRequestRecord>().FirstAsync(item => item.Id == requestId, cancellationToken);
        if (request is null)
            return ApiResults.NotFound(HttpContext);
        if (request.Status is SongRequestStatuses.Fulfilled or SongRequestStatuses.Declined or SongRequestStatuses.Withdrawn)
            return Results.Conflict(new ApiErrorResponse(new ApiErrorDetail(ErrorCodes.ResourceConflict, "Voting is closed for this request.", HttpContext.TraceIdentifier)));

        // 只忽略目标复合键的重复；其他约束错误、连接错误和取消均向上传播。
        await db.Ado.ExecuteCommandAsync("""
            INSERT INTO song_request_votes (request_id, user_id, created_at_utc)
            VALUES (@requestId, @userId, now())
            ON CONFLICT (request_id, user_id) DO NOTHING
            """, new { requestId, userId }, cancellationToken);
        return Results.NoContent();
    }

    [HttpGet("me/song-requests", Name = "GetMySongRequests")]
    [Authorize]
    [Tags("Song Requests")]
    public async Task<IResult> GetMyRequests(
        ISqlSugarClient db,
        int? page,
        int? pageSize,
        CancellationToken cancellationToken)
    {
        if (!TryGetUserId(HttpContext.User, out var userId))
            return Results.Unauthorized();
        if (!TryGetPaging(HttpContext, page, pageSize, out var error, out var pageNumber, out var size))
            return error!;
        var query = db.Queryable<SongRequestRecord>()
            .Where(request => request.CreatedByUserId == userId ||
                SqlFunc.Subqueryable<SongRequestVote>().Where(vote => vote.RequestId == request.Id && vote.UserId == userId).Any());
        var total = await query.CountAsync(cancellationToken);
        var requests = await query.OrderByDescending(request => request.UpdatedAtUtc)
            .Skip((pageNumber - 1) * size).Take(size)
            .ToListAsync(cancellationToken);
        var items = await ToDtosAsync(db, requests, userId, cancellationToken);
        return Results.Ok(new PageResult<SongRequestDto>(items, pageNumber, size, total));
    }

    [HttpDelete("song-requests/{requestId:guid}", Name = "WithdrawSongRequest")]
    [Authorize]
    [Tags("Song Requests")]
    public async Task<IResult> WithdrawRequest(
        Guid requestId,
        ISqlSugarClient db,
        CancellationToken cancellationToken)
    {
        if (!TryGetUserId(HttpContext.User, out var userId))
            return Results.Unauthorized();
        var isAdmin = HttpContext.User.IsInRole("admin");
        var result = await SongRequestWrites.WithdrawAsync(db, requestId, userId, isAdmin,
            isAdmin ? AdminAudit.Capture(HttpContext) : null, cancellationToken);
        if (result.NotFound) return ApiResults.NotFound(HttpContext);
        if (result.Conflict is { } conflict) return RequestConflict(conflict);
        return Results.NoContent();
    }

    /// <summary>
    /// 管理员重新开启一条已结束的需求：declined/withdrawn → open，清空当前处理备注
    /// （拒绝/撤回原因保留在时间线中），写审计并通知提交人。
    /// 用于「当时缺音源，现在找到了」「误撤回后恢复」这类回补场景。
    /// </summary>
    [HttpPost("admin/song-requests/{requestId:guid}/reopen", Name = "ReopenSongRequest")]
    [Authorize(Roles = "admin")]
    [Tags("Admin Song Requests")]
    public async Task<IResult> ReopenRequest(
        Guid requestId,
        ReopenSongRequestRequest reopen,
        ISqlSugarClient db,
        CancellationToken cancellationToken)
    {
        if (!TryGetUserId(HttpContext.User, out var adminUserId))
            return Results.Unauthorized();
        if (string.IsNullOrWhiteSpace(reopen.Reason) || reopen.Reason.Trim().Length > 2000)
            return ApiResults.ValidationError(HttpContext, "reason", "A reason is required and must be at most 2000 characters.");

        return await ReopenAsync(requestId, reopen.Reason, db, adminUserId, cancellationToken);
    }

    /// <summary>
    /// 需求处理时间线：按时间正序返回状态事件，供卡片展开查看「提交 → 纳入计划 → 处理中 → 已入库」。
    /// 备注（拒绝原因/重新开启原因）仅对提交人本人与管理员可见。
    /// </summary>
    [HttpGet("song-requests/{requestId:guid}/timeline", Name = "GetSongRequestTimeline")]
    [Tags("Song Requests")]
    public async Task<IResult> GetTimeline(
        Guid requestId,
        ISqlSugarClient db,
        CancellationToken cancellationToken)
    {
        var request = await db.Queryable<SongRequestRecord>()
            .Where(item => item.Id == requestId)
            .Select(item => new { item.Id, item.CreatedAtUtc, item.CreatedByUserId, item.Status })
            .FirstAsync(cancellationToken);
        if (request is null)
            return ApiResults.NotFound(HttpContext);

        var viewerId = TryGetUserId(HttpContext.User, out var authenticatedUserId) ? authenticatedUserId : (Guid?)null;
        var canSeeNotes = HttpContext.User.IsInRole("admin") || (viewerId.HasValue && request.CreatedByUserId == viewerId.Value);

        var events = await db.Queryable<SongRequestEventRecord>()
            .Where(evt => evt.RequestId == requestId)
            .OrderBy(evt => evt.CreatedAtUtc)
            .OrderBy(evt => evt.Id)
            .Select(evt => new { evt.Id, evt.EventKind, evt.FromStatus, evt.ToStatus, evt.ActorKind, evt.Note, evt.CreatedAtUtc })
            .ToListAsync(cancellationToken);

        // 历史数据兜底：事件表上线前创建的记录没有事件，用创建时间合成一条「提交」事件。
        var timeline = events.Count > 0
            ? events.Select(evt => new SongRequestTimelineItemDto(
                evt.Id,
                evt.EventKind,
                evt.FromStatus,
                evt.ToStatus,
                evt.ActorKind,
                canSeeNotes ? evt.Note : null,
                AsUtc(evt.CreatedAtUtc))).ToList()
            :
            [
                new SongRequestTimelineItemDto(
                    request.Id,
                    SongRequestEventKinds.Submitted,
                    null,
                    SongRequestStatuses.Open,
                    SongRequestActorKinds.User,
                    null,
                    AsUtc(request.CreatedAtUtc))
            ];

        return Results.Ok(timeline);
    }

    [HttpGet("admin/song-requests", Name = "GetAdminSongRequests")]
    [Authorize(Roles = "admin")]
    [Tags("Admin Song Requests")]
    public async Task<IResult> GetAdminRequests(
        ISqlSugarClient db,
        string? status,
        string? q,
        string? sort,
        int? page,
        int? pageSize,
        CancellationToken cancellationToken)
    {
        if (!TryGetPaging(HttpContext, page, pageSize, out var error, out var pageNumber, out var size))
            return error!;
        if (!TryGetSort(sort, out var sortBy))
            return ApiResults.ValidationError(HttpContext, "sort", "sort must be votes or createdAt.");
        var query = db.Queryable<SongRequestRecord>();
        if (!string.IsNullOrWhiteSpace(status))
        {
            var normalizedStatus = status.Trim().ToLowerInvariant();
            if (!SongRequestStatuses.All.Contains(normalizedStatus))
                return ApiResults.ValidationError(HttpContext, "status", "The song request status is not supported.");
            query = query.Where(request => request.Status == normalizedStatus);
        }
        if (!string.IsNullOrWhiteSpace(q))
        {
            var term = q.Trim();
            query = query.Where(request =>
                request.Title.Contains(term) ||
                request.ArtistName.Contains(term) ||
                (request.AlbumTitle != null && request.AlbumTitle.Contains(term)));
        }
        var total = await query.CountAsync(cancellationToken);
        var ordered = sortBy == "createdAt"
            ? query.OrderByDescending(request => request.CreatedAtUtc)
            : query
                .OrderByDescending(request => SqlFunc.Subqueryable<SongRequestVote>().Where(vote => vote.RequestId == request.Id).Count())
                .OrderByDescending(request => request.CreatedAtUtc);
        var requests = await ordered.Skip((pageNumber - 1) * size).Take(size).ToListAsync(cancellationToken);
        var items = await ToDtosAsync(db, requests, null, cancellationToken);
        return Results.Ok(new PageResult<SongRequestDto>(items, pageNumber, size, total));
    }

    [HttpPatch("admin/song-requests/{requestId:guid}", Name = "UpdateSongRequest")]
    [Authorize(Roles = "admin")]
    [Tags("Admin Song Requests")]
    public async Task<IResult> UpdateRequest(
        Guid requestId,
        UpdateSongRequestRequest update,
        ISqlSugarClient db,
        IOptions<SongRequestFulfillmentOptions> fulfillmentOptions,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(update.Status) || !SongRequestStatuses.All.Contains(update.Status.Trim().ToLowerInvariant()))
            return ApiResults.ValidationError(HttpContext, "status", "A valid song request status is required.");
        if (update.AdminNote?.Length > 2000)
            return ApiResults.ValidationError(HttpContext, "adminNote", "Admin note must be at most 2000 characters.");

        if (!TryGetUserId(HttpContext.User, out var adminUserId))
            return Results.Unauthorized();
        var result = await SongRequestWrites.UpdateAsync(db, requestId, update.Status.Trim().ToLowerInvariant(),
            update.AdminNote, update.MatchedTrackId, fulfillmentOptions.Value, AdminAudit.Capture(HttpContext), cancellationToken);
        if (result.NotFound) return ApiResults.NotFound(HttpContext);
        if (result.Conflict is { } conflict) return RequestConflict(conflict);
        if (result.ValidationField is { } field)
            return ApiResults.ValidationError(HttpContext, field, result.ValidationMessage!);
        var request = result.Request!;
        var voteCount = await db.Queryable<SongRequestVote>().Where(vote => vote.RequestId == requestId).CountAsync(cancellationToken);
        return Results.Ok(ToDto(request, voteCount, false, request.CreatedByUserId == adminUserId));
    }

    /// <summary>
    /// 批量构造需求 DTO：票数与「我是否已投」各一次批量查询（GROUP BY / IN），避免逐行 N+1。
    /// </summary>
    private static async Task<List<SongRequestDto>> ToDtosAsync(
        ISqlSugarClient db, List<SongRequestRecord> requests, Guid? userId, CancellationToken cancellationToken)
    {
        var ids = requests.Select(request => request.Id).ToList();
        var voteCounts = await LoadVoteCountsAsync(db, ids, cancellationToken);
        var myVotes = userId.HasValue && ids.Count > 0
            ? (await db.Queryable<SongRequestVote>()
                .Where(vote => ids.Contains(vote.RequestId) && vote.UserId == userId.Value)
                .Select(vote => vote.RequestId)
                .ToListAsync(cancellationToken)).ToHashSet()
            : [];
        return requests
            .Select(request => ToDto(
                request,
                voteCounts.GetValueOrDefault(request.Id),
                myVotes.Contains(request.Id),
                userId.HasValue && request.CreatedByUserId == userId.Value))
            .ToList();
    }

    /// <summary>批量统计各需求的票数（DB 端 GROUP BY 聚合）。</summary>
    private static async Task<Dictionary<Guid, int>> LoadVoteCountsAsync(
        ISqlSugarClient db, List<Guid> requestIds, CancellationToken cancellationToken)
    {
        if (requestIds.Count == 0)
            return [];
        var rows = await db.Queryable<SongRequestVote>()
            .Where(vote => requestIds.Contains(vote.RequestId))
            .GroupBy(vote => vote.RequestId)
            .Select(vote => new { vote.RequestId, Count = SqlFunc.AggregateCount(vote.RequestId) })
            .ToListAsync(cancellationToken);
        return rows.ToDictionary(row => row.RequestId, row => row.Count);
    }

    private static SongRequestDto ToDto(SongRequestRecord request, int voteCount, bool myVote, bool createdByMe) => new(
        request.Id,
        request.Title,
        request.ArtistName,
        request.AlbumTitle,
        request.Status,
        voteCount,
        myVote,
        request.MatchedTrackId,
        AsUtc(request.CreatedAtUtc),
        AsUtc(request.UpdatedAtUtc),
        createdByMe);


    private static bool TryGetUserId(ClaimsPrincipal principal, out Guid userId) => Guid.TryParse(principal.FindFirstValue("sub"), out userId);
    private static bool TryGetPaging(HttpContext ctx, int? page, int? pageSize, out IResult? error, out int pageNumber, out int size)
    {
        pageNumber = page ?? 1;
        size = pageSize ?? 20;
        error = null;
        if (pageNumber < 1)
            error = ApiResults.ValidationError(ctx, "page", "page must be at least 1.");
        else if (size < 1 || size > 1000)
            error = ApiResults.ValidationError(ctx, "pageSize", "pageSize must be between 1 and 1000.");
        return error is null;
    }
    private static bool TryGetSort(string? sort, out string sortBy)
    {
        sortBy = string.IsNullOrWhiteSpace(sort) ? "votes" : sort.Trim().ToLowerInvariant();
        return sortBy is "votes" or "createdat";
    }
    private async Task<IResult> ReopenAsync(Guid requestId, string reason, ISqlSugarClient db,
        Guid adminUserId, CancellationToken cancellationToken)
    {
        var result = await SongRequestWrites.ReopenAsync(db, requestId, reason, AdminAudit.Capture(HttpContext), cancellationToken);
        if (result.NotFound) return ApiResults.NotFound(HttpContext);
        if (result.Conflict is { } conflict) return RequestConflict(conflict);
        var request = result.Request!;
        var voteCount = await db.Queryable<SongRequestVote>().Where(vote => vote.RequestId == requestId).CountAsync(cancellationToken);
        return Results.Ok(ToDto(request, voteCount, false, request.CreatedByUserId == adminUserId));
    }

    private IResult RequestConflict(string message) => Results.Conflict(new ApiErrorResponse(
        new ApiErrorDetail(ErrorCodes.ResourceConflict, message, HttpContext.TraceIdentifier)));

    private static DateTime AsUtc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);
}
