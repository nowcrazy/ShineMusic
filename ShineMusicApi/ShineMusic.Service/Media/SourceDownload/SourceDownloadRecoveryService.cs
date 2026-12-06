using System.Text.Json;
using ShineMusic.Model.Contracts;
using ShineMusic.Model.Entities;
using ShineMusic.Service.SourceProviders.Engine;
using SqlSugar;

namespace ShineMusic.Service.SourceDownload;

/// <summary>Validates a replacement source against the immutable requested identity before retrying the same task.</summary>
public sealed class SourceDownloadRecoveryService(ISqlSugarClient db, ProviderAccessService providerAccess)
{
    public async Task<SourceDownloadRecoveryError?> PrepareCandidateAsync(
        ExternalDownloadTask task, SourceDownloadRetryRequest request, CancellationToken cancellationToken)
    {
        var selected = request.Candidate;
        if (selected is null || string.IsNullOrWhiteSpace(selected.Provider)
            || string.IsNullOrWhiteSpace(selected.ProviderTrackId)
            || selected.Provider.Length > 32 || selected.ProviderTrackId.Length > 128
            || selected.Provider.Any(character => !char.IsAsciiLetterOrDigit(character) && character != '_')
            || selected.ProviderTrackId.Any(char.IsControl))
            return new("invalid_candidate", "A provider and provider track ID are required.");
        if (request.ExpectedUpdatedAtUtc.UtcDateTime != task.UpdatedAtUtc)
            return new("task_changed", "The task changed; reload before retrying.");
        if (task.LeaseUntilUtc > DateTime.UtcNow || task.ImportItemId is not null)
            return new("task_owned", "The task has an active lease or an existing import; inspect it before selecting a new candidate.");
        var provider = selected.Provider.ToLowerInvariant();
        var trackId = selected.ProviderTrackId.Trim();
        if (!providerAccess.IsDownloadConfigured(provider))
            return new("source_unavailable", "The selected provider does not have download enabled.");
        if (await db.Queryable<ExternalDownloadTask>().AnyAsync(
                other => other.Id != task.Id && other.SourceProvider == provider && other.ProviderTrackId == trackId,
                cancellationToken))
            return new("source_duplicate", "Another task already owns this provider track ID.");

        SourceSearchResult? metadata;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            metadata = await providerAccess.GetMetadataAsync(provider, trackId, budget.Token).WaitAsync(budget.Token);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return new("source_unavailable", "The selected candidate metadata could not be verified.");
        }
        if (metadata is null || !string.Equals(metadata.Provider, provider, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(metadata.ProviderTrackId, trackId, StringComparison.Ordinal))
            return new("source_unavailable", "The selected candidate metadata could not be verified.");

        var expected = new TrackIdentity(task.ExpectedTitle ?? task.Title ?? "",
            ReadArtists(task.ExpectedArtistsJson ?? task.ArtistsJson), task.ExpectedDurationMs ?? task.DurationMs,
            task.ExpectedAlbumTitle ?? task.AlbumTitle);
        if (!IsIdentityAccepted(expected, new(metadata.Title, metadata.Artists, metadata.DurationMs, metadata.AlbumTitle)))
            return new("candidate_identity_mismatch", "The selected candidate does not match the original requested recording.");

        task.ExpectedTitle ??= task.Title;
        task.ExpectedArtistsJson ??= task.ArtistsJson;
        task.ExpectedDurationMs ??= task.DurationMs;
        task.ExpectedAlbumTitle ??= task.AlbumTitle;
        var candidate = new SourceSearchItemDto(provider, trackId, metadata.Title, metadata.Artists,
            metadata.AlbumTitle, metadata.DurationMs, metadata.Genres, metadata.CoverUrl, metadata.SourcePageUrl,
            metadata.License, metadata.Quality, metadata.IsLosslessAvailable, metadata.ReleaseYear);
        task.SourceProvider = provider;
        task.ProviderTrackId = trackId;
        task.CandidateProvidersJson = JsonSerializer.Serialize(new[] { candidate });
        task.AttemptIndex = 0;
        task.Title = metadata.Title;
        task.ArtistsJson = JsonSerializer.Serialize(metadata.Artists);
        task.AlbumTitle = metadata.AlbumTitle;
        task.DurationMs = metadata.DurationMs;
        task.ReleaseYear = metadata.ReleaseYear;
        task.GenresJson = JsonSerializer.Serialize(metadata.Genres);
        task.CoverUrl = metadata.CoverUrl;
        task.SourcePageUrl = metadata.SourcePageUrl;
        task.License = metadata.License;
        task.AudioQualityTier = metadata.Quality;
        task.DownloadCheckpointJson = null;
        task.AutoScore = null;
        task.IsAutoPublished = false;
        return null;
    }
    /// <summary>Serialize recovery assignments to the same source identity inside the caller's transaction.</summary>
    public async Task<bool> CandidateIsUnclaimedAsync(ExternalDownloadTask task, CancellationToken cancellationToken)
    {
        await db.Ado.ExecuteCommandAsync("SELECT pg_advisory_xact_lock(hashtextextended(@identity, 0))",
            new SugarParameter("@identity", $"source-recovery:{task.SourceProvider}:{task.ProviderTrackId}"));
        return !await db.Queryable<ExternalDownloadTask>().AnyAsync(other => other.Id != task.Id
            && other.SourceProvider == task.SourceProvider && other.ProviderTrackId == task.ProviderTrackId,
            cancellationToken);
    }


    /// <summary>Verify supplied identity fields and every expected artist with the shared production matcher.</summary>
    public static bool IsIdentityAccepted(TrackIdentity expected, TrackIdentity actual)
    {
        if (string.IsNullOrWhiteSpace(expected.Title) || expected.Artists.Count == 0
            || expected.Artists.Any(string.IsNullOrWhiteSpace)
            || expected.DurationMs is not > 0 || actual.DurationMs is not > 0)
            return false;
        return expected.Artists.All(artist =>
            TrackIdentityMatcher.Evaluate(expected with { Artists = [artist] }, actual).Verdict == IdentityVerdict.Matched);
    }

    private static IReadOnlyList<string> ReadArtists(string? value)
    {
        try { return JsonSerializer.Deserialize<string[]>(value ?? "[]") ?? []; }
        catch (JsonException) { return []; }
    }
}

public sealed record SourceDownloadRecoveryError(string Code, string Message);
