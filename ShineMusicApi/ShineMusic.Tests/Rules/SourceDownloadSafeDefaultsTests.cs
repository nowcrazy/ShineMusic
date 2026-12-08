using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using ShineMusic.Api.Extensions;
using ShineMusic.Model.Options;
using ShineMusic.Service.SourceDownload;
using Xunit;

namespace ShineMusic.Tests.Rules;

/// <summary>下载框架默认关闭显式接入的音源，不携带凭据；旧平台配置不能恢复退役实现。</summary>
public sealed class SourceDownloadSafeDefaultsTests
{
    private static SourceDownloadOptions Defaults() => new();

    [Fact]
    public void Defaults_disable_enhanced_provider_and_keep_retired_configuration_absent()
    {
        var options = Defaults();
        Assert.Empty(options.ProviderFramework.Providers);
        Assert.True(options.ProviderFramework.Enabled);
        Assert.True(new SourceProviderPolicyOptions().DownloadEnabled);
        Assert.IsType<NeteaseEnhancedOptions>(options.NeteaseEnhanced);
        Assert.False(options.NeteaseEnhanced.Enabled);
        Assert.Equal("http://127.0.0.1:3001", options.NeteaseEnhanced.BaseUrl);
        Assert.True(string.IsNullOrEmpty(options.NeteaseEnhanced.Cookie));
        Assert.Equal(20, options.NeteaseEnhanced.TimeoutSeconds);
        foreach (var name in new[] { "Netease", "Migu", "Kuwo", "Kugou", "Qq", "Qishui", "Qianqian", "Audius", "Jamendo", "Bilibili", "Bodian" })
            Assert.Null(typeof(SourceDownloadOptions).GetProperty(name));
        Assert.Null(typeof(YtDlpSourceOptions).GetProperty("Enabled"));
        var endpoint = new HttpAudioUrlEndpointOptions();
        Assert.False(endpoint.Enabled);
        Assert.Null(endpoint.Url);
        Assert.Equal(AudioUrlEndpointTypes.HttpJson, endpoint.Type);
        Assert.Empty(endpoint.Headers);
        Assert.Empty(endpoint.DownloadHeaders);
    }

    [Fact]
    public void Service_assembly_only_bundles_the_explicit_enhanced_provider()
    {
        var provider = Assert.Single(typeof(IMusicSourceProvider).Assembly.GetTypes(), type =>
            !type.IsAbstract && !type.IsInterface && typeof(IMusicSourceProvider).IsAssignableFrom(type));
        Assert.Equal(typeof(NeteaseEnhancedSourceProvider), provider);
    }

    [Fact]
    public void Startup_validation_accepts_framework_defaults_when_config_section_is_missing()
    {
        using var provider = BuildOptionsProvider(new Dictionary<string, string?>());
        var options = provider.GetRequiredService<IOptions<SourceDownloadOptions>>().Value;

        Assert.Empty(options.ProviderFramework.Providers);
        Assert.True(options.ProviderFramework.Enabled);
        Assert.False(options.NeteaseEnhanced.Enabled);
        Assert.Equal(100, options.ScoreWeights.Total);
        Assert.True(options.Download.MaxFileSizeBytes > 0);
        Assert.False(string.IsNullOrWhiteSpace(options.YtDlp.ExecutablePath));
    }

    [Theory]
    [InlineData("SourceDownload:AutoPublishThreshold", "-1")]
    [InlineData("SourceDownload:AutoPublishThreshold", "101")]
    [InlineData("SourceDownload:ScoreWeights:Title", "26")]
    [InlineData("SourceDownload:ScoreWeights:Lyrics", "-1")]
    public void Startup_validation_rejects_invalid_framework_config_values(string key, string value)
    {
        using var provider = BuildOptionsProvider(new Dictionary<string, string?> { [key] = value });

        Assert.Throws<OptionsValidationException>(
            () => provider.GetRequiredService<IOptions<SourceDownloadOptions>>().Value);
    }

    [Theory]
    [InlineData("http://127.0.0.1:3001")]
    [InlineData("http://localhost:3001/api")]
    [InlineData("https://music-api.example/api")]
    public void Enhanced_startup_accepts_loopback_http_and_remote_https(string address)
    {
        using var provider = BuildOptionsProvider(new Dictionary<string, string?>
        {
            ["SourceDownload:NeteaseEnhanced:Enabled"] = "true",
            ["SourceDownload:NeteaseEnhanced:BaseUrl"] = address,
        });
        Assert.True(provider.GetRequiredService<IOptions<SourceDownloadOptions>>().Value.NeteaseEnhanced.Enabled);
    }

    [Theory]
    [InlineData("http://music-api.example")]
    [InlineData("https://user:secret@music-api.example")]
    [InlineData("http://127.0.0.1:3001/?cookie=secret")]
    [InlineData("http://127.0.0.1:3001/#fragment")]
    [InlineData("file:///tmp/api")]
    public void Enhanced_startup_rejects_unsafe_service_addresses(string address)
    {
        using var provider = BuildOptionsProvider(new Dictionary<string, string?>
        {
            ["SourceDownload:NeteaseEnhanced:Enabled"] = "true",
            ["SourceDownload:NeteaseEnhanced:BaseUrl"] = address,
        });
        Assert.Throws<OptionsValidationException>(
            () => provider.GetRequiredService<IOptions<SourceDownloadOptions>>().Value);
    }

    [Fact]
    public void Appsettings_and_code_defaults_agree_on_quality_policy_and_empty_provider_policies()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "ShineMusic.Api", "appsettings.json")))
            directory = directory.Parent;
        if (directory is null)
        {
            directory = new DirectoryInfo(Directory.GetCurrentDirectory());
            while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "ShineMusicApi", "ShineMusic.Api", "appsettings.json")))
                directory = directory.Parent;
            if (directory is not null) directory = new DirectoryInfo(Path.Combine(directory.FullName, "ShineMusicApi"));
        }
        Assert.NotNull(directory);
        var configuration = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(directory!.FullName, "ShineMusic.Api", "appsettings.json"))
            .Build();
        var configured = configuration.GetSection("SourceDownload").Get<SourceDownloadOptions>()!;
        var policy = configured.ProviderFramework.QualityPolicy;
        Assert.Equal("320K", policy.PreferredQuality);
        Assert.Equal("192K", policy.MinimumQuality);
        Assert.True(policy.AllowLossyFallback);
        Assert.False(policy.AllowPreview);
        Assert.True(policy.RequireFullTrack);
        Assert.Equal(Defaults().ProviderFramework.QualityPolicy.MinimumQuality, policy.MinimumQuality);
        Assert.Empty(configured.ProviderFramework.Providers);
        Assert.True(configured.NeteaseEnhanced.Enabled);
        Assert.Equal(Defaults().NeteaseEnhanced.BaseUrl, configured.NeteaseEnhanced.BaseUrl);
        Assert.True(string.IsNullOrEmpty(configured.NeteaseEnhanced.Cookie));
    }

    private static ServiceProvider BuildOptionsProvider(IDictionary<string, string?> overrides)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(overrides)
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddShineMusicOptions(configuration, new TestHostEnvironment());
        return services.BuildServiceProvider();
    }

    private sealed class TestHostEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Production";
        public string ApplicationName { get; set; } = "ShineMusic.Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
