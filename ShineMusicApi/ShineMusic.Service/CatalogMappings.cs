using System.Text.Json;
using ShineMusic.Model.Entities;
using SqlSugar;

namespace ShineMusic.Service;

/// <summary>Provider keys are scoped by namespace and identifier family, preserving case-sensitive IDs.</summary>
public sealed record CatalogKey(string Namespace, string ExternalId, string IdentifierType)
{
    public static CatalogKey? Create(string? trackIdNamespace, string? externalId, string? identifierType = null)
    {
        var ns = trackIdNamespace?.Trim().ToLowerInvariant() switch
        {
            "qqmusic" or "qq-music" => "qq",
            "netease-search" or "netease-metadata" => "netease",
            var value => value
        };
        var id = externalId?.Trim();
        if (string.IsNullOrWhiteSpace(ns) || string.IsNullOrWhiteSpace(id)
            || ns.Length > 80 || id.Length > 255 || id.Any(char.IsControl)
            || ns.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.')))
            return null;
        var type = string.IsNullOrWhiteSpace(identifierType)
            ? ns == "qq" && (!id.All(char.IsAsciiDigit) || id.Length == 14) ? "mid" : "track_id"
            : identifierType.Trim().ToLowerInvariant();
        if (type is "id" or "numeric") type = "track_id";
        return type is "track_id" or "mid" ? new CatalogKey(ns, id, type) : null;
    }
}

/// <summary>Verified catalog identities. Reads and writes are bounded. No provider is contacted here.</summary>
public static class CatalogMappings
{
    private const int BatchSize = 400;
    private const string Version = "catalog-v1";

    private sealed record Snapshot(string Title, string[] Artists, long? DurationMs, Guid? AlbumId,
        string? Isrc, string[] PublishedHashes);

    /// <summary>Read active mappings for tracks visible to this owner, or public mappings only.</summary>
    public static async Task<Dictionary<CatalogKey, CatalogMapping>> LookupAsync(
        ISqlSugarClient db, IEnumerable<CatalogKey?> keys, Guid? ownerId, CancellationToken cancellationToken)
    {
        var requested = keys.OfType<CatalogKey>().Distinct();
        var result = new Dictionary<CatalogKey, CatalogMapping>();
        foreach (var batch in requested.Chunk(BatchSize))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var namespaces = batch.Select(key => key.Namespace).Distinct(StringComparer.Ordinal).ToArray();
            var ids = batch.Select(key => key.ExternalId).Distinct(StringComparer.Ordinal).ToArray();
            var query = db.Queryable<CatalogMapping, Track>((map, track) => map.TrackId == track.Id)
                .Where((map, track) => map.IsActive && map.ConflictTrackId == null && !track.IsRecycled
                    && ids.Contains(map.ExternalTrackId) && namespaces.Contains(map.TrackIdNamespace));
            if (ownerId is { } owner)
                query = query.Where((map, track) => (map.OwnerUserId == null && track.PublishedAt != null)
                    || (map.OwnerUserId == owner && track.OwnerUserId == owner && track.PublishedAt == null));
            else
                query = query.Where((map, track) => map.OwnerUserId == null && track.PublishedAt != null);
            var rows = await query.Select((map, track) => map).ToListAsync(cancellationToken);
            var exact = batch.ToHashSet();
            foreach (var row in rows)
            {
                var key = new CatalogKey(row.TrackIdNamespace, row.ExternalTrackId, row.IdentifierType);
                if (exact.Contains(key) && (row.OwnerUserId.HasValue || !result.ContainsKey(key)))
                    result[key] = row;
            }
        }
        return result;
    }

    public static bool IsCurrent(CatalogMapping mapping, Track track, IEnumerable<string> artists,
        IEnumerable<MediaAsset> assets) =>
        !track.IsRecycled && (mapping.OwnerUserId is null ? track.PublishedAt.HasValue
            : !track.PublishedAt.HasValue && track.OwnerUserId == mapping.OwnerUserId)
        && IsCurrent(mapping, track.Id, track.Title, track.DurationMs, track.AlbumId, track.Isrc,
            artists, assets.Where(a => a.IsPublished && a.TrackId == track.Id).Select(a => a.ContentHash));

