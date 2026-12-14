// 职责：V2.0 Phase 1 的 Registry / 健康状态 / DI / 适配层测试。
// 全部离线：不连 DB / MQ / 网络，不依赖真实音源凭据。

using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using ShineMusic.Api.Extensions;
using ShineMusic.Model.Options;
using ShineMusic.Model.Ports;
using ShineMusic.Service;
using ShineMusic.Service.SourceDownload;
using ShineMusic.Service.SourceProviders.Abstractions;
using ShineMusic.Service.SourceProviders.Adapters;
using ShineMusic.Service.SourceProviders.Engine;
using Xunit;

namespace ShineMusic.Tests.SourceProviders;

public sealed class ProviderFrameworkTests
{
    private static IOptions<SourceDownloadOptions> Wrap(SourceDownloadOptions options) =>
        Microsoft.Extensions.Options.Options.Create(options);

    private static void AddOfflinePlaybackDependencies(IServiceCollection services)
    {
        services.AddSingleton<IMediaTranscoder, UnexpectedMediaTranscoder>();
        services.AddSingleton<IHostEnvironment>(new OfflineEnvironment());
        services.AddSingleton<IOptions<FfmpegOptions>>(Options.Create(new FfmpegOptions()));
        services.AddSingleton<FfmpegMediaService>();
    }

