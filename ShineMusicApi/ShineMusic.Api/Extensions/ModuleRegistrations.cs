// 职责：按业务模块分组的 DI 注册。
// 原先 621 行的 ServiceCollectionExtensions 把六个模块的注册混在一个方法里；
// 这里按「纵向模块」拆开，ServiceCollectionExtensions 只保留总装入口。
// 注意：IEnumerable<T> 的解析顺序即注册顺序（歌词源兜底链、音源 provider 顺序、歌单解析器顺序），
// 因此同一接口的多个实现必须留在同一个模块方法内，不得跨模块拆分。

using System.Net.Http.Headers;
using System.Text;
using Microsoft.Extensions.Options;
using ShineMusic.Model.Options;
using ShineMusic.Model.Ports;
using ShineMusic.Repository.Data;
using ShineMusic.Repository.Persistence;
using ShineMusic.Repository.Storage;
using ShineMusic.Service;
using ShineMusic.Service.Application;
using ShineMusic.Service.Lyrics;
using ShineMusic.Service.Media;
using ShineMusic.Service.PlaylistImport;
using ShineMusic.Service.SourceDownload;
using ShineMusic.Service.SourceProviders.Adapters;
using ShineMusic.Service.SourceProviders.Engine;

namespace ShineMusic.Api.Extensions;