    public static bool IsCurrent(CatalogMapping mapping, Guid trackId, string title, long? durationMs,
        Guid? albumId, string? isrc, IEnumerable<string> artists, IEnumerable<string> publishedHashes)
    {
        if (!mapping.IsActive || mapping.ConflictTrackId.HasValue || mapping.TrackId != trackId
            || mapping.EvidenceVersion != Version || string.IsNullOrEmpty(mapping.EvidenceJson)) return false;
        try
        {
            var snapshot = JsonSerializer.Deserialize<MappingSnapshot>(mapping.EvidenceJson);
            return snapshot is { Artists: not null, PublishedHashes: not null }
                && snapshot.Title == title && snapshot.DurationMs == durationMs
                && snapshot.AlbumId == albumId && snapshot.Isrc == isrc
                && snapshot.Artists.ToHashSet(StringComparer.Ordinal).SetEquals(artists)
                && snapshot.PublishedHashes.ToHashSet(StringComparer.Ordinal).SetEquals(publishedHashes);
        }
        catch (JsonException) { return false; }
    }

    private sealed record MappingSnapshot(string Title, string[] Artists, long? DurationMs, Guid? AlbumId,
        string? Isrc, string[] PublishedHashes);

    public static async Task<string> ConfirmAsync(ISqlSugarClient db, CatalogKey key, Guid trackId,
        string method, CancellationToken cancellationToken, Guid? ownerId = null) =>
        (await ConfirmBatchAsync(db, [(key, trackId)], method, cancellationToken, ownerId))[0];

    /// <summary>Insert at most 400 verified bindings and immutable metadata/audio snapshots per SQL call.</summary>
    public static async Task<IReadOnlyList<string>> ConfirmBatchAsync(
        ISqlSugarClient db, IEnumerable<(CatalogKey Key, Guid TrackId)> bindings, string method,
        CancellationToken cancellationToken, Guid? ownerId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(method);
        var input = bindings.ToArray();
        var outcomes = new Dictionary<CatalogKey, string>();
        var unique = new List<(CatalogKey Key, Guid TrackId)>();
        var competingBindings = new List<(CatalogKey Key, Guid TrackId)>();
        foreach (var group in input.Distinct().GroupBy(item => item.Key))
        {
            var targets = group.Select(item => item.TrackId).Distinct().ToArray();
            if (targets.Length > 1)
            {
                outcomes[group.Key] = "conflict";
                competingBindings.AddRange(targets.Skip(1).Select(trackId => (group.Key, trackId)));
            }
            else unique.Add(group.First());
        }
        foreach (var batch in competingBindings.Chunk(BatchSize))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var payload = JsonSerializer.Serialize(batch.Select(item => new
            {
                ns = item.Key.Namespace, external_id = item.Key.ExternalId,
                kind = item.Key.IdentifierType, track_id = item.TrackId
            }));
            await db.Ado.ExecuteCommandAsync("""
                WITH conflicts AS (
                    SELECT * FROM jsonb_to_recordset(CAST(@payload AS jsonb))
                    AS x(ns text, external_id text, kind text, track_id uuid)
                )
                UPDATE catalog_mappings m SET conflict_track_id = c.track_id, updated_at_utc = now()
                FROM conflicts c JOIN tracks t ON t.id = c.track_id
                WHERE m.track_id_namespace = c.ns AND m.external_track_id = c.external_id
                  AND m.identifier_type = c.kind AND m.is_active AND m.conflict_track_id IS NULL
                  AND NOT t.is_recycled
                  AND ((m.owner_user_id IS NULL AND t.published_at IS NOT NULL)
                    OR (m.owner_user_id = CAST(@owner AS uuid) AND t.published_at IS NULL
                        AND t.owner_user_id = m.owner_user_id))
                """, new { payload, owner = ownerId?.ToString() }, cancellationToken);
        }
        foreach (var batch in unique.Chunk(BatchSize))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var payload = JsonSerializer.Serialize(batch.Select(item => new
            {
                id = Guid.NewGuid(), track_id = item.TrackId, ns = item.Key.Namespace,
                external_id = item.Key.ExternalId, kind = item.Key.IdentifierType
            }));
            await db.Ado.ExecuteCommandAsync("""
                WITH input AS (
                    SELECT * FROM jsonb_to_recordset(CAST(@payload AS jsonb))
                    AS x(id uuid, track_id uuid, ns text, external_id text, kind text)
                ), visible AS (
                    SELECT i.*, t.title, t.duration_ms, t.album_id, t.isrc,
                           CASE WHEN t.published_at IS NULL THEN t.owner_user_id END AS owner_id
                    FROM input i JOIN tracks t ON t.id = i.track_id
                    WHERE NOT t.is_recycled AND (t.published_at IS NOT NULL OR t.owner_user_id = CAST(@owner AS uuid))
                )
                INSERT INTO catalog_mappings
                    (id, track_id, track_id_namespace, external_track_id, identifier_type, owner_user_id,
                     is_active, verification_method, evidence_version, verified_at_utc, evidence_json,
                     created_at_utc, updated_at_utc)
                SELECT v.id, v.track_id, v.ns, v.external_id, v.kind, v.owner_id, true, @method, @version,
                       now(), jsonb_build_object(
                           'Title', v.title, 'DurationMs', v.duration_ms, 'AlbumId', v.album_id, 'Isrc', v.isrc,
                           'Artists', ARRAY(SELECT a.name FROM track_artists ta JOIN artists a ON ta.artist_id = a.id
                                            WHERE ta.track_id = v.track_id),
                           'PublishedHashes', ARRAY(SELECT a.content_hash FROM media_assets a
                                                    WHERE a.track_id = v.track_id AND a.is_published)
                       )::text, now(), now()
                FROM visible v
                WHERE NOT EXISTS (
                    SELECT 1 FROM catalog_mappings m
                    WHERE m.track_id_namespace = v.ns AND m.external_track_id = v.external_id
                      AND m.identifier_type = v.kind AND m.owner_user_id IS NOT DISTINCT FROM v.owner_id
                      AND (m.is_active OR @method <> 'admin_manual')
                )
                ORDER BY v.ns, v.external_id, v.kind
                ON CONFLICT DO NOTHING
                """, new { payload, owner = ownerId?.ToString(), method, version = Version }, cancellationToken);