    private sealed class UnexpectedMediaTranscoder : IMediaTranscoder
    {
        public Task<MediaProbe> ProbeAsync(string sourcePath, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Provider registration tests must not probe audio.");

        public Task TranscodeToAacAsync(string sourcePath, string destinationPath, int bitrateKbps,
            CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Provider registration tests must not transcode audio.");
    }

    private sealed class OfflineEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Testing";
        public string ApplicationName { get; set; } = "ShineMusic.Tests";
        public string ContentRootPath { get; set; } = Path.GetTempPath();
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    // ─────────────────────── Registry：发现 / 能力索引 / 优先级 ───────────────────────

    [Fact]
    public void Registry_orders_providers_by_configured_priority()
    {
        var options = FrameworkFixtures.Options(configure =>
        {
            configure.ProviderFramework.Providers["alpha"] = new SourceProviderPolicyOptions { Priority = 10 };
            configure.ProviderFramework.Providers["beta"] = new SourceProviderPolicyOptions { Priority = 100 };
        });
        // 注册顺序刻意与优先级相反，证明排序来自配置而不是 DI 顺序。
        var (registry, _, _) = FrameworkFixtures.Build(
            options, new FakeV2Provider("alpha"), new FakeV2Provider("beta"));

        Assert.Equal(new[] { "beta", "alpha" }, registry.List().Select(item => item.ProviderName).ToArray());
    }

    [Fact]
    public void Priority_ties_follow_di_registration_order()
    {
        var (registry, _, _) = FrameworkFixtures.Build(
            FrameworkFixtures.Options(),
            new FakeV2Provider("alpha"), new FakeV2Provider("beta"));

        Assert.Equal(new[] { "alpha", "beta" }, registry.List().Select(item => item.ProviderName).ToArray());
        Assert.Equal(new[] { "alpha", "beta" },
            registry.Resolve<IMusicSearchProvider>(ProviderCapability.Search)
                .Select(item => item.ProviderName).ToArray());
    }

    [Fact]
    public void Resolve_excludes_providers_whose_capability_is_not_declared_dispatchable()
    {
        var downloadOnly = new FakeV2Provider("download-only",
            capabilities: FrameworkFixtures.Capabilities((ProviderCapability.Download320, ProviderStatus.Available)));
        var unknownSearch = new FakeV2Provider("unknown-search",
            capabilities: FrameworkFixtures.Capabilities((ProviderCapability.Search, ProviderStatus.Unknown)));
        var healthy = new FakeV2Provider("healthy");

        var (registry, _, _) = FrameworkFixtures.Build(
            FrameworkFixtures.Options(), downloadOnly, unknownSearch, healthy);

        var resolved = registry.Resolve<IMusicSearchProvider>(ProviderCapability.Search);
        Assert.Single(resolved);
        Assert.Equal("healthy", resolved[0].ProviderName);
    }

    [Fact]
    public void Unknown_health_check_capability_is_never_dispatched()
    {
        var provider = new FakeV2Provider("p", capabilities: FrameworkFixtures.Capabilities(
            (ProviderCapability.Search, ProviderStatus.Available),
            (ProviderCapability.HealthCheck, ProviderStatus.Unknown)));
        var (registry, _, _) = FrameworkFixtures.Build(FrameworkFixtures.Options(), provider);

        Assert.Single(registry.Resolve<IMusicSearchProvider>(ProviderCapability.Search));
        Assert.Empty(registry.Resolve<IMusicSearchProvider>(ProviderCapability.HealthCheck));
    }

    [Fact]
    public void SearchEnabled_and_DownloadEnabled_gates_are_independent()
    {
        var options = FrameworkFixtures.Options(configure =>
            configure.ProviderFramework.Providers["split"] = new SourceProviderPolicyOptions
            {
                SearchEnabled = false,
                DownloadEnabled = true,
            });
        var (registry, _, _) = FrameworkFixtures.Build(options, new FakeV2Provider("split"));

        Assert.Empty(registry.Resolve<IMusicSearchProvider>(ProviderCapability.Search));
        Assert.Single(registry.Resolve<IMusicDownloadProvider>(ProviderCapability.Download320));
    }

    [Fact]
    public void Config_disabled_provider_never_reappears_after_health_success()
    {
        var health = new ProviderHealthTracker();
        health.RecordSuccess("off", TimeSpan.FromMilliseconds(10));
        Assert.True(health.TrySetCircuitState("off", ProviderCircuitState.Closed, true));

        var options = FrameworkFixtures.Options(configure =>
            configure.ProviderFramework.Providers["off"] = new SourceProviderPolicyOptions { Enabled = false });
        var registry = new ProviderRegistry([new FakeV2Provider("off")], Wrap(options), health);

        Assert.Empty(registry.Resolve<IMusicSearchProvider>(ProviderCapability.Search));
        Assert.Null(registry.Find("off"));

        var snapshot = registry.Health("off");
        Assert.NotNull(snapshot);
        Assert.False(snapshot.IsEnabled);
        Assert.Equal(ProviderStatus.Unavailable, snapshot.Status);
        Assert.Equal(ProviderCircuitState.ConfigDisabled, snapshot.CircuitState);
        Assert.False(health.TrySetCircuitState("off", ProviderCircuitState.Closed, false));
        health.RecordSuccess("off", TimeSpan.Zero, configEnabled: false);
        Assert.Equal(ProviderCircuitState.ConfigDisabled, health.Snapshot("off", false).CircuitState);
    }

    [Fact]
    public void Open_circuit_blocks_dispatch_but_keeps_descriptor_visible()
    {
        var health = new ProviderHealthTracker();
        Assert.True(health.TrySetCircuitState("p", ProviderCircuitState.Open, true));
        var registry = new ProviderRegistry([new FakeV2Provider("p")], Wrap(FrameworkFixtures.Options()), health);

        Assert.Single(registry.List());
        Assert.Empty(registry.Resolve<IMusicSearchProvider>(ProviderCapability.Search));
        Assert.Equal(ProviderStatus.Unavailable, registry.Health("p")!.Status);
    }

    // ─────────────────────── 运行时健康：与配置维度分离 ───────────────────────

    [Fact]
    public void Health_tracker_accumulates_success_rate_latency_and_consecutive_failures()
    {
        var tracker = new ProviderHealthTracker();
        Assert.Equal(ProviderStatus.Unknown, tracker.Snapshot("p", true).Status);

        tracker.RecordSuccess("p", TimeSpan.FromMilliseconds(100));
        tracker.RecordSuccess("p", TimeSpan.FromMilliseconds(300));
        tracker.RecordFailure("p", "boom", TimeSpan.FromMilliseconds(200));

        var snapshot = tracker.Snapshot("p", true);
        Assert.Equal(3, snapshot.TotalCalls);
        Assert.Equal(1, snapshot.TotalFailures);
        Assert.Equal(1, snapshot.ConsecutiveFailures);
        Assert.Equal(2d / 3, snapshot.SuccessRate, 3);
        Assert.Equal(200, snapshot.AverageLatency.TotalMilliseconds);
        Assert.Equal(ProviderStatus.Degraded, snapshot.Status);
        Assert.Equal("boom", snapshot.LastErrorCode);
        Assert.NotNull(snapshot.LastCheckTime);

        tracker.RecordSuccess("p", TimeSpan.Zero);
        Assert.Equal(0, tracker.Snapshot("p", true).ConsecutiveFailures);
        tracker.Reset("p");
        Assert.Equal(ProviderStatus.Unknown, tracker.Snapshot("p", true).Status);
    }

    // ─────────────────────── DI：新增音源只改一处 ───────────────────────

    [Fact]
    public void AddMusicProvider_preserves_registration_order_and_shares_singleton()
    {
        var services = new ServiceCollection();
        services.AddMusicProvider<FakeDiProviderA>();
        services.AddMusicProvider<FakeDiProviderB>();
        using var serviceProvider = services.BuildServiceProvider();

        var providers = serviceProvider.GetServices<IMusicProvider>().ToArray();
        Assert.Equal(new[] { "a", "b" }, providers.Select(item => item.ProviderName).ToArray());
        Assert.Same(serviceProvider.GetRequiredService<FakeDiProviderA>(), providers[0]);
        Assert.Same(serviceProvider.GetRequiredService<FakeDiProviderB>(), providers[1]);
    }

    [Fact]
    public void Api_module_registers_three_disabled_single_role_providers_and_shares_singletons()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Wrap(FrameworkFixtures.Options()));
        AddOfflinePlaybackDependencies(services);
        services.AddShineMusicProviderFrameworkModule();
        using var serviceProvider = services.BuildServiceProvider();

