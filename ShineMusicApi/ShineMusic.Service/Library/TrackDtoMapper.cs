using ShineMusic.Model.Contracts;
using ShineMusic.Model.Entities;
using ShineMusic.Model.Domain;

namespace ShineMusic.Service;

/// <summary>已水合曲目的公共契约映射，不执行查询或 HTTP 操作。</summary>
public static class TrackDtoMapper
{
    public static TrackDto ToDto(Track track)
    {
        var primaryAsset = track.MediaAssets.FirstOrDefault(asset => asset.IsPrimary) ?? track.MediaAssets.FirstOrDefault();
        return new TrackDto(
            track.Id,
            track.Title,
            track.TrackArtists.Where(link => link.Artist is not null).Select(link => new ArtistSummaryDto(link.Artist.Id, link.Artist.Name)).ToArray(),
            track.Album is null ? null : new AlbumSummaryDto(track.Album.Id, track.Album.Title),
            track.TrackNumber,
            track.DiscNumber,
            track.ReleaseYear,
            track.TrackGenres.Select(link => link.Genre.Name).Where(name => !name.Contains('\uFFFD')).Order().ToArray(),
            track.DurationMs,
            ArtworkUrl(track.ArtworkId ?? track.Album?.ArtworkId),
            primaryAsset is null ? null : new AudioDto(primaryAsset.Container, primaryAsset.Codec, primaryAsset.BitrateKbps),
            track.ReleaseDate, track.Isrc, MetadataMerge.List(track.AlbumArtistsJson), MetadataMerge.List(track.OriginalGenresJson).Where(name => !name.Contains('\uFFFD')).ToArray(),
            ExtensionMetadataDocument.Read(track.ExtensionMetadataJson), track.RegionCategory,
            CatalogMetadataCompleteness.MissingFields(track));
    }

    private static string? ArtworkUrl(Guid? id) => id.HasValue ? $"/api/v1/artwork/{id.Value}" : null;
}
