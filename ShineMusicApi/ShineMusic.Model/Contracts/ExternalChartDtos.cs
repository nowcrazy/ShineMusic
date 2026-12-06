namespace ShineMusic.Model.Contracts;

/// <summary>External ranking metadata; a missing local track must never change its official rank.</summary>
public sealed record ExternalChartEntryDto(int Rank, string SourceTrackId, string Title,
    IReadOnlyList<string> Artists, string? AlbumTitle, int? DurationMs, string? ArtworkUrl,
    string SourceUrl, TrackDto? Track = null);

public sealed record ExternalChartDto(string Id, string Title, string Source, string SourceUrl,
    string? UpdatedAt, DateTimeOffset? FetchedAt, bool Stale, string Status,
    IReadOnlyList<ExternalChartEntryDto> Tracks);

public sealed record ExternalChartsDto(string Source, IReadOnlyList<ExternalChartDto> Items);
