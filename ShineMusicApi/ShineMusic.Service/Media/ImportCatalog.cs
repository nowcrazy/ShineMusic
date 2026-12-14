using System.Text.Json;
using ShineMusic.Model.Domain;
using ShineMusic.Model.Entities;
using ShineMusic.Model.Ports;
using ShineMusic.Repository.Data;
using SqlSugar;

namespace ShineMusic.Service;

/// <summary>Connects catalog lookups to import enrichment and publication.</summary>
public static class ImportCatalog
{
    private sealed record SourceSnapshot(string SourceProvider, string ProviderTrackId,
        string? OriginalPlatform, string? OriginalTrackId, string? ExpectedTitle,
        string? ExpectedArtistsJson, long? ExpectedDurationMs, string? ExpectedAlbumTitle,
        string? Title, string ArtistsJson, long? DurationMs, string? AlbumTitle);

    private sealed record TrackSnapshot(Track Track, string[] Artists, string[] AlbumArtists,
        string[] Genres, Album? Album);

    /// <summary>Find a verified public catalog target for an import item without issuing network requests.</summary>
    public static async Task<LocalCatalogResult?> LookupAsync(ISqlSugarClient db, IAudioStorage? storage,
        LibraryImportItem item, ExternalDownloadTask? sourceTask, CancellationToken cancellationToken)
    {
        var title = sourceTask?.ExpectedTitle ?? item.Title ?? sourceTask?.Title;
        var artistsJson = sourceTask?.ExpectedArtistsJson ?? item.ArtistsJson ?? sourceTask?.ArtistsJson;
        var artists = PublishGate.DeserializeList(artistsJson);
        var duration = sourceTask?.ExpectedDurationMs ?? item.DurationMs ?? sourceTask?.DurationMs;
        var album = sourceTask?.ExpectedAlbumTitle ?? item.AlbumTitle ?? sourceTask?.AlbumTitle;
        var platform = sourceTask?.OriginalPlatform ?? sourceTask?.SourceProvider;
        var sourceId = sourceTask is null ? null
            : sourceTask.OriginalPlatform is null ? sourceTask.ProviderTrackId : sourceTask.OriginalTrackId;
        var request = new LocalCatalogRequest(title, artists, album, duration, platform, sourceId,
            item.ContentHash, OwnerId: null);
        var result = (await LocalCatalog.LookupAsync(db, storage, [request], cancellationToken))[0];
        return result;
    }

