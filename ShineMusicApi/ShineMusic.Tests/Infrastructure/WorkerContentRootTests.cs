using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using ShineMusic.Common.Configuration;
using Xunit;

namespace ShineMusic.Tests.Infrastructure;

public sealed class WorkerContentRootTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("shinemusic-worker-");

    [Theory]
    [InlineData("ShineMusicApi/ShineMusic.Worker/bin/Debug/net10.0", "Development")]
    [InlineData("publish/worker", "Production")]
    public void Repository_build_and_systemd_share_the_api_root(string output, string environment)
    {
        var api = CreateRepository();
        var worker = CreateSettings(output, """{"source":"worker"}""");
        File.WriteAllText(Path.Combine(_root.FullName, ".env"), environment == "Development"
            ? "POSTGRES_PASSWORD=test\nREDIS_PASSWORD=test\nRABBITMQ_DEFAULT_PASS=test"
            : "invalid-if-read");
        File.WriteAllText(Path.Combine(api, "appsettings.Development.json"), """{"Redis":{"ConnectionString":"override"}}""");

        using var host = BuildHost(worker, environment);
        var configuration = host.Services.GetRequiredService<IConfiguration>();
        Assert.Equal(api, host.Services.GetRequiredService<IHostEnvironment>().ContentRootPath);
        Assert.Equal("api", configuration["source"]);
        Assert.Equal("repo-host", configuration["server:origin"]);
        Assert.Equal(environment == "Development" ? "127.0.0.1" : "base", configuration["RabbitMQ:HostName"]);
        if (environment == "Development")
            Assert.Equal("override", configuration["Redis:ConnectionString"]);
    }

    [Fact]
    public void Standalone_publish_uses_its_own_settings_without_a_marker_or_parent_configuration()
    {
        var worker = CreateSettings("publish/worker", """{"source":"worker"}""");
        File.WriteAllText(Path.Combine(worker, "appsettings.Production.json"), """{"profile":"production"}""");
        File.WriteAllText(Path.Combine(_root.FullName, "appsettings.json"), """{"source":"other"}""");
        File.WriteAllText(Path.Combine(_root.CreateSubdirectory("config").FullName, "hosts.json"), "invalid-if-read");

        using var host = BuildHost(worker, "Production");
        var configuration = host.Services.GetRequiredService<IConfiguration>();
        Assert.Equal(worker, host.Services.GetRequiredService<IHostEnvironment>().ContentRootPath);
        Assert.Equal("worker", configuration["source"]);
        Assert.Equal("production", configuration["profile"]);
    }

    [Fact]
    public void Explicit_root_takes_precedence_and_is_isolated_from_repository_sources()
    {
        CreateRepository();
        File.WriteAllText(Path.Combine(_root.FullName, ".env"), "invalid-if-read");
        var worker = CreateSettings("publish/worker");
        var configured = CreateSettings("external", """{"source":"configured"}""");

        using var host = BuildHost(worker, "Development", configured);
        Assert.Equal(configured, host.Services.GetRequiredService<IHostEnvironment>().ContentRootPath);
        var configuration = host.Services.GetRequiredService<IConfiguration>();
        Assert.Equal("configured", configuration["source"]);
        Assert.Null(configuration["server:origin"]);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("relative-input")]
    [InlineData("nonexistent-input")]
    [InlineData("empty-input")]
    public void Invalid_explicit_root_fails_without_fallback_or_disclosing_the_input(string input)
    {
        CreateRepository();
        var worker = CreateSettings("publish/worker");
        var configured = input switch
        {
            "nonexistent-input" => Path.Combine(_root.FullName, input),
            "empty-input" => _root.CreateSubdirectory(input).FullName,
            _ => input
        };

        var error = Assert.Throws<InvalidOperationException>(() => new HostBuilder().UseWorkerContentRoot(worker, configured));
        Assert.Contains("SHINEMUSIC_WORKER_CONTENT_ROOT", error.Message, StringComparison.Ordinal);
        Assert.Contains("appsettings.json", error.Message, StringComparison.Ordinal);
        if (!string.IsNullOrWhiteSpace(input))
            Assert.DoesNotContain(input, error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Missing_base_settings_fail_in_the_selected_layout(bool repository)
    {
        var worker = _root.CreateSubdirectory("publish/worker").FullName;
        if (repository)
        {
            File.Delete(Path.Combine(CreateRepository(), "appsettings.json"));
            File.WriteAllText(Path.Combine(worker, "appsettings.json"), "{}");
        }
        else
        {
            File.WriteAllText(Path.Combine(_root.FullName, "appsettings.json"), "{}");
            File.WriteAllText(Path.Combine(worker, "appsettings.Production.json"), "{}");
        }

        var error = Assert.Throws<InvalidOperationException>(() => new HostBuilder().UseWorkerContentRoot(worker, null));
        Assert.Contains(repository ? "ShineMusic.Api/appsettings.json" : "Worker publish directory", error.Message, StringComparison.Ordinal);
        Assert.Contains("SHINEMUSIC_WORKER_CONTENT_ROOT", error.Message, StringComparison.Ordinal);
    }

    // Simulate the host's JSON sources without reading the process environment or user secrets.
    private IHost BuildHost(string worker, string environment, string? configured = null) =>
        new HostBuilder().UseContentRoot(_root.FullName).UseEnvironment(environment)
            .ConfigureAppConfiguration((_, configuration) => configuration
                .AddJsonFile("appsettings.json")
                .AddJsonFile($"appsettings.{environment}.json", optional: true))
            .UseWorkerContentRoot(worker, configured)
            .Build();

    private string CreateRepository()
    {
        var api = CreateSettings("ShineMusicApi/ShineMusic.Api", """{"source":"api","RabbitMQ":{"HostName":"base"}}""");
        File.WriteAllText(Path.Combine(_root.FullName, "ShineMusicApi", "ShineMusic.slnx"), "<Solution />");
        File.WriteAllText(Path.Combine(_root.CreateSubdirectory("config").FullName, "hosts.json"), """{"server":{"origin":"repo-host"}}""");
        return api;
    }

    private string CreateSettings(string relativePath, string json = "{}")
    {
        var path = _root.CreateSubdirectory(relativePath).FullName;
        File.WriteAllText(Path.Combine(path, "appsettings.json"), json);
        return path;
    }

    public void Dispose() => _root.Delete(recursive: true);
}
