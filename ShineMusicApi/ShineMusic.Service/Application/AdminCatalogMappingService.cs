using ShineMusic.Model.Entities;
using ShineMusic.Model.Ports;
using ShineMusic.Repository.Persistence;
using SqlSugar;

namespace ShineMusic.Service.Application;

/// <summary>管理员维护公开曲目的来源映射，确认和撤销与审计记录一起提交。</summary>
public sealed class AdminCatalogMappingService(ISqlSugarClient db)
{
    public sealed record HistoricalCandidate(Guid DownloadTaskId, CatalogKey Key, Guid TrackId,
        string? SourceTitle, string CatalogTitle);

    public async Task<IReadOnlyList<CatalogMapping>> ListAsync(Guid? trackId, int limit, CancellationToken cancellationToken)
    {
        var query = db.Queryable<CatalogMapping>().Where(row => row.OwnerUserId == null);
        if (trackId.HasValue)
            query = query.Where(row => row.TrackId == trackId.Value);
        return await query.OrderByDescending(row => row.UpdatedAtUtc).Take(limit).ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<HistoricalCandidate>> HistoricalCandidatesAsync(int limit, CancellationToken cancellationToken)
    {
        var tasks = await db.Queryable<ExternalDownloadTask, LibraryImportItem, Track>((task, item, track) =>
                new JoinQueryInfos(JoinType.Inner, task.ImportItemId == item.Id,
                    JoinType.Inner, item.PublishedTrackId == track.Id))
            .Where((task, item, track) => task.Status == ExternalDownloadTaskStatuses.Completed
                && !item.IsDeleted && !item.IsUserUpload && track.PublishedAt != null && !track.IsRecycled)
            .OrderByDescending((task, item, track) => task.CreatedAtUtc).Take(limit)
            .Select((task, item, track) => new { task.Id, task.SourceProvider, task.ProviderTrackId,
                task.OriginalPlatform, task.OriginalTrackId, task.Title, trackId = track.Id, catalogTitle = track.Title })
            .ToListAsync(cancellationToken);
        var candidates = tasks.SelectMany(task => new[]
            {
                CatalogKey.Create(task.SourceProvider, task.ProviderTrackId),
                CatalogKey.Create(task.OriginalPlatform, task.OriginalTrackId)
            }.OfType<CatalogKey>().Distinct().Select(key =>
                new HistoricalCandidate(task.Id, key, task.trackId, task.Title, task.catalogTitle))).ToArray();
        var mappings = await CatalogMappings.LookupAsync(db, candidates.Select(item => item.Key), null, cancellationToken);
        return candidates.Where(item => !mappings.ContainsKey(item.Key)).ToArray();
    }

    public async Task<(CatalogMapping? Mapping, bool Conflict)> ConfirmAsync(CatalogKey key, Guid trackId,
        string reason, AdminAuditContext context, CancellationToken cancellationToken)
    {
        await db.Ado.BeginTranAsync();
        try
        {
            var outcome = await CatalogMappings.ConfirmAsync(db, key, trackId, "admin_manual", cancellationToken);
            if (outcome != "confirmed")
            {
                await db.Ado.RollbackTranAsync();
                return (null, outcome == "conflict");
            }
            var mapping = (await CatalogMappings.LookupAsync(db, [key], null, cancellationToken))[key];
            AdminAuditWriter.Add(context, db, "catalog_mapping.confirmed", "catalog_mapping", mapping.Id,
                new { mapping.TrackId, mapping.TrackIdNamespace, mapping.ExternalTrackId, mapping.IdentifierType, Reason = reason });
            await db.Ado.CommitTranAsync();
            return (mapping, false);
        }
        catch
        {
            await db.Ado.RollbackTranAsync();
            throw;
        }
    }

    public async Task<bool> RevokeAsync(Guid mappingId, string reason, AdminAuditContext context,
        CancellationToken cancellationToken)
    {
        await db.Ado.BeginTranAsync();
        try
        {
            if (!await CatalogMappings.RevokeAsync(db, mappingId, reason, cancellationToken))
            {
                await db.Ado.RollbackTranAsync();
                return false;
            }
            AdminAuditWriter.Add(context, db, "catalog_mapping.revoked", "catalog_mapping", mappingId, new { Reason = reason });
            await db.Ado.CommitTranAsync();
            return true;
        }
        catch
        {
            await db.Ado.RollbackTranAsync();
            throw;
        }
    }
}
