// 职责：外部音源抓歌管理端点（仅管理员，受功能开关 SourceDownload 控制）。
// 提供「搜索音源 → 创建下载任务 → 跟踪任务 → 重试失败任务」的闭环；
// 下载与入库的实际执行由 RabbitMQ 消费端（SourceDownloadJob + LibraryImportJob）完成。

using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using ShineMusic.Api.Extensions;
using ShineMusic.Model.Contracts;
using ShineMusic.Model.Entities;
using ShineMusic.Model.Options;
using ShineMusic.Service;
using ShineMusic.Service.Messaging;
using ShineMusic.Service.PlaylistImport;
using ShineMusic.Service.SourceDownload;
using ShineMusic.Service.SourceProviders.Abstractions;
using ShineMusic.Service.SourceProviders.Engine;
using SqlSugar;

namespace ShineMusic.Api.Controllers;

/// <summary>Handles administrator searches, download tasks, and retries for external music sources.</summary>
[ApiController]
[Route("api/v1/admin/source-downloads")]
[Authorize(Roles = "admin")]
[FeatureGate(nameof(FeatureOptions.SourceDownload))]
[Tags("Admin Source Download")]
[ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
[ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
[ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status403Forbidden)]
[ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
[ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status409Conflict)]
public sealed class SourceDownloadController : ControllerBase
{
    /// <summary>搜索音源平台：provider=all 时并行聚合各启用源，单源失败不拖垮整体（providerErrors 标注）。</summary>
    [HttpGet("search", Name = "SearchMusicSources")]
    public async Task<IResult> Search(
        [FromQuery] string? query,
        [FromQuery] string? provider,
        [FromQuery] int? limit,
        [FromQuery] string? mode,
        ISearchAggregator searchAggregator,
        IOptions<SourceDownloadOptions> options,
        ProviderAccessService providerAccess,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(query))
            return ApiResults.ValidationError(HttpContext, "query", "A search query is required.");
        var effectiveLimit = Math.Clamp(limit ?? 20, 1, 50);
        var providerFilter = string.IsNullOrWhiteSpace(provider) ? "all" : provider.Trim().ToLowerInvariant();
        if (!SourceSearchMatcher.TryParse(query, mode ?? "title", out var criteria, out var queryError))
            return ApiResults.ValidationError(HttpContext, "query", queryError);
        var searchCriteria = criteria!;

        // Phase 2：可搜索源清单以 V2 ProviderRegistry 为准（用户裁决「四处统一收口」）。
        // 并行扇出、单源超时、异常收敛、健康熔断全部由 ISearchAggregator / ProviderOrchestrator 承担。
        var results = new List<SourceSearchItemDto>();
        var errors = new List<SourceProviderErrorDto>();
        var registryProviders = searchAggregator.Providers;
        var knownProviders = registryProviders
            .Select(descriptor => descriptor.ProviderName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (providerFilter != "all" && !knownProviders.Contains(providerFilter))
            return ApiResults.ValidationError(HttpContext, "provider", $"Unknown source provider '{providerFilter}'.");

        // 未启用的源不视为错误，仅当显式指定该源时给出提示。
        if (providerFilter != "all"
            && searchAggregator.GetSearchProviderNames(providerFilter).Count == 0)
        {
            var disabled = registryProviders.First(descriptor =>
                string.Equals(descriptor.ProviderName, providerFilter, StringComparison.OrdinalIgnoreCase));
            errors.Add(new SourceProviderErrorDto(providerFilter, disabled.DisabledReason ?? "Source is disabled."));
        }

        // 单源 / 总预算取自 V2 ProviderFramework:Search；这里的 legacy 预算只用于 CanDownloadAsync 轻量预判。
        var budgetSeconds = Math.Clamp(options.Value.SearchBudgetSeconds, 5, 300);
        const int sourceLimit = 50;
        var providerNames = providerFilter == "all" ? null : new[] { providerFilter };
        var aggregated = await searchAggregator.SearchAsync(
            searchCriteria.ProviderQuery, providerNames, sourceLimit, cancellationToken);
        foreach (var outcome in aggregated.Outcomes)
        {
            if (outcome.ErrorCode is not null)
                errors.Add(new SourceProviderErrorDto(outcome.ProviderName, DescribeSearchError(outcome, budgetSeconds)));
            results.AddRange(outcome.Results.Select(item => new SourceSearchItemDto(
                item.Provider, item.ProviderTrackId, item.Title, item.Artists, item.AlbumTitle,
                item.DurationMs, item.Genres, item.CoverUrl, item.SourcePageUrl, item.License,
                item.Quality, item.IsLosslessAvailable, item.ReleaseYear)));
        }

        results = SourceSearchMatcher.Filter(results, searchCriteria).ToList();

        // 搜索角色和下载角色可分别注册；仅明确共享编号空间时将按钮提交的来源映射到下载角色。
        // 没有下载路由的搜索结果仍可浏览，任务创建阶段会明确拒绝不可用的下载能力。
        results = results.SelectMany(item =>
        {
            var routed = searchAggregator.RouteDownloadCandidates(item);
            return routed.Count > 0 ? routed : [item];
        }).DistinctBy(item => (item.Provider.ToLowerInvariant(), item.ProviderTrackId)).ToList();

        // Preserve the wider matched page until availability filtering finishes. Otherwise
        // an unavailable first match consumes the limit and hides later usable results.

        // 可下载性预判：对每个 provider 的搜索结果并行调用 CanDownloadAsync，
        // 过滤掉预判为不可下载的条目（如 VIP/无版权/占位资源），只展示可下载的曲目。
        // 单条预判超时/异常时保守保留（CanDownloadAsync 内部已返回 true），不误删。
        // 预算：复用搜索预算，避免整体响应被拖垮。
        if (results.Count > 0)
        {
            var checkTasks = results.Select(async item =>
            {
                // 搜索能力独立于下载：未开启下载的源仍返回候选，不调用资源预判。
                if (!providerAccess.IsDownloadConfigured(item.Provider))
                    return (item, true);
                // 纯 V2 provider（无 legacy 实例）不做预判，保守放行；不改变原有「预判失败不误删」策略。
                var provider = searchAggregator.FindLegacyProvider(item.Provider);
                if (provider is null)
                    return (item, true);
                using var checkCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                checkCts.CancelAfter(TimeSpan.FromSeconds(budgetSeconds));
                try
                {
                    var canDownload = await provider.CanDownloadAsync(item.ProviderTrackId, checkCts.Token);
                    return (item, canDownload);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                    return (item, true); // 预判失败时保守保留
                }
            });
            var checkedItems = await Task.WhenAll(checkTasks);
            var beforeCount = results.Count;
            results = checkedItems.Where(x => x.Item2).Select(x => x.Item1).ToList();
            var filteredCount = beforeCount - results.Count;
            results = results.GroupBy(item => item.Provider, StringComparer.OrdinalIgnoreCase)
                .SelectMany(group => group.Take(effectiveLimit)).ToList();
            return Results.Ok(new SourceSearchResponse(results, errors, filteredCount));
        }
        return Results.Ok(new SourceSearchResponse(results, errors, 0));
    }

    /// <summary>把 V2 结构化错误码翻译成管理端沿用已久的中文 providerErrors 文案。</summary>
    private static string DescribeSearchError(ProviderSearchOutcome outcome, int budgetSeconds) =>
        outcome.ErrorCode switch
        {
            ProviderOrchestrator.ErrorNotAvailable => "音源暂时不可用，已跳过该源。",
            ProviderOrchestrator.ErrorProviderTimeout or ProviderOrchestrator.ErrorBudgetExhausted =>
                $"搜索超时（>{budgetSeconds} 秒），已跳过该源",
            _ => "搜索失败，已跳过该源",
        };

    /// <summary>创建下载任务（202 Accepted）：支持单 provider 批量 + 多候选换源两种模式。</summary>
    [HttpPost("tasks", Name = "CreateSourceDownloadTasks")]
    public async Task<IResult> CreateTasks(
        [FromBody] CreateSourceDownloadTasksRequest request,
        ISqlSugarClient db,
        SourceDownloadService service,
        CancellationToken cancellationToken)
    {
        if (!HttpContext.User.TryGetUserId(out var userId))
            return Results.Unauthorized();

        // 多候选换源模式（Candidates 非空）：按音质从好到坏排序后创建单个任务（所有候选存 CandidateProvidersJson）。
        if (request.Candidates is { Count: > 0 })
        {
            if (request.Candidates.Count > 20)
                return ApiResults.ValidationError(HttpContext, "candidates", "At most 20 candidates per request.");
            if (request.Candidates.Any(c => string.IsNullOrWhiteSpace(c.Provider) || string.IsNullOrWhiteSpace(c.ProviderTrackId)))
                return ApiResults.ValidationError(HttpContext, "candidates", "Each candidate must have a provider and providerTrackId.");
            try
            {
                var result = await service.CreateTasksAsync(request, userId, cancellationToken);
                AdminAudit.Add(HttpContext, db, "source_download.task_created", "source_download_task",
                    result.Created.Count > 0 ? result.Created[0].Id : Guid.Empty,
                    new { mode = "multi-candidate", totalCandidates = request.Candidates.Count, created = result.Created.Count, skipped = result.SkippedDuplicates.Count });
                return Results.Accepted(value: new CreateSourceDownloadTasksResultDto(
                    result.Created.Select(task => ToDto(task)).ToList(), result.SkippedDuplicates));
            }
            catch (SourceUnavailableException exception)
            {
                return ApiResults.Error(HttpContext, StatusCodes.Status409Conflict, ErrorCodes.SourceUnavailable, exception.Message);
            }
        }

        // 单 provider 批量模式（旧前端兼容）。
        if (string.IsNullOrWhiteSpace(request.Provider))
            return ApiResults.ValidationError(HttpContext, "provider", "A source provider is required.");
        if (request.ProviderTrackIds is null || request.ProviderTrackIds.Count == 0)
            return ApiResults.ValidationError(HttpContext, "providerTrackIds", "At least one track id is required.");
        if (request.ProviderTrackIds.Count > 20)
            return ApiResults.ValidationError(HttpContext, "providerTrackIds", "At most 20 tracks can be queued per request.");
        if (request.ProviderTrackIds.Any(id => string.IsNullOrWhiteSpace(id) || id.Length > 128))
            return ApiResults.ValidationError(HttpContext, "providerTrackIds", "Track ids must be non-empty and at most 128 characters.");

        try
        {
            var result = await service.CreateTasksAsync(request, userId, cancellationToken);
            AdminAudit.Add(HttpContext, db, "source_download.task_created", "source_download_task", result.Created.Count > 0 ? result.Created[0].Id : Guid.Empty,
                new { provider = request.Provider, created = result.Created.Count, skipped = result.SkippedDuplicates.Count });
            return Results.Accepted(value: new CreateSourceDownloadTasksResultDto(
                result.Created.Select(task => ToDto(task)).ToList(), result.SkippedDuplicates));
        }
        catch (SourceUnavailableException exception)
        {
            return ApiResults.Error(HttpContext, StatusCodes.Status409Conflict, ErrorCodes.SourceUnavailable, exception.Message);
        }
    }

    /// <summary>任务列表：按状态筛选 + 关键词（曲名/艺人/专辑）+ 分页（默认按创建时间倒序）。</summary>
    [HttpGet("tasks", Name = "ListSourceDownloadTasks")]
    public async Task<IResult> ListTasks(
        [FromQuery] string? status,
        [FromQuery] string? q,
        [FromQuery] int? page,
        [FromQuery] int? pageSize,
        [FromQuery] string? sortBy,
        [FromQuery] string? sortDirection,
        ISqlSugarClient db,
        CancellationToken cancellationToken)
    {
        var effectivePage = Math.Max(1, page ?? 1);
        var effectivePageSize = Math.Clamp(pageSize ?? 20, 1, 1000);
        var query = db.Queryable<ExternalDownloadTask>();
        if (!string.IsNullOrWhiteSpace(status))
        {
            var normalized = status.Trim().ToLowerInvariant();
            query = query.Where(task => task.Status == normalized);
        }
        if (!string.IsNullOrWhiteSpace(q))
        {
            var term = q.Trim();
            query = query.Where(task =>
                (task.Title != null && task.Title.Contains(term)) ||
                (task.AlbumTitle != null && task.AlbumTitle.Contains(term)) ||
                task.ArtistsJson.Contains(term));
        }
        var total = await query.CountAsync(cancellationToken);
        var ascending = string.Equals(sortDirection, "asc", StringComparison.OrdinalIgnoreCase);
        var sortField = sortBy?.Trim().ToLowerInvariant();
        var orderedQuery = sortField switch
        {
            "title" => ascending ? query.OrderBy(task => task.Title) : query.OrderByDescending(task => task.Title),
            "releaseyear" => ascending ? query.OrderBy(task => task.ReleaseYear) : query.OrderByDescending(task => task.ReleaseYear),
            "status" => ascending ? query.OrderBy(task => task.Status) : query.OrderByDescending(task => task.Status),
            "durationms" => ascending ? query.OrderBy(task => task.DurationMs) : query.OrderByDescending(task => task.DurationMs),
            "createdat" => ascending ? query.OrderBy(task => task.CreatedAtUtc) : query.OrderByDescending(task => task.CreatedAtUtc),
            _ => query.OrderByDescending(task => task.CreatedAtUtc)
        };
        var items = await orderedQuery
            .Skip((effectivePage - 1) * effectivePageSize)
            .Take(effectivePageSize)
            .ToListAsync(cancellationToken);
        var hasLyricsByTask = await ResolveHasLyricsAsync(db, items, cancellationToken);
        return Results.Ok(new ExternalDownloadTaskListDto(
            items.Select(task => ToDto(task, hasLyricsByTask.GetValueOrDefault(task.Id))).ToList(),
            total, effectivePage, effectivePageSize));
    }

    /// <summary>任务详情。</summary>
    [HttpGet("tasks/{taskId:guid}", Name = "GetSourceDownloadTask")]
    public async Task<IResult> GetTask(Guid taskId, ISqlSugarClient db, CancellationToken cancellationToken)
    {
        var task = await db.Queryable<ExternalDownloadTask>()
            .FirstAsync(candidate => candidate.Id == taskId, cancellationToken);
        if (task is null) return ApiResults.NotFound(HttpContext);
        var hasLyricsByTask = await ResolveHasLyricsAsync(db, [task], cancellationToken);
        return Results.Ok(ToDto(task, hasLyricsByTask.GetValueOrDefault(task.Id)));
    }

    /// <summary>重试失败任务：仅 failed 状态可重试，重置为 queued 并重新投递。</summary>
    [HttpPost("tasks/{taskId:guid}/retry", Name = "RetrySourceDownloadTask")]
    public async Task<IResult> RetryTask(
        Guid taskId,
        ISqlSugarClient db,
        IRabbitMessageBus messageBus,
        [FromServices] ProviderAccessService providerAccess,
        CancellationToken cancellationToken,
        [FromBody(EmptyBodyBehavior = Microsoft.AspNetCore.Mvc.ModelBinding.EmptyBodyBehavior.Allow)]
        SourceDownloadRetryRequest? request = null)
    {
        var task = await db.Queryable<ExternalDownloadTask>().FirstAsync(candidate => candidate.Id == taskId, cancellationToken);
        if (task is null)
            return ApiResults.NotFound(HttpContext);
        if (task.Status != ExternalDownloadTaskStatuses.Failed)
            return ApiResults.Error(HttpContext, StatusCodes.Status409Conflict, ErrorCodes.ResourceConflict, "Only failed tasks can be retried.");

        var previousProvider = task.SourceProvider;
        var previousProviderTrackId = task.ProviderTrackId;
        if (request is not null)
        {
            var recovery = HttpContext.RequestServices.GetRequiredService<SourceDownloadRecoveryService>();
            var error = await recovery.PrepareCandidateAsync(task, request, cancellationToken);
            if (error is not null)
                return ApiResults.Error(HttpContext, error.Code == "invalid_candidate" ? 400 : 409, error.Code, error.Message);
        }
        if (!providerAccess.IsDownloadConfigured(task.SourceProvider))
            return ApiResults.Error(HttpContext, StatusCodes.Status409Conflict, ErrorCodes.SourceUnavailable,
                "该任务的下载来源尚未接入，不能重试。历史记录已保留。");
        var candidateRecovery = request is not null;
        var snapshotProvider = previousProvider;
        var snapshotProviderTrackId = previousProviderTrackId;

        var snapshotAttempt = task.AttemptId;
        var snapshotUpdatedAt = task.UpdatedAtUtc;
        var resetTime = new DateTime(DateTime.UtcNow.Ticks / 10 * 10, DateTimeKind.Utc);
        task.Status = ExternalDownloadTaskStatuses.Queued;
        task.ErrorCode = null;
        task.ErrorMessage = null;
        // 手动重试给新一轮完整自动退避额度。
        task.AutoRetryCount = 0;
        task.NextRetryAtUtc = null;
        task.RetryRoundId = Guid.NewGuid();
        task.UpdatedAtUtc = resetTime;
        task.WorkerId = null;
        task.AttemptId = null;
        task.LeaseUntilUtc = null;
        task.LastHeartbeatAtUtc = null;
        // 状态重置、审计与待发消息同一事务提交。
        Guid outboxId;
        await db.Ado.BeginTranAsync();
        try
        {
            if (candidateRecovery && !await HttpContext.RequestServices.GetRequiredService<SourceDownloadRecoveryService>()
                    .CandidateIsUnclaimedAsync(task, cancellationToken))
            {
                await db.Ado.RollbackTranAsync();
                return ApiResults.Error(HttpContext, 409, ErrorCodes.SourceDuplicate, "Another task already owns this candidate.");
            }
            var changed = await db.Updateable(task)
                .UpdateColumns(item => new { item.Status, item.ErrorCode, item.ErrorMessage, item.AutoRetryCount, item.RetryRoundId,
                    item.NextRetryAtUtc, item.UpdatedAtUtc, item.WorkerId, item.AttemptId, item.LeaseUntilUtc, item.LastHeartbeatAtUtc,
                    item.SourceProvider, item.ProviderTrackId, item.CandidateProvidersJson, item.AttemptIndex,
                    item.ExpectedTitle, item.ExpectedArtistsJson, item.ExpectedDurationMs, item.ExpectedAlbumTitle,
                    item.Title, item.ArtistsJson, item.AlbumTitle, item.DurationMs, item.ReleaseYear, item.GenresJson,
                    item.CoverUrl, item.SourcePageUrl, item.License, item.AudioQualityTier, item.DownloadCheckpointJson,
                    item.AutoScore, item.IsAutoPublished })
                .Where(item => item.Id == taskId && item.Status == ExternalDownloadTaskStatuses.Failed
                    && item.AttemptId == snapshotAttempt && item.UpdatedAtUtc == snapshotUpdatedAt
                    && item.SourceProvider == snapshotProvider && item.ProviderTrackId == snapshotProviderTrackId
                    && (item.LeaseUntilUtc == null || item.LeaseUntilUtc <= resetTime))
                .ExecuteCommandAsync(cancellationToken);
            if (changed != 1)
            {
                await db.Ado.RollbackTranAsync();
                return ApiResults.Conflict(HttpContext, "The task changed or is owned by a media worker; reload before retrying.");
            }
            AdminAudit.Add(HttpContext, db, "source_download.task_retried", "source_download_task", task.Id,
                new { task.RetryRoundId, candidateRecovery, previousProvider, previousProviderTrackId,
                    candidateProvider = task.SourceProvider, candidateProviderTrackId = task.ProviderTrackId });
            outboxId = await MessageOutbox.EnqueueAsync(db, QueueNames.Downloads, task.Id, cancellationToken);
            await db.Ado.CommitTranAsync();
        }
        catch
        {
            await db.Ado.RollbackTranAsync();
            throw;
        }
        await MessageOutboxDispatcher.TryDeliverAsync(db, messageBus, outboxId, cancellationToken);
        var hasLyricsByTask = await ResolveHasLyricsAsync(db, [task], cancellationToken);
        return Results.Ok(ToDto(task, hasLyricsByTask.GetValueOrDefault(task.Id)));
    }

    /// <summary>
    /// 换源重试：对已失败任务换一个音源平台重新创建下载任务。
    /// 自动模式（未指定 provider）会在除当前 provider 外的所有已启用平台上依次搜索同曲匹配；
    /// 指定 provider 时仅在该平台搜索。新任务独立于原失败任务（保留失败历史可追溯）。
    /// </summary>
    [HttpPost("tasks/{taskId:guid}/switch-source", Name = "SwitchSourceForDownloadTask")]
    public async Task<IResult> SwitchSource(
        Guid taskId,
        [FromBody] SwitchSourceRequest request,
        SourceDownloadFallbackService fallbackService,
        ISqlSugarClient db,
        CancellationToken cancellationToken)
    {
        if (!HttpContext.User.TryGetUserId(out var userId))
            return Results.Unauthorized();

        var result = await fallbackService.SwitchSourceAsync(
            taskId, userId, request.Provider, cancellationToken);

        if (result.Success && result.Response is not null)
        {
            AdminAudit.Add(HttpContext, db, "source_download.task_switched_source",
                "source_download_task", taskId,
                new { newTaskId = result.Response.NewTaskId, newProvider = result.Response.NewProvider });
            return Results.Accepted(value: result.Response);
        }

        return result.FailureKind switch
        {
            SwitchSourceFailureKind.TaskNotFound => ApiResults.NotFound(HttpContext),
            SwitchSourceFailureKind.NotFailed => ApiResults.Error(HttpContext, StatusCodes.Status409Conflict,
                ErrorCodes.ResourceConflict, result.FailureMessage ?? "Only failed tasks can switch source."),
            SwitchSourceFailureKind.InsufficientMetadata => ApiResults.Error(HttpContext, StatusCodes.Status400BadRequest,
                ErrorCodes.ValidationError, result.FailureMessage ?? "Insufficient task metadata."),
            SwitchSourceFailureKind.ProviderUnavailable => ApiResults.Error(HttpContext, StatusCodes.Status409Conflict,
                ErrorCodes.SourceUnavailable, result.FailureMessage ?? "Target provider is unavailable."),
            SwitchSourceFailureKind.DuplicateTask => ApiResults.Error(HttpContext, StatusCodes.Status409Conflict,
                ErrorCodes.SourceDuplicate, result.FailureMessage ?? "A task for this track already exists on the target provider."),
            _ => ApiResults.Error(HttpContext, StatusCodes.Status404NotFound,
                ErrorCodes.SourceUnavailable, result.FailureMessage ?? "No matching track found on alternative providers.")
        };
    }

    /// <summary>
    /// 未匹配/无音源曲目列表：覆盖「独立加入下载队列」与「导入歌单待补齐」两条链路，
    /// 只读展示，不会创建任何下载任务。
    /// </summary>
    [HttpGet("unmatched", Name = "ListUnmatchedSourceTracks")]
    public async Task<IResult> ListUnmatched(
        [FromQuery] string? status,
        [FromQuery] string? q,
        [FromQuery] int? page,
        [FromQuery] int? pageSize,
        PlaylistImportService importService,
        CancellationToken cancellationToken)
    {
        var result = await importService.ListUnmatchedAsync(
            status, q, Math.Max(1, page ?? 1), Math.Clamp(pageSize ?? 100, 1, 1000), cancellationToken);
        return Results.Ok(result);
    }

    /// <summary>实体 → DTO 映射（ArtistsJson 反序列化为数组；hasLyrics 由调用方按 ImportItemId→PublishedTrackId→Lyrics 解析后传入）。</summary>
    private static ExternalDownloadTaskDto ToDto(ExternalDownloadTask task, bool? hasLyrics = null) => new(
        task.Id,
        task.SourceProvider,
        task.ProviderTrackId,
        task.Title,
        DeserializeList(task.ArtistsJson),
        task.AlbumTitle,
        task.DurationMs,
        task.AudioQualityTier,
        task.License,
        task.SourcePageUrl,
        task.CoverUrl,
        task.Status,
        task.AutoScore,
        task.IsAutoPublished,
        task.ErrorCode,
        task.ErrorMessage,
        task.AutoRetryCount,
        task.NextRetryAtUtc,
        task.ImportItemId,
        task.CreatedAtUtc,
        task.UpdatedAtUtc,
        hasLyrics,
        task.ReleaseYear,
        DeserializeAttemptErrors(task.AttemptErrorsJson, task.RetryRoundId));

    /// <summary>展示当前重试轮次的诊断；原始 JSON 保留所有旧轮次，防止历史 503 被当成本轮失败。</summary>
    private static List<TaskAttemptErrorDto>? DeserializeAttemptErrors(string? json, Guid? retryRoundId)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Array) return null;
            var attempts = new List<TaskAttemptErrorDto>();
            foreach (var entry in document.RootElement.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object) return null;
                Guid? entryRoundId = null;
                if (entry.TryGetProperty("RetryRoundId", out var round) && round.ValueKind != JsonValueKind.Null)
                {
                    if (round.ValueKind != JsonValueKind.String || !round.TryGetGuid(out var id)) continue;
                    entryRoundId = id;
                }
                if (entryRoundId == retryRoundId && entry.Deserialize<TaskAttemptErrorDto>() is { } attempt)
                    attempts.Add(attempt);
            }
            return attempts;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>
    /// 批量解析任务的歌词有无：ImportItemId → LibraryImportItem.PublishedTrackId → Lyrics 存在性。
    /// 未关联曲目的任务不出现在结果中（DTO 上 HasLyrics 保持 null）。
    /// </summary>
    private static async Task<Dictionary<Guid, bool>> ResolveHasLyricsAsync(
        ISqlSugarClient db, IReadOnlyCollection<ExternalDownloadTask> tasks, CancellationToken cancellationToken)
    {
        var importItemIds = tasks
            .Where(task => task.ImportItemId.HasValue)
            .Select(task => task.ImportItemId!.Value)
            .Distinct()
            .ToList();
        if (importItemIds.Count == 0) return [];

        var importItems = await db.Queryable<LibraryImportItem>()
            .Where(item => importItemIds.Contains(item.Id) && item.PublishedTrackId != null)
            .Select(item => new { item.Id, TrackId = item.PublishedTrackId!.Value })
            .ToListAsync(cancellationToken);
        var trackIdByItem = importItems.ToDictionary(entry => entry.Id, entry => entry.TrackId);
        if (trackIdByItem.Count == 0) return [];

        var trackIds = trackIdByItem.Values.Distinct().ToList();
        var tracksWithLyrics = (await db.Queryable<Lyric>()
                .Where(lyric => trackIds.Contains(lyric.TrackId))
                .Select(lyric => lyric.TrackId)
                .ToListAsync(cancellationToken))
            .ToHashSet();

        var result = new Dictionary<Guid, bool>();
        foreach (var task in tasks)
        {
            if (task.ImportItemId is { } itemId && trackIdByItem.TryGetValue(itemId, out var trackId))
                result[task.Id] = tracksWithLyrics.Contains(trackId);
        }
        return result;
    }

    /// <summary>把 JSON 数组字符串解析为字符串列表；解析失败返回空列表。</summary>
    private static List<string> DeserializeList(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try { return JsonSerializer.Deserialize<List<string>>(json) ?? []; }
        catch (JsonException) { return []; }
    }
}
