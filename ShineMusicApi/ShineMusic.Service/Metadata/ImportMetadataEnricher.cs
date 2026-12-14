using System.Globalization;
using System.Text.Json;
using ShineMusic.Model.Entities;
using ShineMusic.Repository.Data;
using ShineMusic.Service.SourceDownload;

namespace ShineMusic.Service;

public sealed class ImportMetadataEnricher(ArtworkFetcher artworkFetcher, QuarantineStoragePaths storagePaths,
    ILogger<ImportMetadataEnricher> logger, ProviderMetadataEnricher providerMetadata,
    IOptions<MetadataLookupOptions>? options = null)
{
    private readonly MetadataLookupOptions _settings = options?.Value ?? new();

    public CancellationTokenSource CreateBudget(CancellationToken token)
    {
        var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(_settings.TimeoutSeconds, 1, 120)));
        return budget;
    }

    // Only publication fields can justify a request. Optional metadata may accompany a verified response.
    public static bool NeedsEnrichment(LibraryImportItem item) =>
        NeedsArtwork(item) || ProviderMetadataEnricher.NeedsRelease(item);

    private static bool NeedsArtwork(LibraryImportItem item) =>
        string.IsNullOrWhiteSpace(item.ArtworkStorageKey) && !MetadataMerge.Locked(item, "cover");

    public Task<bool> EnrichAsync(LibraryImportItem item, CancellationToken cancellationToken) =>
        EnrichAsync(item, null, null, cancellationToken);

    public async Task<bool> EnrichAsync(LibraryImportItem item, string? trustedProvider, string? trustedTrackId,
        CancellationToken cancellationToken) =>
        (await EnrichFieldsAsync(item, trustedProvider, trustedTrackId, cancellationToken).ConfigureAwait(false)).Count > 0;

    public Task<IReadOnlyList<string>> EnrichFieldsAsync(LibraryImportItem item, CancellationToken cancellationToken) =>
        EnrichFieldsAsync(item, null, null, cancellationToken);

    public async Task<IReadOnlyList<string>> EnrichFieldsAsync(LibraryImportItem item, string? trustedProvider,
        string? trustedTrackId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var filled = new List<string>();
        var artists = MetadataMerge.List(item.ArtistsJson);
        var region = ItunesMetadataHelper.DeriveRegion(item.ItunesCountry,
            MetadataMerge.List(item.OriginalGenresJson).FirstOrDefault() ?? MetadataMerge.List(item.GenresJson).FirstOrDefault(),
            artists.FirstOrDefault());
        if (string.IsNullOrWhiteSpace(item.RegionCategory) && region is not null
            && !MetadataMerge.Locked(item, "regionCategory")
            && MetadataMerge.Fill(item, "regionCategory", item.RegionCategory, region, true, value => item.RegionCategory = value,
                "derived:market", item.ItunesTrackId?.ToString(CultureInfo.InvariantCulture)))
            filled.Add("regionCategory");
        if (!NeedsEnrichment(item) || string.IsNullOrWhiteSpace(item.Title)
            || item.DurationMs is not > 0 || artists.All(string.IsNullOrWhiteSpace)) return filled;

        var token = cancellationToken;
        var original = new TrackIdentity(item.Title, artists, item.DurationMs, item.AlbumTitle);
        var known = item.ItunesTrackId is > 0 ? item.ItunesTrackId : null;
        if (string.Equals(trustedProvider, "itunes", StringComparison.OrdinalIgnoreCase)
            && long.TryParse(trustedTrackId, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedId) && parsedId > 0)
            known = parsedId;
        try
        {
            if (known is { } knownId && _settings.ItunesEnabled)
            {
                var direct = await artworkFetcher.FetchMatchedAsync(original.Title, artists, item.AlbumTitle, item.DurationMs,
                    "artwork", Path.Combine(storagePaths.Root, "artwork"),
                    _settings.ArtworkEnabled && NeedsArtwork(item), knownId, token);
                if (direct.Success)
                {
                    filled.AddRange(Apply(item, direct));
                    if (!ImportScoringPolicy.HasCurrentMachineEvidence(item) && direct.ItunesTrackId is { } id)
                        ImportScoringPolicy.RecordMachineEvidence(item, original,
                            new(direct.TrackTitle ?? "", [direct.ArtistName ?? ""], direct.TrackTimeMs, direct.AlbumTitle),
                            "itunes", id.ToString(CultureInfo.InvariantCulture));
                }
            }
            // A known key is checked first. If it cannot fill the remaining core fields, use the
            // separately configured search/metadata roles without treating a lookup failure as a miss.
            if (_settings.ProvidersEnabled && ProviderMetadataEnricher.NeedsRelease(item))
            {
                var provider = string.Equals(trustedProvider, "itunes", StringComparison.OrdinalIgnoreCase)
                    ? null : trustedProvider;
                var providerId = string.Equals(trustedProvider, "itunes", StringComparison.OrdinalIgnoreCase)
                    ? null : trustedTrackId;
                var outcome = await providerMetadata.EnrichReleaseAsync(item, provider, providerId, token);
                filled.AddRange(outcome.Fields);
                if (outcome.Ambiguous) return filled.Distinct().ToArray();
            }
            var download = _settings.ArtworkEnabled && NeedsArtwork(item)
                && storagePaths.TryResolve("artwork/.placeholder", out _);
            if (!_settings.ItunesEnabled || (!download && !ProviderMetadataEnricher.NeedsRelease(item)) || known.HasValue) return filled;
            var directory = Path.Combine(storagePaths.Root, "artwork");
            var result = await artworkFetcher.FetchMatchedAsync(original.Title, artists, item.AlbumTitle, item.DurationMs,
                "artwork", directory, download, known, token);
            var audit = MetadataMerge.Audit(item.MetadataAuditJson);
            audit.RemoveAll(row => row.Field == "itunesDiagnostics");
            audit.Add(new("itunesDiagnostics", JsonSerializer.Serialize(new { source = "itunes", id = result.ItunesTrackId ?? known,
                reason = result.Error ?? "identity_album_confirmed", result.Candidates }), "itunes", null, DateTime.UtcNow, false));
            item.MetadataAuditJson = JsonSerializer.Serialize(audit);
            if (result.Error is { } error)
            {
                item.WarningsJson = JsonSerializer.Serialize(MetadataMerge.List(item.WarningsJson).Append(error).Distinct());
                logger.LogDebug("Metadata unresolved for {Id}: {Reason}", item.Id, error);
            }
            if (!result.Success) return filled;
            filled.AddRange(Apply(item, result));
            if (result.StorageKey is { } unused && unused != item.ArtworkStorageKey && storagePaths.TryResolve(unused, out var path))
                ArtworkFetcher.RemoveTemporary(path);
            if (result.ItunesTrackId is > 0 && !ImportScoringPolicy.HasCurrentMachineEvidence(item))
                ImportScoringPolicy.RecordMachineEvidence(item, original, new(result.TrackTitle ?? "", [result.ArtistName ?? ""],
                    result.TrackTimeMs, result.AlbumTitle), "itunes", result.ItunesTrackId.Value.ToString(CultureInfo.InvariantCulture));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            item.WarningsJson = JsonSerializer.Serialize(MetadataMerge.List(item.WarningsJson).Append("metadata_timeout").Distinct());
        }
        return filled.Distinct().ToArray();
    }

    /// <summary>调用者须先确认录音身份；现有值和人工空值均受保护。</summary>
    public static IReadOnlyList<string> Apply(LibraryImportItem item, ItunesMetadataResult result)
    {
        if (!result.Success) return [];
        var filled = new List<string>();
        var sourceId = result.ItunesTrackId?.ToString(CultureInfo.InvariantCulture);
        void Fill<T>(string field, T current, T candidate, bool empty, Action<T> assign)
        {
            if (MetadataMerge.Fill(item, field, current, candidate, empty, assign, "itunes", sourceId)) filled.Add(field);
        }
        Fill("album", item.AlbumTitle, result.AlbumTitle, string.IsNullOrWhiteSpace(item.AlbumTitle), v => item.AlbumTitle = v);
        // 日期与既有年份不一致时记录冲突，不让同一条目同时声称两个发行年份。
        var date = result.ReleaseDate;
        if (date is not null && item.ReleaseYear is { } year && !date.StartsWith(year.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal))
            MetadataMerge.Fill(item, "releaseDate", item.ReleaseDate, date, false, v => item.ReleaseDate = v, "itunes", sourceId);
        else if (!MetadataMerge.Locked(item, "releaseYear"))
            Fill("releaseDate", item.ReleaseDate, date, item.ReleaseDate is null, v => item.ReleaseDate = v);
        Fill("releaseYear", item.ReleaseYear, result.ReleaseYear is >= 1800 and <= 2200 ? result.ReleaseYear : null, item.ReleaseYear is null, v => item.ReleaseYear = v);
        Fill("trackNumber", item.TrackNumber, result.TrackNumber, item.TrackNumber is null, v => item.TrackNumber = v);
        Fill("discNumber", item.DiscNumber, result.DiscNumber, item.DiscNumber is null, v => item.DiscNumber = v);
        Fill("cover", item.ArtworkStorageKey, result.StorageKey, string.IsNullOrWhiteSpace(item.ArtworkStorageKey), v => item.ArtworkStorageKey = v);
        var genres = string.IsNullOrWhiteSpace(result.Genre) ? Array.Empty<string>() : new[] { result.Genre.Trim() };
        Fill("originalGenres", MetadataMerge.List(item.OriginalGenresJson), genres, MetadataMerge.List(item.OriginalGenresJson).Length == 0, v => item.OriginalGenresJson = JsonSerializer.Serialize(v));
        if (GenreMoodMapper.Map(result.Genre) is { } mood)
            if (MetadataMerge.Fill(item, "genres", MetadataMerge.List(item.GenresJson), new[] { mood }, MetadataMerge.List(item.GenresJson).Length == 0,
                v => item.GenresJson = JsonSerializer.Serialize(v), "derived:genre-map", sourceId)) filled.Add("genres");
        Fill("explicit", item.IsExplicit, ItunesMetadataHelper.ParseExplicit(result.Explicitness), item.IsExplicit is null, v => item.IsExplicit = v);
        Fill("itunesTrackId", item.ItunesTrackId, result.ItunesTrackId, item.ItunesTrackId is null, v => item.ItunesTrackId = v);
        Fill("itunesCountry", item.ItunesCountry, result.Country, string.IsNullOrWhiteSpace(item.ItunesCountry), v => item.ItunesCountry = v);
        var regionCategory = ItunesMetadataHelper.DeriveRegion(result.Country, result.Genre,
            result.ArtistName ?? MetadataMerge.List(item.ArtistsJson).FirstOrDefault());
        Fill("regionCategory", item.RegionCategory, regionCategory,
            string.IsNullOrWhiteSpace(item.RegionCategory), v => item.RegionCategory = v);
        return filled;
    }
}
