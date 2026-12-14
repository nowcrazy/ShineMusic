using System.Net;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using ShineMusic.Model.Options;
using ShineMusic.Model.Ports;
using ShineMusic.Service.SourceDownload;
using Xunit;

namespace ShineMusic.Tests.SourceProviders;

public sealed class VerifiedPlaybackCacheTests
{
    [Fact]
    public async Task Concurrent_requests_reuse_one_verified_file_without_forwarding_credentials()
    {
        using var test = new Harness();
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ =>
            test.Cache.GetAsync("track", test.Audio, 200000, CancellationToken.None)));
        Assert.All(results, result => Assert.Equal(results[0].Path, result.Path));
        Assert.Equal(1, test.Factory.Calls);
        Assert.Equal(1, test.Media.Calls);
        Assert.True(File.Exists(results[0].Path));
    }

    [Fact]
    public async Task Declared_flac_with_actual_mp3_is_reported_as_measured_mp3()
    {
        using var test = new Harness();
        var result = await test.Cache.GetAsync("track", test.Audio, 200000, CancellationToken.None);
        Assert.Equal("mp3", result.Container);
        Assert.Equal("mp3", result.Codec);
        Assert.Equal(128, result.BitrateKbps);
    }

    [Theory]
    [InlineData(30000, "mp3", "mp3")]
    [InlineData(205001, "mp3", "mp3")]
    [InlineData(200000, "flac", "mp3")]
    [InlineData(200000, "mp3", "unknown")]
    public async Task Invalid_duration_or_encoding_is_rejected_and_deleted(long duration, string container, string codec)
    {
        using var test = new Harness();
        test.Media.Result = new(container, codec, 128, duration, container);
        await Assert.ThrowsAsync<SourceUnavailableException>(() =>
            test.Cache.GetAsync("track", test.Audio, 200000, CancellationToken.None));
        Assert.Empty(Directory.GetFiles(test.Root, "*.cache*", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Both_declared_and_streamed_oversized_bodies_are_rejected(bool contentLength)
    {
        using var test = new Harness();
        test.Settings.PlaybackFallback.MaxEntryBytes = 2;
        test.Factory.IncludeLength = contentLength;
        await Assert.ThrowsAsync<SourceUnavailableException>(() =>
            test.Cache.GetAsync("track", test.Audio, 200000, CancellationToken.None));
        Assert.Equal(0, test.Media.Calls);
        Assert.Empty(Directory.GetFiles(test.Root, "*.cache*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Cancellation_during_probe_deletes_partial_resource_and_allows_retry()
    {
        using var test = new Harness();
        using var cancellation = new CancellationTokenSource();
        test.Media.BeforeProbe = token => { cancellation.Cancel(); token.ThrowIfCancellationRequested(); };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            test.Cache.GetAsync("track", test.Audio, 200000, cancellation.Token));
        Assert.Empty(Directory.GetFiles(test.Root, "*.cache*", SearchOption.AllDirectories));
        test.Media.BeforeProbe = null;
        var file = await test.Cache.GetAsync("track", test.Audio, 200000, CancellationToken.None);
        Assert.True(File.Exists(file.Path));
        Assert.Equal(2, test.Factory.Calls);
    }

    [Fact]
    public async Task Capacity_evicts_an_older_file()
    {
        using var test = new Harness();
        test.Settings.PlaybackFallback.MaxCacheBytes = 4;
        var first = await test.Cache.GetAsync("first", test.Audio, 200000, CancellationToken.None);
        var second = await test.Cache.GetAsync("second", test.Audio, 200000, CancellationToken.None);
        Assert.False(File.Exists(first.Path));
        Assert.True(File.Exists(second.Path));
    }

    [Fact]
    public async Task Status_and_clear_account_for_verified_files()
    {
        using var test = new Harness();
        var file = await test.Cache.GetAsync("track", test.Audio, 200000, CancellationToken.None);
        Assert.Equal(new VerifiedPlaybackCacheStatus(1, 4, 1024), test.Cache.GetStatus());
        await test.Cache.ClearAsync(CancellationToken.None);
        Assert.False(File.Exists(file.Path));
        Assert.Equal(new VerifiedPlaybackCacheStatus(0, 0, 1024), test.Cache.GetStatus());
    }

    [Fact]
    public async Task Private_urls_are_rejected_before_a_client_is_created()
    {
        using var test = new Harness();
        await Assert.ThrowsAsync<SourceUnavailableException>(() => test.Cache.GetAsync("track",
            test.Audio with { DownloadUrl = "http://127.0.0.1/audio.mp3" }, 200000, CancellationToken.None));
        Assert.Equal(0, test.Factory.Calls);
    }

    [Fact]
    public async Task A_second_cache_cannot_clean_files_owned_by_the_first_instance()
    {
        using var test = new Harness();
        var file = await test.Cache.GetAsync("track", test.Audio, 200000, CancellationToken.None);
        using var other = new VerifiedPlaybackCache(test.Factory, test.Media, Options.Create(test.Settings), new Environment(test.Root));
        Assert.Throws<SourceUnavailableException>(() => other.GetStatus());
        Assert.True(File.Exists(file.Path));
        test.Cache.Dispose();
        Assert.Equal(0, other.GetStatus().Entries);
        Assert.False(File.Exists(file.Path));
    }

    [Fact]
    public async Task Different_keys_generate_serially_and_cached_hits_do_not_wait_for_generation()
    {
        using var test = new Harness();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cached = await test.Cache.GetAsync("cached", test.Audio, 200000, CancellationToken.None);
        test.Settings.PlaybackFallback.MaxEntryBytes = 4;
        test.Factory.BeforeResponse = async token => { entered.TrySetResult(); await release.Task.WaitAsync(token); };
        var first = test.Cache.GetAsync("first", test.Audio, 200000, CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var second = test.Cache.GetAsync("second", test.Audio, 200000, CancellationToken.None);
        Assert.Equal(2, test.Factory.Calls); // cached + first; second has not started HTTP.
        var hit = await test.Cache.GetAsync("cached", test.Audio, 200000, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(cached.Path, hit.Path);
        release.SetResult();
        await Task.WhenAll(first, second);
        Assert.Equal(3, test.Factory.Calls);
    }

    private sealed class Harness : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "verified-playback-" + Guid.NewGuid().ToString("N"));
        public SourceDownloadOptions Settings { get; } = new();
        public Factory Factory { get; } = new();
        public Media Media { get; } = new();
        public VerifiedPlaybackCache Cache { get; }
        public SourceDownloadInfo Audio { get; } = new("https://media.example/audio.flac", "flac", true, null, "lossless")
        { RequestHeaders = new Dictionary<string, string> { ["Cookie"] = "secret", ["Authorization"] = "secret" } };

        public Harness()
        {
            Directory.CreateDirectory(Root);
            Settings.PlaybackFallback.CacheDirectory = "cache";
            Settings.PlaybackFallback.MaxCacheBytes = 1024;
            Settings.PlaybackFallback.MaxEntryBytes = 1024;
            Settings.PlaybackFallback.CacheMinutes = 10;
            Settings.PlaybackFallback.TimeoutSeconds = 5;
            Cache = new(Factory, Media, Options.Create(Settings), new Environment(Root));
        }

        public void Dispose() { Cache.Dispose(); Directory.Delete(Root, recursive: true); }
    }

    private sealed class Factory : IHttpClientFactory
    {
        public int Calls;
        public bool IncludeLength { get; set; } = true;
        public Func<CancellationToken, Task>? BeforeResponse { get; set; }
        public HttpClient CreateClient(string name)
        {
            Assert.Equal(PublicAudioHttpTransport.DownloadHttpClientName, name);
            return new HttpClient(new Handler(this));
        }
        private sealed class Handler(Factory owner) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Interlocked.Increment(ref owner.Calls);
                Assert.Null(request.Headers.Authorization);
                Assert.False(request.Headers.Contains("Cookie"));
                Assert.Null(request.Headers.Range);
                if (owner.BeforeResponse is not null) await owner.BeforeResponse(cancellationToken);
                HttpContent content = owner.IncludeLength
                    ? new ByteArrayContent([1, 2, 3, 4])
                    : new UnknownLengthContent();
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            }
        }
    }

    private sealed class UnknownLengthContent : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            stream.WriteAsync(new byte[] { 1, 2, 3, 4 }).AsTask();
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
    }

    private sealed class Media : IMediaTranscoder
    {
        public int Calls;
        public MediaProbe Result { get; set; } = new("mp3", "mp3", 128, 200000, "mp3");
        public Action<CancellationToken>? BeforeProbe { get; set; }
        public Task<MediaProbe> ProbeAsync(string sourcePath, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            BeforeProbe?.Invoke(cancellationToken);
            return Task.FromResult(Result);
        }
        public Task TranscodeToAacAsync(string sourcePath, string destinationPath, int bitrateKbps,
            CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class Environment(string root) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Tests";
        public string ApplicationName { get; set; } = "Tests";
        public string ContentRootPath { get; set; } = root;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
