// 职责：歌单导入编排层——解析预览（逐曲匹配曲库）、导入落库（建歌单 + 已匹配插轨 +
// 未匹配建 pending 并触发多音源静默下载）、以及歌单详情读取时的 pending 懒结算
// （下载发布完成 → 转正为 UserPlaylistTrack；失败终态标记）。

using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using ShineMusic.Model.Contracts;
using ShineMusic.Model.Entities;
using ShineMusic.Model.Options;
using ShineMusic.Model.Ports;
using ShineMusic.Service.SourceDownload;
using ShineMusic.Service.SourceProviders.Engine;
using SqlSugar;

namespace ShineMusic.Service.PlaylistImport;

/// <summary>解析预览中的单条曲目（含曲库匹配结果）。</summary>
public sealed record PlaylistPreviewTrack(
    string Title,
    IReadOnlyList<string> Artists,
    string? AlbumTitle,
    int? DurationMs,
    bool Matched,
    Guid? MatchedTrackId);

/// <summary>解析预览结果。</summary>
public sealed record PlaylistParsePreview(
    string Platform,
    string Name,
    string? CoverUrl,
    int Total,
    IReadOnlyList<PlaylistPreviewTrack> Tracks,
    string? SnapshotId = null);

/// <summary>导入结果汇总。</summary>
public sealed record PlaylistImportResult(Guid PlaylistId, int Total, int Matched, int Pending);

public sealed record PlaylistDownloadQueueResult(int Total, int Matched, int Queued);

/// <summary>重新补齐结果：转正 / 重建任务 / 仍无音源 / 保持不动 的分项数量。</summary>
public sealed record PlaylistRematchResult(
    Guid PlaylistId,
    int Total,
    int Promoted,
    int Retried,
    int NoSource,
    int Unchanged);

/// <summary>后台补齐单轮结果：结算（转正/终态）数、本轮处理数、成功建任务数、无音源数。</summary>
public sealed record PlaylistBackfillOutcome(int Settled, int Processed, int Queued, int NoSource);

