using System.Net;
using System.Security.Cryptography;
using System.Text;
using ShineMusic.Model.Options;
using ShineMusic.Model.Ports;

namespace ShineMusic.Service.SourceDownload;

/// <summary>Internal, measured playback resource. Paths must never be exposed in API metadata.</summary>
public sealed record VerifiedPlaybackFile(string Path, string Container, string Codec,
    int? BitrateKbps, long DurationMs, long SizeBytes);

public sealed record VerifiedPlaybackCacheStatus(int Entries, long Bytes, long MaxBytes);

/// <summary>Anonymous bounded full-file cache; validates actual codec and duration before publishing.</summary>
public sealed class VerifiedPlaybackCache(
    IHttpClientFactory clients, IMediaTranscoder media,
    IOptions<SourceDownloadOptions> options, IHostEnvironment environment,
    FfmpegMediaService? integrity = null) : IDisposable
{
    private sealed class Entry(VerifiedPlaybackFile file, DateTimeOffset expires)
    {
        public VerifiedPlaybackFile File { get; } = file;
        public DateTimeOffset Expires { get; } = expires;
        public DateTimeOffset Used { get; set; } = DateTimeOffset.UtcNow;
    }

    private sealed class KeyLock
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);
        public int Users { get; set; }
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly Dictionary<string, KeyLock> _locks = new(StringComparer.Ordinal);
    private long _orphanBytes;
    private readonly SemaphoreSlim _generation = new(1, 1);
    private FileStream? _directoryLock;

    public void Dispose()
    {
        lock (_gate)
        {
            _directoryLock?.Dispose();
            _directoryLock = null;
        }
    }

    public VerifiedPlaybackCacheStatus GetStatus()
    {
        lock (_gate)
        {
            Cleanup(options.Value.PlaybackFallback.MaxCacheBytes);
            return new(_entries.Count, _orphanBytes + _entries.Values.Sum(entry => entry.File.SizeBytes),
                options.Value.PlaybackFallback.MaxCacheBytes);
        }
    }

    public Task ClearAsync(CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            Cleanup(options.Value.PlaybackFallback.MaxCacheBytes);
            foreach (var pair in _entries.ToArray())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!_locks.ContainsKey(pair.Key) && Delete(pair.Value.File.Path)) _entries.Remove(pair.Key);
            }
        }
        return Task.CompletedTask;
    }

    public async Task<VerifiedPlaybackFile> GetAsync(string key, SourceDownloadInfo audio,
        long expectedDurationMs, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(audio);
        if (expectedDurationMs <= 0) throw new SourceUnavailableException("替代音频缺少可验证的原曲时长。");
        if (!PublicAudioHttpTransport.IsAllowedUri(audio.DownloadUrl))
            throw new SourceUnavailableException("替代音频地址无效。");
        var settings = options.Value.PlaybackFallback;
        var maximum = Math.Min(settings.MaxEntryBytes, settings.MaxCacheBytes);
        if (maximum <= 0 || settings.CacheMinutes <= 0 || settings.TimeoutSeconds <= 0)
            throw new SourceUnavailableException("播放缓存配置无效。");
        // Identity and expected duration are part of the cache key; caller keys are never filenames.
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key + ":" + expectedDurationMs)));
        KeyLock keyLock;
        lock (_gate)
        {
            if (!_locks.TryGetValue(hash, out keyLock!)) _locks[hash] = keyLock = new();
            keyLock.Users++;
        }
        var entered = false;
        var generationEntered = false;
        try
        {
            await keyLock.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            entered = true;
            cancellationToken.ThrowIfCancellationRequested();
            lock (_gate)
            {
                Cleanup(settings.MaxCacheBytes);
                if (_entries.TryGetValue(hash, out var entry) && entry.Expires > DateTimeOffset.UtcNow
                    && File.Exists(entry.File.Path))
                {
                    entry.Used = DateTimeOffset.UtcNow;
                    return entry.File;
                }
                if (_entries.TryGetValue(hash, out entry))
                {
                    if (!Delete(entry.File.Path)) throw new SourceUnavailableException("过期缓存正在使用，请稍后重试。");
                    _entries.Remove(hash);
                }
            }

            await _generation.WaitAsync(cancellationToken).ConfigureAwait(false);
            generationEntered = true;
            lock (_gate)
            {
                // Reserve the maximum temporary-file budget before generating. Existing files
                // held by readers are retained, and generation fails if space cannot be reserved.
                Cleanup(settings.MaxCacheBytes - maximum);
                if (_orphanBytes + _entries.Values.Sum(entry => entry.File.SizeBytes) > settings.MaxCacheBytes - maximum)
                    throw new SourceUnavailableException("播放缓存空间正在使用，请稍后重试。");
            }
            var directory = CacheDirectory();
            Directory.CreateDirectory(directory);
            var finalPath = System.IO.Path.Combine(directory, hash + "-" + Guid.NewGuid().ToString("N") + ".cache");
            var path = finalPath + ".part";
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(settings.TimeoutSeconds, 1, 600)));
            var published = false;
            try
            {
                using var client = clients.CreateClient(PublicAudioHttpTransport.DownloadHttpClientName);
                // Defense in depth against a factory accidentally adding platform headers.
                client.DefaultRequestHeaders.Clear();
                using var request = new HttpRequestMessage(HttpMethod.Get, audio.DownloadUrl);
                request.Headers.Accept.ParseAdd("audio/*");
                request.Headers.AcceptEncoding.ParseAdd("identity");
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                    .ConfigureAwait(false);
                var type = response.Content.Headers.ContentType?.MediaType;
                if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentRange is not null
                    || response.Content.Headers.ContentEncoding.Any(value => !value.Equals("identity", StringComparison.OrdinalIgnoreCase))
                    || type is not null && !type.StartsWith("audio/", StringComparison.OrdinalIgnoreCase)
                        && type is not ("application/octet-stream" or "binary/octet-stream"))
                    throw new SourceUnavailableException("替代来源未返回完整音频。");
                if (response.Content.Headers.ContentLength > maximum)
                    throw new SourceUnavailableException("替代音频超过播放缓存大小限制。");
                long size = 0;
                await using (var input = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false))
                await using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    65536, FileOptions.Asynchronous))
                {
                    var buffer = new byte[65536];
                    int count;
                    while ((count = await input.ReadAsync(buffer, timeout.Token).ConfigureAwait(false)) > 0)
                    {
                        if (size > maximum - count)
                            throw new SourceUnavailableException("替代音频超过播放缓存大小限制。");
                        await output.WriteAsync(buffer.AsMemory(0, count), timeout.Token).ConfigureAwait(false);
                        size += count;
                    }
                }
                if (size == 0 || response.Content.Headers.ContentLength is { } declared && declared != size)
                    throw new SourceUnavailableException("替代音频传输不完整。");
                var probe = await media.ProbeAsync(path, timeout.Token).ConfigureAwait(false);
                var container = NormalizeContainer(probe);
                if (container is null || probe.DurationMs is not > 0
                    || Math.Abs((double)probe.DurationMs.Value - expectedDurationMs) > 5000)
                    throw new SourceUnavailableException("替代音频编码或完整时长未通过校验。");
                if (integrity is not null)
                    await integrity.ValidateCompleteAsync(path, timeout.Token).ConfigureAwait(false);
                var result = new VerifiedPlaybackFile(finalPath, container, probe.Codec, probe.BitrateKbps,
                    probe.DurationMs.Value, size);
                timeout.Token.ThrowIfCancellationRequested();
                lock (_gate)
                {
                    // Eviction and publishing are atomic across different keys.
                    Cleanup(settings.MaxCacheBytes - size);
                    if (_orphanBytes + _entries.Values.Sum(entry => entry.File.SizeBytes) > settings.MaxCacheBytes - size)
                        throw new SourceUnavailableException("播放缓存空间正在使用，请稍后重试。");
                    File.Move(path, finalPath);
                    _entries[hash] = new(result, DateTimeOffset.UtcNow.AddMinutes(settings.CacheMinutes));
                    published = true;
                }
                return result;
            }
            finally
            {
                if (!published) Delete(path);
            }
        }
        finally
        {
            if (generationEntered) _generation.Release();
            if (entered) keyLock.Semaphore.Release();
            lock (_gate)
            {
                if (--keyLock.Users == 0)
                {
                    _locks.Remove(hash);
                    keyLock.Semaphore.Dispose();
                }
            }
        }
    }

    private static string? NormalizeContainer(MediaProbe probe)
    {
        var container = probe.Container.ToLowerInvariant();
        var codec = probe.Codec.ToLowerInvariant();
        return (container, codec) switch
        {
            ("mp3", "mp3") => "mp3",
            ("flac", "flac") => "flac",
            ("wav", "pcm_s16le" or "pcm_s24le" or "pcm_s32le" or "pcm_f32le" or "pcm_f64le") => "wav",
            ("m4a" or "mp4" or "mov", "aac" or "alac") => "m4a",
            ("aac", "aac") => "aac",
            ("ogg" or "opus", "opus" or "vorbis") => "ogg",
            _ => null,
        };
    }

    // Invoked under _gate; TTL is absolute, capacity evicts least recently used resources.
    private void Cleanup(long maximum)
    {
        // Metadata is deliberately process-local. Remove files left by a previous process;
        // files still opened by a reader remain accounted for instead of exceeding capacity.
        var directory = CacheDirectory();
        EnsureDirectoryLock(directory);
        _orphanBytes = 0;
        if (Directory.Exists(directory))
        {
            var known = _entries.Values.Select(entry => entry.File.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var path in Directory.EnumerateFiles(directory, "*.cache"))
            {
                var name = System.IO.Path.GetFileNameWithoutExtension(path);
                if (!IsCacheName(name) || known.Contains(path)) continue;
                if (!Delete(path))
                {
                    try { _orphanBytes += new FileInfo(path).Length; }
                    catch (FileNotFoundException) { }
                }
            }
            // A killed process can leave partial files. The active download budget is at most
            // ten minutes, so files older than eleven minutes cannot belong to an active request.
            foreach (var path in Directory.EnumerateFiles(directory, "*.cache.part"))
            {
                var name = System.IO.Path.GetFileName(path)[..^11];
                if (IsCacheName(name) && File.GetLastWriteTimeUtc(path) < DateTime.UtcNow.AddMinutes(-11))
                    Delete(path);
            }
        }
        var now = DateTimeOffset.UtcNow;
        foreach (var pair in _entries.Where(pair => pair.Value.Expires <= now || !File.Exists(pair.Value.File.Path)).ToArray())
        {
            if (Delete(pair.Value.File.Path)) _entries.Remove(pair.Key);
        }
        var size = _orphanBytes + _entries.Values.Sum(entry => entry.File.SizeBytes);
        foreach (var pair in _entries.OrderBy(pair => pair.Value.Used).ToArray())
        {
            if (size <= maximum) break;
            if (!Delete(pair.Value.File.Path)) continue;
            size -= pair.Value.File.SizeBytes;
            _entries.Remove(pair.Key);
        }
    }

    private void EnsureDirectoryLock(string directory)
    {
        if (_directoryLock is not null) return;
        Directory.CreateDirectory(directory);
        try
        {
            // Persistent lock filename avoids unlink/recreate races. The OS releases the handle
            // on process exit; no second cache instance may inspect or delete this directory.
            _directoryLock = new FileStream(System.IO.Path.Combine(directory, ".playback.lock"),
                FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            throw new SourceUnavailableException("播放缓存目录已被其他服务占用，请配置独立目录。");
        }
    }

    private static bool IsCacheName(string name) => name.Length == 97 && name[64] == '-'
        && !name.Where((_, index) => index != 64).Any(character => !Uri.IsHexDigit(character));

    private string CacheDirectory()
    {
        var directory = options.Value.PlaybackFallback.CacheDirectory;
        return System.IO.Path.GetFullPath(System.IO.Path.IsPathRooted(directory)
            ? directory : System.IO.Path.Combine(environment.ContentRootPath, directory));
    }

    private static bool Delete(string path)
    {
        try { File.Delete(path); return true; }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }
}
