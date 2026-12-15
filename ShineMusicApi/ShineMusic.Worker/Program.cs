// =============================================================================
// 文件：ShineMusic.Worker/Program.cs
// 用途：P5 —— 可独立部署的 Media Worker 宿主。
//
// 它承载媒体后台任务（下载/导入消费、重试扫描、租约恢复与音源健康监控），
// 与 Web 进程通过 RabbitMQ 协作；Web 进程用 Worker__Mode=web 关掉媒体组，
// 两边不会重复消费同一条队列。若两边都不设置（默认 all），行为与改造前完全一致。
//
// 设计取舍：Worker 复用 ShineMusic.Api 的组合根扩展方法（选项校验、基础设施、
// 按模块 DI），避免复制 600 行注册逻辑。仓库布局下与 Web 共用 API 内容根。
// 单独发布时默认使用程序集目录，可用 SHINEMUSIC_WORKER_CONTENT_ROOT 指定绝对目录。
// 两进程内容根不同时，须显式配置指向同一批文件的存储与凭据目录。
// 后续若要彻底解耦，可把 Extensions/ 抽到独立的 ShineMusic.Composition 项目。
//
// 启动：
//   dotnet run --project ShineMusicApi/ShineMusic.Worker
//   # Web 侧：Worker__Mode=web dotnet run --project ShineMusicApi/ShineMusic.Api
// =============================================================================

using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ShineMusic.Api.Extensions;
using ShineMusic.Common.Configuration;
using ShineMusic.Repository.Data;
using SqlSugar;

PostgresTimestampConfiguration.Initialize();

var host = Host.CreateDefaultBuilder(args)
    .UseWorkerContentRoot(AppContext.BaseDirectory,
        Environment.GetEnvironmentVariable(WorkerContentRootExtensions.ContentRootVariable))
    .ConfigureServices((context, services) =>
    {
        services.AddShineMusicOptions(context.Configuration, context.HostingEnvironment);
        // Media Worker 固定只跑媒体组，API 用 Worker:Mode=web 承载非媒体组。
        services.AddShineMusicInfrastructure(context.Configuration, context.HostingEnvironment.EnvironmentName,
            HostedServiceMode.MediaOnly);
        services.AddShineMusicApplicationServices();
    })
    .Build();

host.Services.GetRequiredService<ILoggerFactory>()
    .CreateLogger("Worker.Startup")
    .LogInformation("ShineMusic Media Worker starting | ContentRoot={ContentRoot} | Mode=MediaOnly | Cache={Cache}",
        host.Services.GetRequiredService<IHostEnvironment>().ContentRootPath,
        host.Services.GetRequiredService<IDistributedCache>().GetType().Name);

// Apply additive schema changes before the media hosted services claim or recover work.
await using (var scope = host.Services.CreateAsyncScope())
{
    SqlSugarSchemaBootstrap.Initialize(
        scope.ServiceProvider.GetRequiredService<ISqlSugarClient>(),
        scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("Worker.Schema"));
}
await host.RunAsync();
