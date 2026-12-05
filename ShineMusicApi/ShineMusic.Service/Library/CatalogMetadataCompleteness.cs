using System.Linq.Expressions;
using ShineMusic.Model.Entities;
using SqlSugar;

namespace ShineMusic.Service;

/// <summary>曲库核心资料判定；查询和 DTO 使用同一组字段，曲序、碟序、流派为可选资料。</summary>
public static class CatalogMetadataCompleteness
{
    /// <summary>缺少核心资料的 SQL 表达式；与 <see cref="MissingFields"/> 的水合实体判定对应。</summary>
    public static Expression<Func<Track, bool>> MissingPredicate => track =>
        SqlFunc.IsNullOrEmpty(SqlFunc.Trim(track.Title)) ||
        !SqlFunc.Subqueryable<TrackArtist>().LeftJoin<Artist>((link, artist) => link.ArtistId == artist.Id)
            .Where((link, artist) => link.TrackId == track.Id && SqlFunc.Length(SqlFunc.Trim(artist.Name)) > 0).Any() ||
        !SqlFunc.Subqueryable<Album>()
            .Where(album => album.Id == track.AlbumId && SqlFunc.Length(SqlFunc.Trim(album.Title)) > 0).Any() ||
        track.ReleaseYear == null || track.ReleaseYear < 1800 || track.ReleaseYear > 2200 ||
        !(track.ArtworkId.HasValue ||
            SqlFunc.Subqueryable<Album>().Where(album => album.Id == track.AlbumId && album.ArtworkId.HasValue).Any());

    /// <summary>返回稳定的字段键；调用前须水合艺人和专辑导航。</summary>
    public static IReadOnlyList<string> MissingFields(Track track)
    {
        ArgumentNullException.ThrowIfNull(track);
        var fields = new List<string>();
        if (string.IsNullOrWhiteSpace(track.Title)) fields.Add("title");
        if (!track.TrackArtists.Any(link => link.Artist is not null && !string.IsNullOrWhiteSpace(link.Artist.Name))) fields.Add("artists");
        if (string.IsNullOrWhiteSpace(track.Album?.Title)) fields.Add("album");
        if (track.ReleaseYear is null or < 1800 or > 2200) fields.Add("releaseYear");
        if (!(track.ArtworkId ?? track.Album?.ArtworkId).HasValue) fields.Add("artwork");
        return fields;
    }
}
