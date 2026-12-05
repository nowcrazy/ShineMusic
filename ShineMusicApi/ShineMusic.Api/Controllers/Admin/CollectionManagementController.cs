using ShineMusic.Repository.Persistence;
// =============================================================================
// 文件：CollectionManagementController.cs
// 端点组：运营歌单（Editorial Collections）管理 —— 歌单的创建、信息修改、删除与曲目编排。
// 路由前缀：/api/v1/admin/collections（仅 admin 角色可访问，服务端独立鉴权）。
// 数据模型：EditorialCollection（标题/描述/封面/排序/发布态）+ CollectionTrack（曲目与集合内顺序）。
// 业务规则：
// - 歌单曲目仅允许编排「已发布」曲目（PublishedAt != null），私有曲目不会出现在公共歌单中；
// - 封面可显式指定（ArtworkId），未指定时自动取首曲的封面（曲目封面优先，其次专辑封面）；
// - 新歌单排序号自动排在现有歌单之后（max(SortOrder)+1），发布后即出现在前台「发现」页；
// - 曲目替换为整体替换语义（按传入数组顺序重排 SortOrder），非增量增删；
// - 所有写操作随业务变更同事务写入管理员审计日志。
// =============================================================================
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using ShineMusic.Model.Contracts;
using ShineMusic.Model.Entities;
using ShineMusic.Repository.Data;
using ShineMusic.Service;
using SqlSugar;

namespace ShineMusic.Api.Controllers;

