using System.Text.Json;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ShineMusic.Model.Options;
using ShineMusic.Service;
using ShineMusic.Service.SourceDownload;

// Explicit anonymous network probe. Never loads application settings or credentials.
var root = Directory.GetCurrentDirectory();
while (!File.Exists(Path.Combine(root, "AGENTS.md")))
    root = Directory.GetParent(root)?.FullName ?? throw new InvalidOperationException("Run inside the repository.");
var output = Path.Combine(root, "logs/local/playback-probe", DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(output);
var settings = new SourceDownloadOptions();
settings.NeteaseEnhanced.Enabled = true;
settings.NeteaseEnhanced.Cookie = "";
settings.PlaybackFallback.Enabled = true;
settings.PlaybackFallback.CacheDirectory = Path.Combine(output, "audio");
settings.PlaybackFallback.TimeoutSeconds = 90;
var options = Options.Create(settings);
var factory = new Factory();
var ffmpeg = new FfmpegMediaService(Options.Create(new FfmpegOptions
{
    ExecutablePath = Path.Combine(root, "ShineMusicApi/tools/ffmpeg/bin/ffmpeg.exe"),
    ProbeExecutablePath = Path.Combine(root, "ShineMusicApi/tools/ffmpeg/bin/ffprobe.exe"),
    TimeoutMinutes = 2,
}), NullLogger<FfmpegMediaService>.Instance);
using var cache = new VerifiedPlaybackCache(factory, new MediaTranscoderAdapter(ffmpeg), options, new ProbeEnvironment(root), ffmpeg);
var fallback = new PlaybackFallbackService(factory, options, cache);
var source = new NeteaseEnhancedSourceProvider(factory, options, playbackFallback: fallback);
var observations = new List<object>();
var accepted = 0;
var cacheChecksPassed = true;
try
{
    foreach (var id in new[] { "66842", "347230", "186016" })
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        try
        {
            var track = await source.GetTrackAsync(id, deadline.Token) ?? throw new SourceUnavailableException("No metadata.");
            // Exercise the production fallback and measured cache directly as well as the official-first provider.
            var audio = await fallback.ResolveAsync(track, deadline.Token);
            var file = audio.VerifiedPlaybackFilePath ?? throw new InvalidOperationException("No verified file.");
            var probe = await ffmpeg.ProbeAsync(file, deadline.Token);
            var before = factory.AudioRequests;
            var replay = await fallback.ResolveAsync(track, deadline.Token);
            var cacheReused = replay.VerifiedPlaybackFilePath == file && factory.AudioRequests == before;
            var integrated = await source.ResolvePlaybackAsync(id, deadline.Token);
            accepted++;
            cacheChecksPassed &= cacheReused;
            observations.Add(new { id, passed = true, track.Title, track.Artists, track.AlbumTitle,
                expectedDurationMs = track.DurationMs, actualDurationMs = probe.DurationMs, probe.Codec,
                audio.Container, audio.BitrateKbps, audio.Quality, audio.ResolverId,
                bytes = new FileInfo(file).Length, fullDecode = true, cacheReused,
                integratedResolver = integrated.ResolverId });
        }
        catch (Exception exception) when (exception is SourceUnavailableException or HttpRequestException
            or MediaProcessingException or OperationCanceledException or IOException)
        {
            observations.Add(new { id, passed = false, reason = exception.GetType().Name });
        }
    }
}
finally
{
    await cache.ClearAsync(CancellationToken.None);
    var report = new { anonymous = true, observations, cacheAfterCleanup = cache.GetStatus(),
        remainingAudioFiles = Directory.Exists(settings.PlaybackFallback.CacheDirectory)
            ? Directory.GetFiles(settings.PlaybackFallback.CacheDirectory, "*.cache*").Length : 0 };
    await File.WriteAllTextAsync(Path.Combine(output, "report.json"), JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
    Console.WriteLine(JsonSerializer.Serialize(report));
    Console.WriteLine(Path.Combine(output, "report.json"));
}
// Coverage misses remain explicit observations. Exit success requires a real verified
// replacement and replay reuse, rather than pretending that every sample was available.
return accepted > 0 && cacheChecksPassed && cache.GetStatus().Entries == 0 ? 0 : 1;

sealed class Factory : IHttpClientFactory
{
    public int AudioRequests;
    public HttpClient CreateClient(string name)
    {
        if (name == PublicAudioHttpTransport.DownloadHttpClientName)
        {
            Interlocked.Increment(ref AudioRequests);
            return new HttpClient(PublicAudioHttpTransport.CreateHandler(allowAutoRedirect: true)) { Timeout = Timeout.InfiniteTimeSpan };
        }
        return new HttpClient(new SocketsHttpHandler { UseCookies = false, UseProxy = false, AllowAutoRedirect = false })
            { Timeout = Timeout.InfiniteTimeSpan };
    }
}

sealed class ProbeEnvironment(string root) : IHostEnvironment
{
    public string EnvironmentName { get; set; } = "Probe";
    public string ApplicationName { get; set; } = "PlaybackProbe";
    public string ContentRootPath { get; set; } = root;
    public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
}
