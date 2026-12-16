using ShineMusic.Model.Entities;
using ShineMusic.Model.Ports;
using ShineMusic.Service.SourceDownload;
using SqlSugar;

namespace ShineMusic.Service;

/// <summary>只读本地曲库查找请求。此查询不联网、不写库，也不会创建下载任务。</summary>
public sealed record LocalCatalogRequest(
    string? Title,
    IReadOnlyList<string> Artists,
    string? Album,
    long? DurationMs,
    string? Platform = null,
    string? SourceId = null,
    string? Hash = null,
    Guid? OwnerId = null,
    int? MinimumBitrateKbps = null,
    bool RequireOriginal = false)
{
    // Playlist imports prefer the supplied album and require a strict five-second window.
    internal Func<string?, string>? PlaylistAlbumKey { get; init; }
}

/// <summary>本地查找结果。录音结论和音频可用性分开返回，避免将暂时的存储故障当作无命中。</summary>
public sealed record LocalCatalogResult(
    Guid? TrackId,
    Guid? PlayableTrackId,
    bool StorageUnavailable,
    bool Ambiguous,
    string Reason,
    string AudioStatus,
    IReadOnlyList<Guid>? CandidateTrackIds = null,
    bool VerifiedMapping = false,
    bool ExactHash = false)
{
    public bool Matched => TrackId.HasValue && !Ambiguous;
}

/// <summary>共享的本地曲库判断。调用方在结果之后决定关联、补查或等待。</summary>
public static class LocalCatalog
{
    private const int BatchSize = 400;

    private sealed class TrackRow
    {
        public Guid Id { get; set; }
        public string Title { get; set; } = string.Empty;
        public Guid? AlbumId { get; set; }
        public long? DurationMs { get; set; }
        public DateTimeOffset? PublishedAt { get; set; }
        public Guid? OwnerUserId { get; set; }
        public bool IsRecycled { get; set; }
        public string? Isrc { get; set; }
    }

    private sealed class AssetRow
    {
        public Guid TrackId { get; set; }
        public string StorageKey { get; set; } = string.Empty;
        public string ContentHash { get; set; } = string.Empty;
        public int? BitrateKbps { get; set; }
        public bool IsOriginal { get; set; }
        public bool IsPublished { get; set; }
    }

