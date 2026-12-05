// LibraryImportJob.cs
// 曲库导入的后台处理器（RabbitMQ 消费端按消息触发，每条消息一个 DI 作用域）。
// 该文件包含两个职责内聚的类型：
//   1. LibraryImportJob：单条导入项的处理（校验 → 解析元数据 → 转码 AAC → 入库待审核），
//      可直接注入 scoped 的 ISqlSugarClient / ImportPublishService；
//   2. LibraryImportRetrySweepJob：周期性扫描「处理失败且可重试」的条目重新投递（定时器驱动）。
//
// 业务状态机（LibraryImportItem.Status）仍是唯一事实源：重试节奏完全由业务表 + 扫描作业控制，
// 保证重启后状态可恢复、可观测；消息重复投递时状态守卫（仅 Uploaded 才处理）保证幂等。

using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Options;
using ShineMusic.Model.Contracts;
using ShineMusic.Model.Domain;
using ShineMusic.Model.Entities;
using ShineMusic.Model.Options;
using ShineMusic.Repository.Data;
using ShineMusic.Service.Media;
using ShineMusic.Service.Messaging;
using ShineMusic.Service.SourceDownload;
using SqlSugar;
using static ShineMusic.Service.ImportFormatting;

namespace ShineMusic.Service;

/// <summary>
/// 曲库导入处理作业：推动单条导入项的状态机从 Uploaded 到 PendingReview/PendingPublication/Published。
/// 完整流程：校验文件 → ffprobe 探测 → TagLib# 解析元数据 → 歌词多源匹配 → ffmpeg 转码 AAC → 持久化。
/// 任一阶段抛出 MediaProcessingException 时，将条目标记为 ProcessingFailed 并记录错误码；
/// 未知异常兜底同样落 ProcessingFailed（作业本身不再抛——业务表已完整记录，消费端直接 ack）。
/// </summary>
public sealed class LibraryImportJob(
    ISqlSugarClient db,
    IOptions<UploadOptions> uploadOptions,
    IOptions<TranscodingOptions> transcodingOptions,
    IOptions<SourceDownloadOptions> sourceDownloadOptions,
    IOptions<LibraryImportOptions> libraryImportOptions,
    FfmpegMediaService mediaService,
    AudioMetadataParser metadataParser,
    ILyricsResolver lyricsResolver,
    QuarantineStoragePaths storagePaths,
    LibraryStoragePaths libraryPaths,
    ImportPublishService publishService,
    ImportMetadataEnricher metadataEnricher,
    MediaTaskLeaseService leases,
    ILogger<LibraryImportJob> logger,
    UserLibraryWorkflowService? userLibraryWorkflow = null)
{
    /// <summary>把两份配置收敛为领域策略的输入，直通与周期扫描共用同一口径。</summary>
    private AutoPublishThresholds Thresholds() => new(
        sourceDownloadOptions.Value.AutoPublishEnabled,
        sourceDownloadOptions.Value.AutoPublishThreshold,
        libraryImportOptions.Value.AutoPublishEnabled,
        libraryImportOptions.Value.AutoPublishThreshold);

    /// <summary>
    /// 处理单条导入项。由 RabbitMQ 消息触发（上传接口投递 / 启动恢复 / 失败重试扫描）。
    /// </summary>
    public async Task ProcessAsync(Guid itemId, CancellationToken cancellationToken)
    {
        var claim = await leases.TryClaimImportAsync(itemId, cancellationToken);
        if (!claim.Acquired)
            return;
        var attemptId = claim.AttemptId;
        await using var heartbeat = leases.StartImportHeartbeat(itemId, attemptId, cancellationToken);
        cancellationToken = heartbeat.Token;
        var item = await db.Queryable<LibraryImportItem>().FirstAsync(candidate => candidate.Id == itemId, cancellationToken);

        var committed = false;
        var releaseLease = true;
        try
        {
            await db.Ado.BeginTranAsync();
            try
            {
                await ImportExecutionGuard.LockAsync(db, item, attemptId, cancellationToken);
                await db.Updateable<LibraryImportBatch>()
                    .SetColumns(batch => batch.Status == LibraryImportStatuses.Processing)
                    .SetColumns(batch => batch.CompletedAtUtc == (DateTime?)null)
                    .Where(batch => batch.Id == item.BatchId)
                    .ExecuteCommandAsync(cancellationToken);
                await db.Ado.CommitTranAsync();
            }
            catch { await db.Ado.RollbackTranAsync(); throw; }
            // 阶段 1：校验 —— 状态置为 Validating，检查文件存在性、扩展名与大小。
            item.Status = LibraryImportItemStatuses.Validating;
            item.TranscodeStatus = "queued";
            item.ErrorCode = null;
            item.ErrorMessage = null;
            item.UpdatedAtUtc = DateTime.UtcNow;
            await leases.UpdateOwnedAsync(item, attemptId, cancellationToken);
            // 通过隔离存储路径解析器定位上传文件的物理路径。
            if (!storagePaths.TryResolve(item.SourceStorageKey, out var sourcePath) || !File.Exists(sourcePath))
                throw new MediaProcessingException(ErrorCodes.ResourceNotFound, "The uploaded file could not be found in quarantine.");

            var extension = Path.GetExtension(item.DisplayName).TrimStart('.').ToLowerInvariant();
            if (!uploadOptions.Value.AllowedFormats.Contains(extension, StringComparer.OrdinalIgnoreCase))
                throw new MediaProcessingException(ErrorCodes.UnsupportedMediaFormat, "The file extension is not allowed.");
            if (new FileInfo(sourcePath).Length > uploadOptions.Value.MaxFileSizeBytes)
                throw new MediaProcessingException(ErrorCodes.UploadTooLarge, "The file exceeded the configured upload limit.");

            // 使用 ffprobe 探测真实容器，防止扩展名伪造。
            var probe = await mediaService.ProbeAsync(sourcePath, cancellationToken);
            if (!MatchesAllowedContainer(probe.FormatNames, uploadOptions.Value.AllowedFormats))
                throw new MediaProcessingException(ErrorCodes.UnsupportedMediaFormat, "The detected audio container is not allowed.");

            // ffprobe can read intact headers in an otherwise damaged file. Decode all frames
            // during validation, before metadata network requests or transcoding can begin.
            await mediaService.ValidateCompleteAsync(sourcePath, cancellationToken);

            // 阶段 2：解析元数据 —— 状态置为 ParsingMetadata，保存探测结果。
            item.Status = LibraryImportItemStatuses.ParsingMetadata;
            item.Container = probe.Container;
            item.Codec = probe.Codec;
            item.BitrateKbps = probe.BitrateKbps;
            item.SampleRateHz = probe.SampleRateHz;
            item.BitsPerSample = probe.BitsPerSample;
            item.Channels = probe.Channels;
            item.CodecProfile = probe.CodecProfile;
            MetadataMerge.RecordExisting(item, "durationMs", probe.DurationMs, "ffprobe");
            MetadataMerge.RecordExisting(item, "codec", probe.Codec, "ffprobe");
            MetadataMerge.RecordExisting(item, "bitrateKbps", probe.BitrateKbps, "ffprobe");
            item.DurationMs = probe.DurationMs;
            item.UpdatedAtUtc = DateTime.UtcNow;
            await leases.UpdateOwnedAsync(item, attemptId, cancellationToken);

            // 通过 TagLib# 解析标签并提取封面。
            // 空值回退：外部音源下载的文件常无 ID3 标签，解析结果为空时保留音源 API 预填的元数据
            // （手动上传原本就无预填值，?? 回退无副作用）。
            var metadata = metadataParser.Parse(sourcePath, item.Id, attemptId);
            MetadataMerge.ApplyTags(item, metadata);
            if (item.LyricsSource is null && !string.IsNullOrWhiteSpace(item.Lyrics)
                && MetadataMerge.Audit(item.MetadataAuditJson).Any(row => row.Field == "lyrics" && row.Source == "embedded"))
            {
                item.LyricsSource = LyricsSources.Embedded;
                item.LyricsConfidence = 1;
            }

            // 原平台ID仅在关联任务与当前条目身份一致时用于歌词查询。
            var warnings = metadata.Warnings.ToList();
            var sourceTask = item.SourceProvider is null ? null : await db.Queryable<ExternalDownloadTask>()
                .FirstAsync(task => task.ImportItemId == item.Id, cancellationToken);
            var lyricsQuery = CreateLyricsQuery(item, item.Lyrics ?? metadata.Lyrics, sourcePath, sourceTask);
            var shouldResolveLyrics = string.IsNullOrWhiteSpace(item.Lyrics)
                ? !MetadataMerge.Locked(item, "lyrics")
                : string.IsNullOrWhiteSpace(item.TranslatedLyrics) && !MetadataMerge.Locked(item, "translatedLyrics");
            var lyricsMatch = shouldResolveLyrics ? await lyricsResolver.ResolveAsync(lyricsQuery, cancellationToken) : null;
            ImportLyrics.ApplyMatch(item, lyricsMatch);
            if (lyricsQuery.Diagnostics.Count > 0)
            {
                var audit = MetadataMerge.Audit(item.MetadataAuditJson);
                audit.RemoveAll(row => row.Field == "lyricsDiagnostics");
                audit.Add(new("lyricsDiagnostics", JsonSerializer.Serialize(lyricsQuery.Diagnostics), "lyrics-resolver",
                    lyricsQuery.SourceTrackId, DateTime.UtcNow, false));
                item.MetadataAuditJson = JsonSerializer.Serialize(audit);
            }
            if (string.IsNullOrWhiteSpace(item.Lyrics))
            {
                warnings.Add("lyrics_missing");
            }
            item.WarningsJson = JsonSerializer.Serialize(warnings);
            await metadataEnricher.EnrichAsync(item, cancellationToken);
            if (item.IsUserUpload)
            {
                var uploaderId = await db.Queryable<LibraryImportBatch>().Where(batch => batch.Id == item.BatchId)
                    .Select(batch => batch.CreatedByUserId).FirstAsync(cancellationToken);
                if (userLibraryWorkflow is null)
                    throw new MediaProcessingException(ErrorCodes.InternalError, "The user library workflow is unavailable.");
                await userLibraryWorkflow.CompleteUploadAsync(item, uploaderId, sourcePath, attemptId, cancellationToken);
                committed = true;
                await CleanupCommittedUploadAsync(item, attemptId, cancellationToken);
                await UpdateBatchStatusAsync(item.BatchId, cancellationToken);
                return;
            }
            // 阶段 3：转码 —— 状态置为 Transcoding，转码子状态置为 processing。
            item.Status = LibraryImportItemStatuses.Transcoding;
            item.TranscodeStatus = "processing";
            item.UpdatedAtUtc = DateTime.UtcNow;
            await leases.UpdateOwnedAsync(item, attemptId, cancellationToken);

            var reuseOriginal = !item.IsUserUpload && PlaybackMediaPolicy.CanReuseOriginal(item);
            var outputKey = reuseOriginal ? item.SourceStorageKey : $"transcoded/{item.Id:N}/{attemptId:N}.m4a";
            if (!storagePaths.TryResolve(outputKey, out var outputPath))
                throw new MediaProcessingException(ErrorCodes.InternalError, "The output path is invalid.");
            if (!reuseOriginal)
            {
                await mediaService.TranscodeToAacAsync(sourcePath, outputPath, transcodingOptions.Value.BitrateKbps, cancellationToken);
                var outputProbe = await mediaService.ProbeAsync(outputPath, cancellationToken);
                if (!string.Equals(outputProbe.Codec, "aac", StringComparison.OrdinalIgnoreCase))
                    throw new MediaProcessingException(ErrorCodes.TranscodeFailed, "The output did not contain AAC audio.");
            }

            // 阶段 4：完成 —— 转码产物落库，按来源分流：管理员导入进入人工审核发布队列；
            // 用户上传自动私有入库（立即可听），并进入“待审核转公开”队列。
            item.TranscodedStorageKey = outputKey;
            item.TranscodeStatus = "succeeded";
            item.TranscodeFormat = reuseOriginal ? item.Container : "m4a";
            item.TranscodeBitrateKbps = reuseOriginal ? item.BitrateKbps : transcodingOptions.Value.BitrateKbps;

            if (item.IsUserUpload)
            {
                var uploaderId = await db.Queryable<LibraryImportBatch>()
                    .Where(batch => batch.Id == item.BatchId)
                    .Select(batch => batch.CreatedByUserId)
                    .FirstAsync(cancellationToken);
                var (privateTrackId, alreadyPublic) = await AutoPublishPrivateAsync(item, uploaderId, outputPath, cancellationToken);
                if (privateTrackId is null)
                {
                    // 同一音频已被其他用户作为私有曲目上传，无法安全引用。
                    item.Status = LibraryImportItemStatuses.ProcessingFailed;
                    item.ErrorCode = "duplicate_private_upload";
                    item.ErrorMessage = "The same audio was uploaded as a private track by another user.";
                }
                else
                {
                    item.PublishedTrackId = privateTrackId;
                    // 引用到已公开曲目（重复上传同一首公共歌曲）直接终态；新建私有曲目待管理员审核转公开。
                    item.Status = alreadyPublic
                        ? LibraryImportItemStatuses.Published
                        : LibraryImportItemStatuses.PendingPublication;
                }
            }
            else
            {
                // 音源抓歌条目：转码完成后先评分落库；达标且总开关开启时走 ImportPublishService 直通发布，
                // 未达标/开关关闭/直通失败一律转人工审核（不自动丢弃）。
                if (item.SourceProvider is not null)
                {
                    var identity = SourceDownload.SourceScoreCalculator.EvaluateTaskIdentity(item, sourceTask);
                    var score = ImportScoringPolicy.Evaluate(item, sourceDownloadOptions.Value.ScoreWeights, identity);
                    ImportScoringPolicy.Apply(item, score);

                    if (ImportScoringPolicy.AutomaticRejectionReason(item, score) is null && AutoPublishPolicy.ShouldAutoPublish(
                            hasSourceProvider: true,
                            score.Total,
                            Thresholds()))
                    {
                        // PublishAsync 的前置守卫要求「已审核 + ReadyToPublish」，直通即视为评分审核通过。
                        item.IsMetadataReviewed = true;
                        item.Status = LibraryImportItemStatuses.ReadyToPublish;
                        item.UpdatedAtUtc = DateTime.UtcNow;
                        releaseLease = false;
                        await leases.UpdateOwnedAsync(item, attemptId, cancellationToken);

                        var previousPublishedTrackId = item.PublishedTrackId;
                        var publishResult = await publishService.PublishAsync(
                            item,
                            new ImportPublishContext(Guid.Empty, $"auto-publish:{item.Id:N}", IsAutomatic: true, AttemptId: attemptId),
                            forceFulfill: false,
                            overrideReason: null,
                            cancellationToken);
                        if (publishResult.Succeeded)
                        {
                            committed = true;
                            releaseLease = true;
                            // PublishAsync 内部已完成事务提交、批次收口与隔离区清理，仅回写外部任务终态。
                            return;
                        }
                        // 直通失败不阻断：降级转人工审核，由管理员在审核页处理。
                        logger.LogWarning("Auto-publish failed for import item {ImportItemId} (score {Score}): {Message}; falling back to manual review.",
                            item.Id, score.Total, publishResult.Error?.Message);
                        item.IsMetadataReviewed = false;
                        item.Status = LibraryImportItemStatuses.PendingReview;
                        item.PublishedTrackId = previousPublishedTrackId;
                        ImportPublicationRetryPolicy.RecordFailure(item, publishResult.Error!, DateTime.UtcNow);
                    }
                    else
                    {
                        item.Status = LibraryImportItemStatuses.PendingReview;
                    }
                }
                else
                {
                    // 管理员手动导入：与音源抓歌相同，转码完成后评分；达标直通发布，未达标转人工审核。
                    var identity = SourceDownload.SourceScoreCalculator.EvaluateTaskIdentity(item, sourceTask);
                    var score = ImportScoringPolicy.Evaluate(item, sourceDownloadOptions.Value.ScoreWeights, identity);
                    ImportScoringPolicy.Apply(item, score);

                    if (ImportScoringPolicy.AutomaticRejectionReason(item, score) is null && AutoPublishPolicy.ShouldAutoPublish(
                            hasSourceProvider: false,
                            score.Total,
                            Thresholds()))
                    {
                        item.IsMetadataReviewed = true;
                        item.Status = LibraryImportItemStatuses.ReadyToPublish;
                        item.UpdatedAtUtc = DateTime.UtcNow;
                        releaseLease = false;
                        await leases.UpdateOwnedAsync(item, attemptId, cancellationToken);

                        var previousPublishedTrackId = item.PublishedTrackId;
                        var publishResult = await publishService.PublishAsync(
                            item,
                            new ImportPublishContext(Guid.Empty, $"auto-publish:{item.Id:N}", IsAutomatic: true, AttemptId: attemptId),
                            forceFulfill: false,
                            overrideReason: null,
                            cancellationToken);
                        if (publishResult.Succeeded)
                        {
                            committed = true;
                            releaseLease = true;
                            // PublishAsync 内部已完成事务提交、批次收口与隔离区清理。
                            return;
                        }
                        // 直通失败不阻断：降级转人工审核，由管理员在审核页处理。
                        logger.LogWarning("Auto-publish failed for manual import item {ImportItemId} (score {Score}): {Message}; falling back to manual review.",
                            item.Id, score.Total, publishResult.Error?.Message);
                        item.IsMetadataReviewed = false;
                        item.Status = LibraryImportItemStatuses.PendingReview;
                        item.PublishedTrackId = previousPublishedTrackId;
                        ImportPublicationRetryPolicy.RecordFailure(item, publishResult.Error!, DateTime.UtcNow);
                    }
                    else
                    {
                        item.Status = LibraryImportItemStatuses.PendingReview;
                    }
                }
            }
            item.UpdatedAtUtc = DateTime.UtcNow;
            await SaveCompletionAsync(item, attemptId, cancellationToken);
            committed = true;
            releaseLease = true;
            // 入库成功后清理隔离区（源文件/转码产物/封面均已落库，不再保留）。
            if (item.IsUserUpload && item.Status is LibraryImportItemStatuses.PendingPublication or LibraryImportItemStatuses.Published)
            {
                await CleanupCommittedUploadAsync(item, attemptId, cancellationToken);
            }
            // 尝试将所属批次标记为完成。
            await UpdateBatchStatusAsync(item.BatchId, cancellationToken);
        }
        catch (MediaLeaseLostException)
        {
            logger.LogWarning("Import item {ImportItemId} attempt {AttemptId} lost its lease; ignoring its result.", itemId, attemptId);
        }
        catch (OperationCanceledException) when (heartbeat.Lost)
        {
            logger.LogWarning("Import item {ImportItemId} attempt {AttemptId} stopped after losing its lease.", itemId, attemptId);
        }
        catch (Exception exception) when (committed && exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "Import item {ImportItemId} was committed; housekeeping will not change its result.", itemId);
        }
        catch (MediaProcessingException exception) when (!heartbeat.Lost)
        {
            // 业务校验或处理失败：标记为 ProcessingFailed 并保存错误码。
            item.Status = LibraryImportItemStatuses.ProcessingFailed;
            if (item.TranscodeStatus == "processing")
                item.TranscodeStatus = "failed";
            item.ErrorCode = exception.Code;
            item.ErrorMessage = SafeErrorMessage(exception.Code);
            item.UpdatedAtUtc = DateTime.UtcNow;
            await SaveFailureAsync(item, attemptId, cancellationToken);
            releaseLease = true;
            await UpdateBatchStatusAsync(item.BatchId, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException && !heartbeat.Lost)
        {
            // 未知异常兜底：同样落业务失败态（作业不再外抛，消息消费者正常 ack，失败明细以业务表为准）。
            logger.LogError(exception, "Failed to process import item {ImportItemId}.", itemId);
            item.Status = LibraryImportItemStatuses.ProcessingFailed;
            if (item.TranscodeStatus == "processing")
                item.TranscodeStatus = "failed";
            item.ErrorCode = ErrorCodes.InternalError;
            item.ErrorMessage = SafeErrorMessage(ErrorCodes.InternalError);
            item.UpdatedAtUtc = DateTime.UtcNow;
            await SaveFailureAsync(item, attemptId, CancellationToken.None);
            releaseLease = true;
            await UpdateBatchStatusAsync(item.BatchId, CancellationToken.None);
        }
        finally
        {
            // An interrupted auto-publication is still ready_to_publish. Keep its
            // expiring ownership marker so media recovery can find it after a crash.
            if (releaseLease)
                await leases.ReleaseImportAsync(itemId, attemptId, CancellationToken.None);
        }
    }

    private async Task SaveCompletionAsync(LibraryImportItem item, Guid attemptId, CancellationToken ct)
    {
        await db.Ado.BeginTranAsync();
        try
        {
            await leases.UpdateOwnedAsync(item, attemptId, ct);
            if (item.SourceProvider is not null)
                await UpdateExternalTaskAsync(item, autoPublished: false, ct);
            await db.Ado.CommitTranAsync();
        }
        catch { await db.Ado.RollbackTranAsync(); throw; }
    }

    private async Task SaveFailureAsync(LibraryImportItem item, Guid attemptId, CancellationToken ct)
    {
        await db.Ado.BeginTranAsync();
        try
        {
            await leases.UpdateOwnedAsync(item, attemptId, ct);
            await RecordExternalProcessingErrorAsync(item, ct);
            await db.Ado.CommitTranAsync();
        }
        catch { await db.Ado.RollbackTranAsync(); throw; }
    }

    private async Task CleanupCommittedUploadAsync(LibraryImportItem item, Guid attemptId, CancellationToken ct)
    {
        // A late execution must never delete a source still needed by a replacement
        // attempt. Only the row that durably published this attempt can release it.
        var committed = await db.Queryable<LibraryImportItem>().AnyAsync(row => row.Id == item.Id
            && !row.IsDeleted && row.AttemptId == attemptId && row.Status == LibraryImportItemStatuses.Published
            && row.PublishedTrackId == item.PublishedTrackId, ct);
        if (!committed) return;
        TryDeleteQuarantineFile(item.SourceStorageKey);
        TryDeleteQuarantineFile(item.TranscodedStorageKey);
        TryDeleteQuarantineFile(item.ArtworkStorageKey);
    }

    /// <summary>
    /// 用户上传条目的自动私有入库：创建私有曲目（仅上传者可听）+ 播放媒体资产 + 歌词 + 曲库引用。
    /// 发布时按内容哈希二次查重：命中公开曲目（或上传者自己的私有曲目）直接建引用、不重复存储；
    /// 命中其他用户的私有曲目时无法安全引用，返回 null（调用方标记处理失败）。
    /// </summary>
    /// <returns>(曲目 Id, 是否为已公开曲目)；无法入库时为 (null, false)。</returns>
    private async Task<(Guid? TrackId, bool AlreadyPublic)> AutoPublishPrivateAsync(
        LibraryImportItem item,
        Guid uploaderId,
        string transcodedPath,
        CancellationToken cancellationToken)
    {
        // 二次查重：内容哈希命中已有媒体资产。
        var existing = await db.Queryable<MediaAsset>()
            .LeftJoin<Track>((asset, track) => asset.TrackId == track.Id)
            .Where((asset, track) => asset.ContentHash == item.ContentHash)
            .Select((asset, track) => new { asset.TrackId, track.PublishedAt, track.OwnerUserId })
            .FirstAsync(cancellationToken);
        if (existing is not null)
        {
            var isPublic = existing.PublishedAt != null;
            if (!isPublic && existing.OwnerUserId != uploaderId)
                return (null, false);
            if (!await db.Queryable<UserLibraryItem>().AnyAsync(entry => entry.UserId == uploaderId && entry.TrackId == existing.TrackId, cancellationToken))
                await db.Insertable(new UserLibraryItem { UserId = uploaderId, TrackId = existing.TrackId }).ExecuteCommandAsync(cancellationToken);
            return (existing.TrackId, isPublic);
        }

        // 标题回退：标签缺失时用文件名主干，保证曲目可识别。
        var title = string.IsNullOrWhiteSpace(item.Title)
            ? Path.GetFileNameWithoutExtension(item.DisplayName).Trim()
            : item.Title.Trim();
        if (title.Length == 0)
            title = "未命名曲目";

        var track = new Track
        {
            Title = title.Length <= 300 ? title : title[..300],
            TrackNumber = item.TrackNumber,
            DiscNumber = item.DiscNumber,
            ReleaseYear = item.ReleaseYear,
            ReleaseDate = item.ReleaseDate,
            RegionCategory = item.RegionCategory,
            Isrc = item.Isrc,
            AlbumArtistsJson = item.AlbumArtistsJson,
            OriginalGenresJson = item.OriginalGenresJson,
            MetadataAuditJson = item.MetadataAuditJson,
            ExtensionMetadataJson = item.ExtensionMetadataJson,
            DurationMs = item.DurationMs,
            AddedAtUtc = DateTimeOffset.UtcNow,
            // 私有：PublishedAt 为空，前台查询天然不可见，仅上传者本人可播放。
            PublishedAt = null,
            OwnerUserId = uploaderId
        };

        // 媒体资产：仅存转码产物（playback m4a），不存原文件，避免原文件数倍冗余。
        var assetId = Guid.NewGuid();
        var playbackKey = $"playback/{track.Id:N}/{assetId:N}.m4a";
        if (!libraryPaths.TryResolve(playbackKey, out var finalPlaybackPath))
            throw new MediaProcessingException(ErrorCodes.InternalError, "The playback destination is invalid.");
        Directory.CreateDirectory(Path.GetDirectoryName(finalPlaybackPath)!);
        System.IO.File.Copy(transcodedPath, finalPlaybackPath, overwrite: false);
        var playbackAsset = new MediaAsset
        {
            Id = assetId,
            TrackId = track.Id,
            StorageKey = playbackKey,
            Container = "m4a",
            Codec = "aac",
            ContentHash = item.ContentHash,
            BitrateKbps = item.TranscodeBitrateKbps,
            IsPublished = true,
            IsPrimary = true
        };

        // 封面：内嵌封面直接搬运；无内嵌封面时私有阶段不抓取外部图（转公开审核时可再补）。
        Artwork? artwork = null;
        if (item.ArtworkStorageKey is not null && storagePaths.TryResolve(item.ArtworkStorageKey, out var artworkSource) && System.IO.File.Exists(artworkSource))
        {
            var artworkId = Guid.NewGuid();
            var artworkExtension = Path.GetExtension(artworkSource);
            var artworkKey = $"artwork/{artworkId:N}{artworkExtension}";
            if (libraryPaths.TryResolve(artworkKey, out var artworkDestination))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(artworkDestination)!);
                System.IO.File.Copy(artworkSource, artworkDestination, overwrite: false);
                artwork = new Artwork { Id = artworkId, StorageKey = artworkKey, ContentType = GetImageContentType(artworkExtension) };
                track.ArtworkId = artwork.Id;
            }
        }

        // 艺人/专辑/流派：与发布流程一致的查重建档（名称大小写不敏感；SqlSugar 不级联保存，需显式逐表写入）。
        var resolvedArtists = new List<Artist>();
        var newArtists = new List<Artist>();
        foreach (var artistName in DeserializeList(item.ArtistsJson))
        {
            var normalized = artistName.ToUpperInvariant();
            var artist = await db.Queryable<Artist>().FirstAsync(candidate => SqlFunc.ToUpper(candidate.Name) == normalized, cancellationToken);
            if (artist is null)
            {
                artist = new Artist { Name = artistName };
                newArtists.Add(artist);
            }
            resolvedArtists.Add(artist);
        }

        Album? album = null;
        var albumIsNew = false;
        var albumArtworkNeedsUpdate = false;
        if (!string.IsNullOrWhiteSpace(item.AlbumTitle))
        {
            var albumName = item.AlbumTitle.Trim();
            album = await db.Queryable<Album>().FirstAsync(candidate => SqlFunc.ToUpper(candidate.Title) == albumName.ToUpperInvariant(), cancellationToken);
            if (album is null)
            {
                album = new Album { Title = albumName, ReleaseYear = item.ReleaseYear, ArtworkId = artwork?.Id };
                albumIsNew = true;
            }
            else if (artwork is not null && album.ArtworkId is null)
            {
                album.ArtworkId = artwork.Id;
                albumArtworkNeedsUpdate = true;
            }
            track.AlbumId = album.Id;
        }

        var resolvedGenres = new List<Genre>();
        var newGenres = new List<Genre>();
        foreach (var genreName in DeserializeList(item.GenresJson))
        {
            var normalized = genreName.ToUpperInvariant();
            var genre = await db.Queryable<Genre>().FirstAsync(candidate => SqlFunc.ToUpper(candidate.Name) == normalized, cancellationToken);
            if (genre is null)
            {
                genre = new Genre { Name = genreName };
                newGenres.Add(genre);
            }
            resolvedGenres.Add(genre);
        }

        // 歌词：内嵌/旁挂/外部源自动匹配的结果直接落库（来源与置信度一并保留）。
        var importedLyrics = ImportLyrics.CreateRecords(item, track.Id);

        // 曲目创建链路（封面/专辑/艺人/流派/歌词/资产/用户引用）同事务提交，等价原先单次 SaveChanges 的原子性。
        await db.Ado.BeginTranAsync();
        try
        {
            if (artwork is not null)
                await db.Insertable(artwork).ExecuteCommandAsync(cancellationToken);
            if (albumIsNew)
                await db.Insertable(album!).ExecuteCommandAsync(cancellationToken);
            else if (albumArtworkNeedsUpdate)
            {
                var albumId = album!.Id;
                var albumArtworkId = album.ArtworkId;
                await db.Updateable<Album>()
                    .SetColumns(candidate => candidate.ArtworkId == albumArtworkId)
                    .Where(candidate => candidate.Id == albumId)
                    .ExecuteCommandAsync(cancellationToken);
            }
            foreach (var artist in newArtists)
                await db.Insertable(artist).ExecuteCommandAsync(cancellationToken);
            foreach (var genre in newGenres)
                await db.Insertable(genre).ExecuteCommandAsync(cancellationToken);
            await db.Insertable(track).ExecuteCommandAsync(cancellationToken);

            // 关联表写入：元数据里艺人/流派名可能重复（同一艺人在 ArtistsJson 出现多次），
            // 先按 Id 去重，避免复合主键 (TrackId,ArtistId)/(TrackId,GenreId) 冲突。
            var distinctArtists = resolvedArtists.DistinctBy(a => a.Id).ToList();
            var distinctGenres = resolvedGenres.DistinctBy(g => g.Id).ToList();

            // 曲目是新建的，TrackArtist/TrackGenre 不可能预存；用 Storageable+WhereColumns
            // 统一走"不存在则插入"，同时把批内重复交给 WhereColumns 兜底去重。
            if (distinctArtists.Count > 0)
            {
                var trackArtists = distinctArtists
                    .Select(a => new TrackArtist { TrackId = track.Id, ArtistId = a.Id })
                    .ToList();
                await db.Storageable(trackArtists)
                    .WhereColumns(link => new { link.TrackId, link.ArtistId })
                    .ToStorage()
                    .AsInsertable.ExecuteCommandAsync(cancellationToken);
            }

            // AlbumArtist 需兼容"同专辑多首曲目分批导入/并发导入"：专辑已存在、关联可能已建。
            // 用 Storageable+WhereColumns(AlbumId,ArtistId) 只插入库中尚不存在的组合，
            // 替代原先 AnyAsync 先查再插的竞态窗口（并发事务互相看不到未提交行导致重复插入）。
            if (album is not null && distinctArtists.Count > 0)
            {
                var albumArtists = distinctArtists
                    .Select(a => new AlbumArtist { AlbumId = album.Id, ArtistId = a.Id })
                    .ToList();
                await db.Storageable(albumArtists)
                    .WhereColumns(link => new { link.AlbumId, link.ArtistId })
                    .ToStorage()
                    .AsInsertable.ExecuteCommandAsync(cancellationToken);
            }

            if (distinctGenres.Count > 0)
            {
                var trackGenres = distinctGenres
                    .Select(g => new TrackGenre { TrackId = track.Id, GenreId = g.Id })
                    .ToList();
                await db.Storageable(trackGenres)
                    .WhereColumns(link => new { link.TrackId, link.GenreId })
                    .ToStorage()
                    .AsInsertable.ExecuteCommandAsync(cancellationToken);
            }
            foreach (var lyric in importedLyrics)
                await db.Insertable(lyric).ExecuteCommandAsync(cancellationToken);
            await db.Insertable(playbackAsset).ExecuteCommandAsync(cancellationToken);
            await db.Insertable(new UserLibraryItem { UserId = uploaderId, TrackId = track.Id }).ExecuteCommandAsync(cancellationToken);
            await db.Ado.CommitTranAsync();
        }
        catch
        {
            await db.Ado.RollbackTranAsync();
            throw;
        }

        return (track.Id, false);
    }

    private async Task RecordExternalProcessingErrorAsync(LibraryImportItem item, CancellationToken cancellationToken)
    {
        var code = item.ErrorCode;
        var message = item.ErrorMessage;
        await db.Updateable<ExternalDownloadTask>()
            .SetColumns(task => task.ErrorCode == code)
            .SetColumns(task => task.ErrorMessage == message)
            .SetColumns(task => task.UpdatedAtUtc == DateTime.UtcNow)
            .Where(task => task.ImportItemId == item.Id)
            .ExecuteCommandAsync(cancellationToken);
    }

    /// <summary>
    /// 回写外部音源下载任务的终态：导入流水线处理完成后，按 ImportItemId 反查任务，
    /// 写入评分与 completed 状态（AutoPublished 区分直通入库还是转人工审核）。任务不存在时静默跳过。
    /// </summary>
    private async Task UpdateExternalTaskAsync(LibraryImportItem item, bool autoPublished, CancellationToken cancellationToken)
    {
        // 先取到局部变量：SqlSugar 的 SetColumns 右侧按"值"解析，避免被误当成同名列。
        var autoScore = item.AutoScore;
        await db.Updateable<ExternalDownloadTask>()
            .SetColumns(task => task.Status == ExternalDownloadTaskStatuses.Completed)
            .SetColumns(task => task.AutoScore == autoScore)
            .SetColumns(task => task.IsAutoPublished == autoPublished)
            .SetColumns(task => task.ErrorCode == (string?)null)
            .SetColumns(task => task.ErrorMessage == (string?)null)
            .SetColumns(task => task.UpdatedAtUtc == DateTime.UtcNow)
            .Where(task => task.ImportItemId == item.Id)
            .ExecuteCommandAsync(cancellationToken);
    }

    /// <summary>仅把与当前条目身份一致的关联下载任务ID用于同源歌词查询。</summary>
    public static LyricsQuery CreateLyricsQuery(LibraryImportItem item, string? embedded, string? path,
        ExternalDownloadTask? sourceTask)
    {
        var artists = DeserializeArtistsList(item.ArtistsJson);
        var trusted = sourceTask is not null && !string.IsNullOrWhiteSpace(sourceTask.Title)
            && artists.Count > 0 && DeserializeArtistsList(sourceTask.ArtistsJson).Count > 0
            && string.Equals(sourceTask.SourceProvider, item.SourceProvider, StringComparison.OrdinalIgnoreCase)
            && TrackIdentityMatcher.Evaluate(new(item.Title ?? "", artists, item.DurationMs, item.AlbumTitle),
                new(sourceTask.Title, DeserializeArtistsList(sourceTask.ArtistsJson), sourceTask.DurationMs, sourceTask.AlbumTitle))
                .Verdict == IdentityVerdict.Matched;
        return new(item.Title, artists, item.AlbumTitle, item.DurationMs, embedded, path,
            trusted ? sourceTask!.SourceProvider : null, trusted ? sourceTask!.ProviderTrackId : null);
    }

    /// <summary>反序列化艺人 JSON 列表（与 PublishGate.DeserializeList 逻辑一致，但本类已有该方法）。</summary>
    private static List<string> DeserializeArtistsList(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try { return JsonSerializer.Deserialize<List<string>>(json) ?? []; }
        catch (JsonException) { return []; }
    }

    /// <summary>删除隔离区中的单个文件（入库后清理，失败仅忽略）。</summary>
    private void TryDeleteQuarantineFile(string? storageKey)
    {
        if (storageKey is null || !storagePaths.TryResolve(storageKey, out var path))
            return;
        try { if (System.IO.File.Exists(path)) System.IO.File.Delete(path); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>
    /// 根据批次内所有导入项的状态，推进批次的整体状态。
    /// 当批次内所有条目都处于终态（待审核/已发布/已拒绝/处理失败）时，
    /// 将批次标记为 Completed 或 CompletedWithErrors，并记录完成时间。
    /// </summary>
    private async Task UpdateBatchStatusAsync(Guid batchId, CancellationToken cancellationToken)
    {
        var statuses = await db.Queryable<LibraryImportItem>()
            .Where(item => item.BatchId == batchId)
            .Select(item => item.Status)
            .ToListAsync(cancellationToken);
        // 若存在非终态条目，则批次尚未完成，直接返回。
        if (statuses.Count == 0 || statuses.Any(status => status is not (
            LibraryImportItemStatuses.PendingReview or
            LibraryImportItemStatuses.ReadyToPublish or
            LibraryImportItemStatuses.PendingPublication or
            LibraryImportItemStatuses.Published or
            LibraryImportItemStatuses.Rejected or
            LibraryImportItemStatuses.ProcessingFailed)))
            return;

        // 只要有处理失败或被拒绝的条目，批次即标记为带错完成。
        var hasErrors = statuses.Any(status => status is LibraryImportItemStatuses.ProcessingFailed or LibraryImportItemStatuses.Rejected);
        var batchStatus = hasErrors ? LibraryImportStatuses.CompletedWithErrors : LibraryImportStatuses.Completed;
        await db.Updateable<LibraryImportBatch>()
            .SetColumns(batch => batch.Status == batchStatus)
            .SetColumns(batch => batch.CompletedAtUtc == DateTime.UtcNow)
            .Where(batch => batch.Id == batchId)
            .ExecuteCommandAsync(cancellationToken);
    }

}

/// <summary>
/// 导入条目自动恢复扫描（每 5 分钟驱动）：
///   1. processing_failed 且错误码可重试的条目（ffmpeg 抖动/资源竞争等瞬时失败），
///      重置回 uploaded 并重新投递，最多重试 <see cref="MaxProcessingRetries"/> 次；
///   2. 对完成转码但自动发布暂时失败的条目，以独立租约重试发布。
/// 中间态的恢复统一由媒体调度方按租约到期判断，不能根据阶段更新时间强制重置。
/// 注：Where 表达式里只用编译器内联的 const / 闭包局部变量；private static readonly 字段
///     不能被 SqlSugar Expression 解析器访问，会抛 "Field can't be private"。
/// </summary>
public sealed class LibraryImportRetrySweepJob(
    ISqlSugarClient db,
    IRabbitMessageBus messageBus,
    ImportPublishService publishService,
    IOptions<SourceDownloadOptions> sourceDownloadOptions,
    IOptions<LibraryImportOptions> libraryImportOptions,
    ILogger<LibraryImportRetrySweepJob> logger,
    StorageGovernanceService storageGovernance,
    MediaTaskLeaseService leases)
{
    /// <summary>processing_failed 的自动重试上限（超出后停留在 failed，需人工处理）。</summary>
    private const int MaxProcessingRetries = 2;

    /// <summary>自动发布兜底重试判定阈值（分钟）：降级为 pending_review 的高分条目，
    /// 超过该时间未被发布 → 再次尝试自动 PublishAsync。</summary>
    private const int AutoPublishStuckMinutes = 5;

    /// <summary>每轮扫描的条目上限（避免瞬时批量投递压垮队列）。</summary>
    private const int BatchLimit = 20;

    /// <summary>执行一轮恢复扫描与重投递。</summary>
    public async Task SweepAsync(CancellationToken cancellationToken)
    {
        await storageGovernance.CleanupRetiredAsync(db, cancellationToken);
        await publishService.RepairPublicationHousekeepingAsync(cancellationToken);
        var now = DateTime.UtcNow;
        // 卡在 lambda 外预计算好 DateTime 阈值；SqlSugar 可解析闭包捕获的局部变量。
        var autoPublishStuckThreshold = now.AddMinutes(-AutoPublishStuckMinutes);

        // ===== 1) processing_failed 可重试条目 =====
        // 永久性失败错误码（unsupported / damaged audio / upload_too_large / resource_not_found / duplicate_private_upload）
        // 重试不会改变结果，直接在 WHERE 中显式排除（不用 HashSet.Contains，SqlSugar 解析不了）。
        var failedCandidates = await db.Queryable<LibraryImportItem>()
            .Where(item => !item.IsDeleted && item.Status == LibraryImportItemStatuses.ProcessingFailed
                && item.ProcessingRetryCount < MaxProcessingRetries
                && (item.ErrorCode == null
                    || (item.ErrorCode != ErrorCodes.UnsupportedMediaFormat
                        && item.ErrorCode != ErrorCodes.UploadTooLarge
                        && item.ErrorCode != ErrorCodes.ResourceNotFound
                        && item.ErrorCode != ErrorCodes.MediaCorrupt
                        && item.ErrorCode != ErrorCodes.PrivateStorageQuotaExceeded
                        && item.ErrorCode != ErrorCodes.PrivateStorageUsageUnavailable
                        && item.ErrorCode != "duplicate_private_upload")))
            .OrderBy(item => item.UpdatedAtUtc)
            .Take(BatchLimit)
            .ToListAsync(cancellationToken);

        var totalRecovered = 0;

        foreach (var item in failedCandidates)
        {
            var oldRetryCount = item.ProcessingRetryCount;
            var retryCount = oldRetryCount + 1;
            var updatedAt = item.UpdatedAtUtc;
            var outboxId = await MessageOutbox.MutateIfAsync(db, QueueNames.Imports, item.Id, async () =>
                await db.Updateable<LibraryImportItem>()
                .SetColumns(row => row.Status == LibraryImportItemStatuses.Uploaded)
                .SetColumns(row => row.TranscodeStatus == "queued")
                .SetColumns(row => row.ErrorCode == (string?)null)
                .SetColumns(row => row.ErrorMessage == (string?)null)
                .SetColumns(row => row.ProcessingRetryCount == retryCount)
                .SetColumns(row => row.UpdatedAtUtc == now)
                .SetColumns(row => row.WorkerId == null)
                .SetColumns(row => row.AttemptId == (Guid?)null)
                .SetColumns(row => row.LeaseUntilUtc == (DateTime?)null)
                .SetColumns(row => row.LastHeartbeatAtUtc == (DateTime?)null)
                .Where(row => row.Id == item.Id && !row.IsDeleted && row.Status == LibraryImportItemStatuses.ProcessingFailed
                    && row.ProcessingRetryCount == oldRetryCount && row.UpdatedAtUtc == updatedAt
                    && (row.WorkerId == null || row.LeaseUntilUtc == null || row.LeaseUntilUtc <= now))
                .ExecuteCommandAsync(cancellationToken) == 1, cancellationToken);
            if (outboxId is null) continue;
            await MessageOutboxDispatcher.TryDeliverAsync(db, messageBus, outboxId.Value, cancellationToken);
            logger.LogInformation(
                "Import item {ImportItemId} ({Status}) re-queued for processing retry {Attempt}/{Max}.",
                item.Id, LibraryImportItemStatuses.Uploaded, retryCount, MaxProcessingRetries);
            totalRecovered++;
        }

        // 已落库但首次消息投递失败的条目仍处于 uploaded；重复消息由状态守卫处理。
        var queuedThreshold = now - TimeSpan.FromMinutes(1);
        var unstartedIds = await db.Queryable<LibraryImportItem>()
            .Where(item => !item.IsDeleted && item.Status == LibraryImportItemStatuses.Uploaded && item.UpdatedAtUtc < queuedThreshold)
            .OrderBy(item => item.UpdatedAtUtc)
            .Take(BatchLimit)
            .Select(item => item.Id)
            .ToListAsync(cancellationToken);
        foreach (var id in unstartedIds)
        {
            var outboxId = await MessageOutbox.EnsureAsync(db, QueueNames.Imports, id, cancellationToken);
            if (outboxId is not null)
            {
                await MessageOutboxDispatcher.TryDeliverAsync(db, messageBus, outboxId.Value, cancellationToken);
                totalRecovered++;
            }
        }

        // ===== 3) 自动发布兜底：pending_review 但 AutoScore ≥ 阈值 且 转码成功 且 超过滞后期 =====
        // 场景：ImportJob 的自动发布条件满足但 PublishAsync 当时失败（文件短暂不可用、瞬态错误），
        // 降级为 pending_review；后续无人触发再次发布。这里周期重试，直到发布成功或耗尽重试机会。
        // 注意：用户上传 (IsUserUpload=true) 不走此自动发布路径（需要人工审核）。
        // 下面的 SqlSugar 查询是 AutoPublishPolicy.ShouldAutoPublish 的 SQL 投影：
        // 表达式树无法直接调用领域方法，调整阈值/开关语义时必须两处同步。
        var srcThreshold = sourceDownloadOptions.Value.AutoPublishThreshold;
        var libThreshold = libraryImportOptions.Value.AutoPublishThreshold;
        var reviewRequiredCode = ImportPublicationRetryPolicy.ReviewRequiredCode;
        var exhaustedCode = ImportPublicationRetryPolicy.ExhaustedCode;
        var autoPublishCandidates = new List<LibraryImportItem>();
        // Select due retries before mutating any rows. Paging past not-yet-due rows
        // prevents a full first page of deferred retries from starving later work.
        const int scanPageSize = BatchLimit * 5;
        for (var offset = 0; autoPublishCandidates.Count < BatchLimit; offset += scanPageSize)
        {
            var page = await db.Queryable<LibraryImportItem>()
            .Where(item => !item.IsDeleted && item.Status == LibraryImportItemStatuses.PendingReview
                && item.TranscodeStatus == "succeeded"
                && item.IsMetadataReviewed == false
                && item.IsUserUpload == false
                && (item.ErrorCode == null || (item.ErrorCode != reviewRequiredCode && item.ErrorCode != exhaustedCode))
                && item.UpdatedAtUtc < autoPublishStuckThreshold
                && (item.SourceProvider != null || item.AutoScore != null)
                && (
                    // 音源抓歌条目：评分开关开启且分数达到音源阈值
                    (item.SourceProvider != null
                        && sourceDownloadOptions.Value.AutoPublishEnabled
                        && item.AutoScore >= srcThreshold)
                    ||
                    // 管理员手动导入条目：评分开关开启且分数达到手动导入阈值
                    (item.SourceProvider == null
                        && libraryImportOptions.Value.AutoPublishEnabled
                        && item.AutoScore >= libThreshold)
                ))
            .OrderBy(item => item.UpdatedAtUtc)
            .OrderBy(item => item.Id)
            .Skip(offset)
            .Take(scanPageSize)
            .ToListAsync(cancellationToken);
            autoPublishCandidates.AddRange(page.Where(item => ImportPublicationRetryPolicy.CanAttempt(item, now))
                .Take(BatchLimit - autoPublishCandidates.Count));
            if (page.Count < scanPageSize) break;
        }

        foreach (var candidate in autoPublishCandidates)
        {
            var claim = await leases.TryClaimImportPublicationAsync(candidate.Id, cancellationToken);
            if (!claim.Acquired) continue;
            await using var heartbeat = leases.StartImportHeartbeat(candidate.Id, claim.AttemptId, cancellationToken);
            LibraryImportItem? item = null;
            ImportPublicationRetryPolicy.RetryState? previousRetry = null;
            Guid? previousPublishedTrackId = null;
            var releaseLease = false;
            try
            {
                item = await db.Queryable<LibraryImportItem>().FirstAsync(row => row.Id == candidate.Id, heartbeat.Token);
                previousRetry = ImportPublicationRetryPolicy.Read(item);
                previousPublishedTrackId = item.PublishedTrackId;
                if (!ImportPublicationRetryPolicy.CanAttempt(item, DateTime.UtcNow))
                {
                    item.IsMetadataReviewed = false;
                    item.Status = LibraryImportItemStatuses.PendingReview;
                    await leases.UpdateOwnedAsync(item, claim.AttemptId, heartbeat.Token);
                    releaseLease = true;
                    continue;
                }
                var publishResult = await publishService.PublishAsync(
                    item,
                    new ImportPublishContext(Guid.Empty, $"auto-publish-sweep:{item.Id:N}", IsAutomatic: true, AttemptId: claim.AttemptId),
                    forceFulfill: false,
                    overrideReason: null,
                    heartbeat.Token);
                if (publishResult.Succeeded)
                {
                    releaseLease = true;
                    logger.LogInformation("Import item {ImportItemId} auto-published via sweep (score {Score}).", item.Id, item.AutoScore);
                    totalRecovered++;
                }
                else
                {
                    item.IsMetadataReviewed = false;
                    item.Status = LibraryImportItemStatuses.PendingReview;
                    item.PublishedTrackId = previousPublishedTrackId;
                    item.UpdatedAtUtc = DateTime.UtcNow;
                    ImportPublicationRetryPolicy.RecordFailure(item, publishResult.Error!, item.UpdatedAtUtc, previousRetry);
                    await leases.UpdateOwnedAsync(item, claim.AttemptId, heartbeat.Token);
                    releaseLease = true;
                    var retry = ImportPublicationRetryPolicy.Read(item)!;
                    logger.LogWarning("Import item {ImportItemId} auto-publication failed (score {Score}): {Message}; disposition={Disposition}, attempts={Attempts}, nextRetryAtUtc={NextRetryAtUtc}.",
                        item.Id, item.AutoScore, publishResult.Error?.Message, retry.Disposition, retry.Attempts, retry.NextRetryAtUtc);
                }
            }
            catch (Exception exception) when (item is not null && !heartbeat.Token.IsCancellationRequested
                && ImportPublicationRetryPolicy.TransientFailure(exception) is not null)
            {
                // PublishAsync also performs queries and validation before its transaction catch.
                // Persist those operational failures with the same bounded policy as result failures.
                var error = ImportPublicationRetryPolicy.TransientFailure(exception)!;
                item.IsMetadataReviewed = false;
                item.Status = LibraryImportItemStatuses.PendingReview;
                item.PublishedTrackId = previousPublishedTrackId;
                item.UpdatedAtUtc = DateTime.UtcNow;
                ImportPublicationRetryPolicy.RecordFailure(item, error, item.UpdatedAtUtc, previousRetry);
                await leases.UpdateOwnedAsync(item, claim.AttemptId, heartbeat.Token);
                releaseLease = true;
                var retry = ImportPublicationRetryPolicy.Read(item)!;
                logger.LogWarning(exception,
                    "Import item {ImportItemId} auto-publication interrupted: reason={Reason}, disposition={Disposition}, attempts={Attempts}, nextRetryAtUtc={NextRetryAtUtc}.",
                    item.Id, retry.Reason, retry.Disposition, retry.Attempts, retry.NextRetryAtUtc);
            }
            finally
            {
                if (releaseLease)
                    await leases.ReleaseImportAsync(candidate.Id, claim.AttemptId, CancellationToken.None);
            }
        }

        if (totalRecovered > 0)
            logger.LogInformation("Import retry sweep recovered {Total} item(s) (failed={Failed}, autoPublish={AutoPublish}).",
                totalRecovered, failedCandidates.Count, autoPublishCandidates.Count);
    }

}
