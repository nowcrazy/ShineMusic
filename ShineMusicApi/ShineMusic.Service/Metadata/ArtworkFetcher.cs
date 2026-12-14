// ArtworkFetcher.cs
// iTunes 元数据 + 封面自动获取服务：当音频文件没有内嵌封面/流派/专辑/年份时，
// 根据歌手/专辑/曲目信息调用 iTunes Search API 搜索并一次性拿到所有缺失字段。
//
// iTunes Search API 特点：
// - 完全免费，无需 API Key
// - 支持 artist + album + song 组合搜索
// - 返回 artworkUrl100（100x100），URL 中把 100x100 替换为 600x600 可获高分辨率
// - 同时返回 primaryGenreName（英文流派）、collectionName（专辑名）、releaseDate（ISO 日期）
// - 有调用频率限制（约 20 次/分钟）

using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text;
using ShineMusic.Service.SourceDownload;
using ShineMusic.Service.Media;
using Microsoft.Extensions.Options;

namespace ShineMusic.Service;

/// <summary>
/// iTunes 元数据获取结果。一次调用同时拿到封面 + 流派 + 专辑 + 发行年，
/// 以及歌手、时长、曲序/碟序、曲目 ID、商店代码、成人标记等溯源字段。
/// </summary>
public sealed record ItunesMetadataResult(
    bool Success,
    string? StorageKey = null,
    string? ContentType = null,
    string? Error = null,
    // 匹配确认后的元数据，无封面时同样返回。
    string? Genre = null,
    string? AlbumTitle = null,
    int? ReleaseYear = null,
    string? ArtistName = null,
    long? TrackTimeMs = null,
    int? TrackNumber = null,
    int? DiscNumber = null,
    long? ItunesTrackId = null,
    string? Country = null,
    string? Explicitness = null,
    string? ReleaseDate = null,
    string? TrackTitle = null,
    bool ArtworkAvailable = false,
    IReadOnlyList<string>? Candidates = null);

