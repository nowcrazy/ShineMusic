# 歌单解析巡检

更新日期：2026-12-05。

从仓库根目录执行（.NET 10）：

```powershell
dotnet run --project .\ShineMusicApi\tools\PlaylistProbe\PlaylistProbe.csproj -- .\ShineMusicApi\.artifacts\playlist-probe-new "https://music.163.com/playlist?id=19723756"
# QQ 解析使用单独输出目录。
dotnet run --project .\ShineMusicApi\tools\PlaylistProbe\PlaylistProbe.csproj -- .\ShineMusicApi\.artifacts\playlist-probe-qq-new "https://y.qq.com/n/ryqq/playlist/7707261125"
dotnet test .\ShineMusicApi\ShineMusic.Tests\ShineMusic.Tests.csproj --filter FullyQualifiedName~PlaylistParserReliabilityTests
```

生产 Metadata 模块注册、命名 HTTP 客户端和 parser；匿名配置，不启动 Host、DB、MQ 或导入任务。传入链接时只检查指定链接；未传入时检查两个默认网易样本并尝试发现公开QQ歌单。每个解析预算 180 秒，目录请求 25 秒。报告只写指定输出目录；上述 `.artifacts/` 被仓库忽略，无需配置会话专用环境变量。重跑时选用新的目录名，保留先前结果；报告和临时产物不提交 Git。

report.json 包含平台数量、解析数量、缺标题/艺人/来源编号数、重复项、顺序曲目，以及 HTTP 状态/字节数/请求长度和平台原始顺序编号。异常仅记录固定安全消息或异常类型，不打印 Cookie 或网络异常全文。失败不等于平台永久不支持。QQ 若仅返回一页或总数不明会明确失败，不猜测未经验证的分页协议。

历史样本记录：网易 19723756 为 100/100，3778678 为 200/200；QQ 7707261125 为 66/66。三者缺标题、艺人、来源 ID、重复项均为 0。QQ ID 来自公开 fcg_get_diss_by_tag.fcg 目录（categoryId=10000000, sortId=5, sin=0, ein=1）。首页与旧推荐接口曾失败，保留失败报告后再用发现的 ID 重试成功。这些记录不代表当前运行通过，结果随平台变化，应重新运行并核对新报告。

## 消息队列巡检

```powershell
dotnet run --project .\ShineMusicApi\tools\PlaylistProbe\QueueProbe.csproj -c Release -- .\ShineMusicApi\.artifacts\step4-queue-new
```

原 ChainProbe 下载巡检已随内置下载来源退役移除；歌单元数据解析工具独立保留。

QueueProbe加载appsettings.json中的RabbitMQ连接，使用GUID唯一的 `shinemusic.probe.*` durable队列，结束删除自己的队列；总预算90秒。通过真实RabbitMessageBus.CreateChannelAsync与RabbitQueueConsumerService子类验证并发1/2/3，每组9条中主动失败1条，其余8条完成。普通异常按生产路径nack(requeue:false)，无DLX配置时是丢弃，不声称自动重试。另以关闭未ack通道验证相同消息Redelivered=true。发布直接使用生产创建的隔离通道，避免RabbitMessageBus.PublishAsync附带声明业务队列；不消费、清理或投递正式队列。此测试不涉及数据库认领、业务恢复扫描或歌曲入库。

QueueProbe 仅加载 API 的 `appsettings.json`，不加载开发配置、User Secrets、`.env` 或环境变量覆盖，不启动业务 Host、不写曲库，也不改生产并发配置。它要求该配置中的 RabbitMQ 连接对当前机器可用；不会自动复用本机覆盖配置中的凭据。不要为运行探针把实际部署凭据写回受版本控制的配置文件。该目录中的项目通过 `Directory.Build.props` 使用独立 bin/obj 目录，避免依赖解析互相污染。队列报告 `queue.json` 的每项 passed 字段才是结果，进程成功退出不代表所有检查通过。
