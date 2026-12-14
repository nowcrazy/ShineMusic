using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using ShineMusic.Api.Extensions;
using static ShineMusic.Api.Application.LibraryImportDtoMapper;
using static ShineMusic.Api.Application.ImportDiagnosis;
using ShineMusic.Model.Contracts;
using ShineMusic.Model.Domain;
using ShineMusic.Model.Entities;
using ShineMusic.Model.Options;
using ShineMusic.Model.Ports;
using ShineMusic.Repository.Data;
using ShineMusic.Service;
using ShineMusic.Service.Messaging;
using SqlSugar;
using UploadOutcome = ShineMusic.Service.LibraryUploadSubmission.Outcome;

namespace ShineMusic.Api.Controllers;

/// <summary>Handles administrator uploads, review, preview, publishing, and cleanup of imported media.</summary>
[ApiController]
[Route("api/v1/admin/library")]
[Authorize(Roles = "admin")]
[FeatureGate(nameof(FeatureOptions.AdminLibraryImport))]
[Tags("Admin Library Import")]
[ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
[ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
[ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status403Forbidden)]
[ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
[ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status409Conflict)]
public sealed class LibraryImportController : ControllerBase
{
    [HttpPost("imports", Name = "UploadLibraryImportBatch")]
    public async Task<IResult> UploadBatch(
        ISqlSugarClient db,
        ImportStagingService staging,
        IRabbitMessageBus messageBus,
        IOptions<UploadOptions> uploadOptions,
        IOptions<SongRequestFulfillmentOptions> fulfillmentOptions,
        ILogger<LibraryImportController> logger,
        CancellationToken cancellationToken)
    {
        var options = uploadOptions.Value;
        if (!MediaTypeHeaderValue.TryParse(HttpContext.Request.ContentType, out var contentType) ||
            !string.Equals(contentType.MediaType.Value, "multipart/form-data", StringComparison.OrdinalIgnoreCase))
            return ApiResults.ValidationError(HttpContext, "contentType", "A multipart/form-data request is required.");

        if (HttpContext.Request.ContentLength is > 0 && HttpContext.Request.ContentLength > options.MaxBatchSizeBytes)
            return ApiResults.Error(HttpContext, StatusCodes.Status413PayloadTooLarge, ErrorCodes.UploadTooLarge, "The upload batch exceeded the configured limit.");

        Guid? requestKey = null;
        if (Request.Headers.TryGetValue("Idempotency-Key", out var header))
        {
            if (header.Count != 1 || !Guid.TryParseExact(header[0], "D", out var key) || key == Guid.Empty)
                return ApiResults.ValidationError(HttpContext, "Idempotency-Key", "Expected one non-empty UUID.");
            requestKey = key;
        }

        Guid? songRequestId = null;
        ImportStagingService.StagedResult staged;
        try
        {
            staged = await staging.StageAsync(HttpContext.Request, cancellationToken);
        }
        catch (LyricsPairingException)
        {
            return ApiResults.ValidationError(HttpContext, "files", "Lyrics pairing is ambiguous. Use one audio and one lyric file per matching name.");
        }
        catch (UploadLimitException)
        {
            return ApiResults.Error(HttpContext, StatusCodes.Status413PayloadTooLarge, ErrorCodes.UploadTooLarge, "The file or batch exceeded the configured upload limit.");
        }
        catch (EmptyUploadException)
        {
            return ApiResults.ValidationError(HttpContext, "files", "Empty files are not accepted.");
        }
        catch (UnsupportedFormatException)
        {
            return ApiResults.Error(HttpContext, StatusCodes.Status415UnsupportedMediaType, ErrorCodes.UnsupportedMediaFormat, "The file extension is not allowed.");
        }
        catch (InvalidDataException)
        {
            return ApiResults.Error(HttpContext, StatusCodes.Status413PayloadTooLarge, ErrorCodes.UploadTooLarge, "The multipart request exceeded its configured limit.");
        }
        catch (InvalidOperationException)
        {
            return ApiResults.Error(HttpContext, StatusCodes.Status500InternalServerError, ErrorCodes.InternalError, "Unable to stage the upload.");
        }

        // 未与任何音频配对的歌词文件会被忽略；显式记告警，避免用户误以为歌词已挂上。
        if (staged.OrphanLyrics.Count > 0)
            logger.LogWarning("Ignored {Count} lyrics file(s) without a matching audio track: {Orphans}.",
                staged.OrphanLyrics.Count, string.Join(", ", staged.OrphanLyrics));

        var keepStagedFiles = false;
        try
        {
            // 读取可选的 songRequestId 表单字段（表单已由暂存服务解析并缓冲）。
            var requestIdValue = staged.Form["songRequestId"].FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(requestIdValue))
            {
                if (requestIdValue.Length > 64)
                    return ApiResults.ValidationError(HttpContext, "songRequestId", "songRequestId must be at most 64 characters.");
                if (!Guid.TryParse(requestIdValue.Trim(), out var parsedRequestId))
                    return ApiResults.ValidationError(HttpContext, "songRequestId", "songRequestId must be a UUID.");
                songRequestId = parsedRequestId;
            }

            if (staged.Audio.Count == 0)
                return ApiResults.ValidationError(HttpContext, "files", "At least one audio file is required.");

            var fingerprint = requestKey.HasValue
                ? await LibraryUploadSubmission.FingerprintAsync(staged, songRequestId, cancellationToken)
                : null;
            var actor = AdminAudit.Capture(HttpContext);
            LibraryUploadSubmission.Result submission;
            await db.Ado.BeginTranAsync();
            try
            {
                submission = await LibraryUploadSubmission.SaveInTransactionAsync(db, actor, staged, songRequestId,
                    requestKey, fingerprint, cancellationToken);
                if (submission.Status == UploadOutcome.Created)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    // COMMIT can succeed even when its acknowledgement is lost. Preserve that directory
                    // until the database outcome is known. Never delete files a worker might now own.
                    keepStagedFiles = true;
                    await db.Ado.CommitTranAsync();
                }
                else
                {
                    await db.Ado.RollbackTranAsync();
                }
            }
            catch
            {
                if (keepStagedFiles)
                    logger.LogWarning("Upload commit result uncertain for batch {BatchId}. Retaining staged files for reconciliation.", staged.BatchId);
                await db.Ado.RollbackTranAsync();
                throw;
            }

            switch (submission.Status)
            {
                case UploadOutcome.KeyConflict:
                    return ApiResults.Error(HttpContext, StatusCodes.Status409Conflict, ErrorCodes.ResourceConflict,
                        "This Idempotency-Key was already used for a different upload.");
                case UploadOutcome.RequestNotFound:
                case UploadOutcome.BatchUnavailable:
                    return ApiResults.NotFound(HttpContext);
                case UploadOutcome.DuplicateAudio:
                    return ApiResults.Error(HttpContext, StatusCodes.Status409Conflict, ErrorCodes.ResourceConflict,
                        "The upload batch contains audio that is already published or being processed.");
            }
            var batch = submission.Batch!;
            foreach (var outboxId in submission.OutboxIds ?? [])
                await MessageOutboxDispatcher.TryDeliverAsync(db, messageBus, outboxId, cancellationToken);
            var requests = await LoadRequestsAsync(db, batch.Items.Select(item => item.SongRequestId), cancellationToken);
            return Results.Accepted($"/api/v1/admin/library/imports/{batch.Id}", ToDto(batch, requests, fulfillmentOptions.Value));
        }
        finally
        {
            if (!keepStagedFiles)
                staging.DeleteBatchDirectory(staged.BatchDirectory);
        }
    }

    [HttpGet("imports", Name = "ListLibraryImportBatches")]
    public async Task<IResult> ListBatches(
        ISqlSugarClient db,
        IOptions<SongRequestFulfillmentOptions> fulfillmentOptions,
        [FromQuery] string? status,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        CancellationToken cancellationToken = default)
    {
        if (!User.TryGetUserId(out var ownerId))
            return Results.Unauthorized();
        page = Math.Clamp(page, 1, 1000);
        pageSize = Math.Clamp(pageSize, 1, 1000);
        // 批次历史仅供发起人查询。跨管理员审核仍走独立的 import-items 列表。
        var query = db.Queryable<LibraryImportBatch>()
            .Where(batch => batch.CreatedByUserId == ownerId)
            .Where(batch => SqlFunc.Subqueryable<LibraryImportItem>()
                .Where(item => item.BatchId == batch.Id && !item.IsDeleted && !item.IsUserUpload).Any());
        if (!string.IsNullOrWhiteSpace(status))
            query = query.Where(batch => batch.Status == status);
        var total = await query.CountAsync(cancellationToken);
        var batches = await query
            .OrderByDescending(batch => batch.CreatedAtUtc)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(cancellationToken);
        // 批次内条目一次批量查出后内存水合（替代 Include）。
        var batchIds = batches.Select(batch => batch.Id).ToList();
        var batchItems = batchIds.Count == 0
            ? new List<LibraryImportItem>()
            : await db.Queryable<LibraryImportItem>()
                .Where(item => batchIds.Contains(item.BatchId) && !item.IsDeleted && !item.IsUserUpload)
                .ToListAsync(cancellationToken);
        var itemsByBatch = batchItems.ToLookup(item => item.BatchId);
        foreach (var batch in batches)
            batch.Items = itemsByBatch[batch.Id].ToList();
        var requests = await LoadRequestsAsync(db, batches.SelectMany(batch => batch.Items).Select(item => item.SongRequestId), cancellationToken);
        return Results.Ok(new
        {
            items = batches.Select(batch => ToDto(batch, requests, fulfillmentOptions.Value)).ToArray(),
            page,
            pageSize,
            total
        });
    }

    [HttpGet("imports/{importId:guid}", Name = "GetLibraryImportBatch")]
    public async Task<IResult> GetBatch(
        Guid importId,
        ISqlSugarClient db,
        IOptions<SongRequestFulfillmentOptions> fulfillmentOptions,
        CancellationToken cancellationToken)
    {
        if (!User.TryGetUserId(out var ownerId))
            return Results.Unauthorized();
        var batch = await db.Queryable<LibraryImportBatch>()
            .FirstAsync(item => item.Id == importId && item.CreatedByUserId == ownerId, cancellationToken);
        if (batch is null)
            return ApiResults.NotFound(HttpContext);
        batch.Items = await db.Queryable<LibraryImportItem>()
            .Where(item => item.BatchId == batch.Id && !item.IsDeleted && !item.IsUserUpload)
            .ToListAsync(cancellationToken);
        if (batch.Items.Count == 0)
            return ApiResults.NotFound(HttpContext);
        var requests = await LoadRequestsAsync(db, batch.Items.Select(item => item.SongRequestId), cancellationToken);
        return Results.Ok(ToDto(batch, requests, fulfillmentOptions.Value));
    }

    [HttpGet("import-items/{itemId:guid}", Name = "GetLibraryImportItem")]
    public async Task<IResult> GetItem(
        Guid itemId,
        ISqlSugarClient db,
        IOptions<SongRequestFulfillmentOptions> fulfillmentOptions,
        CancellationToken cancellationToken)
    {
        var item = await db.Queryable<LibraryImportItem>().FirstAsync(candidate => candidate.Id == itemId && !candidate.IsDeleted && !candidate.IsUserUpload, cancellationToken);
        if (item is null)
            return ApiResults.NotFound(HttpContext);
        var requests = await LoadRequestsAsync(db, [item.SongRequestId], cancellationToken);
        var request = item.SongRequestId is Guid requestId && requests.TryGetValue(requestId, out var matched) ? matched : null;
        return Results.Ok(ToDto(item, request, fulfillmentOptions.Value));
    }

    [HttpGet("import-items/{itemId:guid}/preview", Name = "PreviewLibraryImportItem")]
    public async Task<IResult> PreviewItem(
        Guid itemId,
        ISqlSugarClient db,
        QuarantineStoragePaths storagePaths,
        LibraryStoragePaths libraryPaths,
        CancellationToken cancellationToken)
    {
        var item = await db.Queryable<LibraryImportItem>().FirstAsync(candidate => candidate.Id == itemId && !candidate.IsUserUpload, cancellationToken);
        if (item is null)
            return ApiResults.NotFound(HttpContext);
        var storageKey = item.TranscodedStorageKey ?? item.SourceStorageKey;
        if (storagePaths.TryResolve(storageKey, out var path) && System.IO.File.Exists(path))
            return Results.File(path, GetAudioContentType(
                item.TranscodedStorageKey is null || item.TranscodedStorageKey == item.SourceStorageKey
                    ? item.Container : item.TranscodeFormat ?? "m4a"), enableRangeProcessing: true);

        // 已发布的管理端导入：隔离区清理后回退到正式曲库资产。
        if (item.PublishedTrackId is null)
            return ApiResults.NotFound(HttpContext);
        var asset = await db.Queryable<MediaAsset>()
            .Where(candidate => candidate.TrackId == item.PublishedTrackId.Value && candidate.IsPublished)
            .OrderByDescending(candidate => candidate.IsPrimary)
            .Select(candidate => new { candidate.StorageKey, candidate.Container })
            .FirstAsync(cancellationToken);
        if (asset is null || !libraryPaths.TryResolve(asset.StorageKey, out path) || !System.IO.File.Exists(path))
            return ApiResults.NotFound(HttpContext);
        return Results.File(path, GetAudioContentType(asset.Container), enableRangeProcessing: true);
    }

    [HttpPatch("import-items/{itemId:guid}", Name = "UpdateLibraryImportItem")]
    public async Task<IResult> UpdateItem(
        Guid itemId,
        UpdateImportItemRequest update,
        ISqlSugarClient db,
        IOptions<SongRequestFulfillmentOptions> fulfillmentOptions,
        CancellationToken cancellationToken,
        [FromServices] IOptions<SourceDownloadOptions>? sourceOptions = null)
    {
        var item = await db.Queryable<LibraryImportItem>().FirstAsync(candidate => candidate.Id == itemId && !candidate.IsUserUpload, cancellationToken);
        if (item is null)
            return ApiResults.NotFound(HttpContext);
        var snapshot = ImportItemEditSnapshot.Capture(item);
        if (HasActiveLease(item))
            return ApiResults.Conflict(HttpContext, "This import item is currently owned by a media worker.");
        if (LibraryImportStateMachine.IsImmutable(item.Status))
            return ApiResults.Conflict(HttpContext, "This import item can no longer be edited.");
        if (update.Title is not null && (string.IsNullOrWhiteSpace(update.Title) || update.Title.Trim().Length > 300))
            return ApiResults.ValidationError(HttpContext, "title", "Title must be between 1 and 300 characters.");
        if (update.Artists is { Count: > 10 } || update.Artists?.Any(artist => string.IsNullOrWhiteSpace(artist) || artist.Trim().Length > 200) == true)
            return ApiResults.ValidationError(HttpContext, "artists", "At most 10 non-empty artist names of 200 characters are allowed.");
        if (update.AlbumTitle?.Length > 300 || update.Genres is { Count: > 30 } || update.Genres?.Any(genre => genre.Trim().Length > 100) == true)
            return ApiResults.ValidationError(HttpContext, "metadata", "Album or genre metadata exceeds its limit.");
        if (update.RegionCategory?.Trim().Length > 32)
            return ApiResults.ValidationError(HttpContext, "regionCategory", "Region category must be at most 32 characters.");
        if (!string.IsNullOrWhiteSpace(update.RegionCategory)
            && update.RegionCategory.Trim() is not ("华语" or "欧美" or "日韩" or "其他"))
            return ApiResults.ValidationError(HttpContext, "regionCategory", "Choose 华语, 欧美, 日韩 or 其他.");
        if (update.Lyrics?.Length > 20000 || update.TranslatedLyrics?.Length > 20000)
            return ApiResults.ValidationError(HttpContext, "lyrics", "Each lyric must be at most 20000 characters.");
        if (!string.IsNullOrWhiteSpace(update.TranslatedLyrics) &&
            string.IsNullOrWhiteSpace(update.Lyrics ?? item.Lyrics))
            return ApiResults.ValidationError(HttpContext, "translatedLyrics", "Add the original lyrics before a translation.");

        if (!string.IsNullOrWhiteSpace(update.ReleaseDate) && !DateOnly.TryParseExact(update.ReleaseDate,
                "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out _))
            return ApiResults.ValidationError(HttpContext, "releaseDate", "Use yyyy-MM-dd or an empty string to clear.");
        if (!string.IsNullOrWhiteSpace(update.ReleaseDate) && update.ReleaseYear is > 0
            && !update.ReleaseDate.StartsWith(update.ReleaseYear.Value.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal))
            return ApiResults.ValidationError(HttpContext, "releaseDate", "Release date and year must agree.");
        if (!string.IsNullOrWhiteSpace(update.Isrc) && !System.Text.RegularExpressions.Regex.IsMatch(update.Isrc.Trim().ToUpperInvariant(), "^[A-Z]{2}[A-Z0-9]{3}[0-9]{7}$"))
            return ApiResults.ValidationError(HttpContext, "isrc", "ISRC must contain 12 letters/digits in standard form.");
        if (update.AlbumArtists is { Count: > 10 } || update.AlbumArtists?.Any(v => string.IsNullOrWhiteSpace(v) || v.Length > 200) == true
            || update.OriginalGenres is { Count: > 30 } || update.OriginalGenres?.Any(v => string.IsNullOrWhiteSpace(v) || v.Length > 100) == true)
            return ApiResults.ValidationError(HttpContext, "metadata", "Album artists or original genres exceed limits.");
        if (!ExtensionMetadataDocument.IsValid(update.ExtensionMetadata))
            return ApiResults.ValidationError(HttpContext, "extensionMetadata", "Extension metadata must contain at most 50 named fields and 16 KB of JSON.");
        item.Title = update.Title?.Trim() ?? item.Title;
        if (update.Artists is not null)
            item.ArtistsJson = JsonSerializer.Serialize(update.Artists.Select(artist => artist.Trim()).Distinct(StringComparer.OrdinalIgnoreCase));
        if (update.AlbumTitle is not null)
            item.AlbumTitle = string.IsNullOrWhiteSpace(update.AlbumTitle) ? null : update.AlbumTitle.Trim();
        // 歌词：显式传空字符串表示清空，不传(null)表示保持原值。
        // 一旦人工改动，来源统一标记为 manual，避免沿用此前的自动匹配标记。
        if (update.Lyrics is not null)
        {
            var lyrics = string.IsNullOrWhiteSpace(update.Lyrics) ? null : update.Lyrics.Trim();
            if (!string.Equals(item.Lyrics, lyrics, StringComparison.Ordinal))
                ImportLyrics.ClearTranslation(item);
            item.Lyrics = lyrics;
            item.LyricsSource = lyrics is null ? null : LyricsSources.Manual;
            item.LyricsConfidence = lyrics is null ? null : 1.0;
            item.LyricsProviderId = null;
        }
        if (update.TranslatedLyrics is not null)
        {
            ImportLyrics.ClearTranslation(item);
            if (!string.IsNullOrWhiteSpace(update.TranslatedLyrics))
            {
                item.TranslatedLyrics = update.TranslatedLyrics.Trim();
                item.TranslationSource = LyricsSources.Manual;
            }
            MetadataMerge.Manual(item, "translatedLyrics", item.TranslatedLyrics);
        }
        if (update.TrackNumber.HasValue) item.TrackNumber = update.TrackNumber.Value > 0 ? update.TrackNumber : null;
        if (update.DiscNumber.HasValue) item.DiscNumber = update.DiscNumber.Value > 0 ? update.DiscNumber : null;
        if (update.ReleaseYear.HasValue) item.ReleaseYear = update.ReleaseYear.Value is >= 1800 and <= 2200 ? update.ReleaseYear : null;
        if (update.Genres is not null)
            item.GenresJson = JsonSerializer.Serialize(update.Genres.Select(genre => genre.Trim()).Where(genre => genre.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase));
        if (update.SongRequestId.HasValue)
        {
            if (!await db.Queryable<SongRequestRecord>().AnyAsync(request => request.Id == update.SongRequestId.Value, cancellationToken))
                return ApiResults.NotFound(HttpContext);
            item.SongRequestId = update.SongRequestId;
        }
        if (update.ReleaseDate is not null) item.ReleaseDate = string.IsNullOrWhiteSpace(update.ReleaseDate) ? null : update.ReleaseDate.Trim();
        if (!string.IsNullOrWhiteSpace(update.ReleaseDate))
        {
            item.ReleaseYear = int.Parse(update.ReleaseDate[..4], System.Globalization.CultureInfo.InvariantCulture);
            MetadataMerge.Manual(item, "releaseYear", item.ReleaseYear);
        }
        else if (update.ReleaseYear.HasValue && item.ReleaseDate is { } oldDate &&
            (item.ReleaseYear is null || !oldDate.StartsWith(item.ReleaseYear.Value.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal)))
        {
            item.ReleaseDate = null;
            MetadataMerge.Manual(item, "releaseDate", null);
        }
        if (update.Isrc is not null) item.Isrc = string.IsNullOrWhiteSpace(update.Isrc) ? null : update.Isrc.Trim().ToUpperInvariant();
        if (update.AlbumArtists is not null) item.AlbumArtistsJson = JsonSerializer.Serialize(update.AlbumArtists.Select(v => v.Trim()).Distinct());
        if (update.OriginalGenres is not null) item.OriginalGenresJson = JsonSerializer.Serialize(update.OriginalGenres.Select(v => v.Trim()).Distinct());
        if (update.ExtensionMetadata is not null)
            item.ExtensionMetadataJson = ExtensionMetadataDocument.Write(update.ExtensionMetadata);
        if (update.RegionCategory is not null)
        {
            item.RegionCategory = string.IsNullOrWhiteSpace(update.RegionCategory) ? null : update.RegionCategory.Trim();
            MetadataMerge.Manual(item, "regionCategory", item.RegionCategory);
        }
        if (update.Title is not null) MetadataMerge.Manual(item, "title", item.Title);
        if (update.Artists is not null) MetadataMerge.Manual(item, "artists", DeserializeList(item.ArtistsJson));
        if (update.AlbumTitle is not null) MetadataMerge.Manual(item, "album", item.AlbumTitle);
        if (update.ReleaseYear.HasValue) MetadataMerge.Manual(item, "releaseYear", item.ReleaseYear);
        if (update.TrackNumber.HasValue) MetadataMerge.Manual(item, "trackNumber", item.TrackNumber);
        if (update.DiscNumber.HasValue) MetadataMerge.Manual(item, "discNumber", item.DiscNumber);
        if (update.Genres is not null) MetadataMerge.Manual(item, "genres", DeserializeList(item.GenresJson));
        if (update.Lyrics is not null) MetadataMerge.Manual(item, "lyrics", item.Lyrics);
        if (update.ReleaseDate is not null) MetadataMerge.Manual(item, "releaseDate", item.ReleaseDate);
        if (update.Isrc is not null) MetadataMerge.Manual(item, "isrc", item.Isrc);
        if (update.AlbumArtists is not null) MetadataMerge.Manual(item, "albumArtists", MetadataMerge.List(item.AlbumArtistsJson));
        if (update.OriginalGenres is not null) MetadataMerge.Manual(item, "originalGenres", MetadataMerge.List(item.OriginalGenresJson));
        await RecalculateScoreAsync(db, item, sourceOptions, cancellationToken);
        item.IsMetadataReviewed = LibraryImportStateMachine.IsMetadataComplete(item.Title, PublishGate.DeserializeList(item.ArtistsJson).Count);
        item.Status = LibraryImportStateMachine.StatusAfterReview(item.Status, item.IsMetadataReviewed);
        item.UpdatedAtUtc = DateTime.UtcNow;
        // 条目更新 + 审计同事务提交。
        await db.Ado.BeginTranAsync();
        try
        {
            if (!await TrySaveUnownedAsync(db, item, snapshot, cancellationToken))
            {
                await db.Ado.RollbackTranAsync();
                return ApiResults.Conflict(HttpContext, "The import item changed; reload before editing.");
            }
            AdminAudit.Add(HttpContext, db, "library_import_item.updated", "import_item", item.Id, new { fields = new[] { "metadata" } });
            await db.Ado.CommitTranAsync();
        }
        catch
        {
            await db.Ado.RollbackTranAsync();
            throw;
        }
        return Results.Ok(await ToDtoAsync(item, db, fulfillmentOptions.Value, cancellationToken));
    }

    /// <summary>
    /// 一键补全：对单个导入项即时调度「歌词链（内嵌→旁挂→LRCLIB→酷狗→咪咕）+ iTunes 元数据」两条外部源，
    /// 只补空字段、不覆盖人工已填内容，补齐后立即落库并把更新后的条目返回给审核界面刷新表单。
    /// </summary>
    [HttpPost("import-items/{itemId:guid}/enrich", Name = "EnrichLibraryImportItem")]
    public async Task<IResult> EnrichItem(
        Guid itemId,
        ISqlSugarClient db,
        ILyricsResolver lyricsResolver,
        ImportMetadataEnricher metadataEnricher,
        QuarantineStoragePaths storagePaths,
        IOptions<SongRequestFulfillmentOptions> fulfillmentOptions,
        CancellationToken cancellationToken,
        [FromServices] IOptions<SourceDownloadOptions>? sourceOptions = null,
        [FromServices] IAudioStorage? audioStorage = null)
    {
        var item = await db.Queryable<LibraryImportItem>().FirstAsync(candidate => candidate.Id == itemId && !candidate.IsUserUpload, cancellationToken);
        if (item is null)
            return ApiResults.NotFound(HttpContext);
        var snapshot = ImportItemEditSnapshot.Capture(item);
        if (HasActiveLease(item))
            return ApiResults.Conflict(HttpContext, "This import item is currently owned by a media worker.");
        if (LibraryImportStateMachine.IsImmutable(item.Status))
            return ApiResults.Conflict(HttpContext, "This import item can no longer be edited.");

        var before = ImportDiagnosisSnapshot.Capture(item);
        var sourceTask = await db.Queryable<ExternalDownloadTask>()
            .FirstAsync(task => task.ImportItemId == item.Id, cancellationToken);
        var local = await ImportCatalog.LookupAsync(db, audioStorage, item, sourceTask, cancellationToken);
        var filled = new List<string>();

        // 原文和译文分别补空；人工原文也可继续查译文，但绝不覆盖。
        var shouldResolveLyrics = string.IsNullOrWhiteSpace(item.Lyrics)
            ? !MetadataMerge.Locked(item, "lyrics")
            : string.IsNullOrWhiteSpace(item.TranslatedLyrics) && !MetadataMerge.Locked(item, "translatedLyrics");
        if (shouldResolveLyrics)
        {
            storagePaths.TryResolve(item.SourceStorageKey, out var sourcePath);
            var match = await lyricsResolver.ResolveAsync(
                LibraryImportJob.CreateLyricsQuery(item, item.Lyrics, sourcePath, sourceTask),
                cancellationToken);
            filled.AddRange(ImportLyrics.ApplyMatch(item, match));
        }

        var priorAudit = item.MetadataAuditJson;
        var priorWarnings = item.WarningsJson;
        filled.AddRange(await metadataEnricher.EnrichFieldsAsync(item, cancellationToken));

        if (filled.Count > 0 || item.MetadataAuditJson != priorAudit || item.WarningsJson != priorWarnings)
        {
            await RecalculateScoreAsync(db, item, sourceOptions, cancellationToken);
            // 补全不是人工审核；保留原审核状态，冲突由管理员明确确认。
            item.UpdatedAtUtc = DateTime.UtcNow;
            // 条目更新 + 审计同事务提交。
            await db.Ado.BeginTranAsync();
            try
            {
                if (!await TrySaveUnownedAsync(db, item, snapshot, cancellationToken))
                {
                    await db.Ado.RollbackTranAsync();
                    return ApiResults.Conflict(HttpContext, "The import item changed; reload before enriching.");
                }
                AdminAudit.Add(HttpContext, db, "library_import_item.enriched", "import_item", item.Id, new { fields = filled });
                await db.Ado.CommitTranAsync();
            }
            catch
            {
                await db.Ado.RollbackTranAsync();
                throw;
            }
        }

        var dto = await ToDtoAsync(item, db, fulfillmentOptions.Value, cancellationToken);
        var missing = MissingDiagnosisFields(item, storagePaths, includeLyrics: true);
        var skipped = filled.Count > 0 ? Array.Empty<string>()
            : missing.Count == 0 ? ["no_missing_fields"] : ["no_source_match"];
        var diagnosis = BuildDiagnosis(before, item, local, filled, missing, skipped,
            sourceTask, action: "pending_review", published: false, error: null);
        return Results.Ok(new EnrichImportItemResultDto(dto, filled, diagnosis));
    }

    /// <summary>
    /// 上传歌词文件（.lrc / .txt）并解析内容写入导入条目。
    /// 自动检测格式：内容含 [mm:ss] 时间轴标记则按 LRC 处理，否则为纯文本。
    /// </summary>
    [HttpPost("import-items/{itemId:guid}/lyrics-file", Name = "UploadImportItemLyricsFile")]
    public async Task<IResult> UploadLyricsFile(
        Guid itemId,
        ISqlSugarClient db,
        IOptions<SongRequestFulfillmentOptions> fulfillmentOptions,
        CancellationToken cancellationToken,
        [FromServices] IOptions<SourceDownloadOptions>? sourceOptions = null)
    {
        var item = await db.Queryable<LibraryImportItem>().FirstAsync(candidate => candidate.Id == itemId && !candidate.IsUserUpload, cancellationToken);
        if (item is null)
            return ApiResults.NotFound(HttpContext);
        var snapshot = ImportItemEditSnapshot.Capture(item);
        if (HasActiveLease(item))
            return ApiResults.Conflict(HttpContext, "This import item is currently owned by a media worker.");
        if (LibraryImportStateMachine.IsImmutable(item.Status))
            return ApiResults.Conflict(HttpContext, "This import item can no longer be edited.");

        if (!MediaTypeHeaderValue.TryParse(HttpContext.Request.ContentType, out var contentType) ||
            !string.Equals(contentType.MediaType.Value, "multipart/form-data", StringComparison.OrdinalIgnoreCase))
            return ApiResults.ValidationError(HttpContext, "contentType", "A multipart/form-data request is required.");

        var form = await HttpContext.Request.ReadFormAsync(cancellationToken);
        var file = form.Files.Count > 0 ? form.Files[0] : null;
        if (file is null || file.Length == 0)
            return ApiResults.ValidationError(HttpContext, "file", "A lyrics file is required.");

        var extension = Path.GetExtension(file.FileName).TrimStart('.').ToLowerInvariant();
        if (extension is not ("lrc" or "txt"))
            return ApiResults.Error(HttpContext, StatusCodes.Status415UnsupportedMediaType, ErrorCodes.UnsupportedMediaFormat, "Only .lrc and .txt lyrics files are supported.");

        string content;
        await using (var stream = file.OpenReadStream())
        using (var reader = new StreamReader(stream, detectEncodingFromByteOrderMarks: true))
        {
            content = await reader.ReadToEndAsync(cancellationToken);
        }
        if (string.IsNullOrWhiteSpace(content))
            return ApiResults.ValidationError(HttpContext, "file", "The lyrics file is empty.");

        if (!string.Equals(item.Lyrics, content.Trim(), StringComparison.Ordinal))
            ImportLyrics.ClearTranslation(item);
        item.Lyrics = content.Trim();
        // 人工上传的歌词文件，来源标记为 manual，置信度视为最高。
        item.LyricsSource = LyricsSources.Manual;
        item.LyricsConfidence = 1.0;
        item.LyricsProviderId = null;
        await RecalculateScoreAsync(db, item, sourceOptions, cancellationToken);
        item.UpdatedAtUtc = DateTime.UtcNow;
        // 条目更新 + 审计同事务提交。
        await db.Ado.BeginTranAsync();
        try
        {
            if (!await TrySaveUnownedAsync(db, item, snapshot, cancellationToken))
            {
                await db.Ado.RollbackTranAsync();
                return ApiResults.Conflict(HttpContext, "The import item changed; reload before updating lyrics.");
            }
            AdminAudit.Add(HttpContext, db, "library_import_item.lyrics_uploaded", "import_item", item.Id, new { extension, length = content.Length });
            await db.Ado.CommitTranAsync();
        }
        catch
        {
            await db.Ado.RollbackTranAsync();
            throw;
        }
        return Results.Ok(await ToDtoAsync(item, db, fulfillmentOptions.Value, cancellationToken));
    }

    [HttpPost("import-items/{itemId:guid}/publish", Name = "PublishLibraryImportItem")]
    public async Task<IResult> PublishItem(
        Guid itemId,
        [FromQuery] bool forceFulfill,
        [FromQuery] string? overrideReason,
        ISqlSugarClient db,
        ImportPublishService publisher,
        CancellationToken cancellationToken)
    {
        var item = await db.Queryable<LibraryImportItem>().FirstAsync(candidate => candidate.Id == itemId && !candidate.IsUserUpload, cancellationToken);
        if (item is null)
            return ApiResults.NotFound(HttpContext);

        // 核心发布逻辑（建 Track、资产落库、点歌联动、事务与清理）在 ImportPublishService 中，
        // 与「外部音源评分直通自动发布」共用同一条路径。
        var actorId = Guid.Parse(HttpContext.User.FindFirstValue("sub")!);
        var result = await publisher.PublishAsync(
            item,
            new ImportPublishContext(actorId, HttpContext.TraceIdentifier, IsAutomatic: false),
            forceFulfill,
            overrideReason,
            cancellationToken);
        if (result.Error is { } error)
            return error.Kind switch
            {
                ImportPublishErrorKind.NotFound => ApiResults.NotFound(HttpContext),
                ImportPublishErrorKind.Validation => ApiResults.ValidationError(HttpContext, error.Field ?? "metadata", error.Message),
                ImportPublishErrorKind.Coded => ApiResults.Error(HttpContext, StatusCodes.Status409Conflict, error.Code ?? ErrorCodes.ResourceConflict, error.Message),
                ImportPublishErrorKind.Internal => ApiResults.Error(HttpContext, StatusCodes.Status500InternalServerError, error.Code ?? ErrorCodes.InternalError, error.Message),
                _ => ApiResults.Conflict(HttpContext, error.Message)
            };
        return Results.Ok(new PublishImportItemResultDto(result.TrackId!.Value, result.Status!));
    }

    /// <summary>
    /// 批量发布所有「自动发布候选」条目：pending_review + AutoScore ≥ 阈值 + 转码成功 + 非用户上传。
    /// 管理员在审核面板点「一键发布高分」时调用；逐条走 ImportPublishService.PublishAsync，
    /// 失败条目记录原因后继续下一条，最终返回成功/失败明细供前端展示。
    /// </summary>
    [HttpPost("import-items/bulk-publish-candidates", Name = "BulkPublishImportCandidates")]
    public async Task<IResult> BulkPublishCandidates(
        [FromQuery] int? threshold,
        ISqlSugarClient db,
        ImportPublishService publisher,
        IOptions<SourceDownloadOptions> sourceOptions,
        IOptions<LibraryImportOptions> importOptions,
        CancellationToken cancellationToken)
    {
        var actorId = Guid.Parse(HttpContext.User.FindFirstValue("sub")!);
        var traceId = HttpContext.TraceIdentifier;

        // 阈值优先 SourceDownload（音源抓歌），fallback LibraryImport（手动上传），最低 50
        var effectiveThreshold = threshold ?? Math.Max(50, sourceOptions.Value.AutoPublishThreshold);

        var candidates = await db.Queryable<LibraryImportItem>()
            .Where(item =>
                item.Status == LibraryImportItemStatuses.PendingReview &&
                item.AutoScore >= effectiveThreshold &&
                item.TranscodeStatus == "succeeded" &&
                !item.IsUserUpload &&
                item.IsMetadataReviewed &&
                !string.IsNullOrWhiteSpace(item.TranscodedStorageKey))
            .ToListAsync(cancellationToken);

        if (candidates.Count == 0)
            return Results.Ok(new BulkPublishResultDto(0, 0, Array.Empty<BulkPublishItemResult>()));

        var results = new List<BulkPublishItemResult>(candidates.Count);
        var success = 0;
        foreach (var item in candidates)
        {
            try
            {
                var publishResult = await publisher.PublishAsync(
                    item,
                    new ImportPublishContext(actorId, traceId, IsAutomatic: false),
                    forceFulfill: false,
                    overrideReason: null,
                    cancellationToken);

                if (publishResult.Error is null)
                {
                    success++;
                    results.Add(new BulkPublishItemResult(item.Id, item.DisplayName, true, publishResult.TrackId, null));
                }
                else
                {
                    results.Add(new BulkPublishItemResult(item.Id, item.DisplayName, false, null, publishResult.Error.Message));
                }
            }
            catch (Exception ex)
            {
                results.Add(new BulkPublishItemResult(item.Id, item.DisplayName, false, null, ex.Message));
            }
        }

        return Results.Ok(new BulkPublishResultDto(candidates.Count, success, results.ToArray()));
    }

    /// <summary>Explicitly re-enrich, validate and publish every unreviewed administrator import.</summary>
    [HttpPost("import-items/rematch-publish", Name = "RematchPublishImportItems")]
    public async Task<IResult> RematchPublishItems(
        ISqlSugarClient db,
        ImportPublishService publisher,
        ShineMusic.Service.Media.MediaTaskLeaseService leases,
        ILyricsResolver lyricsResolver,
        ImportMetadataEnricher metadataEnricher,
        QuarantineStoragePaths storagePaths,
        ILogger<LibraryImportController> logger,
        CancellationToken cancellationToken)
    {
        var actorId = Guid.Parse(HttpContext.User.FindFirstValue("sub")!);
        // Snapshot IDs over the whole server queue; page/search filters intentionally do not apply.
        var candidates = await db.Queryable<LibraryImportItem>()
            .Where(item => !item.IsDeleted && !item.IsUserUpload && item.PublishedTrackId == null
                && item.Status == LibraryImportItemStatuses.PendingReview)
            .OrderBy(item => item.CreatedAtUtc).OrderBy(item => item.Id)
            .Select(item => new { item.Id, item.DisplayName }).ToListAsync(cancellationToken);
        var results = new List<BulkPublishItemResult>(candidates.Count);
        foreach (var candidate in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var claim = await leases.TryClaimImportRematchAsync(candidate.Id, cancellationToken);
            if (!claim.Acquired)
            {
                results.Add(new(candidate.Id, candidate.DisplayName, false, null, "条目正在处理或状态已改变，请稍后刷新。"));
                continue;
            }
            await using var heartbeat = leases.StartImportHeartbeat(candidate.Id, claim.AttemptId, cancellationToken);
            var itemToken = heartbeat.Token;
            LibraryImportItem? item = null;
            try
            {
                item = await db.Queryable<LibraryImportItem>().FirstAsync(row => row.Id == candidate.Id, itemToken);
                var sourceTask = item.SourceProvider is null ? null
                    : await db.Queryable<ExternalDownloadTask>().FirstAsync(task => task.ImportItemId == item.Id, itemToken);
                if (!MetadataMerge.Locked(item, "lyrics") && string.IsNullOrWhiteSpace(item.Lyrics))
                {
                    storagePaths.TryResolve(item.SourceStorageKey, out var sourcePath);
                    var match = await lyricsResolver.ResolveAsync(LibraryImportJob.CreateLyricsQuery(item, item.Lyrics, sourcePath, sourceTask), itemToken);
                    ImportLyrics.ApplyMatch(item, match);
                }
                await metadataEnricher.EnrichFieldsAsync(item, itemToken);
                await leases.UpdateOwnedAsync(item, claim.AttemptId, itemToken, rematch: true);
                var result = await publisher.PublishAsync(item,
                    new ImportPublishContext(actorId, HttpContext.TraceIdentifier, false, claim.AttemptId, IsRematch: true),
                    false, null, itemToken);
                if (result.Error is { } error)
                {
                    // Publication can mutate its in-memory entity before a transaction rolls back.
                    // Reload the durable row rather than persisting an uncommitted Published state.
                    item = await db.Queryable<LibraryImportItem>().FirstAsync(row => row.Id == candidate.Id, itemToken);
                    item.ErrorMessage = error.Message.Length > 1000 ? error.Message[..1000] : error.Message;
                    await leases.UpdateOwnedAsync(item, claim.AttemptId, itemToken, rematch: true);
                }
                results.Add(new(item.Id, item.DisplayName, result.Succeeded, result.TrackId, result.Error?.Message));
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Rematch publish failed for {ImportItemId}.", candidate.Id);
                results.Add(new(candidate.Id, candidate.DisplayName, false, null, "重新校验入库失败，请检查文件和服务状态后重试。"));
            }
            finally
            {
                await leases.ReleaseImportAsync(candidate.Id, claim.AttemptId, CancellationToken.None);
            }
        }
        return Results.Ok(new BulkPublishResultDto(candidates.Count, results.Count(item => item.Published), results));
    }

    /// <summary>
    /// 批量审核导入条目：一次请求对多个条目执行「通过」或「拒绝」。
    /// - approve：置为元数据已审核 + ready_to_publish（与单条 PATCH 路径一致）。
    /// - reject：置为新终态 identity_rejected（不进入后台自动重试扫描），reason 必填并写入审计日志。
    /// 逐条独立处理，失败条目记录原因后继续下一条，最终返回成功/失败明细供前端展示。
    /// </summary>
    [HttpPost("import-items/bulk-review", Name = "BulkReviewImportItems")]
    public async Task<IResult> BulkReviewItems(
        BulkReviewRequestDto request,
        ISqlSugarClient db,
        QuarantineStoragePaths storagePaths,
        CancellationToken cancellationToken)
    {
        if (request.ItemIds is null || request.ItemIds.Count == 0)
            return ApiResults.ValidationError(HttpContext, "itemIds", "At least one item ID is required.");
        if (string.IsNullOrWhiteSpace(request.Action) ||
            !string.Equals(request.Action.Trim(), "approve", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(request.Action.Trim(), "reject", StringComparison.OrdinalIgnoreCase))
            return ApiResults.ValidationError(HttpContext, "action", "Action must be 'approve' or 'reject'.");
        var action = request.Action.Trim().ToLowerInvariant();
        if (action == "reject" && string.IsNullOrWhiteSpace(request.Reason))
            return ApiResults.ValidationError(HttpContext, "reason", "A reason is required when rejecting items.");

        var distinctIds = request.ItemIds.Distinct().ToList();
        var items = await db.Queryable<LibraryImportItem>()
            .Where(item => distinctIds.Contains(item.Id) && !item.IsDeleted && !item.IsUserUpload)
            .ToListAsync(cancellationToken);

        // 找不到的 Id 单独标记为失败。
        var foundIds = items.Select(item => item.Id).ToHashSet();
        var results = new List<BulkReviewItemResultDto>(distinctIds.Count);
        var success = 0;

        foreach (var itemId in distinctIds)
        {
            if (!foundIds.Contains(itemId))
            {
                results.Add(new BulkReviewItemResultDto(itemId, "(not found)", false, "Item not found."));
                continue;
            }
        }

        foreach (var item in items)
        {
            try
            {
                var snapshot = ImportItemEditSnapshot.Capture(item);
                if (HasActiveLease(item))
                {
                    results.Add(new BulkReviewItemResultDto(item.Id, item.DisplayName, false, "Item is currently owned by a media worker."));
                    continue;
                }
                if (action == "approve")
                {
                    if (LibraryImportStateMachine.IsImmutable(item.Status))
                    {
                        results.Add(new BulkReviewItemResultDto(item.Id, item.DisplayName, false, "Item is in an immutable state."));
                        continue;
                    }
                    item.IsMetadataReviewed = LibraryImportStateMachine.IsMetadataComplete(
                        item.Title, PublishGate.DeserializeList(item.ArtistsJson).Count);
                    item.Status = LibraryImportStateMachine.StatusAfterReview(item.Status, item.IsMetadataReviewed);
                    item.UpdatedAtUtc = DateTime.UtcNow;
                    await db.Ado.BeginTranAsync();
                    try
                    {
                        if (!await TrySaveUnownedAsync(db, item, snapshot, cancellationToken))
                        {
                            await db.Ado.RollbackTranAsync();
                            results.Add(new BulkReviewItemResultDto(item.Id, item.DisplayName, false, "Item changed; reload before reviewing."));
                            continue;
                        }
                        AdminAudit.Add(HttpContext, db, "library_import_item.bulk_approved", "import_item", item.Id);
                        await db.Ado.CommitTranAsync();
                    }
                    catch
                    {
                        await db.Ado.RollbackTranAsync();
                        throw;
                    }
                    success++;
                    results.Add(new BulkReviewItemResultDto(item.Id, item.DisplayName, true, null));
                }
                else // reject
                {
                    if (!LibraryImportStateMachine.CanDiscard(item.Status))
                    {
                        results.Add(new BulkReviewItemResultDto(item.Id, item.DisplayName, false, "Item cannot be discarded in its current state."));
                        continue;
                    }
                    item.Status = LibraryImportItemStatuses.IdentityRejected;
                    item.UpdatedAtUtc = DateTime.UtcNow;
                    await db.Ado.BeginTranAsync();
                    try
                    {
                        if (!await TrySaveUnownedAsync(db, item, snapshot, cancellationToken))
                        {
                            await db.Ado.RollbackTranAsync();
                            results.Add(new BulkReviewItemResultDto(item.Id, item.DisplayName, false, "Item changed; reload before rejecting."));
                            continue;
                        }
                        AdminAudit.Add(HttpContext, db, "library_import_item.identity_rejected", "import_item", item.Id,
                            new { reason = request.Reason?.Trim() });
                        await db.Ado.CommitTranAsync();
                    }
                    catch
                    {
                        await db.Ado.RollbackTranAsync();
                        throw;
                    }
                    // 清理隔离区文件（与单条拒绝端点一致）。
                    DeleteStorageKey(storagePaths, item.SourceStorageKey);
                    if (item.TranscodedStorageKey is not null) DeleteStorageKey(storagePaths, item.TranscodedStorageKey);
                    if (item.ArtworkStorageKey is not null) DeleteStorageKey(storagePaths, item.ArtworkStorageKey);
                    await ImportPublishService.UpdateBatchStatusAsync(db, item.BatchId, cancellationToken);
                    success++;
                    results.Add(new BulkReviewItemResultDto(item.Id, item.DisplayName, true, null));
                }
            }
            catch (Exception ex)
            {
                results.Add(new BulkReviewItemResultDto(item.Id, item.DisplayName, false, ex.Message));
            }
        }

        return Results.Ok(new BulkReviewResultDto(distinctIds.Count, success, results.ToArray()));
    }

    [HttpDelete("import-items/{itemId:guid}/song-request", Name = "UnlinkImportItemSongRequest")]
    public async Task<IResult> UnlinkSongRequest(
        Guid itemId,
        ISqlSugarClient db,
        IOptions<SongRequestFulfillmentOptions> fulfillmentOptions,
        CancellationToken cancellationToken)
    {
        var item = await db.Queryable<LibraryImportItem>().FirstAsync(candidate => candidate.Id == itemId && !candidate.IsUserUpload, cancellationToken);
        if (item is null)
            return ApiResults.NotFound(HttpContext);
        var snapshot = ImportItemEditSnapshot.Capture(item);
        if (HasActiveLease(item))
            return ApiResults.Conflict(HttpContext, "This import item is currently owned by a media worker.");
        if (item.SongRequestId is null)
            return Results.NoContent();

        // 解除“本次导入满足某条点歌”的关联；不影响已发布曲目，仅避免发布时误把需求标记为已满足。
        item.SongRequestId = null;
        item.UpdatedAtUtc = DateTime.UtcNow;
        // 条目更新 + 审计同事务提交。
        await db.Ado.BeginTranAsync();
        try
        {
            if (!await TrySaveUnownedAsync(db, item, snapshot, cancellationToken))
            {
                await db.Ado.RollbackTranAsync();
                return ApiResults.Conflict(HttpContext, "The import item changed; reload before unlinking the request.");
            }
            AdminAudit.Add(HttpContext, db, "library_import_item.song_request_unlinked", "import_item", item.Id);
            await db.Ado.CommitTranAsync();
        }
        catch
        {
            await db.Ado.RollbackTranAsync();
            throw;
        }
        return Results.Ok(await ToDtoAsync(item, db, fulfillmentOptions.Value, cancellationToken));
    }

    /// <summary>
    /// 管理端导入条目列表：仅包含非用户上传条目，用户公共候选通过独立页面审核。
    /// 附带上批次上传者信息，供审核界面展示来源；支持按 标题/评分/状态/时长/创建时间 排序。
    /// </summary>
    /// <param name="sort">排序字段：created（默认）/ title / score / status / duration。</param>
    /// <param name="order">排序方向：desc（默认）/ asc。</param>
    /// <param name="db">数据库上下文。</param>
    /// <param name="fulfillmentOptions">点歌履约配置（用于附带可发布信息）。</param>
    /// <param name="status">条目状态过滤，空表示全部。</param>
    /// <param name="q">关键词：匹配曲名 / 艺人 / 专辑 / 源文件名，空表示不过滤。</param>
    /// <param name="page">页码，默认 1。</param>
    /// <param name="pageSize">每页条数，1~1000，默认 20。</param>
    /// <param name="cancellationToken">请求取消令牌。</param>
    [HttpGet("import-items", Name = "ListLibraryImportItems")]
    public async Task<IResult> ListItems(
        ISqlSugarClient db,
        IOptions<SongRequestFulfillmentOptions> fulfillmentOptions,
        [FromQuery] string? status,
        [FromQuery] string? q,
        [FromQuery] string? sort,
        [FromQuery] string? order,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        CancellationToken cancellationToken = default)
    {
        page = Math.Clamp(page, 1, 1000);
        pageSize = Math.Clamp(pageSize, 1, 1000);
        var query = db.Queryable<LibraryImportItem>().Where(item => !item.IsDeleted && !item.IsUserUpload);
        if (!string.IsNullOrWhiteSpace(status))
            query = query.Where(item => item.Status == status);
        if (!string.IsNullOrWhiteSpace(q))
        {
            var term = q.Trim();
            query = query.Where(item =>
                (item.Title != null && item.Title.Contains(term)) ||
                (item.AlbumTitle != null && item.AlbumTitle.Contains(term)) ||
                item.ArtistsJson.Contains(term) ||
                item.DisplayName.Contains(term));
        }
        var total = await query.CountAsync(cancellationToken);
        var ascending = string.Equals(order, "asc", StringComparison.OrdinalIgnoreCase);
        // 空值（未评分/无标题）统一排在末尾：先按是否存在排序，再按字段排序。
        query = sort?.ToLowerInvariant() switch
        {
            "title" => ascending
                ? query.OrderBy(item => item.Title == null).OrderBy(item => item.Title)
                : query.OrderBy(item => item.Title == null).OrderByDescending(item => item.Title),
            "score" => ascending
                ? query.OrderBy(item => item.AutoScore == null).OrderBy(item => item.AutoScore)
                : query.OrderBy(item => item.AutoScore == null).OrderByDescending(item => item.AutoScore),
            "status" => ascending
                ? query.OrderBy(item => item.Status)
                : query.OrderByDescending(item => item.Status),
            "duration" => ascending
                ? query.OrderBy(item => item.DurationMs == null).OrderBy(item => item.DurationMs)
                : query.OrderBy(item => item.DurationMs == null).OrderByDescending(item => item.DurationMs),
            _ => ascending
                ? query.OrderBy(item => item.CreatedAtUtc)
                : query.OrderByDescending(item => item.CreatedAtUtc),
        };
        var items = await query
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(cancellationToken);
        // 批次一次批量查出后内存水合（替代 Include）。
        var batchIds = items.Select(item => item.BatchId).Distinct().ToList();
        var batches = batchIds.Count == 0
            ? new List<LibraryImportBatch>()
            : await db.Queryable<LibraryImportBatch>().Where(batch => batchIds.Contains(batch.Id)).ToListAsync(cancellationToken);
        var batchMap = batches.ToDictionary(batch => batch.Id);
        foreach (var item in items)
            if (batchMap.TryGetValue(item.BatchId, out var batch))
                item.Batch = batch;
        var requests = await LoadRequestsAsync(db, items.Select(item => item.SongRequestId), cancellationToken);
        return Results.Ok(new
        {
            items = items.Select(item => new LibraryImportItemWithUploaderDto(
                ToDto(item, item.SongRequestId is Guid requestId && requests.TryGetValue(requestId, out var request) ? request : null, fulfillmentOptions.Value),
                item.Batch?.CreatedByUserId)).ToArray(),
            page,
            pageSize,
            total
        });
    }

    [HttpDelete("import-items/{itemId:guid}", Name = "DeleteLibraryImportItem")]
    public async Task<IResult> DeleteItem(Guid itemId, ISqlSugarClient db, QuarantineStoragePaths storagePaths, CancellationToken cancellationToken)
    {
        var item = await db.Queryable<LibraryImportItem>().FirstAsync(candidate => candidate.Id == itemId && !candidate.IsUserUpload, cancellationToken);
        if (item is null)
            return ApiResults.NotFound(HttpContext);
        var snapshot = ImportItemEditSnapshot.Capture(item);
        if (HasActiveLease(item))
            return ApiResults.Conflict(HttpContext, "This import item is currently owned by a media worker.");
        if (!LibraryImportStateMachine.CanDiscard(item.Status))
            return ApiResults.Conflict(HttpContext, "Published items cannot be discarded through the import endpoint.");
        var batchId = item.BatchId;
        item.Status = LibraryImportItemStatuses.Rejected;
        item.UpdatedAtUtc = DateTime.UtcNow;
        // 条目更新 + 审计同事务提交。
        await db.Ado.BeginTranAsync();
        try
        {
            if (!await TrySaveUnownedAsync(db, item, snapshot, cancellationToken))
            {
                await db.Ado.RollbackTranAsync();
                return ApiResults.Conflict(HttpContext, "The import item changed; reload before discarding.");
            }
            AdminAudit.Add(HttpContext, db, "library_import_item.rejected", "import_item", item.Id);
            await db.Ado.CommitTranAsync();
        }
        catch
        {
            await db.Ado.RollbackTranAsync();
            throw;
        }
        DeleteStorageKey(storagePaths, item.SourceStorageKey);
        if (item.TranscodedStorageKey is not null) DeleteStorageKey(storagePaths, item.TranscodedStorageKey);
        if (item.ArtworkStorageKey is not null) DeleteStorageKey(storagePaths, item.ArtworkStorageKey);
        await ImportPublishService.UpdateBatchStatusAsync(db, batchId, cancellationToken);
        return Results.NoContent();
    }

    /// <summary>
    /// 软删除导入条目：仅对终态条目（已拒绝/已发布/处理失败）生效，
    /// 置 IsDeleted=true 后列表查询自动过滤，记录本身不物理删除以便审计与恢复。
    /// </summary>
    [HttpPost("import-items/{itemId:guid}/dismiss", Name = "DismissLibraryImportItem")]
    public async Task<IResult> DismissItem(Guid itemId, ISqlSugarClient db, CancellationToken cancellationToken)
    {
        var item = await db.Queryable<LibraryImportItem>().FirstAsync(candidate => candidate.Id == itemId && !candidate.IsUserUpload, cancellationToken);
        if (item is null)
            return ApiResults.NotFound(HttpContext);
        var snapshot = ImportItemEditSnapshot.Capture(item);
        if (HasActiveLease(item))
            return ApiResults.Conflict(HttpContext, "This import item is currently owned by a media worker.");
        // 仅终态条目可从列表移除；处理中/待审核的条目不允许 dismiss（应先拒绝或发布）。
        if (!LibraryImportStateMachine.CanDismiss(item.Status))
            return ApiResults.Conflict(HttpContext, "Only rejected, published, or failed items can be dismissed.");
        item.IsDeleted = true;
        item.UpdatedAtUtc = DateTime.UtcNow;
        // 条目更新 + 审计同事务提交。
        await db.Ado.BeginTranAsync();
        try
        {
            if (!await TrySaveUnownedAsync(db, item, snapshot, cancellationToken))
            {
                await db.Ado.RollbackTranAsync();
                return ApiResults.Conflict(HttpContext, "The import item changed; reload before dismissing.");
            }
            AdminAudit.Add(HttpContext, db, "library_import_item.dismissed", "import_item", item.Id, new { item.Status });
            await db.Ado.CommitTranAsync();
        }
        catch
        {
            await db.Ado.RollbackTranAsync();
            throw;
        }
        return Results.NoContent();
    }


    private static bool HasActiveLease(LibraryImportItem item) => item.LeaseUntilUtc > DateTime.UtcNow;

    /// <summary>审核或补全改变元数据后，刷新同一条记录上的总分与分项，避免入库流程使用旧分数。</summary>
    private static async Task RecalculateScoreAsync(
        ISqlSugarClient db,
        LibraryImportItem item,
        IOptions<SourceDownloadOptions>? sourceOptions,
        CancellationToken cancellationToken)
    {
        ImportPublicationRetryPolicy.Reset(item);
        if (!string.Equals(item.TranscodeStatus, "succeeded", StringComparison.OrdinalIgnoreCase)) return;

        ExternalDownloadTask? sourceTask = null;
        if (item.SourceProvider is not null)
            sourceTask = await db.Queryable<ExternalDownloadTask>()
                .FirstAsync(task => task.ImportItemId == item.Id, cancellationToken);

        var identity = ShineMusic.Service.SourceDownload.SourceScoreCalculator.EvaluateTaskIdentity(item, sourceTask);
        var score = ImportScoringPolicy.Evaluate(
            item, sourceOptions?.Value.ScoreWeights, identity);
        ImportScoringPolicy.Apply(item, score);
    }

    private static async Task<bool> TrySaveUnownedAsync(ISqlSugarClient db, LibraryImportItem item,
        ImportItemEditSnapshot snapshot, CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        var status = snapshot.Status;
        var attemptId = snapshot.AttemptId;
        var updatedAt = snapshot.UpdatedAtUtc;
        // A successful administrator edit revokes the expired execution too. Keeping
        // its nonce would allow a heartbeat queued before expiry to revive it later.
        item.WorkerId = null;
        item.AttemptId = null;
        item.LeaseUntilUtc = null;
        item.LastHeartbeatAtUtc = null;
        return await db.Updateable(item)
            .Where(row => row.Id == item.Id && row.Status == status && row.AttemptId == attemptId
                && row.UpdatedAtUtc == updatedAt && (row.LeaseUntilUtc == null || row.LeaseUntilUtc <= now))
            .ExecuteCommandAsync(cancellationToken) == 1;
    }

    private readonly record struct ImportItemEditSnapshot(string Status, Guid? AttemptId, DateTime UpdatedAtUtc)
    {
        internal static ImportItemEditSnapshot Capture(LibraryImportItem item) => new(item.Status, item.AttemptId, item.UpdatedAtUtc);
    }

}
