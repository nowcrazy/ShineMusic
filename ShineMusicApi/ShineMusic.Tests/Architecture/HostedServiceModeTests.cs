// 职责：锁定 P5 的后台任务分组，防止 Web 与 Media Worker 同时消费同一条队列。

using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using ShineMusic.Api.Extensions;
using Xunit;

namespace ShineMusic.Tests.Architecture;

public class HostedServiceModeTests
{
    [Theory]
    [InlineData(null, HostedServiceMode.All)]
    [InlineData("all", HostedServiceMode.All)]
    [InlineData("media", HostedServiceMode.MediaOnly)]
    [InlineData("web", HostedServiceMode.NonMediaOnly)]
    [InlineData("none", HostedServiceMode.None)]
    [InlineData("  WeB  ", HostedServiceMode.NonMediaOnly)]
    public void Parses_valid_worker_modes_and_defaults_only_if_missing(string? value, HostedServiceMode expected)
    {
        Assert.Equal(expected, HostedServiceModeParser.Parse(value));
    }

    [Theory]
    [InlineData("unknown-value")]
    [InlineData("")]
    [InlineData("   ")]
    public void Invalid_modes_cannot_enable_consumers(string value)
    {
        var error = Assert.Throws<InvalidOperationException>(() => HostedServiceModeParser.Parse(value));
        Assert.Contains("Worker:Mode", error.Message);
    }

    [Theory]
    [InlineData("Production", null, HostedServiceMode.All)]
    [InlineData("Production", "", HostedServiceMode.NonMediaOnly)]
    [InlineData("Production", "   ", HostedServiceMode.MediaOnly)]
    [InlineData("Staging", null, HostedServiceMode.None)]
    public void Deployed_hosts_require_explicit_redis_configuration(
        string environment, string? connectionString, HostedServiceMode mode)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        config["Redis:ConnectionString"] = connectionString;
        var error = Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddShineMusicInfrastructure(config, environment, mode));
        Assert.Contains("Redis:ConnectionString", error.Message);
    }

    [Theory]
    [InlineData("Development", false)]
    [InlineData("Testing", false)]
    [InlineData("Production", true)]
    public void Local_hosts_and_one_off_commands_allow_memory_cache(string environment, bool maintenanceOnly)
    {
        var services = new ServiceCollection();
        services.AddShineMusicInfrastructure(new ConfigurationBuilder().Build(), environment, maintenanceOnly: maintenanceOnly);
        using var provider = services.BuildServiceProvider();
        Assert.IsType<MemoryDistributedCache>(provider.GetRequiredService<IDistributedCache>());
        Assert.Null(provider.GetService<StackExchange.Redis.IConnectionMultiplexer>());
    }

    [Theory]
    [InlineData("Development")]
    [InlineData("Production")]
    public void Configured_hosts_use_redis_without_requiring_a_live_network_for_registration(string environment)
    {
        var services = new ServiceCollection();
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        config["Redis:ConnectionString"] = "localhost:6379";
        services.AddShineMusicInfrastructure(config, environment);
        Assert.Contains(services, item => item.ServiceType == typeof(StackExchange.Redis.IConnectionMultiplexer));
        using var provider = services.BuildServiceProvider();
        Assert.IsNotType<MemoryDistributedCache>(provider.GetRequiredService<IDistributedCache>());
    }

    [Theory]
    [InlineData(HostedServiceMode.All, 12)]
    [InlineData(HostedServiceMode.MediaOnly, 7)]
    [InlineData(HostedServiceMode.NonMediaOnly, 5)]
    [InlineData(HostedServiceMode.None, 0)]
    public void Registers_only_the_requested_hosted_service_group(HostedServiceMode mode, int expected)
    {
        // 只做容器注册，不解析任何服务：不会连接 PostgreSQL / Redis / RabbitMQ。
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder().Build();
        services.AddShineMusicInfrastructure(configuration, "Testing", mode);
        var hosted = services
            .Where(descriptor => descriptor.ServiceType == typeof(IHostedService))
            .ToList();
        Assert.Equal(expected, hosted.Count);
    }

    [Fact]
    public void Media_and_web_groups_are_disjoint_and_cover_all_services()
    {
        static string[] Names(HostedServiceMode mode)
        {
            var services = new ServiceCollection();
            var configuration = new ConfigurationBuilder().Build();
            services.AddShineMusicInfrastructure(configuration, "Testing", mode);
            return services
                .Where(descriptor => descriptor.ServiceType == typeof(IHostedService))
                .Select(descriptor => descriptor.ImplementationType?.Name ?? string.Empty)
                .OrderBy(name => name, StringComparer.Ordinal)
                .ToArray();
        }

        var all = Names(HostedServiceMode.All);
        var media = Names(HostedServiceMode.MediaOnly);
        var web = Names(HostedServiceMode.NonMediaOnly);
        Assert.Equal(7, media.Length);
        Assert.Equal(5, web.Length);
        Assert.Contains("MediaQueueRecoveryService", media);
        Assert.Contains("MessageOutboxService", media);
        Assert.Contains("SourceDownloadConsumerService", media);
        Assert.Contains("LibraryImportConsumerService", media);
        Assert.Contains("PlaylistPendingBackfillService", web);
        Assert.Contains("LibraryWorkflowSweepService", web);
        Assert.DoesNotContain("MediaQueueRecoveryService", web);
        Assert.Empty(media.Intersect(web));
        Assert.Equal(all.OrderBy(n => n, StringComparer.Ordinal), media.Concat(web).OrderBy(n => n, StringComparer.Ordinal));
    }
}