/// <summary>按业务能力分组的服务注册。</summary>
public static class ModuleRegistrations
{
    /// <summary>基础设施端口与媒体处理实现：换存储/换转码器只改这一处。</summary>
    public static IServiceCollection AddShineMusicInfrastructurePorts(this IServiceCollection services)
    {
        // 存储路径定位、转码/元数据服务。
        services.AddSingleton<LibraryStoragePaths>();
        services.AddSingleton<QuarantineStoragePaths>();
        services.AddSingleton<FfmpegMediaService>();
        services.AddSingleton<IArtworkRenditionEncoder, FfmpegArtworkRenditionEncoder>();
        services.AddSingleton<ArtworkRenditionService>();
        services.AddSingleton<AudioMetadataParser>();
        services.AddOptions<MetadataLookupOptions>().BindConfiguration(MetadataLookupOptions.SectionName);
        services.AddHttpClient(ArtworkFetcher.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
        services.AddSingleton<ArtworkFetcher>();
        services.AddScoped<CatalogMetadataMaintenanceService>();
        services.AddSingleton<ImportMetadataEnricher>();
        services.AddSingleton<ProviderMetadataEnricher>();
        // 领域端口 → 基础设施实现：用例层只依赖 Model.Ports 中的接口。
        services.AddSingleton<IAudioStorage, LocalAudioStorage>();
        services.AddSingleton<IMediaTranscoder, MediaTranscoderAdapter>();
        services.AddScoped<ITrackPlaybackStore, SqlSugarTrackPlaybackStore>();
        services.AddScoped<IArtworkVisibilityStore, SqlSugarArtworkVisibilityStore>();
        services.AddScoped<IPlaylistStore, SqlSugarPlaylistStore>();
        services.AddScoped<IPlaylistShareStore, SqlSugarPlaylistShareStore>();
        services.AddScoped<IUserCollectionStore, SqlSugarUserCollectionStore>();
        // Application 层用例：接口层通过它们表达用例，不再直接注入 ISqlSugarClient。
        services.AddScoped<ArtworkReadUseCase>();
        services.AddScoped<RecommendationStrategyUseCase>();
        services.AddScoped<AdminPlaylistManagementService>();
        services.AddScoped<AdminCatalogMappingService>();
        services.AddScoped<UserCollectionService>();
        services.AddScoped<PlaylistShareService>();
        services.AddScoped<ImportStagingService>();
        services.AddScoped<ImportPublishService>();
        services.AddScoped<ImportScoringService>();
        services.AddSingleton<TemporaryPlaybackService>();
        services.AddSingleton<ITemporaryPlaybackService>(provider => provider.GetRequiredService<TemporaryPlaybackService>());
        return services;
    }

    /// <summary>Metadata 模块：歌词聚合、外部歌单解析与导入。</summary>
    public static IServiceCollection AddShineMusicMetadataModule(this IServiceCollection services)
    {
        // 歌词解析器与外部源提供者链。
        services.AddHttpClient(LyricsResolver.HttpClientName, client => client.Timeout = TimeSpan.FromSeconds(30));
        services.AddSingleton<IExternalLyricsProvider, NeteaseLyricsProvider>();
        services.AddSingleton<IExternalLyricsProvider, LrclibLyricsProvider>();
        services.AddSingleton<IExternalLyricsProvider, KuGouLyricsProvider>();
        services.AddSingleton<IExternalLyricsProvider, MiguLyricsProvider>();
        services.AddSingleton<ILyricsResolver, LyricsResolver>();

        // ===== 外部歌单解析导入 =====
        // 歌单元数据解析独立于已移除的音乐下载来源；不加载旧平台 Cookie。
        services.AddHttpClient(NeteasePlaylistParser.HttpClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(120);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0 Safari/537.36");
            client.DefaultRequestHeaders.Referrer = new Uri("https://music.163.com/");
        });
        services.AddHttpClient(NeteasePlaylistParser.ShareHttpClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(20);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0");
        }).ConfigurePrimaryHttpMessageHandler(() => PublicAudioHttpTransport.CreateHandler());
        services.AddHttpClient(PlaylistShareLink.HttpClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(20);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/126.0 Safari/537.36");
        }).ConfigurePrimaryHttpMessageHandler(() => PublicAudioHttpTransport.CreateHandler());
        services.AddHttpClient(QQMusicPlaylistParser.HttpClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(20);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0 Safari/537.36");
            client.DefaultRequestHeaders.Referrer = new Uri("https://y.qq.com/");
        });
        // 汽水分享页与短链元数据解析。
        services.AddHttpClient(QishuiPlaylistParser.HttpClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(120);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0 Safari/537.36");
            client.DefaultRequestHeaders.Referrer = new Uri("https://music.douyin.com/qishui/");
        });
        services.AddHttpClient("kuwo", client => client.Timeout = TimeSpan.FromSeconds(30));
        services.AddHttpClient("kugou", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (iPhone; CPU iPhone OS 15_0 like Mac OS X) AppleWebKit/605.1.15 Version/15.0 Mobile/15E148 Safari/604.1");
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AutomaticDecompression = System.Net.DecompressionMethods.None,
        });
        services.AddSingleton<YtDlpBridge>();
        services.AddSingleton<IPlaylistParser, NeteasePlaylistParser>();
        services.AddSingleton<IPlaylistParser, QQMusicPlaylistParser>();
        services.AddSingleton<IPlaylistParser, KuwoPlaylistParser>();
        services.AddSingleton<IPlaylistParser, KugouPlaylistParser>();
        services.AddSingleton<IPlaylistParser, QishuiPlaylistParser>();
        services.AddSingleton<IPlaylistParser, YtDlpPlaylistParser>();
        // 解析结果缓存（单例）：预览与导入复用同一次平台抓取，避免导入时二次解析大歌单。
        services.AddSingleton<PlaylistParseCache>();
        services.AddSingleton<ShineMusic.Service.Charts.ExternalChartService>();
        services.AddScoped<PlaylistImportService>();
        return services;
    }

    /// <summary>通用下载、校验与导入框架，以及显式新增的源码服务来源。</summary>
    public static IServiceCollection AddShineMusicMediaModule(this IServiceCollection services)
    {
        services.AddScoped<StorageGovernanceService>();
        // 音频传输客户端不携带平台凭据；平台 API 使用独立客户端。
        services.AddHttpClient(PublicAudioHttpTransport.DownloadHttpClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(120);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("ShineMusic/1.0");
        }).ConfigurePrimaryHttpMessageHandler(() => PublicAudioHttpTransport.CreateHandler(allowAutoRedirect: true));
        services.AddScoped<SourceDownloadService>();
        services.AddScoped<SourceDownloadFallbackService>();
        services.AddScoped<SourceDownloadRecoveryService>();
        services.AddShineMusicProviderFrameworkModule();
        return services;
    }

    /// <summary>注册通用音源框架与 api-enhanced 源码服务适配器。</summary>
    public static IServiceCollection AddShineMusicProviderFrameworkModule(this IServiceCollection services)
    {
        services.AddShineMusicProviderFrameworkCore();
        services.AddHttpClient(NeteaseEnhancedSourceProvider.HttpClientName, client =>
        {
            client.Timeout = Timeout.InfiniteTimeSpan;
            client.DefaultRequestHeaders.UserAgent.ParseAdd("ShineMusic/1.0");
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
        });
        services.AddSingleton<INeteaseCredentialStore, NeteaseEnhancedCredentialStore>();
        services.AddSingleton<NeteaseEnhancedApiClient>();
        services.AddSingleton<NeteaseEnhancedAccountService>();
        services.AddHttpClient(PlaybackFallbackService.HttpClientName, client =>
        {
            client.Timeout = Timeout.InfiniteTimeSpan;
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AllowAutoRedirect = false, UseCookies = false, UseProxy = false,
        });
        services.AddSingleton(provider => new VerifiedPlaybackCache(
            provider.GetRequiredService<IHttpClientFactory>(), provider.GetRequiredService<IMediaTranscoder>(),
            provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<SourceDownloadOptions>>(),
            provider.GetRequiredService<IHostEnvironment>(), provider.GetRequiredService<FfmpegMediaService>()));
        services.AddSingleton<PlaybackFallbackService>();
        services.AddSingleton<NeteaseEnhancedSourceProvider>();
        services.AddSingleton<IMusicSourceProvider>(provider => provider.GetRequiredService<NeteaseEnhancedSourceProvider>());
        services.AddMusicProvider<NeteaseEnhancedProviderAdapter>();
        services.AddMusicProvider<NeteaseSearchProvider>();
        services.AddMusicProvider<NeteaseMetadataProvider>();
        return services;
    }

    /// <summary>Library 模块：曲库查询编排、推荐策略与推荐服务。</summary>
    public static IServiceCollection AddShineMusicLibraryModule(this IServiceCollection services)
    {
        services.AddScoped<UserLibraryWorkflowService>();
        services.AddScoped<RecommendationStrategyService>();
        services.AddScoped<RecommendationService>();
        return services;
    }

    /// <summary>Identity 模块：用户、令牌与邀请邮件。</summary>
    public static IServiceCollection AddShineMusicIdentityModule(this IServiceCollection services)
    {
        // ===== 用户/鉴权服务 =====
        // ===== 用户/鉴权服务 =====
        services.AddScoped<UserService>();
        services.AddSingleton<TokenService>();
        services.AddTransient<IInvitationEmailSender, InvitationEmailSender>();
        return services;
    }

    /// <summary>Admin 模块：消息队列监控等运维能力。</summary>
    public static IServiceCollection AddShineMusicAdminModule(this IServiceCollection services)
    {
        services.AddScoped<MessageQueueStatusService>();
        // RabbitMQ Management HTTP API 客户端（管理后台队列监控）：BaseAddress + Basic 认证随 RabbitMQ 配置走。
        // RabbitMQ Management HTTP API 客户端（管理后台队列监控）：BaseAddress + Basic 认证随 RabbitMQ 配置走。
        services.AddHttpClient(MessageQueueStatusService.HttpClientName, (serviceProvider, client) =>
        {
            var rabbit = serviceProvider.GetRequiredService<IOptions<RabbitOptions>>().Value;
            client.BaseAddress = new Uri($"http://{rabbit.HostName}:{rabbit.ManagementPort}/");
            client.Timeout = TimeSpan.FromSeconds(5);
            var credential = Convert.ToBase64String(
                Encoding.UTF8.GetBytes($"{rabbit.UserName}:{rabbit.Password}"));
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credential);
        });
        return services;
    }
}