            var current = await LookupAsync(db, batch.Select(pair => pair.Key), ownerId, cancellationToken);
            foreach (var pair in batch)
            {
                if (!current.TryGetValue(pair.Key, out var row))
                    outcomes[pair.Key] = "unavailable";
                else if (row.TrackId == pair.TrackId)
                    outcomes[pair.Key] = row.ConflictTrackId.HasValue ? "conflict" : "confirmed";
                else
                {
                    outcomes[pair.Key] = "conflict";
                    await db.Ado.ExecuteCommandAsync("""
                        UPDATE catalog_mappings m SET conflict_track_id = t.id, updated_at_utc = now()
                        FROM tracks t WHERE m.id = @mapping AND m.is_active AND m.conflict_track_id IS NULL
                          AND t.id = @candidate AND NOT t.is_recycled
                          AND ((m.owner_user_id IS NULL AND t.published_at IS NOT NULL)
                            OR (m.owner_user_id = CAST(@owner AS uuid) AND t.published_at IS NULL
                                AND t.owner_user_id = m.owner_user_id))
                        """, new { mapping = row.Id, candidate = pair.TrackId, owner = ownerId?.ToString() },
                        cancellationToken);
                }
            }
        }
        return input.Select(item => outcomes[item.Key]).ToArray();
    }

    public static Task<bool> RevokeAsync(ISqlSugarClient db, CatalogMapping mapping, string reason,
        CancellationToken cancellationToken) =>
        RevokeAsync(db, mapping.Id, reason, cancellationToken);

    /// <summary>Invalidate verified identity after metadata, visibility or media changes.</summary>
    public static async Task<int> InvalidateTrackAsync(ISqlSugarClient db, Guid trackId, string reason,
        CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        return await db.Updateable<CatalogMapping>()
            .SetColumns(row => new CatalogMapping
            {
                IsActive = false, RevokedAtUtc = now,
                RevokeReason = string.IsNullOrWhiteSpace(reason) ? "evidence_changed" : reason,
                UpdatedAtUtc = now
            })
            .Where(row => row.TrackId == trackId && row.IsActive)
            .ExecuteCommandAsync(cancellationToken);
    }

    public static async Task<bool> RevokeAsync(ISqlSugarClient db, Guid mappingId, string reason,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(reason) || reason.Length > 500) return false;
        var now = DateTimeOffset.UtcNow;
        return await db.Updateable<CatalogMapping>()
            .SetColumns(m => new CatalogMapping { IsActive = false, RevokeReason = reason,
                RevokedAtUtc = now, UpdatedAtUtc = now })
            .Where(m => m.Id == mappingId && m.IsActive && m.OwnerUserId == null)
            .ExecuteCommandAsync(cancellationToken) == 1;
    }
}
