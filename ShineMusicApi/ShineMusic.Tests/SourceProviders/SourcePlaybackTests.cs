using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ShineMusic.Api.Controllers;
using ShineMusic.Model.Contracts;
using ShineMusic.Model.Options;
using ShineMusic.Service.SourceDownload;
using ShineMusic.Service.SourceProviders.Abstractions;
using ShineMusic.Service.SourceProviders.Engine;
using Xunit;

namespace ShineMusic.Tests.SourceProviders;

public sealed class SourcePlaybackTests
{
    [Fact]
    public async Task Plays_audio_without_forwarding_credentials_and_disposes_the_upstream()
    {
        var harness = new Harness();
        harness.Context.Request.Headers.Authorization = "Bearer browser-secret";
        harness.Context.Request.Headers.Cookie = "session=browser-cookie";
        harness.Handler.Send = (request, _) =>
        {
            Assert.Equal(PublicAudioHttpTransport.DownloadHttpClientName, harness.Clients.Name);
            Assert.Null(request.Headers.Authorization);
            Assert.False(request.Headers.Contains("Cookie"));
            Assert.Equal("audio/*", request.Headers.Accept.ToString());
            return Task.FromResult(harness.AudioResponse());
        };

        var result = await harness.PlayAsync();
        await result.ExecuteAsync(harness.Context);

        Assert.Equal(200, harness.Context.Response.StatusCode);
        Assert.Equal("audio/mpeg", harness.Context.Response.ContentType);
        Assert.Equal("private, no-store", harness.Context.Response.Headers.CacheControl);
        Assert.Equal("nosniff", harness.Context.Response.Headers.XContentTypeOptions);
        Assert.Equal("complete-audio", Encoding.UTF8.GetString(harness.Body.ToArray()));
        Assert.True(harness.Content.Disposed);
    }

    [Fact]
    public async Task Forwards_a_single_range_and_its_validator_and_preserves_partial_response()
    {
        var harness = new Harness();
        harness.Context.Request.Headers.Range = "bytes=2-4";
        harness.Context.Request.Headers.IfRange = "\"audio-version\"";
        harness.Handler.Send = (request, _) =>
        {
            Assert.Equal("bytes=2-4", request.Headers.Range!.ToString());
            Assert.Equal("\"audio-version\"", request.Headers.IfRange!.ToString());
            var response = harness.AudioResponse(HttpStatusCode.PartialContent, "234");
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(2, 4, 10);
            response.Headers.AcceptRanges.Add("bytes");
            response.Headers.ETag = new EntityTagHeaderValue("\"audio-version\"");
            return Task.FromResult(response);
        };

        var result = await harness.PlayAsync();
        await result.ExecuteAsync(harness.Context);

        Assert.Equal(206, harness.Context.Response.StatusCode);
        Assert.Equal("bytes 2-4/10", harness.Context.Response.Headers.ContentRange);
        Assert.Equal("bytes", harness.Context.Response.Headers.AcceptRanges);
        Assert.Equal(3, harness.Context.Response.ContentLength);
        Assert.Equal("234", Encoding.UTF8.GetString(harness.Body.ToArray()));
    }

