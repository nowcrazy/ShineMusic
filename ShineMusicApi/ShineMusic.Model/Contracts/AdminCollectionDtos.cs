namespace ShineMusic.Model.Contracts;

/// <summary>管理员可见的精选歌单摘要，包括草稿和空歌单。</summary>
public sealed record AdminCollectionSummaryDto(
    Guid Id, string Title, string? Description, string? ArtworkUrl, int TrackCount, bool IsPublished);

/// <summary>管理员可见的精选歌单详情，保留发布状态和封面标识。</summary>
public sealed record AdminCollectionDetailDto(
    Guid Id, string Title, string? Description, string? ArtworkUrl, Guid? ArtworkId,
    bool IsPublished, IReadOnlyList<TrackDto> Tracks);