/// <summary>歌单导入编排服务。</summary>
public sealed partial class PlaylistImportService(
    ISqlSugarClient db,
    IEnumerable<IPlaylistParser> parsers,
    IEnumerable<IMusicSourceProvider> providers,
    ISearchAggregator searchAggregator,
    SourceDownloadService sourceDownloadService,
    PlaylistParseCache parseCache,
    IOptions<SourceDownloadOptions> options,
    ILogger<PlaylistImportService> logger,
    ProviderAccessService? providerAccess = null,
    IAudioStorage? audioStorage = null)
{
    /// <summary>后台补齐时单曲之间的节流间隔：对音源平台搜索接口保持温和，避免批量触发限流。</summary>
    private static readonly TimeSpan BackfillThrottle = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan PlaylistSearchLease = TimeSpan.FromMinutes(15);
    private static ParsedPlaylist WithPlatform(ParsedPlaylist playlist, string platform) =>
        playlist with { Tracks = playlist.Tracks.Select(track => track with { SourcePlatform = platform }).ToArray() };

    /// <summary>pending 状态常量。</summary>
    public static class PendingStatuses
    {
        public const string Pending = "pending";
        public const string Downloading = "downloading";
        public const string NoSource = "no_source";
        public const string Reused = "reused";
        /// <summary>曲库存储暂不可用，等待后台重试本地查找。</summary>
        public const string StorageUnavailable = "storage_unavailable";
        public const string Failed = "failed";
        /// <summary>
        /// 待人工审核：音频已下载完成，但自动评分低于自动发布阈值，条目停在 pending_review，
        /// 需管理员在「曲库导入」页发布后才会转正。此状态是「等审核」而非「等下载」，
        /// 不再参与补齐轮询，避免行永远停在 downloading 造成假死。
        /// </summary>
        public const string NeedsReview = "needs_review";
        /// <summary>
        /// 审核拒绝：音频已下载，但在「导入审核」页被人工拒绝（或处理失败），不会入库。
        /// 与 <see cref="Failed"/> 区分开——这不是音源问题，重试下载也不会改变结果。
        /// </summary>
        public const string Rejected = "rejected";
        /// <summary>用户选择「仅导入歌单」时的跳过态：不自动排队，可在「重新补齐」时手动排入下载队列。</summary>
        public const string Skipped = "skipped";
    }

    /// <summary>搜索阶段单源的结局，用于诊断展示（只记录，不改变候选筛选行为）。</summary>
    public static class SearchOutcomes
    {
        /// <summary>搜索命中标题+艺人，且已进入候选。</summary>
        public const string Matched = "matched";
        /// <summary>搜索有返回，但没有标题+艺人完全一致的条目。</summary>
        public const string NoMatch = "no_match";
        /// <summary>搜索超出单源预算被取消。</summary>
        public const string Timeout = "timeout";
        /// <summary>搜索抛异常。</summary>
        public const string Error = "error";
        /// <summary>命中标题+艺人，但可下载预判为不可下载，未进入候选。</summary>
        public const string Unavailable = "unavailable";
        /// <summary>曲名/艺人为空，未发起搜索。</summary>
        public const string Skipped = "skipped";
    }

    /// <summary>搜索阶段单源诊断（序列化到 SearchDiagnosticsJson）。</summary>
    private sealed record ProviderSearchDiagnostic(string Provider, string Outcome, int ResultCount, string? Message,
        string? ReasonCode = null, string? Stage = null);

    /// <summary>诊断 JSON 统一 camelCase，便于与计划文档/前端约定的字段名一致。</summary>
    private static readonly JsonSerializerOptions DiagnosticsJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    /// <summary>选择 parser 并解析歌单，批量读取候选并匹配曲库；解析结果写入缓存供导入复用。</summary>
    public async Task<PlaylistParsePreview> ParsePreviewAsync(string url, Guid userId, CancellationToken cancellationToken)
    {
        var (platform, parsed) = await ParseAsync(url, cancellationToken);
        parsed = WithPlatform(parsed, platform);
        parseCache.Set(userId, url, platform, parsed);

        var matchedIds = await MatchLibraryBatchAsync(parsed.Tracks, cancellationToken, userId);
        var tracks = new List<PlaylistPreviewTrack>(parsed.Tracks.Count);
        for (var index = 0; index < parsed.Tracks.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var track = parsed.Tracks[index];
            var matchedId = matchedIds[index];
            tracks.Add(new PlaylistPreviewTrack(
                track.Title, track.Artists, track.AlbumTitle, track.DurationMs,
                matchedId.HasValue, matchedId));
        }
        return new PlaylistParsePreview(platform, parsed.Name, parsed.CoverUrl, tracks.Count, tracks, SnapshotId(parsed));
    }

    /// <summary>
    /// 导入歌单：建 UserPlaylist（立即生成）→ 已匹配曲目插 UserPlaylistTrack（保原顺序）→
    /// 未匹配曲目建 pending 行；downloadMissing 为 true 时由后台补齐任务异步搜索音源并建下载任务。
    /// </summary>
    /// <param name="url">外部平台歌单链接。</param>
    /// <param name="name">新歌单名称（留空用原歌单名）。</param>
    /// <param name="userId">所属用户。</param>
    /// <param name="downloadMissing">
    /// true（默认）＝加入下载队列：未匹配曲目置为 pending，后台 worker 逐首搜索音源并下载；
    /// false＝仅导入歌单：未匹配曲目置为 skipped，不占用带宽，之后可在「重新补齐」里手动排入队列。
    /// </param>
    /// <param name="cancellationToken">请求取消信号。</param>
    /// <remarks>
    /// 关键设计：本方法**不做任何音源搜索**。单曲「多源并行搜索 + 可下载预判」实测 25~50 秒，
    /// 200+ 首若同步执行需 1.5 小时以上，必然被前端请求超时掐断，导致歌单只落库前几首
    /// （曾出现「导入 200+ 首却只有 2 个下载任务」）。因此这里只做纯 DB 操作（毫秒级），
    /// 请求内完成落库即返回，补齐进度由 <see cref="BackfillPendingAsync"/> 在后台分轮推进。
    /// </remarks>
    public async Task<PlaylistImportResult> ImportAsync(
        string url, string? name, Guid userId, bool downloadMissing, CancellationToken cancellationToken)
    {
        // 优先复用预览阶段的解析结果：避免二次抓取平台接口（大歌单解析 20~60 秒）。
        if (!parseCache.TryGet(userId, url, out var parsed, out var platform))
            (platform, parsed) = await ParseAsync(url, cancellationToken);
        parsed = WithPlatform(parsed, platform);
        if (parsed.ExpectedTrackCount is { } expectedCount && expectedCount != parsed.Tracks.Count)
            throw new PlaylistParseException($"歌单未完整解析：平台声明 {expectedCount} 首，实际 {parsed.Tracks.Count} 首，未创建歌单。");

        var playlistName = !string.IsNullOrWhiteSpace(name) ? name.Trim() : parsed.Name.Trim();
        if (playlistName.Length > 100)
            playlistName = playlistName[..100];

        var now = DateTime.UtcNow;
        var playlist = new UserPlaylist
        {
            UserId = userId,
            Name = playlistName,
            ImportSnapshotJson = JsonSerializer.Serialize(new { Platform = platform, SourceUrl = url, parsed.ExpectedTrackCount, Tracks = parsed.Tracks }),
            Description = parsed.Description is { Length: > 500 } ? parsed.Description[..500] : parsed.Description,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        };
        var transactionStopwatch = Stopwatch.StartNew();
        await db.Ado.BeginTranAsync();
        try
        {
        await db.Insertable(playlist).ExecuteCommandAsync(cancellationToken);

        var localResults = await LookupLocalCatalogAsync(parsed.Tracks, userId, cancellationToken);
        var matchedIds = localResults.Select(result => result.PlayableTrackId).ToArray();
        var matchedCount = 0;
        var pendingCount = 0;
        var linkedTrackIds = new HashSet<Guid>();
        var playlistTracks = new List<UserPlaylistTrack>();
        var pendingTracks = new List<UserPlaylistPendingTrack>();
        for (var index = 0; index < parsed.Tracks.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var track = parsed.Tracks[index];
            var matchedId = matchedIds[index];
            if (matchedId.HasValue)
            {
                if (linkedTrackIds.Add(matchedId.Value))
                    playlistTracks.Add(new UserPlaylistTrack
                    {
                        PlaylistId = playlist.Id,
                        TrackId = matchedId.Value,
                        SortOrder = index,
                        AddedAtUtc = now
                    });
                matchedCount++;
                continue;
            }

            // 未匹配：只落 pending 行（不在此搜索音源）。
            // 加入下载队列 → pending（后台 worker 接手）；仅导入歌单 → skipped（不占用带宽，可后续手动排入）。
            var pending = new UserPlaylistPendingTrack
            {
                PlaylistId = playlist.Id,
                Title = track.Title,
                ArtistsJson = JsonSerializer.Serialize(track.Artists),
                AlbumTitle = track.AlbumTitle,
                DurationMs = track.DurationMs,
                SourcePlatform = platform,
                SourceTrackId = track.SourceTrackId,
                SourceUrl = track.SourceUrl,
                SortOrder = index,
                Status = !downloadMissing ? PendingStatuses.Skipped
                    : localResults[index].StorageUnavailable ? PendingStatuses.StorageUnavailable : PendingStatuses.Pending,
                SearchDiagnosticsJson = localResults[index].StorageUnavailable
                    ? LocalDiagnostic(localResults[index])
                    : null,
                CreatedAtUtc = now,
                UpdatedAtUtc = now
            };
            pendingTracks.Add(pending);
            pendingCount++;
        }

        await InsertPlaylistRowsAsync(playlistTracks, cancellationToken);
        await InsertPlaylistRowsAsync(pendingTracks, cancellationToken);
        var mappings = matchedIds.Select((trackId, index) => (trackId, track: parsed.Tracks[index]))
            .Where(item => item.trackId.HasValue)
            .Select(item => (Key: CatalogKey.Create(platform, item.track.SourceTrackId), TrackId: item.trackId!.Value))
            .Where(binding => binding.Key is not null)
            .Select(binding => (binding.Key!, binding.TrackId))
            .ToArray();
        if (mappings.Length > 0)
            await CatalogMappings.ConfirmBatchAsync(db, mappings, "playlist", cancellationToken, userId);
        await db.Ado.CommitTranAsync();
        RecordPlaylistTransaction("import", transactionStopwatch, parsed.Tracks.Count);
        return new PlaylistImportResult(playlist.Id, parsed.Tracks.Count, matchedCount, pendingCount);
        }
        catch
        {
            await db.Ado.RollbackTranAsync();
            throw;
        }
    }

    // Bind ordered row indices to the exact server-side preview, including duplicate occurrences.
    private static string SnapshotId(ParsedPlaylist parsed) => Convert.ToHexString(
        System.Security.Cryptography.SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(parsed)));

    /// <summary>只把外部歌单中尚未入库的曲目加入后台下载队列，不创建用户歌单。</summary>
    public async Task<PlaylistDownloadQueueResult> EnqueueDownloadsAsync(
        string url, Guid userId, CancellationToken cancellationToken,
        IReadOnlyList<int>? selectedIndices = null, string? snapshotId = null)
    {
        var cached = parseCache.TryGet(userId, url, out var parsed, out var platform);
        if (selectedIndices is not null)
        {
            if (!cached || string.IsNullOrWhiteSpace(snapshotId) || snapshotId != SnapshotId(parsed))
                throw new PlaylistParseException("预览已过期或发生变化，请重新解析后选择曲目。");
            if (selectedIndices.Count == 0 || selectedIndices.Any(index => index < 0 || index >= parsed.Tracks.Count)
                || selectedIndices.Distinct().Count() != selectedIndices.Count)
                throw new PlaylistParseException("请选择有效且不重复的曲目序号。");
        }
        else if (!cached)
            (platform, parsed) = await ParseAsync(url, cancellationToken);
        parsed = WithPlatform(parsed, platform);

        var tracks = selectedIndices is null ? parsed.Tracks
            : selectedIndices.OrderBy(index => index).Select(index => parsed.Tracks[index]).ToArray();

        var now = DateTime.UtcNow;
        var matchedCount = 0;
        var queueItems = new List<PlaylistDownloadQueueItem>();
        var localResults = await LookupLocalCatalogAsync(tracks, userId, cancellationToken);
        var matchedIds = localResults.Select(result => result.PlayableTrackId).ToArray();
        for (var index = 0; index < tracks.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var track = tracks[index];
            if (matchedIds[index] is not null)
            {
                matchedCount++;
                continue;
            }

            queueItems.Add(new PlaylistDownloadQueueItem
            {
                UserId = userId,
                Title = track.Title,
                ArtistsJson = JsonSerializer.Serialize(track.Artists),
                AlbumTitle = track.AlbumTitle,
                DurationMs = track.DurationMs,
                SourcePlatform = platform,
                SourceTrackId = track.SourceTrackId,
                SourceUrl = track.SourceUrl,
                Status = localResults[index].StorageUnavailable ? PendingStatuses.StorageUnavailable : PendingStatuses.Pending,
                SearchDiagnosticsJson = localResults[index].StorageUnavailable
                    ? LocalDiagnostic(localResults[index])
                    : null,
                CreatedAtUtc = now,
                UpdatedAtUtc = now
            });
        }

        // Keep all write batches atomic, as the previous single bulk INSERT was.
        var mappingBindings = matchedIds.Select((trackId, index) => (trackId, track: tracks[index]))
            .Where(item => item.trackId.HasValue)
            .Select(item => (Key: CatalogKey.Create(platform, item.track.SourceTrackId), TrackId: item.trackId!.Value))
            .Where(binding => binding.Key is not null)
            .Select(binding => (binding.Key!, binding.TrackId))
            .ToArray();
        if (queueItems.Count > 0 || mappingBindings.Length > 0)
        {
            var transactionStopwatch = Stopwatch.StartNew();
            await db.Ado.BeginTranAsync();
            try
            {
                await InsertPlaylistRowsAsync(queueItems, cancellationToken);
                if (mappingBindings.Length > 0)
                    await CatalogMappings.ConfirmBatchAsync(db, mappingBindings, "playlist-queue", cancellationToken, userId);
                await db.Ado.CommitTranAsync();
                RecordPlaylistTransaction("queue", transactionStopwatch, tracks.Count);
            }
            catch
            {
                await db.Ado.RollbackTranAsync();
                throw;
            }
        }

        return new PlaylistDownloadQueueResult(tracks.Count, matchedCount, queueItems.Count);
    }

    /// <summary>
    /// 后台补齐单轮：先结算「下载中」的行（已发布 → 转正；失败终态 → 标记），
    /// 再按创建时间最老优先取一小批 status=pending 的行，逐条搜索音源并建下载任务。
    /// </summary>
    /// <param name="batchSize">本轮最多处理的 pending 行数。</param>
    /// <param name="timeBudget">本轮时间预算，超出即收尾（未处理的行下一轮继续）。</param>
    /// <param name="cancellationToken">宿主停止信号。</param>
    public async Task<PlaylistBackfillOutcome> BackfillPendingAsync(
        int batchSize, TimeSpan timeBudget, CancellationToken cancellationToken)
    {
        // ===== 1) 结算：把已下载完成/失败终态的 pending 行推进到下一状态 =====
        // 含 needs_review：这些行等的是管理员发布，发布成功后下一轮结算即可自动转正。
        // 含 failed / rejected：行被标记失败后，其导入条目仍可能被人工发布（例如先拒绝后重新发布），
        // 若不再结算就会永久卡住、曲目永远进不了歌单。
        var settlePlaylistIds = await db.Queryable<UserPlaylistPendingTrack>()
            .Where(item => item.Status == PendingStatuses.Downloading
                || item.Status == PendingStatuses.NeedsReview
                || item.Status == PendingStatuses.Failed
                || item.Status == PendingStatuses.Rejected)
            .Select(item => item.PlaylistId)
            .Distinct()
            .Take(50)
            .ToListAsync(cancellationToken);
        var settled = 0;
        foreach (var playlistId in settlePlaylistIds)
        {
            try
            {
                await ResolvePendingAsync(playlistId, cancellationToken);
                settled++;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // 单个歌单结算失败不影响其余歌单与后续补齐。
            }
        }

        // ===== 2) 补齐：最老优先取批，逐条建下载任务 =====
        var staleBefore = DateTime.UtcNow - PlaylistSearchLease;
        var ids = await db.Queryable<UserPlaylistPendingTrack>()
            .Where(item => (item.Status == PendingStatuses.Pending || item.Status == PendingStatuses.StorageUnavailable)
                && (item.SearchAttemptId == null || item.UpdatedAtUtc < staleBefore))
            .OrderBy(item => item.UpdatedAtUtc).OrderBy(item => item.Id)
            .Take(Math.Clamp(batchSize, 1, 100)).Select(item => item.Id).ToListAsync(cancellationToken);
        if (ids.Count == 0) return new(settled, 0, 0, 0);
        var attemptId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        await db.Updateable<UserPlaylistPendingTrack>()
            .SetColumns(item => item.SearchAttemptId == (Guid?)attemptId)
            .SetColumns(item => item.UpdatedAtUtc == now)
            .Where(item => ids.Contains(item.Id)
                && (item.Status == PendingStatuses.Pending || item.Status == PendingStatuses.StorageUnavailable)
                && (item.SearchAttemptId == null || item.UpdatedAtUtc < staleBefore))
            .ExecuteCommandAsync(cancellationToken);
        try
        {
            var rows = await db.Queryable<UserPlaylistPendingTrack>()
                .Where(item => ids.Contains(item.Id) && item.SearchAttemptId == attemptId)
                .OrderBy(item => item.CreatedAtUtc).OrderBy(item => item.SortOrder)
                .ToListAsync(cancellationToken);
            var playlistIds = rows.Select(item => item.PlaylistId).Distinct().ToList();
            if (playlistIds.Count == 0) return new(settled, 0, 0, 0);
            var userByPlaylist = (await db.Queryable<UserPlaylist>()
                .Where(item => playlistIds.Contains(item.Id))
                .Select(item => new { item.Id, item.UserId })
                .ToListAsync(cancellationToken)).ToDictionary(item => item.Id, item => item.UserId);
            var stopwatch = Stopwatch.StartNew();
            var local = await LookupLocalCatalogAsync(rows.Select(ToSettlementTrack).ToArray(), null, cancellationToken);
            int processed = 0, queued = 0, noSource = 0;
            var promotions = new List<SettlementPromotion>();
            for (var i = 0; i < rows.Count; i++)
            {
                var pending = rows[i];
                if (!userByPlaylist.ContainsKey(pending.PlaylistId))
                {
                    await MarkPendingAsync(pending, PendingStatuses.Failed, cancellationToken);
                    processed++;
                }
                else if (local[i].PlayableTrackId is { } id)
                    promotions.Add(new(pending, id));
            }
            foreach (var group in promotions.GroupBy(item => item.Pending.PlaylistId))
                processed += await ApplySettlementPromotionsAsync(group.Key, group.ToList(), cancellationToken);
            for (var i = 0; i < rows.Count && stopwatch.Elapsed < timeBudget; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var pending = rows[i];
                if (!userByPlaylist.TryGetValue(pending.PlaylistId, out var userId)
                    || local[i].PlayableTrackId.HasValue) continue;
                processed++;
                if (local[i].StorageUnavailable || local[i].Ambiguous)
                {
                    pending.SearchDiagnosticsJson = LocalDiagnostic(local[i]);
                    pending.Status = local[i].Ambiguous ? PendingStatuses.NeedsReview : PendingStatuses.StorageUnavailable;
                }
                else
                {
                    if (DateTime.UtcNow - now >= PlaylistSearchLease) break;
                    await TryStartSilentDownloadAsync(pending, ToSettlementTrack(pending), userId,
                        cancellationToken, Math.Clamp(options.Value.BackfillSearchBudgetSeconds, 3, 300), false);
                }
                await SaveClaimedPendingSearchAsync(pending, attemptId, cancellationToken);
                if (pending.Status == PendingStatuses.Downloading) queued++;
                if (pending.Status == PendingStatuses.NoSource) noSource++;
                if (!local[i].StorageUnavailable && !local[i].Ambiguous)
                    await Task.Delay(BackfillThrottle, cancellationToken);
            }
            return new(settled, processed, queued, noSource);
        }
        finally
        {
            // Release unprocessed rows on cancellation or budget expiry. Crashed workers age out.
            await db.Updateable<UserPlaylistPendingTrack>()
                .SetColumns(item => item.SearchAttemptId == (Guid?)null)
                .Where(item => ids.Contains(item.Id) && item.SearchAttemptId == attemptId)
                .ExecuteCommandAsync(CancellationToken.None);
        }
    }

    /// <summary>后台处理独立加入下载队列的曲目，不创建或关联任何用户歌单。</summary>
    public async Task<(int Processed, int Queued, int NoSource)> ProcessDownloadQueueAsync(
        int batchSize, TimeSpan timeBudget, CancellationToken cancellationToken)
    {
        var staleBefore = DateTime.UtcNow - PlaylistSearchLease;
        var ids = await db.Queryable<PlaylistDownloadQueueItem>()
            .Where(item => (item.Status == PendingStatuses.Pending || item.Status == PendingStatuses.StorageUnavailable)
                && (item.SearchAttemptId == null || item.UpdatedAtUtc < staleBefore))
            .OrderBy(item => item.UpdatedAtUtc).OrderBy(item => item.Id)
            .Take(Math.Clamp(batchSize, 1, 100)).Select(item => item.Id).ToListAsync(cancellationToken);
        if (ids.Count == 0) return (0, 0, 0);
        var attemptId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        await db.Updateable<PlaylistDownloadQueueItem>()
            .SetColumns(item => item.SearchAttemptId == (Guid?)attemptId)
            .SetColumns(item => item.UpdatedAtUtc == now)
            .Where(item => ids.Contains(item.Id)
                && (item.Status == PendingStatuses.Pending || item.Status == PendingStatuses.StorageUnavailable)
                && (item.SearchAttemptId == null || item.UpdatedAtUtc < staleBefore))
            .ExecuteCommandAsync(cancellationToken);
        try
        {
            var rows = await db.Queryable<PlaylistDownloadQueueItem>()
                .Where(item => ids.Contains(item.Id) && item.SearchAttemptId == attemptId)
                .OrderBy(item => item.CreatedAtUtc).ToListAsync(cancellationToken);
            var stopwatch = Stopwatch.StartNew();
            var pendingRows = rows.Select(row => new UserPlaylistPendingTrack
            {
                Id = row.Id, SearchAttemptId = attemptId,
                Title = row.Title, ArtistsJson = row.ArtistsJson,
                AlbumTitle = row.AlbumTitle, DurationMs = row.DurationMs,
                SourcePlatform = row.SourcePlatform, SourceTrackId = row.SourceTrackId,
                SourceUrl = row.SourceUrl, Status = PendingStatuses.Pending
            }).ToArray();
            var local = await LookupLocalCatalogAsync(pendingRows.Select(ToSettlementTrack).ToArray(), null, cancellationToken);
            int processed = 0, queued = 0, noSource = 0;
            for (var i = 0; i < rows.Count && stopwatch.Elapsed < timeBudget; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var row = rows[i];
                var pending = pendingRows[i];
                processed++;
                if (local[i].PlayableTrackId.HasValue || local[i].StorageUnavailable || local[i].Ambiguous)
                {
                    pending.SearchDiagnosticsJson = LocalDiagnostic(local[i]);
                    pending.Status = local[i].PlayableTrackId.HasValue ? PendingStatuses.Reused
                        : local[i].Ambiguous ? PendingStatuses.NeedsReview : PendingStatuses.StorageUnavailable;
                }
                else
                {
                    if (DateTime.UtcNow - now >= PlaylistSearchLease) break;
                    await TryStartSilentDownloadAsync(pending, ToSettlementTrack(pending), row.UserId,
                        cancellationToken, Math.Clamp(options.Value.BackfillSearchBudgetSeconds, 3, 300), false);
                }
                await SaveClaimedQueueSearchAsync(row, pending, local[i].PlayableTrackId, attemptId, cancellationToken);
                if (pending.Status == PendingStatuses.Downloading) queued++;
                if (pending.Status == PendingStatuses.NoSource) noSource++;
                if (pending.Status is PendingStatuses.Downloading or PendingStatuses.NoSource)
                    await Task.Delay(BackfillThrottle, cancellationToken);
            }
            return (processed, queued, noSource);
        }
        finally
        {
            await db.Updateable<PlaylistDownloadQueueItem>()
                .SetColumns(item => item.SearchAttemptId == (Guid?)null)
                .Where(item => ids.Contains(item.Id) && item.SearchAttemptId == attemptId)
                .ExecuteCommandAsync(CancellationToken.None);
        }
    }

    private static string? LocalDiagnostic(LocalCatalogResult result) => SerializeDiagnostics(
        [new("local", result.PlayableTrackId.HasValue ? SearchOutcomes.Matched : SearchOutcomes.Skipped,
            result.PlayableTrackId.HasValue ? 1 : 0, result.StorageUnavailable ? "本地存储不可用，等待重试。"
            : result.Ambiguous ? "录音有多个候选，需核验。" : "已复用本地可播放音频。", result.Reason, "local")]);

    private async Task SaveClaimedPendingSearchAsync(
        UserPlaylistPendingTrack row, Guid attemptId, CancellationToken cancellationToken)
    {
        await db.Updateable<UserPlaylistPendingTrack>()
            .SetColumns(item => item.Status == row.Status)
            .SetColumns(item => item.DownloadTaskId == row.DownloadTaskId)
            .SetColumns(item => item.SearchDiagnosticsJson == row.SearchDiagnosticsJson)
            .SetColumns(item => item.SearchAttemptId == (Guid?)null)
            .SetColumns(item => item.UpdatedAtUtc == DateTime.UtcNow)
            .Where(item => item.Id == row.Id
                && (item.Status == PendingStatuses.Pending || item.Status == PendingStatuses.StorageUnavailable)
                && item.SearchAttemptId == attemptId)
            .ExecuteCommandAsync(cancellationToken);
    }

    private async Task SaveClaimedQueueSearchAsync(
        PlaylistDownloadQueueItem row, UserPlaylistPendingTrack result, Guid? reusedTrackId, Guid attemptId,
        CancellationToken cancellationToken)
    {
        await db.Updateable<PlaylistDownloadQueueItem>()
            .SetColumns(item => item.Status == result.Status)
            .SetColumns(item => item.ReusedTrackId == reusedTrackId)
            .SetColumns(item => item.DownloadTaskId == result.DownloadTaskId)
            .SetColumns(item => item.SearchDiagnosticsJson == result.SearchDiagnosticsJson)
            .SetColumns(item => item.SearchAttemptId == (Guid?)null)
            .SetColumns(item => item.UpdatedAtUtc == DateTime.UtcNow)
            .Where(item => item.Id == row.Id
                && (item.Status == PendingStatuses.Pending || item.Status == PendingStatuses.StorageUnavailable)
                && item.SearchAttemptId == attemptId)
            .ExecuteCommandAsync(cancellationToken);
    }

    /// <summary>
    /// 未匹配/无音源曲目列表（只读）：合并「独立加入下载队列」与「导入歌单待补齐」两条链路，
    /// 仅返回 no_source / failed 两类，不会创建任何下载任务。
    /// </summary>
    public async Task<UnmatchedTrackListDto> ListUnmatchedAsync(
        string? status, string? keyword, int page, int pageSize, CancellationToken cancellationToken)
    {
        var effectivePage = Math.Max(1, page);
        var effectivePageSize = Math.Clamp(pageSize, 1, 1000);
        var normalizedStatus = string.IsNullOrWhiteSpace(status) ? null : status.Trim().ToLowerInvariant();
        if (normalizedStatus is not null
            && normalizedStatus != PendingStatuses.NoSource
            && normalizedStatus != PendingStatuses.Failed)
            return new UnmatchedTrackListDto([], 0, effectivePage, effectivePageSize, 0, 0);

        // 计数不受关键词与分页影响，供前端标签页展示。
        var noSource = await db.Queryable<PlaylistDownloadQueueItem>()
                .Where(item => item.Status == PendingStatuses.NoSource).CountAsync(cancellationToken)
            + await db.Queryable<UserPlaylistPendingTrack>()
                .Where(item => item.Status == PendingStatuses.NoSource).CountAsync(cancellationToken);
        var taskFailed = await db.Queryable<PlaylistDownloadQueueItem>()
                .Where(item => item.Status == PendingStatuses.Failed).CountAsync(cancellationToken)
            + await db.Queryable<UserPlaylistPendingTrack>()
                .Where(item => item.Status == PendingStatuses.Failed).CountAsync(cancellationToken);

        var queueQuery = db.Queryable<PlaylistDownloadQueueItem>()
            .Where(item => item.Status == PendingStatuses.NoSource || item.Status == PendingStatuses.Failed);
        var pendingQuery = db.Queryable<UserPlaylistPendingTrack>()
            .Where(item => item.Status == PendingStatuses.NoSource || item.Status == PendingStatuses.Failed);
        if (normalizedStatus is not null)
        {
            queueQuery = queueQuery.Where(item => item.Status == normalizedStatus);
            pendingQuery = pendingQuery.Where(item => item.Status == normalizedStatus);
        }
        if (!string.IsNullOrWhiteSpace(keyword))
        {
            var term = keyword.Trim();
            queueQuery = queueQuery.Where(item => item.Title.Contains(term)
                || item.ArtistsJson.Contains(term)
                || (item.AlbumTitle != null && item.AlbumTitle.Contains(term)));
            pendingQuery = pendingQuery.Where(item => item.Title.Contains(term)
                || item.ArtistsJson.Contains(term)
                || (item.AlbumTitle != null && item.AlbumTitle.Contains(term)));
        }

        // Project both sources to the same SQL shape; UNION ALL preserves separate
        // occurrences, including the same id in the two source tables.
        var rowsQuery = db.UnionAll(
            queueQuery.Select(item => new
            {
                item.Id,
                Origin = "queue",
                item.Title,
                item.ArtistsJson,
                item.AlbumTitle,
                item.SourcePlatform,
                // Not a playlist row. Use a typed UUID marker rather than an
                // untyped NULL parameter in PostgreSQL's UNION type resolution.
                PlaylistId = Guid.Empty,
                item.Status,
                item.SearchDiagnosticsJson,
                item.CreatedAtUtc
            }),
            pendingQuery.Select(item => new
            {
                item.Id,
                Origin = "playlist",
                item.Title,
                item.ArtistsJson,
                item.AlbumTitle,
                item.SourcePlatform,
                item.PlaylistId,
                item.Status,
                item.SearchDiagnosticsJson,
                item.CreatedAtUtc
            }));

        var total = await rowsQuery.Clone().CountAsync(cancellationToken);
        // Page is an int supplied by the caller, so compute the offset before
        // narrowing it. An out-of-range page must not wrap back to early rows.
        var offset = ((long)effectivePage - 1) * effectivePageSize;
        if (offset >= total)
            return new UnmatchedTrackListDto([], total, effectivePage, effectivePageSize, noSource, taskFailed);

        var rows = await rowsQuery
            .OrderBy(item => item.CreatedAtUtc, OrderByType.Desc)
            .OrderBy(item => item.Id)
            .OrderBy(item => item.Origin)
            .Skip(checked((int)offset))
            .Take(effectivePageSize)
            .ToListAsync(cancellationToken);

        // Fetch names only for playlists represented on this page.
        var playlistIds = rows.Where(item => item.Origin == "playlist")
            .Select(item => item.PlaylistId).Distinct().ToList();
        var playlistNames = playlistIds.Count == 0
            ? new Dictionary<Guid, string>()
            : (await db.Queryable<UserPlaylist>()
                .Where(playlist => playlistIds.Contains(playlist.Id))
                .Select(playlist => new { playlist.Id, playlist.Name })
                .ToListAsync(cancellationToken))
                .ToDictionary(item => item.Id, item => item.Name);

        // Decode artists/diagnostics only after the database has selected the page.
        var pageItems = rows.Select(item => new UnmatchedTrackDto(
            item.Id, item.Origin, item.Title, DeserializeArtists(item.ArtistsJson), item.AlbumTitle,
            item.SourcePlatform, item.Origin == "playlist" ? playlistNames.GetValueOrDefault(item.PlaylistId) : null,
            item.Status, BuildUnmatchedReason(item.Status, item.SearchDiagnosticsJson), item.CreatedAtUtc)).ToList();
        return new UnmatchedTrackListDto(pageItems, total, effectivePage, effectivePageSize, noSource, taskFailed);
    }

    /// <summary>未匹配原因摘要：基于落库的逐源诊断生成中文说明；无诊断（历史数据）时给出保守提示。</summary>
    private static string BuildUnmatchedReason(string status, string? diagnosticsJson)
    {
        if (status == PendingStatuses.Failed)
            return "下载或导入处理失败；请查看关联下载任务和导入条目的错误，处理失败不代表人工审核拒绝";

        var diagnostics = DeserializeDiagnostics(diagnosticsJson);
        if (diagnostics.Count == 0)
            return "历史数据未记录搜索诊断；可能为音源无匹配或搜索超时";

        if (diagnostics.All(item => item.Outcome == SearchOutcomes.Skipped))
            return "曲名或艺人为空，未发起音源搜索";

        var labels = diagnostics.Select(item => ProviderDisplayName(item.Provider)).Distinct().ToList();
        var noMatch = diagnostics
            .Where(item => item.Outcome == SearchOutcomes.NoMatch)
            .Select(item => ProviderDisplayName(item.Provider))
            .ToList();
        var unavailable = diagnostics
            .Where(item => item.Outcome == SearchOutcomes.Unavailable)
            .Select(item => ProviderDisplayName(item.Provider))
            .ToList();
        var timeouts = diagnostics.Where(item => item.Outcome == SearchOutcomes.Timeout).ToList();
        var errors = diagnostics.Where(item => item.Outcome == SearchOutcomes.Error).ToList();

        var parts = new List<string>
        {
            noMatch.Count > 0
                ? $"未匹配到标题+艺人完全一致的音源（已搜索：{string.Join("、", labels)}），未创建下载任务"
                : $"未找到可用的音源（已搜索：{string.Join("、", labels)}），未创建下载任务"
        };
        if (unavailable.Count > 0)
            parts.Add($"{string.Join("、", unavailable)} 命中但预判不可下载");
        foreach (var timeout in timeouts)
            parts.Add($"{ProviderDisplayName(timeout.Provider)} {timeout.Message ?? "搜索超时"}");
        foreach (var error in errors)
            parts.Add($"{ProviderDisplayName(error.Provider)} 搜索异常：{error.Message ?? "未知错误"}");
        return string.Join("；", parts);
    }

    /// <summary>音源标识 → 中文简称（用于诊断文案）。</summary>
    private static string ProviderDisplayName(string provider) => provider.Trim().ToLowerInvariant() switch
    {
        "netease" => "网易云",
        "kuwo" => "酷我",
        "kugou" => "酷狗",
        "migu" => "咪咕",
        "audius" => "Audius",
        "jamendo" => "Jamendo",
        "ytmusic" => "YouTube Music",
        _ => provider
    };

    /// <summary>按 URL 选择解析器并解析；不支持的平台抛中文友好错误。返回平台标识与解析结果。</summary>
    private async Task<(string Platform, ParsedPlaylist Playlist)> ParseAsync(string url, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(url))
            throw new PlaylistParseException("请粘贴歌单链接。");
        var parser = parsers.FirstOrDefault(candidate => candidate.CanHandle(url));
        if (parser is null)
            throw new PlaylistParseException("暂不支持该平台歌单，当前支持：网易云音乐、QQ 音乐、酷我音乐、酷狗音乐、汽水音乐、YouTube Music。");
        try
        {
            return (parser.Platform, await parser.ParseAsync(url.Trim(), cancellationToken));
        }
        catch (HttpRequestException exception)
        {
            throw new PlaylistParseException($"歌单解析失败（平台接口访问异常），请稍后重试。{exception.StatusCode}");
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new PlaylistParseException("歌单解析失败（平台接口响应超时），请稍后重试。");
        }
    }

    private Task<CreateSourceDownloadTasksResult> CreatePlaylistTasksAsync(
        CreateSourceDownloadTasksRequest request, Guid userId, UserPlaylistPendingTrack pending, CancellationToken token)
    {
        var claim = new PlaylistSearchClaim(pending.Id, pending.SearchAttemptId!.Value,
            pending.PlaylistId == Guid.Empty, pending.SourcePlatform, pending.SourceTrackId);
        return sourceDownloadService.CreateTasksCoreAsync(request, userId, claim, token);
    }

    /// <summary>
    /// 静默下载：候选必须匹配标题 + 艺人；有歌单专辑时优先要求专辑也匹配，
    /// 全部音源都没有专辑命中后才允许回退到标题 + 艺人。无命中直接标记 no_source，不建任务。
    /// </summary>
    private async Task TryStartSilentDownloadAsync(
        UserPlaylistPendingTrack pending, ParsedPlaylistTrack track, Guid userId, CancellationToken cancellationToken,
        int? searchBudgetSeconds = null, bool precheckDownloadable = true)
    {
        try
        {
            // 酷狗歌单：解析结果自带曲目 hash，直接建酷狗下载任务；酷狗不可用则回落全平台搜索。
            if (string.Equals(pending.SourcePlatform, "kugou", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(track.SourceTrackId)
                && await TryCreateDirectTaskAsync(pending, track, userId, cancellationToken, searchBudgetSeconds, precheckDownloadable))
                return;

            // 多音源搜索：并行搜所有启用 provider，单源超时不拖垮整体。
            var (candidates, diagnostics) = await SearchAllProvidersAsync(
                track, cancellationToken, searchBudgetSeconds, precheckDownloadable);
            if (candidates.Count == 0)
            {
                // 曲名带版本尾缀（"阿刁 - Live"）时，平台搜索结果可能因关键词过长而漏掉目标版本；
                // 用主标题（去括号说明与「- Live」尾缀）重搜一次，命中结果仍按原曲名/时长做匹配。
                var queryTitle = BuildQueryTitle(track.Title);
                if (queryTitle.Length > 0 && !string.Equals(queryTitle, track.Title.Trim(), StringComparison.Ordinal))
                {
                    var (retryCandidates, retryDiagnostics) = await SearchAllProvidersAsync(
                        track, cancellationToken, searchBudgetSeconds, precheckDownloadable, queryTitle);
                    candidates = retryCandidates;
                    diagnostics = diagnostics.Concat(retryDiagnostics).ToList();
                    logger.LogInformation(
                        "Retried source search for {Title} by {Artists} with core title {CoreTitle}: {Count} candidates.",
                        track.Title, string.Join("/", track.Artists), queryTitle, candidates.Count);
                }
            }
            var original = await GetNeteaseOriginalCandidateAsync(
                pending, track, searchBudgetSeconds, precheckDownloadable, cancellationToken);
            if (original is not null)
            {
                candidates.RemoveAll(candidate =>
                    string.Equals(candidate.Provider, original.Provider, StringComparison.OrdinalIgnoreCase)
                    && candidate.ProviderTrackId == original.ProviderTrackId);
                candidates.Insert(0, original);
                diagnostics.Insert(0, new ProviderSearchDiagnostic(
                    original.Provider, SearchOutcomes.Matched, 1, "歌单原曲 ID 已通过详情身份校验"));
            }
            pending.SearchDiagnosticsJson = SerializeDiagnostics(diagnostics);
            if (candidates.Count == 0)
            {
                pending.Status = PendingStatuses.NoSource;
                logger.LogWarning(
                    "Playlist track {Title} by {Artists} (album {Album}) had no exact artist/title match after album-first fallback; no download task was created. Diagnostics: {Diagnostics}",
                    track.Title, string.Join("/", track.Artists), track.AlbumTitle, pending.SearchDiagnosticsJson);
                return;
            }

            // 已验证的原曲 ID 优先；其余候选按音质排序。
            var sorted = candidates
                .OrderBy(c => ReferenceEquals(c, original) ? 0 : 1)
                .ThenBy(c => SourceQualities.Rank(c.Quality))
                .ToList();

            // 取首选候选的主信息用于元数据快照。
            var primary = sorted[0];
            var metadata = new Dictionary<string, SourceSearchItemDto>
            {
                [primary.ProviderTrackId] = new SourceSearchItemDto(
                    primary.Provider, primary.ProviderTrackId, primary.Title, primary.Artists, primary.AlbumTitle,
                    primary.DurationMs, primary.Genres, primary.CoverUrl, primary.SourcePageUrl, primary.License,
                    primary.Quality, primary.IsLosslessAvailable, primary.ReleaseYear)
            };

            // 多候选换源模式：所有候选序列化进 CandidateProvidersJson，
            // 下载阶段 SourceDownloadJob 自动串行换源（第一源失败 → 换第二源 → ... → 全部失败标注原因）。
            var request = new CreateSourceDownloadTasksRequest
            {
                Provider = primary.Provider,
                ProviderTrackIds = [primary.ProviderTrackId],
                Metadata = metadata,
                ExpectedTrack = new SourceExpectedTrackDto(track.Title, track.Artists, track.AlbumTitle, track.DurationMs),
                Candidates = sorted.Select(c => new SourceSearchItemDto(
                    c.Provider, c.ProviderTrackId, c.Title, c.Artists, c.AlbumTitle,
                    c.DurationMs, c.Genres, c.CoverUrl, c.SourcePageUrl, c.License,
                    c.Quality, c.IsLosslessAvailable, c.ReleaseYear)).ToList()
            };
            var created = await CreatePlaylistTasksAsync(request, userId, pending, cancellationToken);
            var taskRow = created.Created.Count > 0 ? created.Created[0] : null;
            taskRow ??= await db.Queryable<ExternalDownloadTask>().FirstAsync(
                    candidate => candidate.SourceProvider == primary.Provider && candidate.ProviderTrackId == primary.ProviderTrackId,
                    cancellationToken);
            if (taskRow is not null)
            {
                pending.DownloadTaskId = taskRow.Id;
                pending.Status = PendingStatuses.Downloading;
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // 静默下载是增强路径：任何单条失败都不阻塞导入，保持 pending 状态等待后续人工/重试。
            if (pending.Status == PendingStatuses.Downloading)
                return;
            pending.Status = PendingStatuses.Pending;
        }
    }

    private async Task<SourceSearchResult?> GetNeteaseOriginalCandidateAsync(
        UserPlaylistPendingTrack pending, ParsedPlaylistTrack track,
        int? searchBudgetSeconds, bool precheckDownloadable, CancellationToken cancellationToken)
    {
        if (!string.Equals(pending.SourcePlatform, "netease", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(track.SourceTrackId)
            || string.IsNullOrWhiteSpace(track.Title)
            || !track.Artists.Any(artist => !string.IsNullOrWhiteSpace(artist))
            || !sourceDownloadService.IsDownloadAvailable("netease")
            || !searchAggregator.Providers.Any(descriptor =>
                string.Equals(descriptor.ProviderName, "netease", StringComparison.OrdinalIgnoreCase)
                && descriptor.ConfigEnabled && descriptor.DownloadEnabled
                && descriptor.Declares(ShineMusic.Service.SourceProviders.Abstractions.ProviderCapability.Resolve)))
            return null;

        var provider = providers.FirstOrDefault(candidate =>
            string.Equals(candidate.Provider, "netease", StringComparison.OrdinalIgnoreCase) && candidate.IsEnabled);
        if (provider is null && providerAccess is null)
            return null;

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(searchBudgetSeconds ?? options.Value.SearchBudgetSeconds, 3, 30)));
        try
        {
            var detail = providerAccess is not null
                ? await providerAccess.GetMetadataForIdentityAsync("netease", track.SourceTrackId,
                    new TrackIdentity(track.Title, track.Artists, track.DurationMs, track.AlbumTitle), budget.Token)
                : await provider!.GetTrackAsync(track.SourceTrackId, budget.Token).WaitAsync(budget.Token);
            if (detail is not null)
                detail = searchAggregator.RouteDownloadCandidates(detail).FirstOrDefault(candidate =>
                    string.Equals(candidate.Provider, "netease", StringComparison.OrdinalIgnoreCase));
            if (detail is null
                || detail.ProviderTrackId != track.SourceTrackId
                || EvaluateDownloadCandidate(track, detail).Verdict != IdentityVerdict.Matched)
                return null;

            // 按需取链源在任务真正下载时才访问解析端点，歌单匹配保留搜索/详情的能力快照。
            if (provider is IQualityLadderProvider ladder && provider is not ILazySourceDownloadProvider)
            {
                var qualities = await ladder.ResolveDownloadCandidatesAsync(detail.ProviderTrackId, budget.Token).WaitAsync(budget.Token);
                if (qualities.Count > 0)
                    detail = detail with
                    {
                        Quality = qualities[0].Quality,
                        IsLosslessAvailable = qualities.Any(quality => quality.IsLossless)
                    };
            }
            if (precheckDownloadable && provider is not null
                && !await provider.CanDownloadAsync(detail.ProviderTrackId, budget.Token).WaitAsync(budget.Token))
                return null;
            return detail;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "Playlist original track lookup failed for netease track {TrackId}.", track.SourceTrackId);
            return null;
        }
    }

    /// <summary>
    /// 并行搜索所有启用音源；全局优先保留标题 + 艺人 + 专辑精确匹配，
    /// 只有一个专辑候选都没有时才回退到标题 + 艺人。之后再按时长、音质选候选。
    /// 支持音质阶梯的源先解析实际最高档，再用 CanDownloadAsync 过滤不可下载候选。
    /// </summary>
    private async Task<(List<SourceSearchResult> Candidates, List<ProviderSearchDiagnostic> Diagnostics)> SearchAllProvidersAsync(
        ParsedPlaylistTrack track, CancellationToken cancellationToken,
        int? budgetSecondsOverride = null, bool precheckDownloadable = true, string? queryTitleOverride = null)
    {
        if (string.IsNullOrWhiteSpace(track.Title)
            || !track.Artists.Any(artist => !string.IsNullOrWhiteSpace(artist)))
        {
            return ([], [new ProviderSearchDiagnostic("all", SearchOutcomes.Skipped, 0, "曲名或艺人为空，未发起搜索")]);
        }

        var primaryArtist = track.Artists.First(artist => !string.IsNullOrWhiteSpace(artist));
        // Search may shorten a decorated title, but every candidate must retain the original
        // identity and version as its comparison target.
        var query = $"{queryTitleOverride ?? track.Title} {primaryArtist}";
        // Phase 2：源清单以 V2 Registry 为准，并行扇出 / 总预算 / 单源超时 / 异常收敛统一由聚合器承担。
        // 注意：budgetSecondsOverride 现在只作用于下面的音质阶梯与可下载性预判，
        // 搜索阶段的预算改由 SourceDownload:ProviderFramework:Search 统一控制（裁决④）。
        var budgetSeconds = Math.Clamp(budgetSecondsOverride ?? options.Value.SearchBudgetSeconds, 3, 300);
        var aggregated = await searchAggregator.SearchAsync(
            query, maxResultsPerProvider: 10, cancellationToken: cancellationToken);
        // 搜索源可以只提供信息；补齐队列只使用明确配置下载能力的源。
        var providerResults = aggregated.Outcomes.SelectMany(outcome =>
            searchAggregator.GetDownloadProviders(outcome.ProviderName).Select(download => new ProviderSearchOutcome(
                download.ProviderName,
                outcome.Results.Select(result => result with { Provider = download.ProviderName }).ToArray(),
                outcome.ErrorCode, outcome.ErrorMessage, searchAggregator.FindLegacyProvider(download.ProviderName))))
            .ToArray();

        // 逐源诊断（只记录，不改变候选筛选）：超时/异常源以往被悄悄丢弃，这里显式落库。
        var songAndArtistMatches = providerResults
            .SelectMany(search => search.Results
                .Where(result => MatchesSongAndArtist(track, result))
                .Select(result => (Provider: search.Legacy, Result: result)))
            .ToList();
        var normalizedAlbum = NormalizeLoose(track.AlbumTitle);
        List<(IMusicSourceProvider? Provider, SourceSearchResult Result)> albumMatches = normalizedAlbum.Length == 0
            ? []
            : songAndArtistMatches
                .Where(candidate => NormalizeLoose(candidate.Result.AlbumTitle) == normalizedAlbum)
                .ToList();
        var fallbackMatches = new List<(IMusicSourceProvider? Provider, SourceSearchResult Result)>();
        var selectedMatches = albumMatches.Count > 0 ? albumMatches : songAndArtistMatches;
        if (selectedMatches.Count == 0)
        {
            // 跨语言曲名兜底（如汽水 "BBIBBI" vs 网易云/酷狗原韩文 "삐삐"）：曲名对不上时，
            // 用「艺人 + 专辑 + 时长（±5 秒）」三元组确认同一曲目；三者必须同时命中，避免同名混淆。
            fallbackMatches = FindAlbumArtistDurationMatches(track, providerResults);
            if (fallbackMatches.Count == 0)
            {
                // 平台常给曲名加后缀（"背对背拥抱 (电视剧《爱情睡醒了》插曲)"、"阿刁 (歌手2018)"），
                // 标题全等会漏配；再以「标题包含 + 艺人 + 时长（±5 秒）」兜底，时长约束用于区分 Live/伴奏等版本。
                fallbackMatches = FindContainedTitleMatches(track, providerResults);
            }
            if (fallbackMatches.Count == 0)
            {
                // 版本标记差异（"阿刁 - Live" vs "阿刁 (歌手2018)"）：剥离括号说明与「- Live」等尾缀后比较主标题。
                fallbackMatches = FindCoreTitleMatches(track, providerResults);
            }
            selectedMatches = fallbackMatches;
            if (fallbackMatches.Count > 0)
            {
                logger.LogInformation(
                    "Matched {Title} by {Artist} via album/title fallback ({Count} candidates).",
                    track.Title, primaryArtist, fallbackMatches.Count);
            }
        }

        var diagnostics = providerResults.Select(outcome =>
        {
            if (outcome.ErrorCode is not null)
            {
                var failedOutcome = outcome.ErrorCode is ProviderOrchestrator.ErrorProviderTimeout
                    or ProviderOrchestrator.ErrorBudgetExhausted
                    ? SearchOutcomes.Timeout
                    : SearchOutcomes.Error;
                return new ProviderSearchDiagnostic(
                    outcome.ProviderName, failedOutcome, 0,
                    outcome.ErrorMessage ?? (failedOutcome == SearchOutcomes.Timeout
                        ? $"搜索超时（>{budgetSeconds} 秒）"
                        : "搜索失败"));
            }
            if (!sourceDownloadService.IsDownloadAvailable(outcome.ProviderName))
                return new ProviderSearchDiagnostic(outcome.ProviderName, SearchOutcomes.Unavailable,
                    outcome.Results.Count, "音源未接入已启用的文件下载流水线，未进入候选",
                    "download_provider_unavailable", "candidate_filter");
            var matchedCount = outcome.Results.Count(result =>
                MatchesSongAndArtist(track, result)
                || fallbackMatches.Any(match => ReferenceEquals(match.Result, result)));
            return matchedCount > 0
                ? new ProviderSearchDiagnostic(outcome.ProviderName, SearchOutcomes.Matched, matchedCount, null)
                : new ProviderSearchDiagnostic(
                    outcome.ProviderName,
                    SearchOutcomes.NoMatch,
                    outcome.Results.Count,
                    outcome.Results.Count == 0 ? "未返回搜索结果" : $"返回 {outcome.Results.Count} 条结果，均未通过标题+艺人匹配");
        }).ToList();

        if (selectedMatches.Count == 0)
        {
            logger.LogWarning(
                "No source candidate matched artist {Artist} and title {Title}; album was {Album}.",
                primaryArtist, track.Title, track.AlbumTitle);
            return ([], diagnostics);
        }
        if (normalizedAlbum.Length > 0 && albumMatches.Count == 0)
        {
            logger.LogInformation(
                "No source candidate matched album {Album} for {Title} by {Artist}; falling back to exact artist/title matches.",
                track.AlbumTitle, track.Title, primaryArtist);
        }

        // Use the very same bidirectional identity policy as task creation. A search hit is not
        // a download candidate if its album, recording version or duration remains ambiguous.
        var bestByProvider = selectedMatches
            .Where(candidate => sourceDownloadService.IsDownloadAvailable(candidate.Result.Provider))
            .Where(candidate => EvaluateDownloadCandidate(track, candidate.Result).Verdict == IdentityVerdict.Matched)
            .GroupBy(candidate => candidate.Result.Provider, StringComparer.OrdinalIgnoreCase)
            .Select(group => (
                Provider: searchAggregator.FindLegacyProvider(group.Key),
                Result: PickBestCandidate(group.Select(candidate => candidate.Result), track)!))
            .ToList();

        var precheckRejected = new System.Collections.Concurrent.ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        var candidateTasks = bestByProvider.Select(async selection =>
        {
            var provider = selection.Provider;
            var best = selection.Result;
            // 纯 V2 provider 没有 legacy 实例；只用于诊断展示，不参与可下载性预判。
            var providerName = provider?.Provider ?? best.Provider;
            using var budgetCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            budgetCts.CancelAfter(TimeSpan.FromSeconds(budgetSeconds));

            // Search metadata cannot know whether a Kuwo track has an actual FLAC URL.
            // Resolve its quality ladder before cross-provider sorting; keep the conservative
            // search quality if this optional enrichment times out or fails.
            if (provider is IQualityLadderProvider ladder && provider is not ILazySourceDownloadProvider)
            {
                try
                {
                    var qualityCandidates = await ladder.ResolveDownloadCandidatesAsync(best.ProviderTrackId, budgetCts.Token);
                    if (qualityCandidates.Count > 0)
                    {
                        best = best with
                        {
                            Quality = qualityCandidates[0].Quality,
                            IsLosslessAvailable = qualityCandidates.Any(quality => quality.IsLossless)
                        };
                    }
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    logger.LogWarning(
                        "Playlist backfill quality lookup timed out for provider {Provider}, track {TrackId}; using search quality {Quality}.",
                        providerName, best.ProviderTrackId, best.Quality);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    logger.LogWarning(exception,
                        "Playlist backfill quality lookup failed for provider {Provider}, track {TrackId}; using search quality {Quality}.",
                        providerName, best.ProviderTrackId, best.Quality);
                }
            }

            // 批量补齐模式跳过可下载预判：预判会再消耗一份预算，且下载阶段的换源机制已能兜底，
            // 对「几百首排队」的批量场景性价比太低（单首耗时直接翻倍）。
            if (!precheckDownloadable)
                return best;
            // 纯 V2 provider 没有 legacy 可预判：沿用「预判失败保守保留」的既有策略。
            if (provider is null)
                return best;

            // 轻量预判可下载性：不可下载的候选直接过滤（不浪费换源配额）。
            using var checkCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            checkCts.CancelAfter(TimeSpan.FromSeconds(budgetSeconds));
            try
            {
                var canDownload = await provider.CanDownloadAsync(best.ProviderTrackId, checkCts.Token);
                if (!canDownload) precheckRejected.TryAdd(providerName, 0);
                return canDownload ? best : null;
            }
            catch
            {
                return best; // 预判失败时保守保留
            }
        });
        var selected = (await Task.WhenAll(candidateTasks))
            .Where(result => result is not null)
            .Select(result => result!)
            .ToList();

        // Only an actual negative download precheck is unavailable. Identity/album filtering
        // must never claim that a platform was contacted and declared the song undownloadable.
        var keptProviders = selected.Select(item => item.Provider).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var finalDiagnostics = diagnostics
            .Select(diagnostic =>
            {
                if (diagnostic.Outcome != SearchOutcomes.Matched || keptProviders.Contains(diagnostic.Provider))
                    return diagnostic;
                if (precheckRejected.ContainsKey(diagnostic.Provider))
                    return diagnostic with { Outcome = SearchOutcomes.Unavailable,
                        Message = "可下载性预判明确返回不可下载，未进入候选", ReasonCode = "download_precheck_rejected", Stage = "download_precheck" };
                var rejected = providerResults.Where(outcome => string.Equals(outcome.ProviderName, diagnostic.Provider, StringComparison.OrdinalIgnoreCase))
                    .SelectMany(outcome => outcome.Results).Where(result => MatchesSongAndArtist(track, result)
                        || selectedMatches.Any(match => ReferenceEquals(match.Result, result)))
                    .Select(result => EvaluateDownloadCandidate(track, result))
                    .FirstOrDefault(decision => decision.Verdict != IdentityVerdict.Matched);
                return diagnostic with { Outcome = SearchOutcomes.NoMatch,
                    Message = rejected is null ? "搜索命中未被候选选择策略保留" : $"候选未通过严格身份校验（{rejected.ReasonCode}）",
                    ReasonCode = rejected?.ReasonCode ?? "candidate_not_selected", Stage = "identity_filter" };
            })
            .ToList();
        return (selected, finalDiagnostics);
    }

    internal static IdentityDecision EvaluateDownloadCandidate(ParsedPlaylistTrack track, SourceSearchResult candidate) =>
        SourceDownloadService.EvaluateFallback(new TrackIdentity(track.Title, track.Artists, track.DurationMs, track.AlbumTitle),
            new SourceSearchItemDto(candidate.Provider, candidate.ProviderTrackId, candidate.Title, candidate.Artists,
                candidate.AlbumTitle, candidate.DurationMs, candidate.Genres, candidate.CoverUrl, candidate.SourcePageUrl,
                candidate.License, candidate.Quality, candidate.IsLosslessAvailable, candidate.ReleaseYear));

    /// <summary>序列化搜索诊断；无诊断时返回 null（历史数据无该字段）。</summary>
    private static string? SerializeDiagnostics(IReadOnlyList<ProviderSearchDiagnostic> diagnostics)
        => diagnostics.Count == 0 ? null : JsonSerializer.Serialize(diagnostics, DiagnosticsJsonOptions);

    /// <summary>反序列化搜索诊断；缺失或格式异常时返回空列表。</summary>
    private static List<ProviderSearchDiagnostic> DeserializeDiagnostics(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try { return JsonSerializer.Deserialize<List<ProviderSearchDiagnostic>>(json, DiagnosticsJsonOptions) ?? []; }
        catch (JsonException) { return []; }
    }

    /// <summary>
    /// 酷狗直连建任务：用解析出的 hash 直接创建酷狗下载任务（元数据取自解析结果），
    /// 同时搜索其他启用音源作为换源候选——酷狗失败时自动按音质排序逐个尝试其他源。
    /// 成功返回 true；酷狗不可用/建任务失败返回 false 以回落全平台搜索。
    /// </summary>
    private async Task<bool> TryCreateDirectTaskAsync(
        UserPlaylistPendingTrack pending, ParsedPlaylistTrack track, Guid userId, CancellationToken cancellationToken,
        int? searchBudgetSeconds = null, bool precheckDownloadable = true)
    {
        var kugou = providers.FirstOrDefault(candidate => candidate.Provider == "kugou");
        if (kugou is null || !kugou.IsEnabled || !searchAggregator.Providers.Any(descriptor =>
                descriptor.ProviderName == "kugou" && descriptor.ConfigEnabled && descriptor.DownloadEnabled
                && descriptor.Declares(ShineMusic.Service.SourceProviders.Abstractions.ProviderCapability.Resolve)))
            return false;

        // 酷狗直连候选（hash 已知，零搜索错配）。
        var kugouCandidate = new SourceSearchItemDto(
            kugou.Provider, track.SourceTrackId!, track.Title, track.Artists, track.AlbumTitle,
            track.DurationMs, [], null, track.SourceUrl, null,
            SourceQualities.Standard, false);

        // 并行搜索其他启用音源，作为酷狗失败时的换源候选。
        var (otherCandidates, diagnostics) = await SearchAllProvidersAsync(track, cancellationToken, searchBudgetSeconds, precheckDownloadable);
        var allCandidates = new List<SourceSearchItemDto>();
        if (MatchesSongAndArtist(track, kugouCandidate))
        {
            allCandidates.Add(kugouCandidate);
            // 歌单直连的酷狗候选没有经过搜索阶段，补一条诊断说明它为何在候选里。
            diagnostics.Insert(0, new ProviderSearchDiagnostic(
                kugou.Provider, SearchOutcomes.Matched, 1, "歌单直连（曲目 hash 命中，无需搜索）"));
        }
        // 去重（避免酷狗直连和搜索结果重复），按音质排序。
        allCandidates.AddRange(otherCandidates
            .Where(c => !string.Equals(c.Provider, kugou.Provider, StringComparison.OrdinalIgnoreCase)
                || c.ProviderTrackId != track.SourceTrackId)
            .Select(c => new SourceSearchItemDto(
                c.Provider, c.ProviderTrackId, c.Title, c.Artists, c.AlbumTitle,
                c.DurationMs, c.Genres, c.CoverUrl, c.SourcePageUrl, c.License,
                c.Quality, c.IsLosslessAvailable, c.ReleaseYear)));
        pending.SearchDiagnosticsJson = SerializeDiagnostics(diagnostics);
        var normalizedAlbum = NormalizeLoose(track.AlbumTitle);
        List<SourceSearchItemDto> albumMatches = normalizedAlbum.Length == 0
            ? []
            : allCandidates.Where(candidate => NormalizeLoose(candidate.AlbumTitle) == normalizedAlbum).ToList();
        if (albumMatches.Count > 0)
        {
            allCandidates = albumMatches;
        }
        else if (normalizedAlbum.Length > 0 && allCandidates.Count > 0)
        {
            logger.LogInformation(
                "No source candidate matched album {Album} for {Title}; using exact artist/title fallback.",
                track.AlbumTitle, track.Title);
        }
        if (allCandidates.Count == 0)
        {
            pending.Status = PendingStatuses.NoSource;
            logger.LogWarning(
                "Kugou playlist track {Title} by {Artists} (album {Album}) had no exact artist/title match; no download task was created.",
                track.Title, string.Join("/", track.Artists), track.AlbumTitle);
            return true;
        }

        var sorted = allCandidates
            .OrderBy(c => SourceQualities.Rank(c.Quality))
            .ToList();

        var primary = sorted[0];
        var metadata = new Dictionary<string, SourceSearchItemDto>
        {
            [primary.ProviderTrackId] = primary
        };

        var request = new CreateSourceDownloadTasksRequest
        {
            Provider = primary.Provider,
            ProviderTrackIds = [primary.ProviderTrackId],
            Metadata = metadata,
            ExpectedTrack = new SourceExpectedTrackDto(track.Title, track.Artists, track.AlbumTitle, track.DurationMs),
            Candidates = sorted
        };
        var created = await CreatePlaylistTasksAsync(request, userId, pending, cancellationToken);
        var taskRow = created.Created.Count > 0 ? created.Created[0] : null;
        taskRow ??= await db.Queryable<ExternalDownloadTask>().FirstAsync(
                candidate => candidate.SourceProvider == primary.Provider && candidate.ProviderTrackId == primary.ProviderTrackId,
                cancellationToken);
        if (taskRow is null)
            return false;
        pending.DownloadTaskId = taskRow.Id;
        pending.Status = PendingStatuses.Downloading;
        return true;
    }

    /// <summary>候选挑选：在已通过标题/艺人/专辑校验的结果中优先选时长差 3 秒内最接近者。</summary>
    private static SourceSearchResult? PickBestCandidate(IEnumerable<SourceSearchResult> results, ParsedPlaylistTrack track)
    {
        var candidates = results.ToList();
        if (candidates.Count == 0)
            return null;
        if (track.DurationMs is { } duration)
        {
            var withinWindow = candidates
                .Where(candidate => candidate.DurationMs.HasValue)
                .Select(candidate => (Candidate: candidate, Diff: Math.Abs(candidate.DurationMs!.Value - duration)))
                .Where(entry => entry.Diff < 3000)
                .OrderBy(entry => entry.Diff)
                .ToList();
            if (withinWindow.Count > 0)
                return withinWindow[0].Candidate;
        }
        return candidates[0];
    }

    /// <summary>
    /// 候选是否与歌单原曲身份一致：委托全仓唯一决策点 <see cref="TrackIdentityMatcher.Evaluate"/>。
    /// Rejected → 不进入候选；Matched / Ambiguous → 进入候选（Ambiguous 交下载后身份闸门与评分制最终判定）。
    /// 替代原先基于 <see cref="NormalizeLoose"/> 的私有标题全等 + 艺人集合命中逻辑。
    /// </summary>
    private static bool MatchesSongAndArtist(ParsedPlaylistTrack track, SourceSearchResult candidate)
        => !IsRejected(track.Title, track.Artists, track.DurationMs, candidate.Title, candidate.Artists, candidate.DurationMs);

    private static bool MatchesSongAndArtist(ParsedPlaylistTrack track, SourceSearchItemDto candidate)
        => !IsRejected(track.Title, track.Artists, track.DurationMs, candidate.Title, candidate.Artists, candidate.DurationMs);

    /// <summary>
    /// 候选是否与期望身份不一致（Rejected）。Ambiguous 不在此拒绝——搜索阶段宁可多召回，
    /// 交由发布时的六项元数据评分和独立交付契约做最终判定。
    /// </summary>
    private static bool IsRejected(
        string expectedTitle,
        IReadOnlyList<string> expectedArtists,
        int? expectedDurationMs,
        string candidateTitle,
        IReadOnlyList<string> candidateArtists,
        long? candidateDurationMs)
    {
        var expected = new TrackIdentity(expectedTitle, expectedArtists, expectedDurationMs);
        var candidate = new TrackIdentity(candidateTitle, candidateArtists, candidateDurationMs);
        return TrackIdentityMatcher.Evaluate(expected, candidate).Verdict == IdentityVerdict.Rejected;
    }

    /// <summary>
    /// 跨语言曲名兜底匹配：部分平台对同一首歌使用不同语言的曲名（汽水 "BBIBBI" vs 韩文原名 "삐삐"），
    /// 标题比较必然失败。此时用「艺人 + 专辑 + 时长（±5 秒）」三元组确认，三者必须同时命中。
    /// </summary>
    private static List<(IMusicSourceProvider? Provider, SourceSearchResult Result)> FindAlbumArtistDurationMatches(
        ParsedPlaylistTrack track,
        IReadOnlyList<ProviderSearchOutcome> providerResults)
    {
        var targetAlbum = NormalizeLoose(track.AlbumTitle);
        var targetArtists = track.Artists
            .Select(NormalizeLoose)
            .Where(artist => artist.Length > 0)
            .ToHashSet(StringComparer.Ordinal);
        if (targetAlbum.Length == 0 || targetArtists.Count == 0 || track.DurationMs is not { } durationMs || durationMs <= 0)
            return [];

        return providerResults
            .SelectMany(search => search.Results
                .Where(result => result.DurationMs is { } candidateDuration
                    && Math.Abs(candidateDuration - durationMs) <= 5000
                    && NormalizeLoose(result.AlbumTitle) == targetAlbum
                    && result.Artists.Select(NormalizeLoose).Any(targetArtists.Contains))
                .Select(result => (Provider: search.Legacy, Result: result)))
            .ToList();
    }

    /// <summary>
    /// 标题包含兜底：平台常给曲名追加后缀（"背对背拥抱 (电视剧《爱情睡醒了》插曲)"、"阿刁 (歌手2018)"），
    /// 标题全等会漏配。改为「一方标题包含另一方 + 艺人命中 + 时长 ±5 秒」，时长约束用于排除 Live/伴奏等版本。
    /// </summary>
    private static List<(IMusicSourceProvider? Provider, SourceSearchResult Result)> FindContainedTitleMatches(
        ParsedPlaylistTrack track,
        IReadOnlyList<ProviderSearchOutcome> providerResults)
    {
        var targetTitle = NormalizeLoose(track.Title);
        var targetArtists = track.Artists
            .Select(NormalizeLoose)
            .Where(artist => artist.Length > 0)
            .ToHashSet(StringComparer.Ordinal);
        if (targetTitle.Length < 2 || targetArtists.Count == 0 || track.DurationMs is not { } durationMs || durationMs <= 0)
            return [];

        return providerResults
            .SelectMany(search => search.Results
                .Where(result =>
                {
                    var title = NormalizeLoose(result.Title);
                    if (title.Length < 2 || !(title.Contains(targetTitle, StringComparison.Ordinal)
                            || targetTitle.Contains(title, StringComparison.Ordinal)))
                        return false;
                    return result.DurationMs is { } candidateDuration
                        && Math.Abs(candidateDuration - durationMs) <= 5000
                        && result.Artists.Select(NormalizeLoose).Any(targetArtists.Contains);
                })
                .Select(result => (Provider: search.Legacy, Result: result)))
            .ToList();
    }

    /// <summary>
    /// 主标题兜底：剥离括号说明（"（歌手2018）"）与「 - Live」等尾缀后再比较主标题，
    /// 解决同曲不同版本标注（"阿刁 - Live" vs "阿刁 (歌手2018)"）；仍要求艺人命中且时长 ±5 秒。
    /// </summary>
    private static List<(IMusicSourceProvider? Provider, SourceSearchResult Result)> FindCoreTitleMatches(
        ParsedPlaylistTrack track,
        IReadOnlyList<ProviderSearchOutcome> providerResults)
    {
        var targetTitle = CoreTitle(track.Title);
        var targetArtists = track.Artists
            .Select(NormalizeLoose)
            .Where(artist => artist.Length > 0)
            .ToHashSet(StringComparer.Ordinal);
        if (targetTitle.Length < 2 || targetArtists.Count == 0 || track.DurationMs is not { } durationMs || durationMs <= 0)
            return [];

        return providerResults
            .SelectMany(search => search.Results
                .Where(result =>
                    CoreTitle(result.Title) == targetTitle
                    && result.DurationMs is { } candidateDuration
                    && Math.Abs(candidateDuration - durationMs) <= 5000
                    && result.Artists.Select(NormalizeLoose).Any(targetArtists.Contains))
                .Select(result => (Provider: search.Legacy, Result: result)))
            .ToList();
    }

    /// <summary>主标题：去括号说明、去分隔符后的版本部分、去常见版本词，再松散归一化。</summary>
    private static string CoreTitle(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;
        return NormalizeLoose(BuildQueryTitle(value));
    }

    /// <summary>用于搜索的关键词主体：去掉括号说明（"（歌手2018）"）与「- Live」形式的版本尾缀，保留原始大小写。</summary>
    private static string BuildQueryTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
            return string.Empty;
        var text = BracketContentRegex().Replace(title.Normalize(NormalizationForm.FormKC), " ").Trim();
        var separatorIndex = text.IndexOfAny(['-', '－', '–', '—', '|', '/']);
        if (separatorIndex > 0)
            text = text[..separatorIndex].Trim();
        return text.Length == 0 ? title.Trim() : text;
    }

    /// <summary>归一化：压缩连续空白 + trim + 小写，用于标题/艺人宽松比较。</summary>
    private static string Normalize(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? string.Empty
            : WhitespaceRegex().Replace(value, " ").Trim().ToLowerInvariant();

    /// <summary>
    /// 更宽松的字段归一化：仅保留字母与数字（含 CJK），丢弃空格与全部标点。
    /// 各平台对空格/标点的写法不一致（"G.E.M. 邓紫棋" vs "G.E.M.邓紫棋"），
    /// 严格归一化会把这些同一首歌判成不同曲目。
    /// 注意：
    /// - 身份匹配已收归 <see cref="TrackIdentityMatcher"/>，不再使用此方法；
    /// - 查询曲库时用 <see cref="Normalize"/>（SQL 端按 Title 原值比较）；
    /// - 此方法仅用于搜索阶段的**字段比较**（专辑名/艺人名的松散集合命中），
    ///   属于搜索召回策略，不是身份判定。
    /// </summary>
    private static string NormalizeLoose(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;
        var normalized = value.Normalize(NormalizationForm.FormKC);
        var builder = new StringBuilder(normalized.Length);
        foreach (var character in normalized)
        {
            if (char.IsLetterOrDigit(character))
                builder.Append(char.ToLowerInvariant(character));
        }
        return builder.ToString();
    }

    private static IReadOnlyList<string> DeserializeArtists(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try { return JsonSerializer.Deserialize<List<string>>(json) ?? []; }
        catch (JsonException) { return []; }
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();

    /// <summary>匹配各种括号说明：全/半角圆括号、方括号、直角括号。</summary>
    [GeneratedRegex(@"[（(【\[][^）)】\]]*[）)】\]]")]
    private static partial Regex BracketContentRegex();
}