    [Theory]
    [InlineData("bytes=2-", 2, 9, "23456789")]
    [InlineData("bytes=-3", 7, 9, "789")]
    public async Task Supports_open_ended_and_suffix_ranges(string requested, long from, long to, string body)
    {
        var harness = new Harness();
        harness.Context.Request.Headers.Range = requested;
        harness.Handler.Send = (_, _) =>
        {
            var response = harness.AudioResponse(HttpStatusCode.PartialContent, body);
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, to, 10);
            return Task.FromResult(response);
        };
        var result = await harness.PlayAsync();
        await result.ExecuteAsync(harness.Context);
        Assert.Equal(206, harness.Context.Response.StatusCode);
        Assert.Equal(body, Encoding.UTF8.GetString(harness.Body.ToArray()));
    }

    [Theory]
    [InlineData("nonsense")]
    [InlineData("items=1-2")]
    [InlineData("bytes=0-1,3-4")]
    public async Task Rejects_invalid_or_multiple_ranges_before_resolving_audio(string range)
    {
        var harness = new Harness();
        harness.Context.Request.Headers.Range = range;
        var result = await harness.PlayAsync();
        Assert.Equal(416, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
        Assert.Equal(0, harness.Handler.Calls);
    }

    [Fact]
    public async Task Does_not_fabricate_a_partial_response_when_the_upstream_ignores_range()
    {
        var harness = new Harness();
        harness.Context.Request.Headers.Range = "bytes=2-4";
        var result = await harness.PlayAsync();
        await result.ExecuteAsync(harness.Context);
        Assert.Equal(200, harness.Context.Response.StatusCode);
        Assert.Empty(harness.Context.Response.Headers.ContentRange.ToString());
        Assert.Equal("complete-audio", Encoding.UTF8.GetString(harness.Body.ToArray()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Rejects_inconsistent_or_unrequested_partial_audio(bool wrongRange)
    {
        var harness = new Harness();
        if (wrongRange) harness.Context.Request.Headers.Range = "bytes=2-4";
        harness.Handler.Send = (_, _) =>
        {
            var response = harness.AudioResponse(HttpStatusCode.PartialContent, "567");
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(5, 7, 10);
            return Task.FromResult(response);
        };
        AssertError(await harness.PlayAsync(), 502);
        Assert.True(harness.Content.Disposed);
    }

    [Fact]
    public async Task Preserves_range_rejection_without_exposing_the_upstream_error_body()
    {
        var harness = new Harness();
        harness.Context.Request.Headers.Range = "bytes=100-";
        harness.Handler.Send = (_, _) =>
        {
            var response = harness.AudioResponse(HttpStatusCode.RequestedRangeNotSatisfiable, "private upstream error");
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(10);
            return Task.FromResult(response);
        };
        var result = await harness.PlayAsync();
        Assert.Equal(416, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
        Assert.Equal("bytes */10", harness.Context.Response.Headers.ContentRange);
        Assert.Equal(0, harness.Body.Length);
        Assert.True(harness.Content.Disposed);
    }

    [Theory]
    [InlineData("text/html")]
    [InlineData("application/json")]
    public async Task Rejects_non_audio_responses(string mediaType)
    {
        var harness = new Harness();
        harness.Handler.Send = (_, _) =>
        {
            var response = harness.AudioResponse();
            response.Content.Headers.ContentType = new MediaTypeHeaderValue(mediaType);
            return Task.FromResult(response);
        };
        AssertError(await harness.PlayAsync(), 502);
        Assert.True(harness.Content.Disposed);
    }

    [Fact]
    public async Task Rejects_private_audio_addresses_before_creating_a_download_client()
    {
        var harness = new Harness();
        harness.Source.SingleDownloadInfo = FrameworkFixtures.Info("http://127.0.0.1/private.mp3", false, 320, "mp3");
        AssertError(await harness.PlayAsync(), 502);
        Assert.Equal(0, harness.Handler.Calls);
    }

    [Fact]
    public async Task Enforces_the_configured_audio_size_limit()
    {
        var harness = new Harness();
        harness.Options.Download.MaxFileSizeBytes = 3;
        AssertError(await harness.PlayAsync(), 502);
        Assert.True(harness.Content.Disposed);
    }

    [Theory]
    [InlineData(false, 409)]
    [InlineData(true, 503)]
    public async Task Rechecks_the_provider_switch_and_circuit_before_playback(bool openCircuit, int status)
    {
        var harness = new Harness(downloadEnabled: openCircuit);
        if (openCircuit) Assert.True(harness.Health.TrySetCircuitState("netease", ProviderCircuitState.Open, true));
        AssertError(await harness.PlayAsync(), status);
        Assert.Equal(0, harness.Handler.Calls);
    }

    [Fact]
    public async Task Reports_no_full_audio_without_creating_a_download_task()
    {
        var harness = new Harness();
        harness.Source.ResolveException = new SourceUnavailableException("private provider detail");
        AssertError(await harness.PlayAsync(), 404);
        Assert.Equal(0, harness.Handler.Calls);
    }

    [Fact]
    public async Task Does_not_expose_upstream_urls_or_credentials_on_failure()
    {
        var harness = new Harness();
        harness.Handler.Send = (_, _) => throw new HttpRequestException("https://secret.invalid/audio?cookie=private-secret");
        var error = AssertError(await harness.PlayAsync(), 502);
        Assert.DoesNotContain("secret", JsonSerializer.Serialize(error));
        Assert.DoesNotContain("https://", JsonSerializer.Serialize(error));
    }

    [Fact]
    public async Task Cancels_upstream_loading_when_the_caller_cancels()
    {
        var harness = new Harness();
        using var cancellation = new CancellationTokenSource();
        harness.Handler.Send = async (_, token) =>
        {
            cancellation.Cancel();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return harness.AudioResponse();
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => harness.PlayAsync(cancellation.Token));
    }

    [Fact]
    public async Task Returns_a_safe_timeout_response_instead_of_hanging()
    {
        var harness = new Harness();
        harness.Options.Download.TimeoutSeconds = 1;
        harness.Handler.Send = async (_, token) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return harness.AudioResponse();
        };
        AssertError(await harness.PlayAsync(), 504);
    }

    [Fact]
    public async Task Prefers_the_playback_contract_over_lazy_and_download_resolution()
    {
        var source = new PlaybackSource();
        var harness = new Harness(source: source);

        var result = await harness.PlayAsync();
        await result.ExecuteAsync(harness.Context);

        Assert.Equal("complete-audio", Encoding.UTF8.GetString(harness.Body.ToArray()));
        Assert.Equal(1, source.PlaybackCalls);
        Assert.Equal("123", source.LastPlaybackTrackId);
        Assert.True(source.PlaybackToken.CanBeCanceled);
        Assert.Equal(0, source.LazyCalls);
        Assert.Equal(0, source.DownloadCalls);
        Assert.Equal(1, harness.Handler.Calls);
    }

    [Fact]
    public async Task Does_not_use_download_fallback_when_the_playback_contract_reports_no_full_audio()
    {
        var source = new PlaybackSource
        {
            OnPlayback = (_, _) => Task.FromException<SourceDownloadInfo>(new SourceUnavailableException("private playback detail")),
        };
        var harness = new Harness(source: source);

        var error = AssertError(await harness.PlayAsync(), 404);

        Assert.DoesNotContain("private playback detail", JsonSerializer.Serialize(error));
        Assert.Equal(1, source.PlaybackCalls);
        Assert.Equal(0, source.LazyCalls);
        Assert.Equal(0, source.DownloadCalls);
        Assert.Equal(0, harness.Handler.Calls);
    }

    [Fact]
    public async Task Propagates_caller_cancellation_during_dedicated_playback_resolution()
    {
        using var cancellation = new CancellationTokenSource();
        var source = new PlaybackSource
        {
            OnPlayback = async (_, token) =>
            {
                Assert.True(token.CanBeCanceled);
                cancellation.Cancel();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                throw new InvalidOperationException("Playback resolution ignored caller cancellation.");
            },
        };
        var harness = new Harness(source: source);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => harness.PlayAsync(cancellation.Token));

        Assert.Equal(1, source.PlaybackCalls);
        Assert.Equal(0, source.LazyCalls);
        Assert.Equal(0, source.DownloadCalls);
        Assert.Equal(0, harness.Handler.Calls);
    }

    [Fact]
    public async Task Uses_lazy_download_fallback_and_stops_after_the_first_candidate_without_a_playback_contract()
    {
        var source = new LazyDownloadSource();
        var harness = new Harness(source: source);

        var result = await harness.PlayAsync();
        await result.ExecuteAsync(harness.Context);

        Assert.Equal("complete-audio", Encoding.UTF8.GetString(harness.Body.ToArray()));
        Assert.Equal(1, source.LazyCalls);
        Assert.Equal("123", source.LastLazyTrackId);
        Assert.Equal(new[] { AudioQualityLevel.High320K, AudioQualityLevel.Below320K }, source.LastQualityChain);
        Assert.Equal(0, source.DownloadCalls);
        Assert.Equal(1, harness.Handler.Calls);
    }

    [Fact]
    public async Task Uses_download_fallback_for_providers_without_playback_or_lazy_contracts()
    {
        var source = new DownloadOnlySource();
        var harness = new Harness(source: source);

        var result = await harness.PlayAsync();
        await result.ExecuteAsync(harness.Context);

        Assert.Equal("complete-audio", Encoding.UTF8.GetString(harness.Body.ToArray()));
        Assert.Equal(1, source.DownloadCalls);
        Assert.Equal("123", source.LastDownloadTrackId);
        Assert.Equal(1, harness.Handler.Calls);
    }

    private static ApiErrorResponse AssertError(IResult result, int expectedStatus)
    {
        Assert.Equal(expectedStatus, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
        var error = Assert.IsType<ApiErrorResponse>(Assert.IsAssignableFrom<IValueHttpResult>(result).Value);
        Assert.Equal(ErrorCodes.SourceUnavailable, error.Error.Code);
        Assert.Equal("source-playback-test", error.Error.TraceId);
        return error;
    }

    [Fact]
    public async Task Streams_verified_local_audio_with_range_without_requesting_the_upstream()
    {
        var path = Path.GetTempFileName();
        await File.WriteAllTextAsync(path, "0123456789");
        using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        try
        {
            var source = new PlaybackSource
            {
                OnPlayback = (_, _) => Task.FromResult(FrameworkFixtures.Info("", false, 128, "mp3") with
                {
                    VerifiedPlaybackFilePath = path,
                    ResolverId = "migu",
                }),
            };
            var harness = new Harness(source: source);
            harness.Context.RequestServices = services;
            harness.Context.Request.Method = HttpMethods.Get;
            harness.Context.Request.Headers.Range = "bytes=2-4";

            var result = await harness.PlayAsync();
            await result.ExecuteAsync(harness.Context);

            Assert.Equal(206, harness.Context.Response.StatusCode);
            Assert.Equal("234", Encoding.UTF8.GetString(harness.Body.ToArray()));
            Assert.Equal("bytes 2-4/10", harness.Context.Response.Headers.ContentRange);
            Assert.Equal("migu", harness.Context.Response.Headers["X-Audio-Source"]);
            Assert.Equal("128", harness.Context.Response.Headers["X-Audio-Bitrate-Kbps"]);
            Assert.Equal(0, harness.Handler.Calls);
        }
        finally { File.Delete(path); }
    }

    private sealed class Harness
    {
        public Harness(bool downloadEnabled = true, IMusicSourceProvider? source = null)
        {
            Options = FrameworkFixtures.Options(value => value.ProviderFramework.Providers["netease"] = new()
            {
                DownloadEnabled = downloadEnabled,
            });
            var actual = source ?? Source;
            IMusicProvider registered = actual switch
            {
                ISourcePlaybackProvider playback => new PlaybackBridge(actual, playback),
                ILazySourceDownloadProvider lazy => new LazyBridge(actual, lazy),
                _ => new DownloadBridge(actual),
            };
            var (registry, health, orchestrator) = FrameworkFixtures.Build(Options, registered);
            Health = health;
            Access = new ProviderAccessService(registry, orchestrator, health, NullLogger<ProviderAccessService>.Instance);
            Controller.ControllerContext = new ControllerContext { HttpContext = Context };
            Context.Response.Body = Body;
            Handler.Send = (_, _) => Task.FromResult(AudioResponse());
            Clients = new ClientFactory(Handler);
        }

        public SourceDownloadOptions Options { get; }
        public ProviderHealthTracker Health { get; }
        public ProviderAccessService Access { get; }
        public FakeLegacyProvider Source { get; } = new("netease")
        {
            SingleDownloadInfo = FrameworkFixtures.Info("https://audio.example.test/song.mp3", false, 320, "mp3"),
        };
        public SourcePlaybackController Controller { get; } = new();
        public DefaultHttpContext Context { get; } = new() { TraceIdentifier = "source-playback-test" };
        public MemoryStream Body { get; } = new();
        public RecordingHandler Handler { get; } = new();
        public ClientFactory Clients { get; }
        public TrackingContent Content { get; private set; } = new("unused");

        public Task<IResult> PlayAsync(CancellationToken token = default) =>
            Controller.Stream("netease", "123", Access, Clients, Microsoft.Extensions.Options.Options.Create(Options), token);

        public HttpResponseMessage AudioResponse(HttpStatusCode status = HttpStatusCode.OK, string body = "complete-audio")
        {
            Content = new TrackingContent(body);
            Content.Headers.ContentType = new MediaTypeHeaderValue("audio/mpeg");
            return new HttpResponseMessage(status) { Content = Content };
        }
    }

    private class DownloadBridge(IMusicSourceProvider source) : IMusicDownloadProvider
    {
        public string ProviderName => source.Provider;
        public bool IsConfigEnabled => source.IsEnabled;
        public string? ConfigDisabledReason => source.DisabledReason;
        public IReadOnlyList<ProviderCapabilityDescriptor> DeclaredCapabilities =>
            FrameworkFixtures.Capabilities((ProviderCapability.Resolve, ProviderStatus.Available));

        public async Task<DownloadResult> DownloadAsync(DownloadRequest request, CancellationToken cancellationToken = default) =>
            new()
            {
                Stage = DownloadStage.Resolved,
                ProviderName = ProviderName,
                ProviderTrackId = request.ProviderTrackId,
                Candidate = await source.ResolveDownloadAsync(request.ProviderTrackId, cancellationToken),
            };
    }

    private sealed class PlaybackBridge(IMusicSourceProvider source, ISourcePlaybackProvider playback)
        : DownloadBridge(source), ISourcePlaybackProvider
    {
        public Task<SourceDownloadInfo> ResolvePlaybackAsync(string trackId, CancellationToken cancellationToken) =>
            playback.ResolvePlaybackAsync(trackId, cancellationToken);
    }

    private sealed class LazyBridge(IMusicSourceProvider source, ILazySourceDownloadProvider lazy)
        : DownloadBridge(source), ILazySourceDownloadProvider
    {
        public IAsyncEnumerable<SourceDownloadInfo> ResolveDownloadCandidatesLazilyAsync(
            string providerTrackId, IReadOnlyList<AudioQualityLevel> qualityChain, CancellationToken cancellationToken) =>
            lazy.ResolveDownloadCandidatesLazilyAsync(providerTrackId, qualityChain, cancellationToken);

        public Task<SourceDownloadInfo?> RefreshDownloadAsync(
            string providerTrackId, SourceDownloadInfo previous, CancellationToken cancellationToken) =>
            lazy.RefreshDownloadAsync(providerTrackId, previous, cancellationToken);
    }

    private class DownloadOnlySource : IMusicSourceProvider
    {
        protected SourceDownloadInfo AudioInfo { get; } =
            FrameworkFixtures.Info("https://audio.example.test/song.mp3", false, 320, "mp3");
        public string Provider => "netease";
        public bool IsEnabled => true;
        public string? DisabledReason => null;
        public int DownloadCalls { get; private set; }
        public string? LastDownloadTrackId { get; private set; }

        public Task<SourceSearchResult[]> SearchAsync(string query, int limit, CancellationToken cancellationToken) =>
            Task.FromResult(Array.Empty<SourceSearchResult>());

        public Task<SourceSearchResult?> GetTrackAsync(string providerTrackId, CancellationToken cancellationToken) =>
            Task.FromResult<SourceSearchResult?>(null);

        public Task<SourceDownloadInfo> ResolveDownloadAsync(string providerTrackId, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            DownloadCalls++;
            LastDownloadTrackId = providerTrackId;
            return Task.FromResult(AudioInfo);
        }
    }

    private class LazyDownloadSource : DownloadOnlySource, ILazySourceDownloadProvider
    {
        public int LazyCalls { get; private set; }
        public string? LastLazyTrackId { get; private set; }
        public IReadOnlyList<AudioQualityLevel>? LastQualityChain { get; private set; }

        public async IAsyncEnumerable<SourceDownloadInfo> ResolveDownloadCandidatesLazilyAsync(
            string providerTrackId, IReadOnlyList<AudioQualityLevel> qualityChain,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            LazyCalls++;
            LastLazyTrackId = providerTrackId;
            LastQualityChain = qualityChain.ToArray();
            await Task.CompletedTask;
            yield return AudioInfo;
            throw new InvalidOperationException("Playback must stop after the first lazy candidate.");
        }

        public Task<SourceDownloadInfo?> RefreshDownloadAsync(
            string providerTrackId, SourceDownloadInfo previous, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Playback must not refresh a download.");
    }

    private sealed class PlaybackSource : LazyDownloadSource, ISourcePlaybackProvider
    {
        public int PlaybackCalls { get; private set; }
        public string? LastPlaybackTrackId { get; private set; }
        public CancellationToken PlaybackToken { get; private set; }
        public Func<string, CancellationToken, Task<SourceDownloadInfo>>? OnPlayback { get; init; }

        public Task<SourceDownloadInfo> ResolvePlaybackAsync(string trackId, CancellationToken cancellationToken)
        {
            PlaybackCalls++;
            LastPlaybackTrackId = trackId;
            PlaybackToken = cancellationToken;
            return OnPlayback?.Invoke(trackId, cancellationToken) ?? Task.FromResult(AudioInfo);
        }
    }

    private sealed class ClientFactory(RecordingHandler handler) : IHttpClientFactory
    {
        public string? Name { get; private set; }
        public HttpClient CreateClient(string name)
        {
            Name = name;
            return new HttpClient(handler, disposeHandler: false);
        }
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public new Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> Send { get; set; } = null!;
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Send(request, cancellationToken);
        }
    }

    private sealed class TrackingContent(string value) : ByteArrayContent(Encoding.UTF8.GetBytes(value))
    {
        public bool Disposed { get; private set; }
        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }
}
