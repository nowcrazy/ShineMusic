// 职责：经真实元数据控制器与 ProviderAccessService，区分曲目不存在、音源故障、超时和调用者取消。

using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using ShineMusic.Api.Controllers;
using ShineMusic.Model.Contracts;
using ShineMusic.Service.SourceDownload;
using ShineMusic.Service.SourceProviders.Abstractions;
using ShineMusic.Service.SourceProviders.Engine;
using Xunit;

namespace ShineMusic.Tests.SourceProviders;

public sealed class SourceProviderMetadataFailureTests
{
    private const string TrackId = "track-1";
    private const string TraceId = "metadata-failure-regression";

    [Theory]
    [InlineData("netease")]
    [InlineData("migu")]
    public async Task GetMetadata_returns_200_with_the_provider_metadata(string providerName)
    {
        var provider = new MetadataProvider(providerName, (trackId, _) =>
        {
            Assert.Equal(TrackId, trackId);
            return Task.FromResult<MusicTrack?>(FrameworkFixtures.Track(providerName));
        });
        var harness = new MetadataHarness(provider);

        var result = await harness.GetMetadataAsync();

        Assert.Equal(1, provider.CallCount);
        Assert.Equal(StatusCodes.Status200OK, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
        var response = Assert.IsType<SourceSearchItemDto>(Assert.IsAssignableFrom<IValueHttpResult>(result).Value);
        Assert.Equal(providerName, response.Provider);
        Assert.Equal(TrackId, response.ProviderTrackId);
        Assert.Equal("晴天", response.Title);
        Assert.Equal(["周杰伦"], response.Artists);
        Assert.Equal("叶惠美", response.AlbumTitle);
        Assert.Equal(269000, response.DurationMs);
        Assert.Equal("https://example.test/song", response.SourcePageUrl);
        Assert.Equal(SourceQualities.High, response.Quality);
        Assert.False(response.IsLosslessAvailable);
    }

    [Theory]
    [InlineData("netease")]
    [InlineData("migu")]
    public async Task Legacy_nullable_metadata_lookup_still_returns_null_when_the_provider_fails(string providerName)
    {
        var provider = new MetadataProvider(providerName,
            (_, _) => Task.FromException<MusicTrack?>(new HttpRequestException("Upstream metadata failed.")));
        var harness = new MetadataHarness(provider);

        var result = await harness.GetLegacyMetadataAsync();

        Assert.Null(result);
        Assert.Equal(1, provider.CallCount);
    }

    [Theory]
    [InlineData("netease")]
    [InlineData("migu")]
    public async Task GetMetadata_returns_404_when_provider_successfully_reports_no_track(string providerName)
    {
        var provider = new MetadataProvider(providerName, (_, _) => Task.FromResult<MusicTrack?>(null));
        var harness = new MetadataHarness(provider);

        var result = await harness.GetMetadataAsync();

        Assert.Equal(1, provider.CallCount);
        AssertError(result, StatusCodes.Status404NotFound, ErrorCodes.ResourceNotFound);
    }

    [Theory]
    [InlineData("netease")]
    [InlineData("migu")]
    public async Task GetMetadata_returns_503_without_calling_configured_provider_when_circuit_is_open(string providerName)
    {
        var provider = new MetadataProvider(providerName,
            (_, _) => Task.FromResult<MusicTrack?>(FrameworkFixtures.Track(providerName)));
        var harness = new MetadataHarness(provider);
        Assert.True(harness.Health.TrySetCircuitState(providerName, ProviderCircuitState.Open, configEnabled: true));
        Assert.True(harness.Registry.IsConfigured(providerName, ProviderCapability.Metadata));

        var result = await harness.GetMetadataAsync();

        Assert.Equal(0, provider.CallCount);
        AssertError(result, StatusCodes.Status503ServiceUnavailable, ErrorCodes.SourceUnavailable);
    }

    [Theory]
    [InlineData("netease")]
    [InlineData("migu")]
    public async Task GetMetadata_returns_502_without_exposing_upstream_exception_details(string providerName)
    {
        var exception = new HttpRequestException(
            "GET https://provider-user:provider-password@sensitive-upstream.invalid/track?token=metadata-secret-token; " +
            "Authorization: Bearer metadata-bearer-token; cache=C:\\private\\private-cookie.txt",
            new InvalidOperationException("inner-secret-marker"));
        var provider = new MetadataProvider(providerName, (_, _) => Task.FromException<MusicTrack?>(exception));
        var harness = new MetadataHarness(provider);

        var result = await harness.GetMetadataAsync();

        Assert.Equal(1, provider.CallCount);
        var response = AssertError(result, StatusCodes.Status502BadGateway, ErrorCodes.SourceUnavailable);
        var payload = JsonSerializer.Serialize(response);
        foreach (var sensitiveDetail in new[]
                 {
                     "provider-user", "provider-password", "sensitive-upstream.invalid", "metadata-secret-token",
                     "metadata-bearer-token", "private-cookie.txt", "inner-secret-marker",
                     nameof(HttpRequestException), nameof(InvalidOperationException),
                 })
        {
            Assert.DoesNotContain(sensitiveDetail, payload);
        }
    }

    [Theory]
    [InlineData("netease")]
    [InlineData("migu")]
    public async Task GetMetadata_returns_504_when_configured_provider_timeout_expires(string providerName)
    {
        var provider = new MetadataProvider(providerName, async (_, token) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return FrameworkFixtures.Track(providerName);
        });
        // FrameworkFixtures.Options 使用现有单源配置将真实调度预算设为 1 秒。
        var harness = new MetadataHarness(provider);

        var result = await harness.GetMetadataAsync();

        Assert.Equal(1, provider.CallCount);
        AssertError(result, StatusCodes.Status504GatewayTimeout, ErrorCodes.SourceUnavailable);
    }