    /// <summary>
    /// Fill absent import metadata from one identity-matched public track before lyrics and provider lookups.
    /// Existing values and explicitly locked empty fields remain authoritative.
    /// </summary>
    public static async Task<IReadOnlyList<string>> FillMissingMetadataAsync(ISqlSugarClient db,
        LibraryImportItem item, ExternalDownloadTask? sourceTask, LibraryStoragePaths libraryPaths,
        QuarantineStoragePaths quarantinePaths, Guid? attemptId, CancellationToken cancellationToken)
    {
        if (item.IsUserUpload) return [];
        var local = await LookupAsync(db, null, item, sourceTask, cancellationToken);
        if (local?.TrackId is not { } trackId || local.Ambiguous || local.Reason == "identity_conflict") return [];

        var track = await db.Queryable<Track>()
            .Where(row => row.Id == trackId && row.PublishedAt != null && !row.IsRecycled)
            .FirstAsync(cancellationToken);
        if (track is null) return [];

        var artistNames = await db.Queryable<TrackArtist, Artist>((link, artist) => link.ArtistId == artist.Id)
            .Where((link, artist) => link.TrackId == trackId)
            .Select((link, artist) => artist.Name).ToListAsync(cancellationToken);
        var album = track.AlbumId is { } albumId
            ? await db.Queryable<Album>().FirstAsync(row => row.Id == albumId, cancellationToken)
            : null;
        var albumArtistNames = album is null
            ? []
            : await db.Queryable<AlbumArtist, Artist>((link, artist) => link.ArtistId == artist.Id)
                .Where((link, artist) => link.AlbumId == album.Id)
                .Select((link, artist) => artist.Name).ToListAsync(cancellationToken);
        var genres = await db.Queryable<TrackGenre, Genre>((link, genre) => link.GenreId == genre.Id)
            .Where((link, genre) => link.TrackId == trackId)
            .Select((link, genre) => genre.Name).ToListAsync(cancellationToken);
        var filled = new List<string>();
        var sourceId = trackId.ToString("D");

        void Add<T>(string field, T current, T candidate, bool empty, Action<T> assign)
        {
            if (MetadataMerge.Fill(item, field, current, candidate, empty, assign, "local-catalog", sourceId))
                filled.Add(field);
        }

        Add("title", item.Title, track.Title, string.IsNullOrWhiteSpace(item.Title), value => item.Title = value);
        Add("artists", MetadataMerge.List(item.ArtistsJson), artistNames.ToArray(), MetadataMerge.List(item.ArtistsJson).Length == 0,
            value => item.ArtistsJson = JsonSerializer.Serialize(value));
        Add("album", item.AlbumTitle, album?.Title, string.IsNullOrWhiteSpace(item.AlbumTitle), value => item.AlbumTitle = value);
        Add("releaseYear", item.ReleaseYear, track.ReleaseYear ?? album?.ReleaseYear, item.ReleaseYear is null,
            value => item.ReleaseYear = value);
        Add("releaseDate", item.ReleaseDate, track.ReleaseDate, string.IsNullOrWhiteSpace(item.ReleaseDate),
            value => item.ReleaseDate = value);
        Add("trackNumber", item.TrackNumber, track.TrackNumber, item.TrackNumber is null, value => item.TrackNumber = value);
        Add("discNumber", item.DiscNumber, track.DiscNumber, item.DiscNumber is null, value => item.DiscNumber = value);
        Add("isrc", item.Isrc, track.Isrc, string.IsNullOrWhiteSpace(item.Isrc), value => item.Isrc = value);
        Add("albumArtists", MetadataMerge.List(item.AlbumArtistsJson),
            ParseList(track.AlbumArtistsJson).Length > 0 ? ParseList(track.AlbumArtistsJson) : albumArtistNames.ToArray(),
            MetadataMerge.List(item.AlbumArtistsJson).Length == 0, value => item.AlbumArtistsJson = JsonSerializer.Serialize(value));
        Add("originalGenres", MetadataMerge.List(item.OriginalGenresJson), ParseList(track.OriginalGenresJson),
            MetadataMerge.List(item.OriginalGenresJson).Length == 0, value => item.OriginalGenresJson = JsonSerializer.Serialize(value));
        Add("genres", MetadataMerge.List(item.GenresJson), genres.ToArray(), MetadataMerge.List(item.GenresJson).Length == 0,
            value => item.GenresJson = JsonSerializer.Serialize(value));
        Add("regionCategory", item.RegionCategory, track.RegionCategory, string.IsNullOrWhiteSpace(item.RegionCategory),
            value => item.RegionCategory = value);

        await FillArtworkAsync(db, item, track, album, libraryPaths, quarantinePaths, attemptId, sourceId,
            filled, cancellationToken);
        await FillLyricsAsync(db, item, trackId, sourceId, filled, cancellationToken);

        if (track.DurationMs is > 0 && item.DurationMs is > 0)
        {
            var identity = new SourceDownload.TrackIdentity(item.Title ?? string.Empty,
                MetadataMerge.List(item.ArtistsJson), item.DurationMs, item.AlbumTitle);
            var reference = new SourceDownload.TrackIdentity(track.Title, artistNames, track.DurationMs,
                album?.Title, track.Isrc);
            ImportScoringPolicy.RecordMachineEvidence(item, identity, reference, "local-catalog", sourceId);
        }

        return filled;
    }

    /// <summary>Return a matching public track for media repair/reuse after the import identity is checked.</summary>
    public static async Task<Guid?> TryReuseAsync(ISqlSugarClient db, LibraryImportItem item,
        IAudioStorage storage, CancellationToken cancellationToken)
    {
        var sourceTask = await FindSourceTaskAsync(db, item.Id, cancellationToken);
        var local = await LookupAsync(db, storage, item, sourceTask, cancellationToken);
        if (local?.TrackId is not { } trackId || local.Ambiguous || local.Reason == "identity_conflict"
            || local.StorageUnavailable) return null;
        return trackId;
    }

    /// <summary>Persist verified provider identifiers in the same transaction as a public import.</summary>
    public static async Task ConfirmPublicationAsync(ISqlSugarClient db, LibraryImportItem item, Guid trackId,
        CancellationToken cancellationToken)
    {
        if (item.IsUserUpload) return;
        var sourceTask = await FindSourceTaskAsync(db, item.Id, cancellationToken);
        if (sourceTask is null) return;
        var bindings = new[]
        {
            (CatalogKey.Create(sourceTask.SourceProvider, sourceTask.ProviderTrackId), trackId),
            (CatalogKey.Create(sourceTask.OriginalPlatform, sourceTask.OriginalTrackId), trackId)
        }.Where(binding => binding.Item1 is not null)
            .Select(binding => (binding.Item1!, binding.trackId)).DistinctBy(binding => binding.Item1).ToArray();
        if (bindings.Length == 0) return;
        await CatalogMappings.ConfirmBatchAsync(db, bindings, "import-published", cancellationToken);
    }