    /// <summary>按批量 SQL 读取可见候选，再在进程内执行完整艺人和录音版本判断。</summary>
    public static async Task<IReadOnlyList<LocalCatalogResult>> LookupAsync(
        ISqlSugarClient db,
        IAudioStorage? storage,
        IReadOnlyList<LocalCatalogRequest> requests,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(requests);
        if (requests.Count == 0) return [];

        var trackMappings = new Dictionary<(Guid? OwnerId, CatalogKey Key), CatalogMapping>();
        var requestKeys = requests.Select(request => CatalogKey.Create(request.Platform, request.SourceId)).ToArray();
        foreach (var group in requests.Select((request, index) => (request, key: requestKeys[index]))
            .Where(pair => pair.key is not null).GroupBy(pair => pair.request.OwnerId))
        {
            var found = await CatalogMappings.LookupAsync(db, group.Select(pair => pair.key), group.Key, cancellationToken);
            foreach (var mapping in found) trackMappings[(group.Key, mapping.Key)] = mapping.Value;
        }
        // This lowercase exact-title SQL key is only a candidate prefilter.
        // Recording identity is decided below by TrackIdentityMatcher.
        var normalizedTitles = requests.Select(request => request.Title?.Trim().ToLowerInvariant() ?? string.Empty)
            .Where(title => title.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var normalizedHashes = requests.Select(request => request.Hash?.Trim())
            .Where(hash => !string.IsNullOrWhiteSpace(hash)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var owners = requests.Where(request => request.OwnerId.HasValue)
            .Select(request => request.OwnerId!.Value).Distinct().ToArray();
        var tracks = new List<TrackRow>();
        foreach (var batch in normalizedTitles.Chunk(BatchSize))
        {
            cancellationToken.ThrowIfCancellationRequested();
            tracks.AddRange(await db.Queryable<Track>()
                .Where(track => batch.Contains(SqlFunc.ToLower(track.Title)))
                .Where(track => !track.IsRecycled && (track.PublishedAt != null
                    || (track.OwnerUserId != null && owners.Contains(track.OwnerUserId.Value))))
                .Select(track => new TrackRow
                {
                    Id = track.Id, Title = track.Title, AlbumId = track.AlbumId,
                    DurationMs = track.DurationMs, PublishedAt = track.PublishedAt,
                    OwnerUserId = track.OwnerUserId, IsRecycled = track.IsRecycled, Isrc = track.Isrc
                }).ToListAsync(cancellationToken));
        }

        // Hash is a stronger key than a textual candidate. Keep it as an additional
        // lookup because a caller may not have a reliable title tag.
        if (normalizedHashes.Length > 0)
        {
            foreach (var batch in normalizedHashes.Chunk(BatchSize))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var ids = await db.Queryable<MediaAsset>()
                    .Where(asset => batch.Contains(asset.ContentHash) && asset.IsPublished)
                    .Select(asset => asset.TrackId).ToListAsync(cancellationToken);
                if (ids.Count > 0)
                {
                    var extra = await db.Queryable<Track>()
                        .Where(track => ids.Contains(track.Id) && !track.IsRecycled && track.PublishedAt != null)
                        .Select(track => new TrackRow
                        {
                            Id = track.Id, Title = track.Title, AlbumId = track.AlbumId,
                            DurationMs = track.DurationMs, PublishedAt = track.PublishedAt,
                            OwnerUserId = track.OwnerUserId, IsRecycled = track.IsRecycled, Isrc = track.Isrc
                        }).ToListAsync(cancellationToken);
                    tracks.AddRange(extra);
                    foreach (var ownerId in requests.Where(request => request.OwnerId.HasValue)
                        .Select(request => request.OwnerId!.Value).Distinct())
                        tracks.AddRange(await db.Queryable<Track>()
                            .Where(track => ids.Contains(track.Id) && track.OwnerUserId == ownerId
                                && track.PublishedAt == null && !track.IsRecycled)
                            .Select(track => new TrackRow
                            {
                                Id = track.Id, Title = track.Title, AlbumId = track.AlbumId,
                                DurationMs = track.DurationMs, PublishedAt = track.PublishedAt,
                                OwnerUserId = track.OwnerUserId, IsRecycled = track.IsRecycled, Isrc = track.Isrc
                            }).ToListAsync(cancellationToken));
                }
            }
        }

        var mappedIds = trackMappings.Values.Select(mapping => mapping.TrackId).Distinct().ToArray();
        foreach (var batch in mappedIds.Chunk(BatchSize))
        {
            cancellationToken.ThrowIfCancellationRequested();
            tracks.AddRange(await db.Queryable<Track>()
                .Where(track => batch.Contains(track.Id) && !track.IsRecycled
                    && (track.PublishedAt != null || track.OwnerUserId != null))
                .Select(track => new TrackRow
                {
                    Id = track.Id, Title = track.Title, AlbumId = track.AlbumId,
                    DurationMs = track.DurationMs, PublishedAt = track.PublishedAt,
                    OwnerUserId = track.OwnerUserId, IsRecycled = track.IsRecycled, Isrc = track.Isrc
                }).ToListAsync(cancellationToken));
        }

        var uniqueTracks = tracks.GroupBy(track => track.Id).Select(group => group.First()).ToArray();
        // A track can be collected by title, hash and mapping reads. Index the deduplicated
        // rows once so each provider mapping resolves by ID without scanning the full batch.
        var tracksById = uniqueTracks.ToDictionary(track => track.Id);
        var trackIds = uniqueTracks.Select(track => track.Id).ToArray();
        var artistNames = new Dictionary<Guid, List<string>>();
        foreach (var batch in trackIds.Chunk(BatchSize))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var rows = await db.Queryable<TrackArtist, Artist>((link, artist) => link.ArtistId == artist.Id)
                .Where((link, artist) => batch.Contains(link.TrackId))
                .Select((link, artist) => new { link.TrackId, artist.Name }).ToListAsync(cancellationToken);
            foreach (var row in rows)
            {
                if (!artistNames.TryGetValue(row.TrackId, out var names)) artistNames[row.TrackId] = names = [];
                names.Add(row.Name);
            }
        }
        var albums = new Dictionary<Guid, string>();
        var albumIds = uniqueTracks.Where(track => track.AlbumId.HasValue).Select(track => track.AlbumId!.Value).Distinct().ToArray();
        foreach (var batch in albumIds.Chunk(BatchSize))
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var row in await db.Queryable<Album>().Where(album => batch.Contains(album.Id))
                .Select(album => new { album.Id, album.Title }).ToListAsync(cancellationToken)) albums[row.Id] = row.Title;
        }
        var assets = new Dictionary<Guid, List<AssetRow>>();
        foreach (var batch in trackIds.Chunk(BatchSize))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var rows = await db.Queryable<MediaAsset>().Where(asset => batch.Contains(asset.TrackId) && asset.IsPublished)
                .Select(asset => new AssetRow { TrackId = asset.TrackId, StorageKey = asset.StorageKey,
                    ContentHash = asset.ContentHash, BitrateKbps = asset.BitrateKbps,
                    IsOriginal = asset.IsOriginal, IsPublished = asset.IsPublished }).ToListAsync(cancellationToken);
            foreach (var row in rows)
            {
                if (!assets.TryGetValue(row.TrackId, out var list)) assets[row.TrackId] = list = [];
                list.Add(row);
            }
        }

        var byTitle = uniqueTracks.ToLookup(track => TrackIdentityMatcher.NormalizeTitle(track.Title),
            StringComparer.OrdinalIgnoreCase);
        var result = new List<LocalCatalogResult>(requests.Count);
        foreach (var request in requests)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var title = TrackIdentityMatcher.NormalizeTitle(request.Title);
            IEnumerable<TrackRow> lookup = title.Length > 0 ? byTitle[title] : [];
            if (!string.IsNullOrWhiteSpace(request.Hash))
                lookup = lookup.Union(uniqueTracks.Where(track => assets.TryGetValue(track.Id, out var hashAssets)
                    && hashAssets.Any(asset => string.Equals(asset.ContentHash, request.Hash.Trim(), StringComparison.OrdinalIgnoreCase))));
            var candidates = lookup
                .Where(track => track.PublishedAt != null || track.OwnerUserId == request.OwnerId).ToArray();
            var expected = new TrackIdentity(request.Title ?? string.Empty, request.Artists ?? [], request.DurationMs, request.Album);
            static Track MappedTrack(TrackRow row) => new()
            {
                Id = row.Id, Title = row.Title, DurationMs = row.DurationMs, AlbumId = row.AlbumId,
                PublishedAt = row.PublishedAt, OwnerUserId = row.OwnerUserId, IsRecycled = row.IsRecycled, Isrc = row.Isrc
            };
            var key = requestKeys[result.Count];
            TrackRow? verified = null;
            if (key is not null && trackMappings.TryGetValue((request.OwnerId, key), out var candidateMapping)
                && tracksById.TryGetValue(candidateMapping.TrackId, out var mapped)
                && (mapped.PublishedAt != null || mapped.OwnerUserId == request.OwnerId))
            {
                var names = artistNames.GetValueOrDefault(mapped.Id) ?? [];
                var mappedAssets = (assets.GetValueOrDefault(mapped.Id) ?? []).Select(asset => new MediaAsset
                {
                    TrackId = asset.TrackId, StorageKey = asset.StorageKey, ContentHash = asset.ContentHash,
                    Container = string.Empty, Codec = string.Empty, BitrateKbps = asset.BitrateKbps,
                    IsOriginal = asset.IsOriginal, IsPublished = asset.IsPublished
                });
                var identity = new TrackIdentity(mapped.Title, names, mapped.DurationMs,
                    mapped.AlbumId is { } mappedAlbumId ? albums.GetValueOrDefault(mappedAlbumId) : null, mapped.Isrc);
                if (!CatalogMappings.IsCurrent(candidateMapping, MappedTrack(mapped), names, mappedAssets)
                    || TrackIdentityMatcher.EvaluateRecording(expected, identity).Verdict != IdentityVerdict.Matched)
                {
                    result.Add(new(null, null, false, false, "identity_conflict", "unknown", [mapped.Id]));
                    continue;
                }
                verified = mapped;
            }
            var exactHashTracks = candidates.Where(track => assets.GetValueOrDefault(track.Id)?.Any(asset =>
                !string.IsNullOrWhiteSpace(request.Hash)
                && string.Equals(asset.ContentHash, request.Hash.Trim(), StringComparison.OrdinalIgnoreCase)) == true).ToArray();
            TrackRow[] matches = verified is not null ? [verified] : exactHashTracks.Length > 0 ? exactHashTracks : candidates.Where(track =>
            {
                var candidate = new TrackIdentity(track.Title, artistNames.GetValueOrDefault(track.Id) ?? [], track.DurationMs,
                    track.AlbumId is { } albumId ? albums.GetValueOrDefault(albumId) : null);
                return TrackIdentityMatcher.EvaluateRecording(expected, candidate).Verdict == IdentityVerdict.Matched;
            }).ToArray();
            if (request.PlaylistAlbumKey is { } albumKey)
            {
                var album = albumKey(request.Album);
                if (matches.Length > 1 && album.Length > 0)
                {
                    var preferred = matches.Where(track => track.AlbumId is { } albumId
                        && albumKey(albums.GetValueOrDefault(albumId)) == album).ToArray();
                    if (preferred.Length > 0) matches = preferred;
                }
                matches = matches.Where(track => track.DurationMs is > 0 && request.DurationMs is > 0
                    && Math.Abs(track.DurationMs.Value - request.DurationMs.Value) < 5000).ToArray();
            }
            if (matches.Length != 1)
            {
                result.Add(matches.Length > 1
                    ? new(null, null, false, true, "ambiguous", "unknown", matches.Select(track => track.Id).ToArray())
                    : new(null, null, false, false, candidates.Length > 0 ? "identity_conflict" : "no_match", "missing", []));
                continue;
            }
            var trackId = matches[0].Id;
            var available = assets.GetValueOrDefault(trackId) ?? [];
            var qualifying = available.Where(asset => !request.RequireOriginal || asset.IsOriginal)
                .Where(asset => !request.MinimumBitrateKbps.HasValue || (asset.BitrateKbps ?? 0) >= request.MinimumBitrateKbps.Value).ToArray();
            var storageUnavailable = false;
            var playable = false;
            foreach (var asset in qualifying)
            {
                if (storage is null || !storage.TryResolveLibrary(asset.StorageKey, out var path))
                {
                    storageUnavailable = true;
                    continue;
                }
                try
                {
                    using var stream = File.OpenRead(path);
                    if (stream.Length > 0) { playable = true; break; }
                }
                catch (FileNotFoundException) { }
                catch (DirectoryNotFoundException) { storageUnavailable |= !Directory.Exists(storage.LibraryRoot); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    storageUnavailable = true;
                }
            }
            storageUnavailable &= !playable;
            var audioStatus = playable ? "playable" : storageUnavailable ? "unavailable"
                : qualifying.Length == 0 && available.Count > 0 ? "quality_low" : "missing";
            result.Add(new(trackId, playable ? trackId : null, storageUnavailable, false,
                playable ? "local_match" : storageUnavailable ? "storage_unavailable" : audioStatus,
                audioStatus, [trackId], verified is not null, exactHashTracks.Any(track => track.Id == trackId)));
        }
        return result;
    }
}