        var source = Assert.IsType<NeteaseEnhancedSourceProvider>(Assert.Single(serviceProvider.GetServices<IMusicSourceProvider>()));
        Assert.Same(serviceProvider.GetRequiredService<NeteaseEnhancedSourceProvider>(), source);
        Assert.Equal("netease", source.Provider);
        Assert.False(source.IsEnabled);
        Assert.False(serviceProvider.GetRequiredService<IOptions<SourceDownloadOptions>>().Value.NeteaseEnhanced.Enabled);
        var providers = serviceProvider.GetServices<IMusicProvider>().ToArray();
        Assert.Equal(3, providers.Length);
        var adapter = Assert.IsType<NeteaseEnhancedProviderAdapter>(providers[0]);
        Assert.IsType<NeteaseSearchProvider>(providers[1]);
        Assert.IsType<NeteaseMetadataProvider>(providers[2]);
        Assert.Same(serviceProvider.GetRequiredService<NeteaseEnhancedProviderAdapter>(), adapter);
        Assert.Equal("netease", adapter.ProviderName);
        Assert.False(adapter.IsConfigEnabled);
        Assert.False(((IMusicProvider)adapter).UsesVerifiedCapabilities);
        Assert.False(string.IsNullOrWhiteSpace(adapter.ConfigDisabledReason));
        Assert.All(providers, provider =>
        {
            Assert.Equal("netease", provider.TrackIdNamespace);
            Assert.Equal("netease", provider.PolicyName);
            Assert.Equal(1, new[] { typeof(IMusicSearchProvider), typeof(IMusicMetadataProvider), typeof(IMusicDownloadProvider) }
                .Count(capability => capability.IsInstanceOfType(provider)));
        });
        var registry = serviceProvider.GetRequiredService<ProviderRegistry>();
        Assert.Equal(3, registry.List().Count);
        var descriptor = Assert.Single(registry.List(), item => item.ProviderName == "netease");
        Assert.Equal("netease", descriptor.ProviderName);
        Assert.False(descriptor.ConfigEnabled);
        Assert.Null(registry.Find("netease"));
        Assert.Empty(registry.Resolve<IMusicSearchProvider>(ProviderCapability.Search));
        Assert.Empty(registry.Resolve<IMusicMetadataProvider>(ProviderCapability.Metadata));
        Assert.Empty(registry.Resolve<IMusicDownloadProvider>(ProviderCapability.Resolve));
        Assert.NotNull(serviceProvider.GetRequiredService<ProviderOrchestrator>());
        Assert.Same(serviceProvider.GetRequiredService<ProviderHealthTracker>(),
            serviceProvider.GetRequiredService<ProviderHealthTracker>());
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public void Netease_roles_inherit_existing_platform_policy_independently(bool metadata, bool search, bool download)
    {
        var options = FrameworkFixtures.Options(value =>
        {
            value.NeteaseEnhanced.Enabled = true;
            value.NeteaseEnhanced.BaseUrl = "http://127.0.0.1:3001";
            value.ProviderFramework.Providers["netease"] = new()
            {
                MetadataEnabled = metadata, SearchEnabled = search, DownloadEnabled = download, Priority = 17
            };
        });
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Wrap(options));
        AddOfflinePlaybackDependencies(services);
        services.AddShineMusicProviderFrameworkModule();
        using var serviceProvider = services.BuildServiceProvider();
        var registry = serviceProvider.GetRequiredService<ProviderRegistry>();

        Assert.All(registry.List(), descriptor => Assert.Equal(17, descriptor.Priority));
        Assert.Equal(metadata ? 1 : 0, registry.Resolve<IMusicMetadataProvider>(ProviderCapability.Metadata).Count);
        Assert.Equal(search ? 1 : 0, registry.Resolve<IMusicSearchProvider>(ProviderCapability.Search).Count);
        Assert.Equal(download ? 1 : 0, registry.Resolve<IMusicDownloadProvider>(ProviderCapability.Resolve).Count);
    }

