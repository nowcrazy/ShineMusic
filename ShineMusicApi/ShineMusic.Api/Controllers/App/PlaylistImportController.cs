// 职责：外部歌单解析 API——支持预览、独立加入下载队列，以及创建用户歌单。

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using ShineMusic.Api.Extensions;
using ShineMusic.Model.Contracts;
using ShineMusic.Model.Entities;
using ShineMusic.Model.Options;
using ShineMusic.Service;
using ShineMusic.Service.Application;
using ShineMusic.Service.PlaylistImport;
using ShineMusic.Service.SourceDownload;
using SqlSugar;

namespace ShineMusic.Api.Controllers;

/// <summary>外部平台及当前系统分享歌单的解析导入。</summary>
[ApiController]
[Route("api/v1/me/playlist-imports")]
[Authorize]
[FeatureGate(nameof(FeatureOptions.UserCollections))]
[Tags("My Library")]
[ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
[ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
[ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status403Forbidden)]
[ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
public sealed class PlaylistImportController : ControllerBase
{
    /// <summary>解析歌单并预览（逐曲标记是否已匹配曲库）。</summary>
    [HttpPost("parse", Name = "ParsePlaylistImport")]
    public async Task<IResult> Parse(
        PlaylistImportParseRequest request,
        PlaylistImportService importService,
        PlaylistShareService shareService,
        CancellationToken cancellationToken)
    {
        if (!HttpContext.User.TryGetUserId(out var userId))
            return Results.Unauthorized();
        try
        {
            var url = request.Url ?? string.Empty;
            var preview = shareService.TryResolveShareToken(url, $"{Request.Scheme}://{Request.Host}", out var token)
                ? await shareService.ParsePreviewAsync(token, url, userId, cancellationToken)
                : await importService.ParsePreviewAsync(url, userId, cancellationToken);
            return Results.Ok(new PlaylistImportParseResponse(
                preview.Platform,
                preview.Name,
                preview.CoverUrl,
                preview.Total,
                preview.Tracks.Select(track => new PlaylistImportPreviewTrackDto(
                    track.Title, track.Artists, track.AlbumTitle, track.DurationMs,
                    track.Matched, track.MatchedTrackId)).ToArray(), preview.SnapshotId));
        }
        catch (PlaylistShareNotFoundException)
        {
            return ApiResults.NotFound(HttpContext);
        }
        catch (PlaylistParseException exception)
        {
            return ApiResults.ValidationError(HttpContext, "url", exception.Message);
        }
        catch (SourceUnavailableException exception)
        {
            return ApiResults.ValidationError(HttpContext, "url", exception.Message);
        }
    }

    /// <summary>只把未匹配曲库的曲目加入后台下载队列，不创建歌单。</summary>
    [HttpPost("queue", Name = "QueuePlaylistDownloads")]
    public async Task<IResult> QueueDownloads(
        PlaylistImportParseRequest request,
        PlaylistImportService importService,
        PlaylistShareService shareService,
        CancellationToken cancellationToken)
    {
        if (!HttpContext.User.TryGetUserId(out var userId))
            return Results.Unauthorized();
        try
        {
            var url = request.Url ?? string.Empty;
            var result = shareService.TryResolveShareToken(url, $"{Request.Scheme}://{Request.Host}", out var token)
                ? await shareService.EnqueueDownloadsAsync(token, url, userId, request.SelectedIndices, request.SnapshotId, cancellationToken)
                : await importService.EnqueueDownloadsAsync(url, userId, cancellationToken, request.SelectedIndices, request.SnapshotId);
            return Results.Accepted(value: new PlaylistDownloadQueueResponse(
                result.Total, result.Matched, result.Queued));
        }
        catch (PlaylistShareNotFoundException)
        {
            return ApiResults.NotFound(HttpContext);
        }
        catch (PlaylistParseException exception)
        {
            return ApiResults.ValidationError(HttpContext, "url", exception.Message);
        }
        catch (SourceUnavailableException exception)
        {
            return ApiResults.ValidationError(HttpContext, "url", exception.Message);
        }
    }

    /// <summary>导入歌单：立即生成新歌单；downloadMissing 为 true 时未匹配曲目加入后台下载队列。</summary>
    [HttpPost("import", Name = "ImportPlaylist")]
    public async Task<IResult> Import(
        PlaylistImportRequest request,
        PlaylistImportService importService,
        PlaylistShareService shareService,
        CancellationToken cancellationToken)
    {
        if (!HttpContext.User.TryGetUserId(out var userId))
            return Results.Unauthorized();
        try
        {
            var url = request.Url ?? string.Empty;
            var result = shareService.TryResolveShareToken(url, $"{Request.Scheme}://{Request.Host}", out var token)
                ? await shareService.ImportAsync(token, url, request.Name, userId, request.DownloadMissing ?? true, cancellationToken)
                : await importService.ImportAsync(url, request.Name, userId, request.DownloadMissing ?? true, cancellationToken);
            return Results.Ok(new PlaylistImportResponse(result.PlaylistId, result.Total, result.Matched, result.Pending));
        }
        catch (PlaylistShareNotFoundException)
        {
            return ApiResults.NotFound(HttpContext);
        }
        catch (PlaylistParseException exception)
        {
            return ApiResults.ValidationError(HttpContext, "url", exception.Message);
        }
        catch (SourceUnavailableException exception)
        {
            return ApiResults.ValidationError(HttpContext, "url", exception.Message);
        }
    }
    /// <summary>查看本人歌单的原始导入快照及逐曲处理状态。</summary>
    [HttpGet("playlists/{playlistId:guid}/progress")]
    public async Task<IResult> Progress(Guid playlistId, ISqlSugarClient db,
        PlaylistImportService importService, CancellationToken cancellationToken)
    {
        if (!HttpContext.User.TryGetUserId(out var userId)) return Results.Unauthorized();
        var playlist = await db.Queryable<UserPlaylist>().FirstAsync(p => p.Id == playlistId, cancellationToken);
        if (playlist is null || playlist.UserId != userId) return ApiResults.NotFound(HttpContext);
        await importService.ResolvePendingAsync(playlistId, cancellationToken);
        var pending = await db.Queryable<UserPlaylistPendingTrack>().Where(p => p.PlaylistId == playlistId)
            .OrderBy(p => p.SortOrder).ToListAsync(cancellationToken);
        var taskIds = pending.Where(p => p.DownloadTaskId.HasValue).Select(p => p.DownloadTaskId!.Value).Distinct().ToList();
        var tasks = taskIds.Count == 0 ? new List<ExternalDownloadTask>()
            : await db.Queryable<ExternalDownloadTask>().Where(t => taskIds.Contains(t.Id)).ToListAsync(cancellationToken);
        var taskMap = tasks.ToDictionary(t => t.Id);
        var importIds = tasks.Where(t => t.ImportItemId.HasValue).Select(t => t.ImportItemId!.Value).Distinct().ToList();
        var imports = importIds.Count == 0 ? new List<LibraryImportItem>()
            : await db.Queryable<LibraryImportItem>().Where(i => importIds.Contains(i.Id)).ToListAsync(cancellationToken);
        var importMap = imports.ToDictionary(i => i.Id);
        var items = new List<PlaylistImportProgressItemDto>();
        foreach (var row in pending)
        {
            var task = row.DownloadTaskId is { } taskId ? taskMap.GetValueOrDefault(taskId) : null;
            var item = task?.ImportItemId is { } itemId ? importMap.GetValueOrDefault(itemId) : null;
            items.Add(new(row.SortOrder, row.Title, row.SourcePlatform, row.SourceTrackId, row.SourceUrl,
                row.Status, row.DownloadTaskId, task?.Status, task?.ImportItemId, item?.Status,
                item?.ErrorCode ?? task?.ErrorCode, item?.ErrorMessage ?? task?.ErrorMessage, row.SearchDiagnosticsJson));
        }
        int? originalCount = null;
        if (playlist.ImportSnapshotJson is { } snapshot)
        {
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(snapshot);
                if (doc.RootElement.TryGetProperty("Tracks", out var tracks) && tracks.ValueKind == System.Text.Json.JsonValueKind.Array)
                    originalCount = tracks.GetArrayLength();
            }
            catch (System.Text.Json.JsonException) { }
        }
        var linkedCount = await db.Queryable<UserPlaylistTrack>().Where(p => p.PlaylistId == playlistId).CountAsync(cancellationToken);
        return Results.Ok(new PlaylistImportProgressDto(playlistId, originalCount, linkedCount,
            pending.Count, playlist.ImportSnapshotJson, items));
    }

    /// <summary>重新补齐歌单中待下载/无音源/下载任务丢失的曲目。</summary>
    /// <remarks>
    /// 对 pending / no_source / failed 以及「下载任务已丢失」的 downloading 行重跑匹配：
    /// 先按标题+艺人+时长命中曲库直接转正，否则重新搜索音源并重建下载任务。逐条节流，耗时按曲目数量线性增长。
    /// </remarks>
    [HttpPost("playlists/{playlistId:guid}/rematch", Name = "RematchPlaylistPending")]
    public async Task<IResult> Rematch(
        Guid playlistId,
        ISqlSugarClient db,
        PlaylistImportService importService,
        CancellationToken cancellationToken)
    {
        if (!HttpContext.User.TryGetUserId(out var userId))
            return Results.Unauthorized();
        var playlist = await db.Queryable<UserPlaylist>()
            .FirstAsync(candidate => candidate.Id == playlistId, cancellationToken);
        if (playlist is null || playlist.UserId != userId)
            return Results.NotFound();

        var result = await importService.RematchPendingAsync(playlistId, cancellationToken);
        return Results.Ok(new PlaylistRematchResponse(
            result.PlaylistId, result.Total, result.Promoted, result.Retried, result.NoSource, result.Unchanged));
    }
}

/// <summary>解析预览请求体。</summary>
/// <param name="Url">外部平台歌单链接。</param>
/// <param name="SelectedIndices">Queue only: zero-based preview row indices; omitted means the whole playlist.</param>
/// <param name="SnapshotId">Preview snapshot required for an explicit selection.</param>
public sealed record PlaylistImportParseRequest(string? Url, IReadOnlyList<int>? SelectedIndices = null, string? SnapshotId = null);

/// <summary>导入请求体。</summary>
/// <param name="Url">外部平台歌单链接。</param>
/// <param name="Name">新歌单名称（留空则用原歌单名）。</param>
/// <param name="DownloadMissing">
/// 未匹配曲目是否加入后台下载队列。缺省 true（加入队列）；
/// 传 false 则仅导入歌单，未匹配曲目标记为跳过，不占用带宽，之后可在「重新补齐」中手动排入队列。
/// </param>
public sealed record PlaylistImportRequest(string? Url, string? Name, bool? DownloadMissing);

/// <summary>解析预览响应中的单条曲目。</summary>
public sealed record PlaylistImportPreviewTrackDto(
    string Title,
    IReadOnlyList<string> Artists,
    string? AlbumTitle,
    int? DurationMs,
    bool Matched,
    Guid? MatchedTrackId);

/// <summary>解析预览响应。</summary>
public sealed record PlaylistImportParseResponse(
    string Platform,
    string Name,
    string? CoverUrl,
    int Total,
    IReadOnlyList<PlaylistImportPreviewTrackDto> Tracks,
    string? SnapshotId = null);

/// <summary>导入响应。</summary>
/// <param name="PlaylistId">新歌单 Id。</param>
/// <param name="Total">原歌单曲目总数。</param>
/// <param name="Matched">已匹配曲库直接入歌单的数量。</param>
/// <param name="Pending">进入待补齐（静默下载）的数量。</param>
public sealed record PlaylistImportResponse(Guid PlaylistId, int Total, int Matched, int Pending);

/// <summary>独立下载队列响应，不包含歌单 Id，因为该操作不会创建歌单。</summary>
public sealed record PlaylistDownloadQueueResponse(int Total, int Matched, int Queued);

/// <summary>重新补齐响应：各分项处理结果。</summary>
/// <param name="PlaylistId">歌单 Id。</param>
/// <param name="Total">参与检查的待处理曲目总数。</param>
/// <param name="Promoted">命中曲库直接转正的曲目数。</param>
/// <param name="Retried">成功重建下载任务的曲目数。</param>
/// <param name="NoSource">仍未找到可用音源的曲目数。</param>
/// <param name="Unchanged">下载仍在进行中、保持不动的曲目数。</param>
public sealed record PlaylistRematchResponse(
    Guid PlaylistId,
    int Total,
    int Promoted,
    int Retried,
    int NoSource,
    int Unchanged);
