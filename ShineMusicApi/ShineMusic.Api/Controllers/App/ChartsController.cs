using ShineMusic.Repository.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using ShineMusic.Model.Entities;
using ShineMusic.Model.Contracts;
using ShineMusic.Service;
using SqlSugar;

namespace ShineMusic.Api.Controllers;

/// <summary>Public charts based on recorded plays, current favorites and publication time.</summary>
[ApiController]
[AllowAnonymous]
[Route("api/v1/charts")]
[Tags("Charts")]
public sealed class ChartsController(ISqlSugarClient db) : ControllerBase
{
    [HttpGet(Name = "GetCharts")]
    public async Task<IResult> GetCharts(CancellationToken cancellationToken, [FromQuery] string? genre = null)
    {
        var genreName = string.IsNullOrWhiteSpace(genre) ? null : genre.Trim();
        var now = DateTime.UtcNow;
        var weekly = await PlayIds(now.AddDays(-7), now, genreName, cancellationToken);
        var favoritesQuery = db.Queryable<Favorite, Track>((favorite, track) => favorite.TrackId == track.Id)
            .Where((favorite, track) => track.PublishedAt.HasValue && !track.IsRecycled && SqlFunc.Subqueryable<MediaAsset>()
                .Where(asset => asset.TrackId == track.Id && asset.IsPublished).Any());
        if (genreName is not null)
            favoritesQuery = favoritesQuery.Where((favorite, track) => SqlFunc.Subqueryable<TrackGenre>()
                .LeftJoin<Genre>((link, g) => link.GenreId == g.Id)
                .Where((link, g) => link.TrackId == track.Id && g.Name == genreName).Any());
        var favorites = await favoritesQuery
            .GroupBy((favorite, track) => favorite.TrackId)
            .OrderByDescending((favorite, track) => SqlFunc.AggregateCount(favorite.TrackId))
            .OrderBy((favorite, track) => favorite.TrackId)
            .Select((favorite, track) => new RankedTrack { TrackId = favorite.TrackId, Count = SqlFunc.AggregateCount(favorite.TrackId) })
            .Take(20).ToListAsync(cancellationToken);
        var allTime = await PlayIds(null, now, genreName, cancellationToken);
        var arrivalsQuery = CatalogQueries.PublishedTracks(db)
            .Where(track => !track.IsRecycled && SqlFunc.Subqueryable<MediaAsset>()
                .Where(asset => asset.TrackId == track.Id && asset.IsPublished).Any());
        if (genreName is not null)
            arrivalsQuery = arrivalsQuery.Where(track => SqlFunc.Subqueryable<TrackGenre>()
                .LeftJoin<Genre>((link, g) => link.GenreId == g.Id)
                .Where((link, g) => link.TrackId == track.Id && g.Name == genreName).Any());
        var arrivals = await arrivalsQuery.OrderByDescending(track => track.PublishedAt).OrderBy(track => track.Id)
            .Select(track => new RankedTrack { TrackId = track.Id }).Take(20).ToListAsync(cancellationToken);

        var ids = weekly.Concat(favorites).Concat(allTime).Concat(arrivals).Select(row => row.TrackId).Distinct().ToList();
        var tracks = ids.Count == 0 ? [] : await CatalogQueries.PublishedTracks(db)
            .Where(track => ids.Contains(track.Id)).ToListAsync(cancellationToken);
        await CatalogQueries.HydrateTracksAsync(db, tracks, cancellationToken);
        var map = tracks.ToDictionary(track => track.Id);
        ChartDto Chart(string id, string title, string description, string metric, DateTime? periodStartUtc, List<RankedTrack> rows) => new(
            id, title, description, "internal", now, periodStartUtc, metric,
            rows.Where(row => map.ContainsKey(row.TrackId)).Select((row, index) => new ChartEntryDto(
                index + 1, row.TrackId,
                metric == "listeners" ? row.ListenerCount : null,
                metric == "listeners" ? row.Count : null,
                metric == "favorites" ? row.Count : null)).ToArray(),
            rows.Where(row => map.ContainsKey(row.TrackId))
                .Select(row => TrackDtoMapper.ToDto(map[row.TrackId])).ToArray());
        const string rules = "仅含已上架、未回收且有已发布音频的曲目，最多20首；同分按曲目ID升序，无记录时为空榜。";
        return Results.Ok(new ChartsResponseDto(
            new[]
            {
                Chart("weekly-plays", "七日热听榜", "按最近7天独立登录听众数降序，开始播放次数辅助排序；统计开始事件，不代表达到有效收听时长，匿名播放未计入。" + rules, "listeners", now.AddDays(-7), weekly),
                Chart("favorites", "收藏榜", "按当前收藏用户数降序，每位用户对同一曲目只计一次，取消收藏后不再计入。" + rules, "favorites", null, favorites),
                Chart("all-time-plays", "累计热听榜", "按累计独立登录听众数降序，开始播放次数辅助排序；统计开始事件，不代表达到有效收听时长，匿名播放未计入。" + rules, "listeners", null, allTime),
                Chart("new-arrivals", "新上架", "按本站上架时间降序，不代表歌曲发行时间。" + rules, "publishedAt", null, arrivals)
            }));
    }

    private Task<List<RankedTrack>> PlayIds(DateTime? since, DateTime now, string? genreName, CancellationToken cancellationToken)
    {
        // A play is the existing ingestion contract's start event, not a duration-qualified listen.
        // Unique logged-in listeners determine rank; repeated starts only break ties.
        // There is no session/duration qualification; never describe this as qualified listening.
        var query = db.Queryable<ListeningEvent, Track>((item, track) => item.TrackId == track.Id)
            .Where((item, track) => item.ListeningEventType == ListeningEventTypes.Play && item.OccurredAtUtc <= now)
            .Where((item, track) => track.PublishedAt.HasValue && !track.IsRecycled && item.UserId != Guid.Empty && SqlFunc.Subqueryable<MediaAsset>()
                .Where(asset => asset.TrackId == track.Id && asset.IsPublished).Any());
        if (since.HasValue)
            query = query.Where((item, track) => item.OccurredAtUtc >= since.Value);
        if (genreName is not null)
            query = query.Where((item, track) => SqlFunc.Subqueryable<TrackGenre>()
                .LeftJoin<Genre>((link, g) => link.GenreId == g.Id)
                .Where((link, g) => link.TrackId == track.Id && g.Name == genreName).Any());
        return query.GroupBy((item, track) => item.TrackId)
            .OrderByDescending((item, track) => SqlFunc.AggregateDistinctCount(item.UserId))
            .OrderByDescending((item, track) => SqlFunc.AggregateCount(item.TrackId)).OrderBy((item, track) => item.TrackId)
            .Select((item, track) => new RankedTrack { TrackId = item.TrackId, Count = SqlFunc.AggregateCount(item.TrackId), ListenerCount = SqlFunc.AggregateDistinctCount(item.UserId) })
            .Take(20).ToListAsync(cancellationToken);
    }

    private sealed class RankedTrack
    {
        public Guid TrackId { get; set; }
        public int Count { get; set; }
        public int ListenerCount { get; set; }
    }
}
