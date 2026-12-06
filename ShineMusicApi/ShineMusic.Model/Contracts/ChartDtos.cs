using System;
using System.Collections.Generic;

namespace ShineMusic.Model.Contracts;

/// <summary>站内榜单，统计开始播放事件，不声称具备有效收听时长口径。</summary>
public sealed record ChartDto(
    string Id,
    string Title,
    string Description,
    string Source,
    DateTime ComputedAtUtc,
    DateTime? PeriodStartUtc,
    string Metric,
    IReadOnlyList<ChartEntryDto> Entries,
    IReadOnlyList<TrackDto> Tracks);

/// <summary>与兼容的 Tracks 列表按顺序对应的排名和统计依据。</summary>
public sealed record ChartEntryDto(
    int Rank,
    Guid TrackId,
    int? ListenerCount,
    int? PlayCount,
    int? FavoriteCount);

public sealed record ChartsResponseDto(IReadOnlyList<ChartDto> Items);
