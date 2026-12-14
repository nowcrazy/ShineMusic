using ShineMusic.Model.Ports;
using ShineMusic.Service;

namespace ShineMusic.Service.PlaylistImport;

public sealed partial class PlaylistImportService
{
    private Task<IReadOnlyList<Guid?>> MatchLibraryBatchAsync(
        IReadOnlyList<ParsedPlaylistTrack> tracks, CancellationToken cancellationToken,
        Guid? ownerId = null) =>
        MatchLibraryBatchCoreAsync(tracks, ownerId, cancellationToken);

    /// <summary>歌单分享等只复用当前调用者可见且实际可播放的曲目。</summary>
    public async Task<IReadOnlyList<Guid?>> MatchPublishedLibraryAsync(
        IReadOnlyList<ParsedPlaylistTrack> tracks, CancellationToken cancellationToken,
        Guid? ownerId = null)
    {
        var results = await LookupLocalCatalogAsync(tracks, ownerId, cancellationToken);
        return results.Select(result => result.PlayableTrackId).ToArray();
    }

    private async Task<IReadOnlyList<Guid?>> MatchLibraryBatchCoreAsync(
        IReadOnlyList<ParsedPlaylistTrack> tracks, Guid? ownerId, CancellationToken cancellationToken)
    {
        var results = await LookupLocalCatalogAsync(tracks, ownerId, cancellationToken);
        return results.Select(result => result.PlayableTrackId).ToArray();
    }

    private Task<IReadOnlyList<LocalCatalogResult>> LookupLocalCatalogAsync(
        IReadOnlyList<ParsedPlaylistTrack> tracks, Guid? ownerId, CancellationToken cancellationToken) =>
        LocalCatalog.LookupAsync(db, audioStorage, tracks.Select(track =>
            string.IsNullOrWhiteSpace(track.Title) || !track.Artists.Any(name => !string.IsNullOrWhiteSpace(name))
                ? new LocalCatalogRequest(null, [], null, null)
                : new LocalCatalogRequest(track.Title, track.Artists, track.AlbumTitle, track.DurationMs,
                    track.SourcePlatform, track.SourceTrackId, OwnerId: ownerId) { PlaylistAlbumKey = NormalizeLoose })
            .ToArray(), cancellationToken);
}
