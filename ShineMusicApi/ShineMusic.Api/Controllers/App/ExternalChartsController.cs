using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using ShineMusic.Model.Contracts;
using ShineMusic.Repository.Persistence;
using ShineMusic.Service;
using ShineMusic.Service.Charts;
using ShineMusic.Service.PlaylistImport;
using SqlSugar;

namespace ShineMusic.Api.Controllers;

[ApiController]
[AllowAnonymous]
[Route("api/v1/charts/external")]
[Tags("Charts")]
public sealed class ExternalChartsController(ExternalChartService charts, PlaylistImportService matching, ISqlSugarClient db) : ControllerBase
{
    [HttpGet(Name = "GetExternalCharts")]
    public async Task<IResult> GetExternalCharts(CancellationToken cancellationToken, [FromQuery] string source = "netease")
    {
        source = source.Trim().ToLowerInvariant();
        if (source is not ("netease" or "qq"))
            return Results.BadRequest(new { error = new { code = "invalid_chart_source", message = "榜单来源仅支持 netease 或 qq。" } });
        var snapshot = await charts.GetAsync(source, cancellationToken);
        var entries = snapshot.Items.SelectMany(chart => chart.Tracks).ToArray();
        if (entries.Length == 0) return Results.Ok(snapshot);
        var matched = await matching.MatchPublishedLibraryAsync(entries.Select(entry => new ParsedPlaylistTrack(
            entry.Title, entry.Artists, entry.AlbumTitle, entry.DurationMs, entry.SourceTrackId, entry.SourceUrl)).ToArray(), cancellationToken);
        var ids = matched.Where(id => id.HasValue).Select(id => id!.Value).Distinct().ToArray();
        var titles = entries.Where((_, index) => matched[index].HasValue).Select(entry => entry.Title.Trim().ToLowerInvariant()).Distinct().ToArray();
        var tracks = ids.Length == 0 ? [] : await CatalogQueries.PublishedTracks(db)
            .Where(track => titles.Contains(SqlFunc.ToLower(track.Title)) && !track.IsRecycled
                && SqlFunc.Subqueryable<ShineMusic.Model.Entities.MediaAsset>().Where(asset => asset.TrackId == track.Id && asset.IsPublished).Any())
            .ToListAsync(cancellationToken);
        await CatalogQueries.HydrateTracksAsync(db, tracks, cancellationToken);
        var candidates = tracks.Select(TrackDtoMapper.ToDto).ToLookup(track => track.Title.Trim().ToLowerInvariant(), StringComparer.Ordinal);
        var index = 0;
        return Results.Ok(snapshot with { Items = snapshot.Items.Select(chart => chart with
        {
            Tracks = chart.Tracks.Select(entry =>
            {
                var id = matched[index++];
                return entry with { Track = id.HasValue ? ExternalChartMatchGuard.SelectUnique(entry, candidates[entry.Title.Trim().ToLowerInvariant()]) : null };
            }).ToArray()
        }).ToArray() });
    }
}