/// <summary>运营歌单管理端点：歌单 CRUD 与曲目编排（仅管理员）。</summary>
[ApiController]
[Route("api/v1/admin/collections")]
[Authorize(Roles = "admin")]
[Tags("Admin Collections")]
[ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
[ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
[ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status403Forbidden)]
[ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
[ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status409Conflict)]
public sealed class CollectionManagementController : ControllerBase
{
    // 单个歌单曲目数量上限（与用户歌单上限保持一致）。
    private const int MaxTracksPerCollection = 200;

    // Match public artwork reads; never serve active content from an untrusted MIME declaration.
    private static readonly HashSet<string> AllowedArtworkContentTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "image/jpeg", "image/png", "image/webp", "image/gif"
    };

    /// <summary>管理端分页查询全部精选歌单，包括未发布和没有曲目的歌单。</summary>
    [HttpGet(Name = "GetAdminCollections")]
    [ProducesResponseType(typeof(PageResult<AdminCollectionSummaryDto>), StatusCodes.Status200OK)]
    public async Task<IResult> GetCollections(
        ISqlSugarClient db, CancellationToken cancellationToken,
        string? q = null, bool? isPublished = null, int page = 1, int pageSize = 20)
    {
        if (page < 1 || (long)(page - 1) * pageSize > int.MaxValue)
            return ApiResults.ValidationError(HttpContext, "page", "page must be at least 1 and within the supported offset range.");
        if (pageSize is < 1 or > 1000)
            return ApiResults.ValidationError(HttpContext, "pageSize", "pageSize must be between 1 and 1000.");

        var query = db.Queryable<EditorialCollection>();
        if (!string.IsNullOrWhiteSpace(q))
        {
            var term = q.Trim();
            query = query.Where(item => item.Title.Contains(term));
        }
        if (isPublished.HasValue)
            query = query.Where(item => item.IsPublished == isPublished.Value);
        var total = await query.CountAsync(cancellationToken);
        var collections = await query.OrderBy(item => item.SortOrder).OrderBy(item => item.Id)
            .Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(cancellationToken);
        var ids = collections.Select(item => item.Id).ToList();
        var links = ids.Count == 0 ? [] : await db.Queryable<CollectionTrack>()
            .Where(link => ids.Contains(link.CollectionId))
            .Where(link => SqlFunc.Subqueryable<Track>()
                .Where(track => track.Id == link.TrackId && track.PublishedAt.HasValue).Any())
            .ToListAsync(cancellationToken);
        var counts = links.GroupBy(link => link.CollectionId).ToDictionary(group => group.Key, group => group.Count());
        var items = collections.Select(item => new AdminCollectionSummaryDto(item.Id, item.Title,
            item.Description, item.ArtworkId.HasValue ? $"/api/v1/admin/collections/{item.Id}/artwork" : null,
            counts.GetValueOrDefault(item.Id), item.IsPublished)).ToArray();
        return Results.Ok(new PageResult<AdminCollectionSummaryDto>(items, page, pageSize, total));
    }

    /// <summary>读取精选歌单详情，允许管理员继续编辑草稿和空歌单。</summary>
    [HttpGet("{collectionId:guid}", Name = "GetAdminCollection")]
    [ProducesResponseType(typeof(AdminCollectionDetailDto), StatusCodes.Status200OK)]
    public async Task<IResult> GetCollection(Guid collectionId, ISqlSugarClient db, CancellationToken cancellationToken)
    {
        var collection = await db.Queryable<EditorialCollection>()
            .FirstAsync(item => item.Id == collectionId, cancellationToken);
        if (collection is null) return ApiResults.NotFound(HttpContext);
        var links = await db.Queryable<CollectionTrack>().Where(link => link.CollectionId == collectionId)
            .OrderBy(link => link.SortOrder).OrderBy(link => link.TrackId).ToListAsync(cancellationToken);
        var trackIds = links.Select(link => link.TrackId).ToList();
        var tracks = trackIds.Count == 0 ? [] : await CatalogQueries.PublishedTracks(db)
            .Where(track => trackIds.Contains(track.Id)).ToListAsync(cancellationToken);
        await CatalogQueries.HydrateTracksAsync(db, tracks, cancellationToken);
        var trackMap = tracks.ToDictionary(track => track.Id);
        var ordered = links.Where(link => trackMap.ContainsKey(link.TrackId))
            .Select(link => TrackDtoMapper.ToDto(trackMap[link.TrackId])).ToArray();
        return Results.Ok(new AdminCollectionDetailDto(collection.Id, collection.Title, collection.Description,
            collection.ArtworkId.HasValue ? $"/api/v1/admin/collections/{collection.Id}/artwork" : null,
            collection.ArtworkId, collection.IsPublished, ordered));
    }

    /// <summary>读取精选歌单关联的封面，允许管理员预览仅被草稿引用的图片；不改变公共封面的可见性。</summary>
    [HttpGet("{collectionId:guid}/artwork", Name = "GetAdminCollectionArtwork")]
    [ProducesResponseType(typeof(byte[]), StatusCodes.Status200OK)]
    public async Task<IResult> GetArtwork(Guid collectionId, ISqlSugarClient db,
        LibraryStoragePaths storagePaths, CancellationToken cancellationToken)
    {
        var collection = await db.Queryable<EditorialCollection>()
            .FirstAsync(item => item.Id == collectionId, cancellationToken);
        if (collection?.ArtworkId is not { } artworkId)
            return ApiResults.NotFound(HttpContext);
        var artwork = await db.Queryable<Artwork>()
            .FirstAsync(item => item.Id == artworkId, cancellationToken);
        if (artwork is null || !AllowedArtworkContentTypes.Contains(artwork.ContentType)
            || !storagePaths.TryResolve(artwork.StorageKey, out var filePath) || !System.IO.File.Exists(filePath))
            return ApiResults.NotFound(HttpContext);

        Response.Headers.CacheControl = "private, no-store";
        Response.Headers.XContentTypeOptions = "nosniff";
        return Results.File(filePath, artwork.ContentType);
    }

    // 【POST /api/v1/admin/collections】创建歌单（标题 + 曲目数组 + 可选封面/描述）。
    // 返回：201 新建歌单摘要；400 标题为空/超长、曲目含未发布或不存在曲目、封面不存在；
    //       401 未登录；403 非管理员。
    [HttpPost(Name = "CreateCollection")]
    public async Task<IResult> Create(
        CreateCollectionRequest request,
        ISqlSugarClient db,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Title) || request.Title.Trim().Length > 100)
            return ApiResults.ValidationError(HttpContext, "title", "Title is required and must be at most 100 characters.");
        if (request.Description is { Length: > 500 })
            return ApiResults.ValidationError(HttpContext, "description", "Description must be at most 500 characters.");

        var parseResult = ParseTrackIds(request.TrackIds);
        if (parseResult.Error is not null)
            return parseResult.Error;
        var trackIds = parseResult.Value!;
        if (trackIds.Length > MaxTracksPerCollection)
            return ApiResults.ValidationError(HttpContext, "trackIds", $"At most {MaxTracksPerCollection} tracks per collection.");
        if (trackIds.Length > 0 && !await AllTracksPublishedAsync(db, trackIds, cancellationToken))
            return ApiResults.ValidationError(HttpContext, "trackIds", "All tracks must exist and be published.");

        Guid? artworkId = null;
        if (!string.IsNullOrWhiteSpace(request.ArtworkId))
        {
            var artworkResult = ParseArtworkId(request.ArtworkId);
            if (artworkResult.Error is not null)
                return artworkResult.Error;
            if (!await db.Queryable<Artwork>().AnyAsync(item => item.Id == artworkResult.Value, cancellationToken))
                return ApiResults.ValidationError(HttpContext, "artworkId", "The specified artwork does not exist.");
            artworkId = artworkResult.Value;
        }
        else if (trackIds.Length > 0)
        {
            // 未指定封面：自动取首曲封面（曲目自身封面优先，其次所属专辑封面）。
            // trackIds 已通过存在性校验，首曲必然存在。
            var firstTrack = await db.Queryable<Track>().FirstAsync(track => track.Id == trackIds[0], cancellationToken);
            artworkId = firstTrack.ArtworkId;
            if (artworkId is null && firstTrack.AlbumId is not null)
            {
                var firstAlbum = await db.Queryable<Album>().FirstAsync(album => album.Id == firstTrack.AlbumId, cancellationToken);
                artworkId = firstAlbum?.ArtworkId;
            }
        }

        // 排序号排在现有歌单之后，保证新歌单出现在列表末尾（SortOrder 越小越靠前）。
        var lastCollection = await db.Queryable<EditorialCollection>().OrderByDescending(item => item.SortOrder).FirstAsync(cancellationToken);
        var nextSortOrder = (lastCollection?.SortOrder ?? 0) + 1;
        var collection = new EditorialCollection
        {
            Title = request.Title.Trim(),
            Description = request.Description?.Trim(),
            ArtworkId = artworkId,
            SortOrder = nextSortOrder,
            IsPublished = true
        };
        var links = trackIds.Select((trackId, index) => new CollectionTrack
        {
            CollectionId = collection.Id,
            TrackId = trackId,
            SortOrder = index
        }).ToList();

        // 歌单本体 + 曲目关联 + 审计同事务提交。
        await db.Ado.BeginTranAsync();
        try
        {
            await db.Insertable(collection).ExecuteCommandAsync(cancellationToken);
            foreach (var link in links)
                await db.Insertable(link).ExecuteCommandAsync(cancellationToken);
            AdminAudit.Add(HttpContext, db, "collection.created", "collection", collection.Id, new
            {
                collection.Title,
                TrackCount = links.Count
            });
            await db.Ado.CommitTranAsync();
        }
        catch
        {
            await db.Ado.RollbackTranAsync();
            throw;
        }

        return Results.Created($"/api/v1/admin/collections/{collection.Id}",
            ToSummary(collection.Id, collection.Title, collection.Description, collection.ArtworkId, links.Count));
    }

    // 【PUT /api/v1/admin/collections/{collectionId}】修改歌单信息（标题/描述/发布态/封面，均为可选的部分更新）。
    // 返回：200 更新后的歌单摘要；400 字段校验失败；404 歌单不存在。
    [HttpPut("{collectionId:guid}", Name = "UpdateCollection")]
    public async Task<IResult> Update(
        Guid collectionId,
        UpdateCollectionRequest request,
        ISqlSugarClient db,
        CancellationToken cancellationToken)
    {
        var collection = await db.Queryable<EditorialCollection>()
            .FirstAsync(item => item.Id == collectionId, cancellationToken);
        if (collection is null)
            return ApiResults.NotFound(HttpContext);

        if (request.Title is not null)
        {
            if (string.IsNullOrWhiteSpace(request.Title) || request.Title.Trim().Length > 100)
                return ApiResults.ValidationError(HttpContext, "title", "Title is required and must be at most 100 characters.");
            collection.Title = request.Title.Trim();
        }
        if (request.Description is not null)
        {
            if (request.Description.Length > 500)
                return ApiResults.ValidationError(HttpContext, "description", "Description must be at most 500 characters.");
            collection.Description = string.IsNullOrWhiteSpace(request.Description) ? null : request.Description.Trim();
        }
        if (request.IsPublished is not null)
            collection.IsPublished = request.IsPublished.Value;
        if (!string.IsNullOrWhiteSpace(request.ArtworkId))
        {
            var artworkResult = ParseArtworkId(request.ArtworkId);
            if (artworkResult.Error is not null)
                return artworkResult.Error;
            if (!await db.Queryable<Artwork>().AnyAsync(item => item.Id == artworkResult.Value, cancellationToken))
                return ApiResults.ValidationError(HttpContext, "artworkId", "The specified artwork does not exist.");
            collection.ArtworkId = artworkResult.Value;
        }

        await db.Ado.BeginTranAsync();
        try
        {
            // Description 允许被清空为 NULL，必须显式 UpdateColumns 才会把 null 写入数据库。
            await db.Updateable(collection)
                .UpdateColumns(item => new { item.Title, item.Description, item.IsPublished, item.ArtworkId })
                .ExecuteCommandAsync(cancellationToken);
            AdminAudit.Add(HttpContext, db, "collection.updated", "collection", collectionId, new
            {
                request.Title,
                request.Description,
                request.IsPublished
            });
            await db.Ado.CommitTranAsync();
        }
        catch
        {
            await db.Ado.RollbackTranAsync();
            throw;
        }

        var trackCount = await db.Queryable<CollectionTrack>()
            .Where(link => link.CollectionId == collectionId &&
                SqlFunc.Subqueryable<Track>().Where(track => track.Id == link.TrackId && track.PublishedAt.HasValue).Any())
            .CountAsync(cancellationToken);
        return Results.Ok(ToSummary(collection.Id, collection.Title, collection.Description, collection.ArtworkId, trackCount));
    }

    // 【DELETE /api/v1/admin/collections/{collectionId}】删除歌单（含集合内曲目关联，曲目本体不受影响）。
    // 返回：204 成功；404 歌单不存在。
    [HttpDelete("{collectionId:guid}", Name = "DeleteCollection")]
    public async Task<IResult> Delete(
        Guid collectionId,
        ISqlSugarClient db,
        CancellationToken cancellationToken)
    {
        var collection = await db.Queryable<EditorialCollection>()
            .FirstAsync(item => item.Id == collectionId, cancellationToken);
        if (collection is null)
            return ApiResults.NotFound(HttpContext);

        // CollectionTrack 无级联外键删除行为，先显式删除关联行再删歌单本体。
        await db.Ado.BeginTranAsync();
        try
        {
            await db.Deleteable<CollectionTrack>().Where(link => link.CollectionId == collectionId).ExecuteCommandAsync(cancellationToken);
            // 同 LyricController：Deleteable(实体) 主键条件会内联小写 GUID 字面量绕过转换器，必须用 Where 谓词形式。
            await db.Deleteable<EditorialCollection>().Where(item => item.Id == collectionId).ExecuteCommandAsync(cancellationToken);
            AdminAudit.Add(HttpContext, db, "collection.deleted", "collection", collectionId, new { collection.Title });
            await db.Ado.CommitTranAsync();
        }
        catch
        {
            await db.Ado.RollbackTranAsync();
            throw;
        }
        return Results.NoContent();
    }

    // 【PUT /api/v1/admin/collections/{collectionId}/tracks】整体替换歌单曲目（按数组顺序重排）。
    // 语义：传入的 trackIds 成为歌单的全部曲目，顺序即 SortOrder；原有关联行全部删除后重建。
    // 返回：200 更新后的歌单摘要；400 曲目含未发布或不存在曲目；404 歌单不存在。
    [HttpPut("{collectionId:guid}/tracks", Name = "ReplaceCollectionTracks")]
    public async Task<IResult> ReplaceTracks(
        Guid collectionId,
        ReplaceCollectionTracksRequest request,
        ISqlSugarClient db,
        CancellationToken cancellationToken)
    {
        var collection = await db.Queryable<EditorialCollection>()
            .FirstAsync(item => item.Id == collectionId, cancellationToken);
        if (collection is null)
            return ApiResults.NotFound(HttpContext);

        var parseResult = ParseTrackIds(request.TrackIds);
        if (parseResult.Error is not null)
            return parseResult.Error;
        var trackIds = parseResult.Value!;
        if (trackIds.Length > MaxTracksPerCollection)
            return ApiResults.ValidationError(HttpContext, "trackIds", $"At most {MaxTracksPerCollection} tracks per collection.");
        if (trackIds.Length > 0 && !await AllTracksPublishedAsync(db, trackIds, cancellationToken))
            return ApiResults.ValidationError(HttpContext, "trackIds", "All tracks must exist and be published.");

        await db.Ado.BeginTranAsync();
        try
        {
            await db.Deleteable<CollectionTrack>().Where(link => link.CollectionId == collectionId).ExecuteCommandAsync(cancellationToken);
            foreach (var (trackId, index) in trackIds.Select((trackId, index) => (trackId, index)))
                await db.Insertable(new CollectionTrack { CollectionId = collectionId, TrackId = trackId, SortOrder = index }).ExecuteCommandAsync(cancellationToken);
            AdminAudit.Add(HttpContext, db, "collection.tracks_replaced", "collection", collectionId, new { TrackCount = trackIds.Length });
            await db.Ado.CommitTranAsync();
        }
        catch
        {
            await db.Ado.RollbackTranAsync();
            throw;
        }

        return Results.Ok(ToSummary(collection.Id, collection.Title, collection.Description, collection.ArtworkId, trackIds.Length));
    }

    /// <summary>
    /// 解析曲目 ID 数组：去重 + 校验 Guid 格式；解析失败时返回字段级 400 错误。
    /// </summary>
    private (Guid[]? Value, IResult? Error) ParseTrackIds(string[] rawIds)
    {
        if (rawIds.Length > MaxTracksPerCollection)
            return (null, ApiResults.ValidationError(HttpContext, "trackIds", $"At most {MaxTracksPerCollection} tracks per collection."));
        var parsed = new List<Guid>(rawIds.Length);
        foreach (var raw in rawIds)
        {
            if (!Guid.TryParse(raw, out var id))
                return (null, ApiResults.ValidationError(HttpContext, "trackIds", $"'{raw}' is not a valid track id."));
            if (!parsed.Contains(id))
                parsed.Add(id);
        }
        return (parsed.ToArray(), null);
    }

    /// <summary>解析封面 ID 字符串；格式非法时返回字段级 400 错误。</summary>
    private (Guid Value, IResult? Error) ParseArtworkId(string rawId) =>
        Guid.TryParse(rawId, out var id)
            ? (id, null)
            : (Guid.Empty, ApiResults.ValidationError(HttpContext, "artworkId", $"'{rawId}' is not a valid artwork id."));

    /// <summary>校验给定曲目 ID 是否全部存在且已发布（已发布曲目才可进入公共歌单）。</summary>
    private static async Task<bool> AllTracksPublishedAsync(ISqlSugarClient db, Guid[] trackIds, CancellationToken cancellationToken) =>
        await db.Queryable<Track>().Where(track => trackIds.Contains(track.Id) && track.PublishedAt.HasValue)
            .CountAsync(cancellationToken) == trackIds.Length;

    /// <summary>构造歌单摘要 DTO（封面 URL 与前台目录端点保持同一格式）。</summary>
    private static CollectionSummaryDto ToSummary(Guid id, string title, string? description, Guid? artworkId, int trackCount) =>
        new(id, title, description, artworkId is null ? null : $"/api/v1/artwork/{artworkId.Value}", trackCount);


}

// 以下为本端点组使用的请求 DTO（由请求体反序列化）。
public sealed record CreateCollectionRequest(string Title, string? Description, string[] TrackIds, string? ArtworkId);  // 创建歌单请求体
public sealed record UpdateCollectionRequest(string? Title, string? Description, bool? IsPublished, string? ArtworkId); // 修改歌单信息请求体（部分更新）
public sealed record ReplaceCollectionTracksRequest(string[] TrackIds);                                                 // 整体替换曲目请求体
