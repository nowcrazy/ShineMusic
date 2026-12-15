using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace ShineMusic.Common.Configuration;

/// <summary>Worker 内容根按显式目录、同一发行版的 API 目录、独立发布目录的顺序选择。</summary>
public static class WorkerContentRootExtensions
{
    public const string ContentRootVariable = "SHINEMUSIC_WORKER_CONTENT_ROOT";

    public static IHostBuilder UseWorkerContentRoot(this IHostBuilder host, string applicationDirectory, string? configuredRoot)
    {
        ArgumentNullException.ThrowIfNull(host);
        if (configuredRoot is not null)
        {
            if (!Path.IsPathFullyQualified(configuredRoot) || !HasSettings(configuredRoot))
                throw new InvalidOperationException($"{ContentRootVariable} must be an absolute directory containing appsettings.json.");

            return host.UseContentRoot(Path.GetFullPath(configuredRoot));
        }

        // dotnet run 和 systemd 的程序集都在发行根下。工作目录可能是另一个仓库，不能据此加载其 .env。
        for (var directory = new DirectoryInfo(applicationDirectory); directory is not null; directory = directory.Parent)
        {
            var repository = directory.FullName;
            if (!File.Exists(Path.Combine(repository, "ShineMusicApi", "ShineMusic.slnx")))
                continue;

            var apiRoot = Path.Combine(repository, "ShineMusicApi", "ShineMusic.Api");
            if (!HasSettings(apiRoot))
                throw new InvalidOperationException(
                    $"Missing ShineMusicApi/ShineMusic.Api/appsettings.json. Restore it or set {ContentRootVariable} explicitly.");

            return host.UseContentRoot(apiRoot).ConfigureAppConfiguration((context, configuration) =>
            {
                configuration.AddLocalInfrastructureEnvironment(repository, context.HostingEnvironment.EnvironmentName);
                configuration.AddJsonFile(Path.Combine(repository, "config", "hosts.json"), optional: true, reloadOnChange: false);
            });
        }

        if (!HasSettings(applicationDirectory))
            throw new InvalidOperationException(
                $"Missing appsettings.json in the Worker publish directory. Republish the Worker or set {ContentRootVariable} explicitly.");

        return host.UseContentRoot(applicationDirectory);
    }

    private static bool HasSettings(string directory) => File.Exists(Path.Combine(directory, "appsettings.json"));
}