    [Theory]
    [InlineData("netease", true)]
    [InlineData("netease", false)]
    [InlineData("migu", true)]
    [InlineData("migu", false)]
    public async Task GetMetadata_propagates_caller_cancellation(string providerName, bool cancelBeforeCall)
    {
        using var caller = new CancellationTokenSource();
        var provider = new MetadataProvider(providerName, (_, token) =>
        {
            caller.Cancel();
            return Task.FromCanceled<MusicTrack?>(token);
        });
        var harness = new MetadataHarness(provider);
        if (cancelBeforeCall)
            caller.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => harness.GetMetadataAsync(caller.Token));

        Assert.Equal(cancelBeforeCall ? 0 : 1, provider.CallCount);
    }

    [Theory]
    [InlineData("netease")]
    [InlineData("migu")]
    public async Task GetMetadata_keeps_409_without_calling_provider_when_metadata_is_disabled(string providerName)
    {
        var provider = new MetadataProvider(providerName,
            (_, _) => Task.FromResult<MusicTrack?>(FrameworkFixtures.Track(providerName)));
        var harness = new MetadataHarness(provider, metadataEnabled: false);

        var result = await harness.GetMetadataAsync();

        Assert.Equal(0, provider.CallCount);
        AssertError(result, StatusCodes.Status409Conflict, ErrorCodes.SourceUnavailable);
    }

    private static ApiErrorResponse AssertError(IResult result, int statusCode, string errorCode)
    {
        Assert.Equal(statusCode, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
        var response = Assert.IsType<ApiErrorResponse>(Assert.IsAssignableFrom<IValueHttpResult>(result).Value);
        Assert.Equal(errorCode, response.Error.Code);
        Assert.False(string.IsNullOrWhiteSpace(response.Error.Message));
        Assert.Equal(TraceId, response.Error.TraceId);
        return response;
    }

    private sealed class MetadataHarness
    {
        private readonly MetadataProvider _provider;
        private readonly ProviderAccessService _access;
        private readonly SourceProvidersController _controller = new()
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { TraceIdentifier = TraceId },
            },
        };

        public MetadataHarness(MetadataProvider provider, bool metadataEnabled = true)
        {
            _provider = provider;
            var options = FrameworkFixtures.Options(value => value.ProviderFramework.Providers[provider.ProviderName] = new()
            {
                MetadataEnabled = metadataEnabled,
            });
            var (registry, health, orchestrator) = FrameworkFixtures.Build(options, provider);
            Registry = registry;
            Health = health;
            _access = new ProviderAccessService(registry, orchestrator, health, [],
                NullLogger<ProviderAccessService>.Instance);
            Assert.Equal(metadataEnabled, registry.IsConfigured(provider.ProviderName, ProviderCapability.Metadata));
        }

        public ProviderRegistry Registry { get; }

        public ProviderHealthTracker Health { get; }

        // 保持调用现有控制器签名；测试不依赖后续 service 可能新增的结构化结果方法。
        public Task<IResult> GetMetadataAsync(CancellationToken cancellationToken = default) =>
            _controller.GetMetadata(_provider.ProviderName, TrackId, Registry, _access, cancellationToken);

        public Task<SourceSearchResult?> GetLegacyMetadataAsync(CancellationToken cancellationToken = default) =>
            _access.GetMetadataAsync(_provider.ProviderName, TrackId, cancellationToken);
    }

    private sealed class MetadataProvider(
        string providerName,
        Func<string, CancellationToken, Task<MusicTrack?>> lookup) : IMusicMetadataProvider
    {
        public string ProviderName => providerName;

        public bool IsConfigEnabled => true;

        public string? ConfigDisabledReason => null;

        public IReadOnlyList<ProviderCapabilityDescriptor> DeclaredCapabilities { get; } =
            FrameworkFixtures.Capabilities((ProviderCapability.Metadata, ProviderStatus.Available));

        public int CallCount { get; private set; }

        public Task<MusicTrack?> GetTrackAsync(string trackId, CancellationToken cancellationToken = default)
        {
            CallCount++;
            cancellationToken.ThrowIfCancellationRequested();
            return lookup(trackId, cancellationToken);
        }
    }
}
