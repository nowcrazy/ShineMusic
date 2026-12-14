using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Npgsql;
using ShineMusic.Model.Contracts;
using ShineMusic.Model.Entities;
using ShineMusic.Model.Options;
using ShineMusic.Repository.Data;
using ShineMusic.Repository.Persistence;
using ShineMusic.Service.SourceDownload;
using SqlSugar;

namespace ShineMusic.Service;

/// <summary>逐首维护公开曲目资料。外部查询只读，写入须带预览版本并在串行化事务中重验。</summary>
public sealed class CatalogMetadataMaintenanceService(
    ISqlSugarClient db,
    ArtworkFetcher artworkFetcher,
    LibraryStoragePaths paths,
    IOptions<SourceDownloadOptions> scoreOptions,
    ILogger<CatalogMetadataMaintenanceService> logger,
    IOptions<MetadataLookupOptions> lookupOptions)
{
    private const int MaxBatch = 100;
    private const string Source = "itunes";
    private readonly ImportScoringService scoring = new(db, scoreOptions);
    private DateTime nextRequestUtc;

    public Task<CatalogMetadataResult> PreviewAsync(CatalogMetadataPreviewRequest request, CancellationToken ct) =>
        RunAsync(Validate(request.TrackIds), id => InspectAsync(id, null, Guid.Empty, ct), ct);

    public Task<CatalogMetadataResult> ApplyAsync(CatalogMetadataApplyRequest request, Guid actorUserId, CancellationToken ct)
    {
        if (actorUserId == Guid.Empty || request.Items is not { Count: >= 1 and <= MaxBatch }
            || request.Items.Any(item => item is null || item.Version?.Length != 64))
            throw new ArgumentException("Select 1 to 100 tracks with preview versions.", nameof(request));
        var ids = Validate(request.Items.Select(item => item.TrackId).ToArray());
        if (ids.Length != request.Items.Count) throw new ArgumentException("Track IDs must be unique.", nameof(request));
        var selections = request.Items.ToDictionary(item => item.TrackId);
        return RunAsync(ids, id => InspectAsync(id, selections[id], actorUserId, ct), ct);
    }

    public Task<CatalogMetadataResult> RollbackAsync(CatalogMetadataRollbackRequest request, Guid actorUserId, CancellationToken ct)
    {
        if (actorUserId == Guid.Empty) throw new ArgumentException("An administrator is required.", nameof(actorUserId));
        var ids = Validate(request.OperationIds);
        return RunAsync(ids, id => RollbackOneAsync(id, actorUserId, ct), ct);
    }

    private static Guid[] Validate(IReadOnlyList<Guid>? ids)
    {
        if (ids is not { Count: >= 1 and <= MaxBatch } || ids.Any(id => id == Guid.Empty))
            throw new ArgumentException($"Select 1 to {MaxBatch} valid IDs.", nameof(ids));
        return ids.Distinct().ToArray();
    }

    private async Task<CatalogMetadataResult> RunAsync(Guid[] ids, Func<Guid, Task<CatalogMetadataRow>> operation, CancellationToken ct)
    {
        var rows = new List<CatalogMetadataRow>(ids.Length);
        foreach (var id in ids)
        {
            ct.ThrowIfCancellationRequested();
            try { rows.Add(await operation(id)); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.SerializationFailure)
            { rows.Add(Error(id, "version_conflict", "conflict")); }
            catch (Exception error)
            {
                logger.LogWarning(error, "Metadata maintenance failed for {TrackId}", id);
                rows.Add(Error(id, "operation_failed", "failed"));
            }
        }
        return new CatalogMetadataResult(rows);
    }

    private async Task<CatalogMetadataRow> InspectAsync(Guid id, CatalogMetadataSelection? selection, Guid actor, CancellationToken ct)
    {
        var state = await ReadStateAsync(id, ct);
        if (state is null) return Error(id, "track_unavailable");

        if (selection is not null && state.Active is { } active && active.Version == selection.Version)
        {
            var applied = DeserializeApplied(active.AppliedChangesJson);
            return Row(state, active.Version, "already_applied", applied?.Changes ?? [], active.Id, [], false, applied?.After.Link?.AutoScore);
        }

        // A leased import is not a missing link. Do not fall back to a track-only edit.
        if (HasActiveLease(state.Links))
            return Row(state, state.Version, "conflict", [], state.Active?.Id, ["version_conflict"], false, null);

        var candidate = await FetchAsync(state, downloadArtwork: false, ct);
        if (selection is null) return await BuildPlanAsync(state, candidate, ct);

        // Verify the preview before downloading an image. This avoids orphan files for stale requests.
        var preview = await BuildPlanAsync(state, candidate, ct);
        if (selection.Version != preview.Version || selection.RepairStatus && !state.CanRepairStatus)
            return preview with { Status = "conflict", Issues = preview.Issues.Append("version_conflict").ToArray() };
        if (preview.Changes.Count == 0 && !selection.RepairStatus)
            return preview with { Status = "unchanged" };

        if (preview.Changes.Any(change => change.Field == "artwork"))
        {
            candidate = await FetchAsync(state, downloadArtwork: true, ct);
        }

        var committed = false;
        await db.Ado.BeginTranAsync(IsolationLevel.Serializable);
        try
        {
            var current = await ReadStateAsync(id, ct);
            if (current is null) return Error(id, "track_unavailable");
            if (HasActiveLease(current.Links)) return Error(id, "version_conflict", "conflict");
            var plan = await BuildPlanAsync(current, candidate, ct);
            if (current.Version != state.Version || plan.Version != selection.Version
                || selection.RepairStatus && !current.CanRepairStatus)
                return plan with { Status = "conflict", Issues = plan.Issues.Append("version_conflict").Distinct().ToArray() };
            if (!SameOperationState(state.Active, current.Active))
                return plan with { Status = "conflict", Issues = ["version_conflict"] };

            var changes = plan.Changes.ToList();
            if (changes.Any(change => change.Field == "artwork")
                && (candidate?.StorageKey is null || !paths.TryResolve(candidate.StorageKey, out var artworkPath)
                    || !ArtworkFetcher.IsReadableImage(artworkPath)))
            {
                changes.RemoveAll(change => change.Field == "artwork");
                if (changes.Count == 0 && !selection.RepairStatus)
                    return plan with { Status = "failed", Changes = [], Issues = ["artwork_unavailable"] };
            }

            var before = Capture(current);
            await ApplyTrackChangesAsync(current, candidate, changes, ct);
            if (current.Item is { } item)
            {
                // Compare against the persisted status, including when repairing a failed import.
                var itemBeforeUpdate = before.Link!;
                var attemptId = item.AttemptId;
                if (selection.RepairStatus)
                {
                    changes.Add(new("import.status", item.Status, LibraryImportItemStatuses.Published, "verified_published_asset"));
                    item.Status = LibraryImportItemStatuses.Published;
                    item.ErrorCode = null;
                    item.ErrorMessage = null;
                }
                ApplyImportChanges(item, candidate, changes);
                ImportScoringPolicy.Apply(item, await scoring.EvaluateAsync(item, ct));
                var now = DateTime.UtcNow;
                item.UpdatedAtUtc = now;
                var linkUpdate = db.Updateable(item).UpdateColumns(row => new
                {
                    row.Status, row.ErrorCode, row.ErrorMessage, row.AlbumTitle, row.ReleaseYear,
                    row.TrackNumber, row.DiscNumber, row.ReleaseDate, row.GenresJson,
                    row.OriginalGenresJson, row.ArtworkStorageKey, row.MetadataAuditJson,
                    row.AutoScore, row.AutoScoreBreakdownJson, row.UpdatedAtUtc
                }).Where(row => row.Id == item.Id && !row.IsDeleted && row.UpdatedAtUtc == itemBeforeUpdate.UpdatedAtUtc
                    && row.Status == itemBeforeUpdate.Status && (row.LeaseUntilUtc == null || row.LeaseUntilUtc <= now));
                linkUpdate = attemptId is { } attempt
                    ? linkUpdate.Where(row => row.AttemptId == attempt)
                    : linkUpdate.Where(row => !row.AttemptId.HasValue);
                if (await linkUpdate.ExecuteCommandAsync(ct) != 1)
                    return Error(id, "version_conflict", "conflict");
            }
            var after = Capture(current);
            var operation = new CatalogMetadataOperation
            {
                TrackId = id,
                ActorUserId = actor,
                Version = selection.Version,
                Status = "applied",
                OriginalSnapshotJson = JsonSerializer.Serialize(before),
                AppliedChangesJson = JsonSerializer.Serialize(new OperationDelta(before, after, changes)),
                CreatedAtUtc = DateTime.UtcNow
            };
            await db.Insertable(operation).ExecuteCommandAsync(ct);
            await db.Ado.CommitTranAsync();
            committed = true;
            return plan with { Status = "applied", Changes = changes, OperationId = operation.Id,
                OriginalScore = state.OriginalScore, EstimatedScore = current.Item?.AutoScore, CanRepairStatus = false };
        }
        catch (Exception error) when (IsSerializationConflict(error))
        {
            return Error(id, "version_conflict", "conflict");
        }
        catch (Exception error)
        {
            logger.LogWarning(error, "Published metadata maintenance transaction failed for {TrackId}", id);
            return Error(id, "operation_failed", "failed");
        }
        finally
        {
            if (!committed) await db.Ado.RollbackTranAsync();
            if (!committed && candidate?.StorageKey is { } key && paths.TryResolve(key, out var path))
            {
                try { File.Delete(path); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                { logger.LogWarning(error, "Could not remove unused artwork for {TrackId}", id); }
            }
        }
    }

    private async Task<State?> ReadStateAsync(Guid id, CancellationToken ct)
    {
        var track = await db.Queryable<Track>().FirstAsync(row => row.Id == id && row.PublishedAt.HasValue && !row.IsRecycled, ct);
        if (track is null) return null;
        await CatalogQueries.HydrateTracksAsync(db, [track], ct);
        var links = await db.Queryable<LibraryImportItem>().Where(row => row.PublishedTrackId == id).ToListAsync(ct);
        var valid = links.Where(link => ValidPublishedLink(track, link)).ToArray();
        var issues = new HashSet<string>();
        if (links.Count != valid.Length) issues.Add("invalid_link");
        if (valid.Length > 1) issues.Add("ambiguous_link");
        if (valid.Length == 0) issues.Add("no_valid_link");
        var item = valid.Length == 1 ? valid[0] : null;
        var canRepair = item?.Status == LibraryImportItemStatuses.ProcessingFailed
            && await HasValidPublishedAssetAsync(track, item, ct);
        if (item?.Status == LibraryImportItemStatuses.ProcessingFailed && canRepair) issues.Add("status_repair_available");
        else if (item?.Status == LibraryImportItemStatuses.ProcessingFailed) issues.Add("track_unavailable");
        var locked = LockedFields(track, item);
        if (locked.Count > 0) issues.Add("metadata_locked");
        if (HasReleaseConflict(track, item)) issues.Add("release_conflict");
        var latest = await db.Queryable<CatalogMetadataOperation>().Where(row => row.TrackId == id)
            .OrderBy(row => row.CreatedAtUtc, OrderByType.Desc).FirstAsync(ct);
        var active = latest?.Status == "applied" ? latest : null;
        if (active is null)
            active = await db.Queryable<CatalogMetadataOperation>().Where(row => row.TrackId == id && row.Status == "applied")
                .OrderBy(row => row.CreatedAtUtc, OrderByType.Desc).FirstAsync(ct);
        var shared = track.AlbumId is { } albumId ? await db.Queryable<Track>()
            .CountAsync(row => row.AlbumId == albumId && row.PublishedAt.HasValue && !row.IsRecycled, ct) : 0;
        var score = ReadOriginalScore(item);
        if (score is null) issues.Add("score_unknown");
        var version = Version(track, item, links, locked, latest, active, canRepair, shared);
        return new State(track, item, links, score, version, latest, active, shared, issues, canRepair, locked);
    }

    private static bool IsSerializationConflict(Exception error) =>
        error.GetBaseException() is PostgresException { SqlState: PostgresErrorCodes.SerializationFailure };

    private static bool HasActiveLease(IEnumerable<LibraryImportItem> links) =>
        links.Any(item => !item.IsDeleted && !item.IsUserUpload && item.LeaseUntilUtc > DateTime.UtcNow);

    private static bool ValidPublishedLink(Track track, LibraryImportItem item)
    {
        if (item.IsDeleted || item.IsUserUpload || item.LeaseUntilUtc > DateTime.UtcNow
            || item.Status is not (LibraryImportItemStatuses.Published or LibraryImportItemStatuses.ProcessingFailed)
            || string.IsNullOrWhiteSpace(item.ContentHash)) return false;
        var asset = track.MediaAssets.FirstOrDefault(row => row.IsOriginal && row.IsPublished
            && row.ContentHash.Equals(item.ContentHash, StringComparison.OrdinalIgnoreCase)
            && (item.OriginalStorageKey is null || item.OriginalStorageKey == row.StorageKey));
        if (asset is null || string.IsNullOrWhiteSpace(item.Title) || MetadataMerge.List(item.ArtistsJson).Length == 0) return false;
        return TrackIdentityMatcher.EvaluateRecording(
            new(track.Title ?? "", Artists(track), track.DurationMs, track.Album?.Title, track.Isrc),
            new(item.Title, MetadataMerge.List(item.ArtistsJson), item.DurationMs, item.AlbumTitle, item.Isrc)).Verdict == IdentityVerdict.Matched;
    }

    private async Task<bool> HasValidPublishedAssetAsync(Track track, LibraryImportItem item, CancellationToken ct)
    {
        var asset = track.MediaAssets.FirstOrDefault(row => row.IsOriginal && row.IsPublished
            && row.ContentHash.Equals(item.ContentHash, StringComparison.OrdinalIgnoreCase));
        if (asset is null || !paths.TryResolve(asset.StorageKey, out var file)) return false;
        try
        {
            await using var stream = File.OpenRead(file);
            var hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, ct));
            return hash.Equals(item.ContentHash, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    private static bool HasReleaseConflict(Track track, LibraryImportItem? item) =>
        item is not null && (item.AlbumTitle is { Length: > 0 } title && track.Album is not null
            && !IdentityMetadataText.AreEquivalent(title, track.Album.Title)
            || item.ReleaseYear is > 0 && track.ReleaseYear is > 0 && item.ReleaseYear != track.ReleaseYear);

    private static HashSet<string> LockedFields(Track track, LibraryImportItem? item) =>
        MetadataMerge.Audit(track.MetadataAuditJson).Concat(item is null ? [] : MetadataMerge.Audit(item.MetadataAuditJson))
            .Where(row => row.ManualLocked || row.CandidateJson is not null)
            .Select(row => row.Field).ToHashSet(StringComparer.OrdinalIgnoreCase);

    private string Version(Track track, LibraryImportItem? item, IReadOnlyList<LibraryImportItem> links,
        IReadOnlySet<string> locked, CatalogMetadataOperation? latest, CatalogMetadataOperation? active,
        bool repair, int shared) => Digest(new
        {
            track.Id, track.Title, track.DurationMs, track.Isrc, track.PublishedAt, track.IsRecycled,
            track.AlbumId, track.ReleaseYear, track.ReleaseDate, track.TrackNumber, track.DiscNumber,
            track.ArtworkId, track.RegionCategory, track.OriginalGenresJson, track.MetadataAuditJson,
            album = track.Album is null ? null : new { track.Album.Id, track.Album.Title, track.Album.ReleaseYear, track.Album.ArtworkId },
            artists = Artists(track), genres = track.TrackGenres.Select(row => row.GenreId).OrderBy(id => id),
            links = links.OrderBy(row => row.Id).Select(row => new { row.Id, row.Status, row.IsDeleted, row.IsUserUpload,
                row.AttemptId, row.LeaseUntilUtc, row.UpdatedAtUtc, row.ContentHash, row.OriginalStorageKey,
                row.AlbumTitle, row.ReleaseYear, row.TrackNumber, row.DiscNumber, row.ReleaseDate,
                row.GenresJson, row.OriginalGenresJson, row.ArtworkStorageKey, row.MetadataAuditJson,
                row.AutoScore, row.AutoScoreBreakdownJson }),
            score = item?.AutoScore, locked = locked.OrderBy(value => value), latest = latest?.Id,
            latestStatus = latest?.Status, active = active?.Id, repair, shared,
            policy = SourceScoreCalculator.PolicyId(scoreOptions.Value.ScoreWeights)
        });

    private async Task<ItunesMetadataResult?> FetchAsync(State state, bool downloadArtwork, CancellationToken ct)
    {
        var track = state.Track;
        var options = lookupOptions.Value;
        var artists = Artists(track);
        var album = track.Album?.Title ?? state.Item?.AlbumTitle;
        var artworkMissing = track.ArtworkId is null && track.Album?.ArtworkId is null
            && !state.Locked.Overlaps(["artwork", "cover"]);
        var needs = artworkMissing || track.ReleaseYear is null || track.TrackNumber is null
            || track.DiscNumber is null || string.IsNullOrWhiteSpace(album)
            || track.TrackGenres.Count == 0 && string.IsNullOrWhiteSpace(track.OriginalGenresJson);
        if (!needs || !options.ProvidersEnabled || !options.ItunesEnabled || state.Issues.Contains("release_conflict")) return null;
        if (string.IsNullOrWhiteSpace(track.Title) || artists.Length == 0 || track.DurationMs is not > 0)
            return new ItunesMetadataResult(false, Error: "identity_insufficient");
        var wait = nextRequestUtc - DateTime.UtcNow;
        if (wait > TimeSpan.Zero) await Task.Delay(wait, ct);
        nextRequestUtc = DateTime.UtcNow.AddMilliseconds(Math.Clamp(options.ItunesIntervalMilliseconds, 0, 60000));
        var dir = Path.Combine(paths.Root, "artwork");
        return state.Item?.ItunesTrackId is > 0
            ? await artworkFetcher.FetchMatchedAsync(track.Title, artists, album, track.DurationMs,
                "artwork", dir, downloadArtwork && artworkMissing, state.Item.ItunesTrackId.Value, ct)
            : await artworkFetcher.FetchMatchedAsync(track.Title, artists, album, track.DurationMs,
                "artwork", dir, downloadArtwork && artworkMissing, ct);
    }

    private async Task<CatalogMetadataRow> BuildPlanAsync(State state, ItunesMetadataResult? candidate, CancellationToken ct)
    {
        var issues = new HashSet<string>(state.Issues);
        if (candidate is { Success: false }) issues.Add(candidate.Error == "metadata_ambiguous" ? "ambiguous_link" : "no_valid_link");
        var changes = ProposedChanges(state, candidate, out var masked);
        if (masked) issues.Add("metadata_locked");
        var version = Digest(new
        {
            state = state.Version,
            candidate = candidate is null ? null : new { candidate.Success, candidate.Error,
                candidate.ItunesTrackId, candidate.TrackTitle, candidate.ArtistName, candidate.TrackTimeMs,
                candidate.AlbumTitle, candidate.ReleaseYear, candidate.ReleaseDate, candidate.TrackNumber,
                candidate.DiscNumber, candidate.Genre, candidate.ArtworkAvailable }
        });
        var score = await EstimateAsync(state, candidate, changes, ct);
        return new CatalogMetadataRow(state.Track.Id, state.Track.Title, version,
            candidate is { Success: false } ? "unavailable" : changes.Count == 0 ? "unchanged" : "preview",
            changes, state.Shared, state.OriginalScore, score, state.Active?.Id, issues.Order(StringComparer.Ordinal).ToArray(), state.CanRepairStatus);
    }

    private static List<CatalogMetadataChange> ProposedChanges(State state, ItunesMetadataResult? candidate, out bool masked)
    {
        var track = state.Track;
        var rows = new List<CatalogMetadataChange>();
        var anyMasked = false;
        void Add(string field, object? existing, object? proposed, string lockField)
        {
            if (proposed is null || existing is not null) return;
            if (state.Locked.Contains(lockField)) { anyMasked = true; return; }
            rows.Add(new(field, null, Convert.ToString(proposed, CultureInfo.InvariantCulture), Source));
        }
        if (candidate is not { Success: true }) { masked = false; return rows; }
        if (track.AlbumId is null && !string.IsNullOrWhiteSpace(candidate.AlbumTitle)) Add("album", null, candidate.AlbumTitle, "album");
        Add("releaseYear", track.ReleaseYear ?? state.Item?.ReleaseYear ?? track.Album?.ReleaseYear, candidate.ReleaseYear, "releaseYear");
        Add("trackNumber", track.TrackNumber ?? state.Item?.TrackNumber, candidate.TrackNumber is > 0 ? candidate.TrackNumber : null, "trackNumber");
        Add("discNumber", track.DiscNumber ?? state.Item?.DiscNumber, candidate.DiscNumber is > 0 ? candidate.DiscNumber : null, "discNumber");
        Add("releaseDate", track.ReleaseDate ?? state.Item?.ReleaseDate, candidate.ReleaseDate, "releaseDate");
        if (track.ArtworkId is null && track.Album?.ArtworkId is null && candidate.ArtworkAvailable)
            Add("artwork", null, "available", "artwork");
        if (track.TrackGenres.Count == 0 && string.IsNullOrWhiteSpace(track.OriginalGenresJson)
            && !string.IsNullOrWhiteSpace(candidate.Genre)) Add("genres", null, candidate.Genre, "genres");
        masked = anyMasked;
        return rows;
    }

    private async Task<int?> EstimateAsync(State state, ItunesMetadataResult? candidate,
        List<CatalogMetadataChange> changes, CancellationToken ct)
    {
        if (state.Item is null) return null;
        var item = state.Item;
        var snapshot = LinkSnapshot.From(item)!;
        try
        {
            // The scoring policy uses field provenance as well as values. Preview the same
            // merge, including locks and audit evidence, without fetching or persisting artwork.
            if (candidate is { ArtworkAvailable: true, StorageKey: null })
                candidate = candidate with { StorageKey = "verified-artwork" };
            ApplyImportChanges(item, candidate, changes);
            return (await scoring.EvaluateAsync(item, ct)).Total;
        }
        finally { snapshot.Restore(item); }
    }

    private async Task ApplyTrackChangesAsync(State state, ItunesMetadataResult? candidate, List<CatalogMetadataChange> changes, CancellationToken ct)
    {
        var track = state.Track;
        if (candidate is { Success: true } && changes.Count > 0)
        {
            if (track.AlbumId is null && changes.Any(row => row.Field == "album"))
            {
                // Never merge unrelated releases by matching their names.
                var album = new Album { Title = candidate.AlbumTitle!.Trim(), ReleaseYear = candidate.ReleaseYear };
                await db.Insertable(album).ExecuteCommandAsync(ct);
                AddChange(changes, "albumId", null, album.Id.ToString());
                track.AlbumId = album.Id;
            }
            if (track.ReleaseYear is null && changes.Any(row => row.Field == "releaseYear")) track.ReleaseYear = candidate.ReleaseYear;
            if (track.TrackNumber is null && changes.Any(row => row.Field == "trackNumber")) track.TrackNumber = candidate.TrackNumber;
            if (track.DiscNumber is null && changes.Any(row => row.Field == "discNumber")) track.DiscNumber = candidate.DiscNumber;
            if (track.ReleaseDate is null && changes.Any(row => row.Field == "releaseDate")) track.ReleaseDate = candidate.ReleaseDate;
            if (track.ArtworkId is null && changes.Any(row => row.Field == "artwork")
                && candidate.StorageKey is { Length: > 0 } key)
            {
                var artwork = new Artwork { StorageKey = key, ContentType = candidate.ContentType ?? "image/jpeg" };
                await db.Insertable(artwork).ExecuteCommandAsync(ct);
                track.ArtworkId = artwork.Id;
                AddChange(changes, "artworkId", null, artwork.Id.ToString());
            }
            if (track.TrackGenres.Count == 0 && changes.Any(row => row.Field == "genres") && candidate.Genre is { Length: > 0 } genre)
            {
                track.OriginalGenresJson = JsonSerializer.Serialize(new[] { genre });
                var mood = GenreMoodMapper.Map(genre);
                if (mood is not null)
                {
                    var existing = await db.Queryable<Genre>().FirstAsync(row => row.Name == mood, ct);
                    if (existing is null)
                    {
                        existing = new Genre { Name = mood };
                        await db.Insertable(existing).ExecuteCommandAsync(ct);
                    }
                    var link = new TrackGenre { TrackId = track.Id, GenreId = existing.Id };
                    await db.Insertable(link).ExecuteCommandAsync(ct);
                    track.TrackGenres.Add(link);
                    AddChange(changes, "genreLink", null, existing.Id.ToString());
                }
            }
            AddTrackAudit(track, candidate);
        }
        if (changes.Any(row => row.Field is "albumId" or "releaseYear" or "trackNumber" or "discNumber"
            or "releaseDate" or "artworkId" or "genreLink" or "genres"))
            await db.Updateable(track).UpdateColumns(row => new
            {
                row.AlbumId, row.ReleaseYear, row.TrackNumber, row.DiscNumber, row.ReleaseDate,
                row.ArtworkId, row.OriginalGenresJson, row.MetadataAuditJson
            }).Where(row => row.Id == track.Id && row.PublishedAt.HasValue && !row.IsRecycled).ExecuteCommandAsync(ct);
    }

    private static void AddTrackAudit(Track track, ItunesMetadataResult candidate)
    {
        var entries = MetadataMerge.Audit(track.MetadataAuditJson);
        void Add(string field, object? value)
        {
            if (value is null || entries.Any(row => row.Field == field)) return;
            entries.Add(new MetadataFieldAuditDto(field, JsonSerializer.Serialize(value), Source,
                candidate.ItunesTrackId?.ToString(CultureInfo.InvariantCulture), DateTime.UtcNow, false));
        }
        Add("album", track.Album?.Title ?? candidate.AlbumTitle);
        Add("releaseYear", track.ReleaseYear);
        Add("trackNumber", track.TrackNumber);
        Add("discNumber", track.DiscNumber);
        Add("releaseDate", track.ReleaseDate);
        Add("artwork", track.ArtworkId);
        Add("genres", track.OriginalGenresJson);
        track.MetadataAuditJson = JsonSerializer.Serialize(entries);
    }

    private static void ApplyImportChanges(LibraryImportItem item, ItunesMetadataResult? candidate,
        List<CatalogMetadataChange> changes)
    {
        if (candidate is not { Success: true }) return;
        var sourceId = candidate.ItunesTrackId?.ToString(CultureInfo.InvariantCulture);
        if (string.IsNullOrWhiteSpace(item.AlbumTitle) && changes.Any(row => row.Field == "album"))
            MetadataMerge.Fill(item, "album", item.AlbumTitle, candidate.AlbumTitle, true, value => item.AlbumTitle = value, Source, sourceId);
        if (item.ReleaseYear is null && changes.Any(row => row.Field == "releaseYear"))
            MetadataMerge.Fill(item, "releaseYear", item.ReleaseYear, candidate.ReleaseYear, true, value => item.ReleaseYear = value, Source, sourceId);
        if (item.TrackNumber is null && changes.Any(row => row.Field == "trackNumber"))
            MetadataMerge.Fill(item, "trackNumber", item.TrackNumber, candidate.TrackNumber, true, value => item.TrackNumber = value, Source, sourceId);
        if (item.DiscNumber is null && changes.Any(row => row.Field == "discNumber"))
            MetadataMerge.Fill(item, "discNumber", item.DiscNumber, candidate.DiscNumber, true, value => item.DiscNumber = value, Source, sourceId);
        if (item.ReleaseDate is null && changes.Any(row => row.Field == "releaseDate"))
            MetadataMerge.Fill(item, "releaseDate", item.ReleaseDate, candidate.ReleaseDate, true, value => item.ReleaseDate = value, Source, sourceId);
        if (string.IsNullOrWhiteSpace(item.ArtworkStorageKey) && changes.Any(row => row.Field == "artwork"))
            MetadataMerge.Fill(item, "cover", item.ArtworkStorageKey, candidate.StorageKey, true, value => item.ArtworkStorageKey = value, Source, sourceId);
        if (MetadataMerge.List(item.GenresJson).Length == 0 && changes.Any(row => row.Field == "genres"))
            MetadataMerge.Fill(item, "genres", MetadataMerge.List(item.GenresJson), new[] { candidate.Genre! }, true,
                value => item.GenresJson = JsonSerializer.Serialize(value), Source, sourceId);
    }

    private static void AddChange(List<CatalogMetadataChange> rows, string field, string? before, string? after)
    {
        var current = rows.FirstOrDefault(row => row.Field == field);
        if (current is null) rows.Add(new(field, before, after, Source));
        else rows[rows.IndexOf(current)] = current with { Field = field, After = after };
    }

    private static string[] Artists(Track track) => track.TrackArtists.Select(row => row.Artist?.Name)
        .OfType<string>().Where(name => !string.IsNullOrWhiteSpace(name)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    private static string Digest<T>(T value) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value))).ToLowerInvariant();

    private static int? ReadOriginalScore(LibraryImportItem? item)
    {
        if (item is null) return null;
        try
        {
            using var document = JsonDocument.Parse(item.AutoScoreBreakdownJson ?? "{}");
            if (document.RootElement.TryGetProperty("publishedScore", out var published))
                return published.TryGetProperty("total", out var total) && total.ValueKind == JsonValueKind.Number && total.TryGetInt32(out var score) ? score : null;
            return item.Status == LibraryImportItemStatuses.Published ? item.AutoScore : null;
        }
        catch (JsonException) { return null; }
    }

    private async Task<CatalogMetadataRow> RollbackOneAsync(Guid operationId, Guid actor, CancellationToken ct)
    {
        var operation = await db.Queryable<CatalogMetadataOperation>().FirstAsync(row => row.Id == operationId, ct);
        if (operation is null || operation.Status is not ("applied" or "rolled_back"))
            return Error(Guid.Empty, "operation_unavailable");
        if (operation.Status == "rolled_back") return Error(operation.TrackId, "already_rolled_back", "rolled_back") with { OperationId = operation.Id };

        var delta = DeserializeApplied(operation.AppliedChangesJson);
        if (delta is null) return Error(operation.TrackId, "operation_unavailable");
        var committed = false;
        await db.Ado.BeginTranAsync(IsolationLevel.Serializable);
        try
        {
            var track = await db.Queryable<Track>().FirstAsync(row => row.Id == operation.TrackId && row.PublishedAt.HasValue && !row.IsRecycled, ct);
            if (track is null) return Error(operation.TrackId, "track_unavailable");
            await CatalogQueries.HydrateTracksAsync(db, [track], ct);
            var links = await db.Queryable<LibraryImportItem>()
                .Where(row => row.PublishedTrackId == operation.TrackId && !row.IsDeleted && !row.IsUserUpload).ToListAsync(ct);
            if (HasActiveLease(links))
                return Error(track.Id, "version_conflict", "conflict") with { Version = operation.Version, OperationId = operation.Id };
            var item = links.FirstOrDefault(row => row.Id == delta.After.Link?.Id);
            if (!StateMatches(track, item, delta.After, delta.Changes))
                return Error(track.Id, "later_edit", "conflict") with { Version = operation.Version, OperationId = operation.Id };
            RestoreTrack(delta.Before.Track, track);
            await db.Updateable(track).UpdateColumns(row => new
            {
                row.AlbumId, row.ReleaseYear, row.TrackNumber, row.DiscNumber, row.ReleaseDate,
                row.ArtworkId, row.OriginalGenresJson, row.MetadataAuditJson
            }).ExecuteCommandAsync(ct);
            if (delta.Before.Link is not null && item is not null)
            {
                RestoreLink(delta.Before.Link, item);
                await db.Updateable(item).UpdateColumns(row => new
                {
                    row.Status, row.ErrorCode, row.ErrorMessage, row.AlbumTitle, row.ReleaseYear,
                    row.TrackNumber, row.DiscNumber, row.ReleaseDate, row.GenresJson,
                    row.OriginalGenresJson, row.ArtworkStorageKey, row.MetadataAuditJson,
                    row.AutoScore, row.AutoScoreBreakdownJson, row.UpdatedAtUtc
                }).ExecuteCommandAsync(ct);
            }
            if (!delta.Before.Track.GenreIds.SequenceEqual(delta.After.Track.GenreIds))
            {
                await db.Deleteable<TrackGenre>().Where(row => row.TrackId == track.Id).ExecuteCommandAsync(ct);
                if (delta.Before.Track.GenreIds.Length > 0)
                    await db.Insertable(delta.Before.Track.GenreIds.Select(genreId => new TrackGenre { TrackId = track.Id, GenreId = genreId }).ToArray()).ExecuteCommandAsync(ct);
            }
            operation.Status = "rolled_back";
            operation.RolledBackBy = actor;
            operation.RolledBackAtUtc = DateTime.UtcNow;
            await db.Updateable(operation).UpdateColumns(row => new { row.Status, row.RolledBackBy, row.RolledBackAtUtc })
                .Where(row => row.Id == operation.Id && row.Status == "applied").ExecuteCommandAsync(ct);
            await db.Ado.CommitTranAsync();
            committed = true;
            return new CatalogMetadataRow(track.Id, track.Title, operation.Version, "rolled_back", delta.Changes,
                0, ReadOriginalScore(item), item?.AutoScore, operation.Id, [], false);
        }
        catch (Exception error) when (IsSerializationConflict(error))
        {
            return Error(operation.TrackId, "version_conflict", "conflict") with { Version = operation.Version, OperationId = operation.Id };
        }
        catch (Exception error)
        {
            logger.LogWarning(error, "Metadata rollback failed for operation {OperationId}", operationId);
            return Error(operation.TrackId, "operation_failed", "failed");
        }
        finally { if (!committed) await db.Ado.RollbackTranAsync(); }
    }

    private static bool StateMatches(Track track, LibraryImportItem? item, OperationState after, IReadOnlyList<CatalogMetadataChange> changes)
    {
        var expected = after.Track;
        var checkTrack = changes.Any(change => change.Field is "albumId" or "releaseYear" or "trackNumber" or "discNumber"
            or "releaseDate" or "artworkId" or "genreLink" or "genres");
        if (checkTrack && (track.AlbumId != expected.AlbumId || track.ReleaseYear != expected.ReleaseYear
            || track.TrackNumber != expected.TrackNumber || track.DiscNumber != expected.DiscNumber
            || track.ReleaseDate != expected.ReleaseDate || track.ArtworkId != expected.ArtworkId
            || track.OriginalGenresJson != expected.OriginalGenresJson || track.MetadataAuditJson != expected.MetadataAuditJson)) return false;
        if (!track.TrackGenres.Select(row => row.GenreId).OrderBy(id => id).SequenceEqual(expected.GenreIds.OrderBy(id => id))) return false;
        if (after.Link is null) return item is null;
        if (item is null || item.Id != after.Link.Id) return false;
        return item.Status == expectedLinkStatus(after, item, changes) && item.ErrorCode == after.Link.ErrorCode
            && item.ErrorMessage == after.Link.ErrorMessage && item.AlbumTitle == after.Link.AlbumTitle
            && item.ReleaseYear == after.Link.ReleaseYear && item.TrackNumber == after.Link.TrackNumber
            && item.DiscNumber == after.Link.DiscNumber && item.ReleaseDate == after.Link.ReleaseDate
            && item.GenresJson == after.Link.GenresJson && item.OriginalGenresJson == after.Link.OriginalGenresJson
            && item.ArtworkStorageKey == after.Link.ArtworkStorageKey && item.MetadataAuditJson == after.Link.MetadataAuditJson
            && item.AutoScore == after.Link.AutoScore && item.AutoScoreBreakdownJson == after.Link.AutoScoreBreakdownJson;

        static string expectedLinkStatus(OperationState state, LibraryImportItem current, IReadOnlyList<CatalogMetadataChange> _) => state.Link!.Status;
    }

    private static void RestoreTrack(TrackSnapshot snapshot, Track track)
    {
        track.AlbumId = snapshot.AlbumId;
        track.ReleaseYear = snapshot.ReleaseYear;
        track.TrackNumber = snapshot.TrackNumber;
        track.DiscNumber = snapshot.DiscNumber;
        track.ReleaseDate = snapshot.ReleaseDate;
        track.ArtworkId = snapshot.ArtworkId;
        track.OriginalGenresJson = snapshot.OriginalGenresJson;
        track.MetadataAuditJson = snapshot.MetadataAuditJson;
    }

    private static void RestoreLink(LinkSnapshot snapshot, LibraryImportItem item)
    {
        item.Status = snapshot.Status;
        item.ErrorCode = snapshot.ErrorCode;
        item.ErrorMessage = snapshot.ErrorMessage;
        item.AlbumTitle = snapshot.AlbumTitle;
        item.ReleaseYear = snapshot.ReleaseYear;
        item.TrackNumber = snapshot.TrackNumber;
        item.DiscNumber = snapshot.DiscNumber;
        item.ReleaseDate = snapshot.ReleaseDate;
        item.GenresJson = snapshot.GenresJson;
        item.OriginalGenresJson = snapshot.OriginalGenresJson;
        item.ArtworkStorageKey = snapshot.ArtworkStorageKey;
        item.MetadataAuditJson = snapshot.MetadataAuditJson;
        item.AutoScore = snapshot.AutoScore;
        item.AutoScoreBreakdownJson = snapshot.AutoScoreBreakdownJson;
        item.UpdatedAtUtc = snapshot.UpdatedAtUtc;
    }

    private static OperationState Capture(State state) => new(TrackSnapshot.From(state.Track), LinkSnapshot.From(state.Item));
    private static OperationDelta? DeserializeApplied(string json)
    { try { return JsonSerializer.Deserialize<OperationDelta>(json); } catch (JsonException) { return null; } }
    private static bool SameOperationState(CatalogMetadataOperation? left, CatalogMetadataOperation? right) => left?.Id == right?.Id && left?.Status == right?.Status;
    private static CatalogMetadataRow Row(State state, string version, string status, IReadOnlyList<CatalogMetadataChange> changes,
        Guid? operationId, IReadOnlyList<string> issues, bool canRepair, int? estimate) =>
        new(state.Track.Id, state.Track.Title, version, status, changes, state.Shared, state.OriginalScore,
            estimate, operationId, issues, canRepair);
    private static CatalogMetadataRow Error(Guid id, string issue, string status = "unavailable") =>
        new(id, string.Empty, string.Empty, status, [], 0, null, null, null, [issue], false);

    private sealed record ScoreOnly(int Total);
    private sealed record State(Track Track, LibraryImportItem? Item, IReadOnlyList<LibraryImportItem> Links,
        int? OriginalScore, string Version, CatalogMetadataOperation? Latest, CatalogMetadataOperation? Active,
        int Shared, HashSet<string> Issues, bool CanRepairStatus, HashSet<string> Locked);
    private sealed record OperationDelta(OperationState Before, OperationState After, IReadOnlyList<CatalogMetadataChange> Changes);
    private sealed record OperationState(TrackSnapshot Track, LinkSnapshot? Link);
    private sealed record TrackSnapshot(Guid? AlbumId, int? ReleaseYear, int? TrackNumber, int? DiscNumber,
        string? ReleaseDate, Guid? ArtworkId, string? OriginalGenresJson, string? MetadataAuditJson, Guid[] GenreIds)
    {
        public static TrackSnapshot From(Track track) => new(track.AlbumId, track.ReleaseYear, track.TrackNumber,
            track.DiscNumber, track.ReleaseDate, track.ArtworkId, track.OriginalGenresJson, track.MetadataAuditJson,
            track.TrackGenres.Select(row => row.GenreId).ToArray());
    }
    private sealed record LinkSnapshot(Guid Id, string Status, string? ErrorCode, string? ErrorMessage, string? AlbumTitle,
        int? ReleaseYear, int? TrackNumber, int? DiscNumber, string? ReleaseDate, string GenresJson, string? OriginalGenresJson,
        string? ArtworkStorageKey, string? MetadataAuditJson, int? AutoScore, string? AutoScoreBreakdownJson, DateTime UpdatedAtUtc)
    {
        public static LinkSnapshot? From(LibraryImportItem? item) => item is null ? null : new(item.Id, item.Status,
            item.ErrorCode, item.ErrorMessage, item.AlbumTitle, item.ReleaseYear, item.TrackNumber, item.DiscNumber,
            item.ReleaseDate, item.GenresJson, item.OriginalGenresJson, item.ArtworkStorageKey, item.MetadataAuditJson,
            item.AutoScore, item.AutoScoreBreakdownJson, item.UpdatedAtUtc);
        public void Restore(LibraryImportItem item) => RestoreLink(this, item);
    }
}
