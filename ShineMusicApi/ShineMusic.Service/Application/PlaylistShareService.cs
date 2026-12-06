using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Configuration;
using ShineMusic.Model.Contracts;
using ShineMusic.Model.Entities;
using ShineMusic.Model.Ports;
using ShineMusic.Service.PlaylistImport;

namespace ShineMusic.Service.Application;

/// <summary>本实例分享、只读预览及独立复制；不调用外部解析器或推进原歌单的待补齐状态。</summary>
public sealed partial class PlaylistShareService(
    IPlaylistShareStore store,
    PlaylistImportService importService,
    IDistributedCache previewCache,
    IConfiguration configuration,
    TimeProvider clock)
{
    public const string Platform = "shinemusic";
    private const string SharePrefix = "/share/playlist/";
    private static readonly TimeSpan PreviewLifetime = TimeSpan.FromMinutes(15);

    public async Task<PlaylistShareDto?> EnsureShareAsync(Guid userId, Guid playlistId, CancellationToken cancellationToken)
    {
        var playlist = await store.EnsureShareAsync(playlistId, userId, RandomToken(), cancellationToken);
        return playlist?.ShareToken is { } token ? new PlaylistShareDto(playlist.Id, token, SharePrefix + token) : null;
    }

    public async Task<PlaylistDetailDto?> GetAsync(string token, CancellationToken cancellationToken)
    {
        if (!IsToken(token)) return null;
        var content = await store.ReadAsync(token, cancellationToken);
        if (content is null) return null;
        var playlist = content.Playlist;
        var tracks = content.Tracks.Select(item => TrackDtoMapper.ToDto(item.Track)).ToArray();
        // Clients merge pending slots with the visible tracks; deleted/hidden rows may leave source gaps.
        var pendingPositions = Rows(content).Select((row, index) => new { Row = row, Index = index })
            .Where(item => !item.Row.TrackId.HasValue).ToDictionary(item => item.Row.Identity, item => item.Index);
        var pending = content.PendingTracks.Select(item => new PlaylistPendingTrackDto(item.Id, item.Title,
            Artists(item.ArtistsJson), item.AlbumTitle, item.DurationMs, item.CoverUrl, pendingPositions[item.Id], item.Status)).ToArray();
        return new PlaylistDetailDto(playlist.Id, playlist.Name, playlist.Description, tracks,
            DateTime.SpecifyKind(playlist.UpdatedAtUtc, DateTimeKind.Utc),
            playlist.ArtworkId.HasValue ? $"/api/v1/artwork/{playlist.ArtworkId.Value}" : tracks.FirstOrDefault()?.ArtworkUrl,
            pending.Length == 0 ? null : pending);
    }

    /// <summary>识别分享路径并验证实例来源；普通外部歌单返回 false，外站分享路径直接拒绝。</summary>
    public bool TryResolveShareToken(string url, string requestOrigin, out string token)
    {
        token = string.Empty;
        var input = url.Trim();
        if (input.Length > 16384) return false;
        string path;
        if (input.StartsWith(SharePrefix, StringComparison.Ordinal))
            path = input;
        else
        {
            var uri = FindShareUri(input);
            if (uri is null) return false;
            var configuredOrigin = configuration["server:origin"] ?? configuration["server:webOrigin"];
            if (uri.Scheme is not ("http" or "https") || uri.UserInfo.Length != 0
                || (!SameOrigin(uri, requestOrigin) && !SameOrigin(uri, configuredOrigin)))
                throw new PlaylistParseException("分享链接不属于当前系统实例。");
            if (uri.Query.Length != 0 || uri.Fragment.Length != 0)
                throw new PlaylistParseException("请使用完整的系统歌单分享链接。");
            path = uri.AbsolutePath;
        }
        token = path[SharePrefix.Length..];
        if (!IsToken(token)) throw new PlaylistParseException("系统歌单分享标识无效。");
        return true;
    }

    public async Task<PlaylistParsePreview> ParsePreviewAsync(string token, string url, Guid userId,
        CancellationToken cancellationToken)
    {
        var content = await ReadRequiredAsync(token, cancellationToken);
        var rows = Rows(content);
        var matches = await MatchAsync(rows, cancellationToken);
        var snapshot = new PreviewSnapshot(RandomToken(), Fingerprint(content, rows),
            clock.GetUtcNow().Add(PreviewLifetime),
            Enumerable.Range(0, rows.Count).Where(index => matches[index] is null).ToArray());
        await previewCache.SetStringAsync(CacheKey(userId, url), JsonSerializer.Serialize(snapshot),
            new DistributedCacheEntryOptions { AbsoluteExpirationRelativeToNow = PreviewLifetime }, cancellationToken);
        return new PlaylistParsePreview(Platform, content.Playlist.Name, CoverUrl(content), rows.Count,
            rows.Select((row, index) => new PlaylistPreviewTrack(row.Title, row.Artists, row.AlbumTitle,
                row.DurationMs, matches[index].HasValue, matches[index])).ToArray(), snapshot.Id);
    }

    public async Task<PlaylistImportResult> ImportAsync(string token, string url, string? name, Guid userId,
        bool downloadMissing, CancellationToken cancellationToken)
    {
        // Always read the current full playlist; preview selection never narrows a copy.
        var content = await ReadRequiredAsync(token, cancellationToken);
        var rows = Rows(content);
        var matches = await MatchAsync(rows, cancellationToken);
        var now = clock.GetUtcNow().UtcDateTime;
        var playlistName = string.IsNullOrWhiteSpace(name) ? content.Playlist.Name : name.Trim();
        var playlist = new UserPlaylist
        {
            UserId = userId,
            Name = playlistName.Length > 100 ? playlistName[..100] : playlistName,
            Description = content.Playlist.Description,
            ArtworkId = content.Playlist.ArtworkId,
            ImportSnapshotJson = JsonSerializer.Serialize(new
            {
                Platform, SourceUrl = url, ExpectedTrackCount = rows.Count, Tracks = rows
            }),
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        };
        var linked = new HashSet<Guid>();
        var tracks = new List<UserPlaylistTrack>();
        var pending = new List<UserPlaylistPendingTrack>();
        var matched = 0;
        for (var index = 0; index < rows.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var row = rows[index];
            var sortOrder = tracks.Count + pending.Count; // Duplicate identities share one playlist association.
            if (matches[index] is { } trackId)
            {
                matched++;
                if (linked.Add(trackId))
                    tracks.Add(new UserPlaylistTrack
                    {
                        PlaylistId = playlist.Id, TrackId = trackId, SortOrder = sortOrder, AddedAtUtc = now
                    });
            }
            else
                pending.Add(new UserPlaylistPendingTrack
                {
                    PlaylistId = playlist.Id,
                    Title = row.Title,
                    ArtistsJson = JsonSerializer.Serialize(row.Artists),
                    AlbumTitle = row.AlbumTitle,
                    DurationMs = row.DurationMs,
                    CoverUrl = row.CoverUrl,
                    SourcePlatform = row.SourcePlatform,
                    SourceTrackId = row.SourceTrackId,
                    SourceUrl = row.SourceUrl,
                    SortOrder = sortOrder,
                    Status = downloadMissing ? PlaylistImportService.PendingStatuses.Pending : PlaylistImportService.PendingStatuses.Skipped,
                    CreatedAtUtc = now,
                    UpdatedAtUtc = now
                });
        }
        await store.CreateCopyAsync(playlist, tracks, pending, cancellationToken);
        return new PlaylistImportResult(playlist.Id, rows.Count, matched, pending.Count);
    }

    public async Task<PlaylistDownloadQueueResult> EnqueueDownloadsAsync(string token, string url, Guid userId,
        IReadOnlyList<int>? selectedIndices, string? snapshotId, CancellationToken cancellationToken)
    {
        if (selectedIndices is null || selectedIndices.Count == 0
            || selectedIndices.Distinct().Count() != selectedIndices.Count)
            throw new PlaylistParseException("请选择有效且不重复的待下载曲目序号。");
        var cached = await previewCache.GetStringAsync(CacheKey(userId, url), cancellationToken);
        var snapshot = cached is null ? null : JsonSerializer.Deserialize<PreviewSnapshot>(cached);
        if (snapshot is null || snapshot.ExpiresAt <= clock.GetUtcNow() || snapshot.Id != snapshotId)
            throw new PlaylistParseException("预览已过期或发生变化，请重新解析后选择曲目。");
        var content = await ReadRequiredAsync(token, cancellationToken);
        var rows = Rows(content);
        if (Fingerprint(content, rows) != snapshot.Fingerprint)
            throw new PlaylistParseException("分享歌单已发生变化，请重新解析后选择曲目。");
        if (selectedIndices.Any(index => index < 0 || index >= rows.Count || !snapshot.MissingIndices.Contains(index)))
            throw new PlaylistParseException("请选择预览中尚未入库的有效曲目序号。");

        var selected = selectedIndices.Order().Select(index => rows[index]).ToArray();
        // A missing row may have been published since preview, without the original playlist settling it.
        var matches = await MatchAsync(selected, cancellationToken);
        var now = clock.GetUtcNow().UtcDateTime;
        var items = new List<PlaylistDownloadQueueItem>();
        for (var index = 0; index < selected.Length; index++)
        {
            if (matches[index].HasValue) continue;
            var row = selected[index];
            items.Add(new PlaylistDownloadQueueItem
            {
                UserId = userId, Title = row.Title, ArtistsJson = JsonSerializer.Serialize(row.Artists),
                AlbumTitle = row.AlbumTitle, DurationMs = row.DurationMs,
                SourcePlatform = row.SourcePlatform, SourceTrackId = row.SourceTrackId, SourceUrl = row.SourceUrl,
                Status = PlaylistImportService.PendingStatuses.Pending, CreatedAtUtc = now, UpdatedAtUtc = now
            });
        }
        await store.EnqueueAsync(items, cancellationToken);
        return new PlaylistDownloadQueueResult(selected.Length, matches.Count(id => id.HasValue), items.Count);
    }

    private async Task<PlaylistShareContent> ReadRequiredAsync(string token, CancellationToken cancellationToken) =>
        (IsToken(token) ? await store.ReadAsync(token, cancellationToken) : null) ?? throw new PlaylistShareNotFoundException();

    private async Task<IReadOnlyList<Guid?>> MatchAsync(IReadOnlyList<ShareRow> rows, CancellationToken cancellationToken)
    {
        var missing = rows.Where(row => !row.TrackId.HasValue).ToArray();
        var matched = missing.Length == 0 ? Array.Empty<Guid?>()
            : await importService.MatchPublishedLibraryAsync(missing.Select(row => new ParsedPlaylistTrack(
                row.Title, row.Artists, row.AlbumTitle, row.DurationMs, row.SourceTrackId, row.SourceUrl)).ToArray(), cancellationToken);
        var missingIndex = 0;
        return rows.Select(row => row.TrackId ?? matched[missingIndex++]).ToArray();
    }

    private static IReadOnlyList<ShareRow> Rows(PlaylistShareContent content) => content.Tracks.Select(item =>
    {
        var track = item.Track;
        return new ShareRow(track.Id, track.Id, item.SortOrder, track.Title,
            track.TrackArtists.Where(link => link.Artist is not null).Select(link => link.Artist.Name)
                .Order(StringComparer.Ordinal).ToArray(),
            track.Album?.Title, track.DurationMs is >= 0 and <= int.MaxValue ? (int)track.DurationMs.Value : null,
            Platform, track.Id.ToString(), null, TrackDtoMapper.ToDto(track).ArtworkUrl, null);
    }).Concat(content.PendingTracks.Select(item => new ShareRow(item.Id, null, item.SortOrder, item.Title,
        Artists(item.ArtistsJson), item.AlbumTitle, item.DurationMs, item.SourcePlatform, item.SourceTrackId,
        item.SourceUrl, item.CoverUrl, item.Status))).OrderBy(row => row.SortOrder).ToArray();

    private static string Fingerprint(PlaylistShareContent content, IReadOnlyList<ShareRow> rows) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            content.Playlist.Id, content.Playlist.Name, content.Playlist.Description, content.Playlist.ArtworkId, Rows = rows
        })));

    private static Uri? FindShareUri(string text)
    {
        foreach (Match match in ShareUrlRegex().Matches(WebUtility.HtmlDecode(text)))
        {
            var candidate = match.Value.TrimEnd(')', ']', '}', ',', ';', '!', '.', '。', '，', '；', '！', '、');
            if (Uri.TryCreate(candidate, UriKind.Absolute, out var uri)
                && uri.AbsolutePath.StartsWith(SharePrefix, StringComparison.Ordinal)) return uri;
        }
        return null;
    }

    [GeneratedRegex(@"https?://[^\s<>""'（）【】《》「」『』，。；！？、]+", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex ShareUrlRegex();

    private static string CacheKey(Guid userId, string url) =>
        $"playlist-share-preview:{userId:N}:{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url.Trim())))}";

    private static bool SameOrigin(Uri uri, string? origin) => Uri.TryCreate(origin, UriKind.Absolute, out var configured)
        && configured.Scheme is "http" or "https"
        && uri.Scheme.Equals(configured.Scheme, StringComparison.OrdinalIgnoreCase)
        && uri.IdnHost.Equals(configured.IdnHost, StringComparison.OrdinalIgnoreCase) && uri.Port == configured.Port;

    private static bool IsToken(string token) => token.Length == 43
        && token.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');

    private static string RandomToken() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
        .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static IReadOnlyList<string> Artists(string json)
    {
        try { return JsonSerializer.Deserialize<string[]>(json) ?? []; }
        catch (JsonException) { return []; }
    }

    private static string? CoverUrl(PlaylistShareContent content) => content.Playlist.ArtworkId is { } artworkId
        ? $"/api/v1/artwork/{artworkId}" : content.Tracks.Count > 0
            ? TrackDtoMapper.ToDto(content.Tracks[0].Track).ArtworkUrl : null;

    private sealed record ShareRow(Guid Identity, Guid? TrackId, int SortOrder, string Title, IReadOnlyList<string> Artists,
        string? AlbumTitle, int? DurationMs, string SourcePlatform, string? SourceTrackId, string? SourceUrl,
        string? CoverUrl, string? Status);

    private sealed record PreviewSnapshot(string Id, string Fingerprint, DateTimeOffset ExpiresAt, int[] MissingIndices);
}

/// <summary>分享已删除或标识不存在，由接口层映射为 404。</summary>
public sealed class PlaylistShareNotFoundException() : Exception("分享歌单不存在。");