    private static async Task<ExternalDownloadTask?> FindSourceTaskAsync(ISqlSugarClient db, Guid itemId,
        CancellationToken cancellationToken) => await db.Queryable<ExternalDownloadTask>()
        .Where(task => task.ImportItemId == itemId)
        .FirstAsync(cancellationToken);

    private static async Task FillArtworkAsync(ISqlSugarClient db, LibraryImportItem item, Track track, Album? album,
        LibraryStoragePaths libraryPaths, QuarantineStoragePaths quarantinePaths, Guid? attemptId,
        string sourceId, List<string> filled, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(item.ArtworkStorageKey) || MetadataMerge.Locked(item, "cover")) return;
        var artworkId = track.ArtworkId ?? album?.ArtworkId;
        if (artworkId is null) return;
        var artwork = await db.Queryable<Artwork>().FirstAsync(row => row.Id == artworkId.Value, cancellationToken);
        if (artwork is null || !libraryPaths.TryResolve(artwork.StorageKey, out var sourcePath)
            || !File.Exists(sourcePath)) return;
        var extension = artwork.ContentType.ToLowerInvariant() switch
        {
            "image/jpeg" or "image/jpg" => ".jpg",
            "image/png" => ".png",
            "image/webp" => ".webp",
            _ => null
        };
        if (extension is null) return;
        var nonce = attemptId?.ToString("N") ?? Guid.NewGuid().ToString("N");
        var key = $"local-catalog/{item.Id:N}/{nonce}-{Guid.NewGuid():N}{extension}";
        if (!quarantinePaths.TryResolve(key, out var destination)) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(sourcePath, destination, overwrite: false);
            if (MetadataMerge.Fill(item, "cover", item.ArtworkStorageKey, key, true,
                value => item.ArtworkStorageKey = value, "local-catalog", sourceId))
            {
                filled.Add("cover");
                return;
            }
            File.Delete(destination);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // A temporary read/write problem is not a catalog miss. Leave the field empty for retry.
        }
    }

    private static async Task FillLyricsAsync(ISqlSugarClient db, LibraryImportItem item, Guid trackId,
        string sourceId, List<string> filled, CancellationToken cancellationToken)
    {
        var original = await db.Queryable<Lyric>()
            .Where(lyric => lyric.TrackId == trackId && (lyric.Role == LyricRoles.Original || lyric.Role == null))
            .OrderByDescending(lyric => lyric.IsDefault).OrderBy(lyric => lyric.CreatedAtUtc)
            .FirstAsync(cancellationToken);
        if (original is null) return;
        if (string.IsNullOrWhiteSpace(item.Lyrics) && !MetadataMerge.Locked(item, "lyrics")
            && MetadataMerge.Fill(item, "lyrics", item.Lyrics, original.Content, true,
                value => item.Lyrics = value, "local-catalog", sourceId))
        {
            item.LyricsSource = original.Source;
            item.LyricsConfidence = original.Confidence;
            item.LyricsProviderId = original.ProviderId;
            filled.Add("lyrics");
        }
        if (string.IsNullOrWhiteSpace(item.Lyrics) || !ImportLyrics.SameOriginal(item.Lyrics, original.Content)
            || !string.IsNullOrWhiteSpace(item.TranslatedLyrics)
            || MetadataMerge.Locked(item, "translatedLyrics")) return;
        var translation = await db.Queryable<Lyric>()
            .Where(lyric => lyric.TrackId == trackId && lyric.Role == LyricRoles.Translation
                && lyric.TranslationOfLyricId == original.Id)
            .OrderBy(lyric => lyric.CreatedAtUtc).FirstAsync(cancellationToken);
        if (translation is null) return;
        if (MetadataMerge.Fill(item, "translatedLyrics", item.TranslatedLyrics, translation.Content, true,
            value => item.TranslatedLyrics = value, "local-catalog", sourceId))
        {
            item.TranslationSource = translation.Source;
            item.TranslationProviderId = translation.ProviderId;
            filled.Add("translatedLyrics");
        }
    }

    private static string[] ParseList(string? json) => MetadataMerge.List(json);
}