/// <summary>
/// 基于 iTunes Search API 的元数据 + 封面自动获取服务。
/// 当音频文件缺失封面、流派、专辑、发行年中的任一项时，
/// 根据已知的 歌手/专辑/歌曲名 组合搜索 iTunes，一次性补全所有字段。
/// </summary>
public sealed class ArtworkFetcher(
    IHttpClientFactory httpClientFactory,
    ILogger<ArtworkFetcher> logger,
    IOptions<MetadataLookupOptions>? options = null,
    IArtworkRenditionEncoder? artworkEncoder = null) : IDisposable
{
    public const string HttpClientName = "itunes-metadata";
    private const int MaxImageSizeBytes = 10 * 1024 * 1024;
    private readonly MetadataLookupOptions _settings = options?.Value ?? new();
    private readonly MetadataRequestGate<ItunesResult[]> _queries = new(options?.Value.ItunesIntervalMilliseconds ?? 3000);
    private readonly MetadataRequestGate<ImageData> _images = new(options?.Value.ProviderIntervalMilliseconds ?? 250, 4);
    private sealed record ImageData(byte[] Bytes, string Type);

    public void Dispose()
    {
        _queries.Dispose();
        _images.Dispose();
    }

    public async Task<ItunesMetadataResult> FetchAsync(string artist, string? album, string? song,
        string storageKeyPrefix, string outputDirectory, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!string.IsNullOrWhiteSpace(song))
            return await FetchMatchedAsync(song, [artist], album, null, storageKeyPrefix, outputDirectory, cancellationToken);
        if (!_settings.ItunesEnabled || string.IsNullOrWhiteSpace(artist) || string.IsNullOrWhiteSpace(album))
            return new(false, Error: "identity_insufficient");
        try
        {
            var candidates = await SearchAsync($"{artist} {album}", "album", PrimaryMarket, cancellationToken);
            var result = candidates.Where(c => Normalize(c.CollectionName) == Normalize(album)
                && Normalize(c.ArtistName) == Normalize(artist)).ToArray();
            if (result.Length != 1)
                return new(false, Error: result.Length == 0 ? "metadata_not_found" : "metadata_ambiguous");
            return await BuildResultAsync(result[0], storageKeyPrefix, outputDirectory, true, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            logger.LogDebug(error, "Album lookup unavailable");
            return new(false, Error: "metadata_source_unavailable");
        }
    }

    public Task<ItunesMetadataResult> FetchByTitleAsync(string title, string storageKeyPrefix, string outputDirectory,
        CancellationToken cancellationToken = default) =>
        FetchMatchedAsync(title, [], null, null, storageKeyPrefix, outputDirectory, cancellationToken);

    public Task<ItunesMetadataResult> FetchMatchedAsync(string title, IReadOnlyList<string> artists,
        string? album, long? durationMs, string storageKeyPrefix, string outputDirectory,
        CancellationToken cancellationToken = default) =>
        FetchMatchedAsync(title, artists, album, durationMs, storageKeyPrefix, outputDirectory, true, null, cancellationToken);

    public Task<ItunesMetadataResult> FetchMatchedAsync(string title, IReadOnlyList<string> artists,
        string? album, long? durationMs, string storageKeyPrefix, string outputDirectory,
        bool downloadArtwork, CancellationToken cancellationToken = default) =>
        FetchMatchedAsync(title, artists, album, durationMs, storageKeyPrefix, outputDirectory, downloadArtwork, null, cancellationToken);

    public async Task<ItunesMetadataResult> FetchMatchedAsync(string title, IReadOnlyList<string> artists,
        string? album, long? durationMs, string storageKeyPrefix, string outputDirectory,
        bool downloadArtwork, long? trustedTrackId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(title) || artists is null || artists.All(string.IsNullOrWhiteSpace)
            || trustedTrackId is <= 0) return new(false, Error: "identity_insufficient");
        if (!_settings.ItunesEnabled) return new(false, Error: "metadata_source_disabled");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(_settings.TimeoutSeconds, 1, 120)));
        var expected = new TrackIdentity(title, artists, durationMs, album);
        try
        {
            using var search = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            search.CancelAfter(TimeSpan.FromSeconds(15));
            foreach (var market in Markets())
            {
                ItunesResult[] rows;
                if (trustedTrackId is { } id)
                {
                    var details = await LookupAsync([id], market, search.Token);
                    rows = details.Where(c => c.ItunesTrackId == id).ToArray();
                }
                else
                    rows = await SearchAsync($"{string.Join(" ", artists)} {title}", "song", market, search.Token);
                var matches = rows.Where(c => Matches(expected, c)).Distinct().ToArray();
                if (matches.Length > 1 || trustedTrackId.HasValue && rows.Length > 0
                    && (matches.Length == 0 || matches.Length != rows.Distinct().Count()))
                    return new(false, Error: "metadata_ambiguous", Candidates: rows.Select(c =>
                        $"{c.ItunesTrackId} {c.TrackName} / {c.CollectionName}").ToArray());
                if (matches.Length == 0) continue;
                return await BuildResultAsync(matches[0], storageKeyPrefix, outputDirectory, downloadArtwork, deadline.Token);
            }
            return new(false, Error: "metadata_not_found");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            logger.LogDebug(error, "Matched iTunes lookup unavailable");
            return new(false, Error: "metadata_source_unavailable");
        }
    }

    /// <summary>Returns the identity associated with a known iTunes ID without downloading artwork.</summary>
    public async Task<TrackIdentity?> GetIdentityByTrackIdAsync(long trackId, CancellationToken cancellationToken)
    {
        if (trackId <= 0 || !_settings.ItunesEnabled) return null;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(_settings.TimeoutSeconds, 1, 120)));
        try
        {
            foreach (var market in Markets())
            {
                var details = await LookupAsync([trackId], market, budget.Token).ConfigureAwait(false);
                var row = details.SingleOrDefault(candidate => candidate.ItunesTrackId == trackId);
                if (row is not null)
                    return new TrackIdentity(row.TrackName ?? string.Empty, [row.ArtistName ?? string.Empty],
                        row.TrackTimeMs, row.CollectionName);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException or InvalidOperationException)
        {
            logger.LogDebug(error, "Known iTunes identity lookup unavailable");
        }
        return null;
    }

    private static bool Matches(TrackIdentity expected, ItunesResult row)
    {
        var actual = new TrackIdentity(row.TrackName ?? "", [row.ArtistName ?? ""], row.TrackTimeMs, row.CollectionName);
        var decision = expected.DurationMs is > 0 ? TrackIdentityMatcher.EvaluateRecording(expected, actual)
            : TrackIdentityMatcher.Evaluate(expected, actual);
        return decision.Verdict == IdentityVerdict.Matched && !string.IsNullOrWhiteSpace(row.CollectionName)
            && (string.IsNullOrWhiteSpace(expected.AlbumTitle) || Normalize(expected.AlbumTitle) == Normalize(row.CollectionName));
    }

    private static string Normalize(string? value) => string.Concat((value ?? "").Normalize(NormalizationForm.FormKC)
        .Where(c => !char.IsWhiteSpace(c))).ToUpperInvariant();

    private string PrimaryMarket => Market(_settings.ItunesPrimaryMarket) ?? "TW";
    private static string? Market(string? value) => value?.Trim().ToUpperInvariant() is { Length: 2 } code
        && code.All(char.IsAsciiLetter) ? code : null;

    private IEnumerable<string> Markets()
    {
        yield return PrimaryMarket;
        if (Market(_settings.ItunesFallbackMarket) is { } fallback && fallback != PrimaryMarket)
            yield return fallback;
    }

    private Task<ItunesResult[]> SearchAsync(string term, string entity, string market, CancellationToken token) =>
        QueryAsync($"search?term={WebUtility.UrlEncode(term)}&media=music&entity={entity}&limit=20&country={market}", 20, token);

    private Task<ItunesResult[]> LookupAsync(long[] ids, string market, CancellationToken token) =>
        QueryAsync($"lookup?id={string.Join(",", ids.Select(id => id.ToString(CultureInfo.InvariantCulture)))}&country={market}", 100, token);

    private Task<ItunesResult[]> QueryAsync(string route, int limit, CancellationToken token) =>
        _queries.GetAsync(route, async ct =>
        {
            using var client = httpClientFactory.CreateClient(HttpClientName);
            client.Timeout = TimeSpan.FromSeconds(15);
            client.MaxResponseContentBufferSize = 2 * 1024 * 1024;
            using var response = await client.GetAsync($"https://itunes.apple.com/{route}", ct);
            _queries.CheckResponse(response);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
            if (!doc.RootElement.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
                throw new JsonException("iTunes response has no result array.");
            return results.EnumerateArray().Take(limit).Select(DeserializeResult).ToArray();
        }, rows => rows.Length == 0 ? 30 : 300, token);

    /// <summary>Reconcile a batch of trusted IDs in input order. Never assume response order or retry conflicting rows.</summary>
    public async Task<IReadOnlyList<ItunesMetadataResult>> LookupBatchAsync(
        IReadOnlyList<(long Id, TrackIdentity Identity)> requests, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(requests);
        token.ThrowIfCancellationRequested();
        var output = new ItunesMetadataResult?[requests.Count];
        if (!_settings.ItunesEnabled) return requests.Select(_ => new ItunesMetadataResult(false, Error: "metadata_source_disabled")).ToArray();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(_settings.TimeoutSeconds, 1, 120)));
        var requested = requests.Select((x, index) => (x.Id, x.Identity, index)).ToLookup(x => x.Id);
        foreach (var chunk in requested.Select(group => group.Key).Where(id => id > 0).Chunk(100))
        {
            var remaining = chunk.ToHashSet();
            try
            {
                foreach (var market in Markets())
                {
                    var attempts = 0;
                    do
                    {
                        var response = await LookupAsync(remaining.Order().ToArray(), market, deadline.Token);
                        foreach (var group in response.Where(c => c.ItunesTrackId is > 0).GroupBy(c => c.ItunesTrackId!.Value))
                        {
                            if (!remaining.Remove(group.Key)) continue;
                            var distinct = group.Distinct().ToArray();
                            foreach (var entry in requested[group.Key])
                                output[entry.index] = distinct.Length == 1 && Matches(entry.Identity, distinct[0])
                                    ? MetadataOnly(distinct[0]) : new(false, Error: "metadata_ambiguous");
                        }
                        attempts++;
                    } while (remaining.Count > 0 && remaining.Count < chunk.Length && attempts < 2);
                    if (remaining.Count == 0) break;
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception error)
            {
                logger.LogDebug(error, "iTunes batch unavailable");
                foreach (var id in remaining)
                    foreach (var entry in requested[id])
                        output[entry.index] = new(false, Error: "metadata_source_unavailable");
            }
        }
        return output.Select(result => result ?? new ItunesMetadataResult(false, Error: "metadata_not_found")).ToArray();
    }

    private static ItunesMetadataResult MetadataOnly(ItunesResult row)
    {
        var date = row.ReleaseDate is { Length: >= 10 } && DateOnly.TryParseExact(row.ReleaseDate[..10], "yyyy-MM-dd",
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var value) ? (DateOnly?)value : null;
        return new(true, Genre: row.PrimaryGenreName, AlbumTitle: row.CollectionName, ReleaseYear: date?.Year,
            ArtistName: row.ArtistName, TrackTimeMs: row.TrackTimeMs, TrackNumber: row.TrackNumber, DiscNumber: row.DiscNumber,
            ItunesTrackId: row.ItunesTrackId, Country: row.Country, Explicitness: row.Explicitness,
            ReleaseDate: date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), TrackTitle: row.TrackName,
            ArtworkAvailable: AllowedImage(row.ArtworkUrl100));
    }

    private static bool AllowedImage(string? url) => Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && uri.UserInfo.Length == 0
        && uri.IdnHost.EndsWith(".mzstatic.com", StringComparison.OrdinalIgnoreCase);

    private async Task<ItunesMetadataResult> BuildResultAsync(ItunesResult row, string prefix, string directory,
        bool download, CancellationToken token)
    {
        var metadata = MetadataOnly(row);
        if (!download || !_settings.ArtworkEnabled || string.IsNullOrWhiteSpace(row.ArtworkUrl100)) return metadata;
        if (!metadata.ArtworkAvailable || artworkEncoder is null) return metadata with { Error = "artwork_unavailable" };
        string? path = null;
        try
        {
            var url = row.ArtworkUrl100.Replace("100x100", "600x600", StringComparison.Ordinal);
            var image = await _images.GetAsync(url, ct => DownloadImageAsync(url, ct), _ => 300, token);
            var extension = image.Type switch { "image/png" => "png", "image/webp" => "webp", _ => "jpg" };
            var filename = $"{Guid.NewGuid():N}.{extension}";
            Directory.CreateDirectory(directory);
            path = Path.Combine(directory, filename);
            await File.WriteAllBytesAsync(path, image.Bytes, token);
            if (!await VerifyImageAsync(path, artworkEncoder, token))
                return metadata with { Error = "artwork_decode_failed" };
            path = null;
            return metadata with { StorageKey = $"{prefix.TrimEnd('/')}/{filename}", ContentType = image.Type };
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            logger.LogDebug(error, "Artwork unavailable for iTunes track {Id}", row.ItunesTrackId);
            return metadata with { Error = "artwork_unavailable" };
        }
        finally { if (path is not null) RemoveTemporary(path); }
    }

    private async Task<ImageData> DownloadImageAsync(string url, CancellationToken token)
    {
        using var client = httpClientFactory.CreateClient(HttpClientName);
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token);
        _images.CheckResponse(response);
        var type = response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant();
        if (response.StatusCode != HttpStatusCode.OK || type is not ("image/jpeg" or "image/png" or "image/webp")
            || response.Content.Headers.ContentLength is > MaxImageSizeBytes)
            throw new InvalidDataException("Invalid artwork response.");
        await using var input = await response.Content.ReadAsStreamAsync(token);
        using var buffer = new MemoryStream();
        var block = new byte[8192];
        int count;
        while ((count = await input.ReadAsync(block, token)) > 0)
        {
            if (buffer.Length + count > MaxImageSizeBytes) throw new InvalidDataException("Oversized artwork.");
            buffer.Write(block, 0, count);
        }
        var bytes = buffer.ToArray();
        if (bytes.Length < 24 || Type(bytes.AsSpan(0, 12), bytes.AsSpan(bytes.Length - 12), bytes.Length) != type)
            throw new InvalidDataException("Artwork type mismatch.");
        return new(bytes, type);
    }

    private static string? Type(ReadOnlySpan<byte> header, ReadOnlySpan<byte> tail, long length)
    {
        if (header[0] == 0xff && header[1] == 0xd8 && header[2] == 0xff && tail[^2] == 0xff && tail[^1] == 0xd9)
            return "image/jpeg";
        if (header[0] == 137 && header[1..8].SequenceEqual("PNG\r\n\x1a\n"u8)
            && tail[4..8].SequenceEqual("IEND"u8)) return "image/png";
        if (header[..4].SequenceEqual("RIFF"u8) && header[8..].SequenceEqual("WEBP"u8)
            && System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(header[4..8]) == length - 8)
            return "image/webp";
        return null;
    }

    public static bool IsReadableImage(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            using var file = File.OpenRead(path);
            if (file.Length is < 24 or > MaxImageSizeBytes) return false;
            Span<byte> header = stackalloc byte[12];
            Span<byte> tail = stackalloc byte[12];
            file.ReadExactly(header);
            file.Seek(-tail.Length, SeekOrigin.End);
            file.ReadExactly(tail);
            return Type(header, tail, file.Length) is not null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }

    public static async Task<bool> VerifyImageAsync(string path, IArtworkRenditionEncoder encoder, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(encoder);
        if (!IsReadableImage(path)) return false;
        var destination = Path.Combine(Path.GetTempPath(), $"shine-artwork-check-{Guid.NewGuid():N}.jpg");
        try
        {
            await encoder.EncodeAsync(path, destination, 64, cancellationToken);
            return IsReadableImage(destination);
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or System.ComponentModel.Win32Exception
            or UnauthorizedAccessException) { return false; }
        finally { RemoveTemporary(destination); }
    }

    internal static void RemoveTemporary(string path)
    {
        try { File.Delete(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private static ItunesResult DeserializeResult(JsonElement item)
    {
        string? GetString(string name)
            => item.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String
                ? el.GetString() : null;

        long? GetLong(string name)
            => item.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out var v)
                ? v : null;

        int? GetInt(string name)
            => item.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var v)
                ? v : null;

        return new ItunesResult(
            ArtworkUrl100: GetString("artworkUrl100"),
            ArtistName: GetString("artistName"),
            CollectionName: GetString("collectionName"),
            TrackName: GetString("trackName"),
            PrimaryGenreName: GetString("primaryGenreName"),
            ReleaseDate: GetString("releaseDate"),
            TrackTimeMs: GetLong("trackTimeMillis"),
            TrackNumber: GetInt("trackNumber"),
            DiscNumber: GetInt("discNumber"),
            ItunesTrackId: GetLong("trackId"),
            Country: GetString("country"),
            Explicitness: GetString("trackExplicitness"));
    }

    /// <summary>iTunes 搜索结果项（完整字段）。</summary>
    private sealed record ItunesResult(
        string? ArtworkUrl100,
        string? ArtistName,
        string? CollectionName,
        string? TrackName,
        string? PrimaryGenreName,
        string? ReleaseDate,
        long? TrackTimeMs,
        int? TrackNumber,
        int? DiscNumber,
        long? ItunesTrackId,
        string? Country,
        string? Explicitness);
}