    [Fact]
    public void Explicit_role_policy_overrides_shared_platform_policy()
    {
        var options = FrameworkFixtures.Options(value =>
        {
            value.NeteaseEnhanced.Enabled = true;
            value.NeteaseEnhanced.BaseUrl = "http://127.0.0.1:3001";
            value.ProviderFramework.Providers["netease"] = new() { Enabled = false, Priority = 5 };
            value.ProviderFramework.Providers["netease-search"] = new() { Enabled = true, Priority = 23 };
        });
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Wrap(options));
        AddOfflinePlaybackDependencies(services);
        services.AddShineMusicProviderFrameworkModule();
        using var serviceProvider = services.BuildServiceProvider();
        var registry = serviceProvider.GetRequiredService<ProviderRegistry>();

        Assert.Equal("netease-search", Assert.Single(registry.Resolve<IMusicSearchProvider>(ProviderCapability.Search)).ProviderName);
        Assert.Equal(23, Assert.Single(registry.List(), descriptor => descriptor.ProviderName == "netease-search").Priority);
        Assert.Empty(registry.Resolve<IMusicMetadataProvider>(ProviderCapability.Metadata));
        Assert.Empty(registry.Resolve<IMusicDownloadProvider>(ProviderCapability.Resolve));
    }

    // ─────────────────────── 适配层：委托老实现、不制造第二条身份链 ───────────────────────

    [Fact]
    public async Task Generic_adapter_maps_search_result_and_reuses_single_track_identity()
    {
        var legacy = new FakeLegacyProvider("fake");
        var options = FrameworkFixtures.Options(configure =>
            configure.ProviderFramework.Search.MaxResultsPerProvider = 7);
        var adapter = new FakeSourceProviderAdapter(legacy, Wrap(options));

        var results = await adapter.SearchAsync("周杰伦 晴天");
        var track = Assert.Single(results);

        Assert.Equal("fake", track.ProviderName);
        Assert.Equal("track-1", track.ProviderTrackId);
        Assert.Equal("晴天", track.Identity.Title);
        Assert.Equal(new[] { "周杰伦" }, track.Identity.Artists.ToArray());
        Assert.Equal(269000, track.Identity.DurationMs);
        Assert.Equal("叶惠美", track.Identity.AlbumTitle);
        Assert.Equal("https://example.test/song", track.SourcePageUrl);
        Assert.Equal(AudioQualityLevel.High320K, track.DeclaredQualityLevel());
        Assert.Equal(7, legacy.LastSearchLimit);
        Assert.Equal(1, legacy.SearchCallCount);
    }

    [Fact]
    public void Generic_adapter_reports_config_disabled_state_from_source_provider()
    {
        var legacy = new FakeLegacyProvider("fake", enabled: false);
        var adapter = new FakeSourceProviderAdapter(legacy, Wrap(FrameworkFixtures.Options()));

        Assert.False(adapter.IsConfigEnabled);
        Assert.NotNull(adapter.ConfigDisabledReason);
        Assert.False(adapter.UsesVerifiedCapabilities);
    }

    [Fact]
    public async Task Generic_adapter_maps_metadata_without_assuming_static_platform_evidence()
    {
        var legacy = new FakeLegacyProvider("custom") { DetailResult = FrameworkFixtures.Result("custom") };
        var adapter = new FakeSourceProviderAdapter(legacy, Wrap(FrameworkFixtures.Options()));

        var track = await adapter.GetTrackAsync("track-1");

        Assert.NotNull(track);
        Assert.Equal("custom", track.ProviderName);
        Assert.Equal("track-1", track.ProviderTrackId);
        Assert.Equal(2003, track.ReleaseYear);
        Assert.False(adapter.UsesVerifiedCapabilities);
    }

    [Fact]
    public void Metadata_catalog_has_no_bundled_platform_evidence()
    {
        Assert.Empty(ProviderMetadataCatalog.ProviderNames);
        Assert.Empty(ProviderMetadataCatalog.GetFields("custom"));
        Assert.Empty(ProviderMetadataCatalog.GetFields("netease"));
    }

    [Fact]
    public void New_provider_layer_defines_no_shadow_identity_matcher()
    {
        // 与 SingleDecisionPointTests 同口径：V2 适配层不得重新定义 TitleMatches/ArtistsMatch/NormalizeTitle。
        var guarded = new[] { "TitleMatches", "ArtistsMatch", "NormalizeTitle" };
        var offenders = typeof(LegacySourceProviderAdapter).Assembly.GetTypes()
            .Where(type => type.Namespace?.StartsWith("ShineMusic.Service.SourceProviders", StringComparison.Ordinal) == true)
            .SelectMany(type => type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic
                                                | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            .Where(method => guarded.Contains(method.Name, StringComparer.Ordinal))
            .Select(method => $"{method.DeclaringType!.Name}.{method.Name}")
            .ToArray();

        Assert.Empty(offenders);
    }
}
