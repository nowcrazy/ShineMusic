# ShineMusic 后端

收藏与歌单的业务复用、分层约定及验收方式见 [后端业务复用与分层实施计划](../docs/后端业务复用与分层实施计划.md)。该文档按仓库现有规则保留在本机 `docs/`。

更新日期：2026-12-05。本目录包含 .NET 10 API、可独立运行的媒体 Worker，以及模型、业务、持久化、公共组件、后台任务和测试工程。产品概览、前端与仓库依赖准备见 [根 README](../README.md)；本文集中说明后端运行、任务恢复、发布规则和运维命令。

## 开发与回归工具

原有三个 Python 脚本已由 .NET 10 控制台工具替代：`tools/ContractGenerator` 使用 Roslyn 生成和检查 App/Web 契约，`tools/ApiProbe` 提供 `smoke` 与 `upload-to-stream` 子命令。运行这些工具不再需要 Python，前端仍使用 `yarn gen:contracts` 和 `yarn check:contracts`。新工具及 `tools/ToolTests` 已加入解决方案，由现有 CI 构建和测试步骤覆盖。

命令、凭据配置、退出码、真实写操作和迁移验收记录见 [开发与回归工具](tools/README.md)。上传检查遵循当前的用户私有入库流程，原脚本的管理员公开导入审核调用已移除。

## 初始化与运行

以下 PowerShell 命令均从**仓库根目录**执行。先按根 README 使用 `scripts/New-LocalInfrastructureEnv.ps1` 生成根 `.env`，并从 `config/hosts.example.json` 创建本机地址配置，填写自己的服务器地址，再启动基础设施。`.env.example` 只列变量名，空模板不能直接用于启动。`.env` 与 `config/hosts.json` 保持本地，不提交实际凭据或部署域名。

```powershell
docker compose up -d postgres redis rabbitmq
dotnet restore ShineMusicApi/ShineMusic.slnx
dotnet build ShineMusicApi/ShineMusic.slnx --configuration Release --no-restore
dotnet run --project ShineMusicApi/ShineMusic.Api -- --create-database --create-admin
dotnet run --project ShineMusicApi/ShineMusic.Api
```

`--create-database` 确保业务数据库存在，单独执行时完成后退出；与 `--create-admin` 一起使用时继续建表、播种并创建管理员。管理员创建默认在交互终端输入资料，也可由进程环境变量 `ADMIN_EMAIL`、`ADMIN_USERNAME`、`ADMIN_NAME`、`ADMIN_PASSWORD` 提供，重复用户名或邮箱会被唯一性校验拒绝。普通启动由初始化服务执行增量表结构准备与必要播种。

开发启动配置默认监听 API 端口 5180；开发环境提供 `/swagger`，健康检查为 `/health`。监听地址和环境以实际启动参数及配置为准。API 在 Web `dist` 存在时托管其静态资源；前端独立部署时另行配置正确的 API 地址、CORS 与可信代理。

开发环境可从仓库 `.env` 读取 Compose 的 PostgreSQL、Redis 和 RabbitMQ 口令；显式环境配置、User Secrets、环境变量和命令行配置优先。生产环境应通过部署配置提供 `Database__ConnectionString`、`Redis__ConnectionString`、`RabbitMQ__Password`、`Auth__SigningKey` 等值，不依赖本机 `.env` 或开发签名键。加载逻辑见 [LocalInfrastructureConfigurationExtensions](ShineMusic.Common/Configuration/LocalInfrastructureConfigurationExtensions.cs)。

## API 与媒体 Worker

默认 `Worker:Mode=all` 时，API 同时运行 HTTP 与全部后台任务，开发时一个进程即可。将媒体处理拆开时，先在两个终端配置相同的 `Auth__SigningKey`（至少 32 个 UTF-8 字节），然后分别执行以下命令。Worker 不会读取 API 的 launch profile，不能依赖其中的开发签名键；下例 API 同样禁用该 profile，使用已配置的签名键。

```powershell
# 终端一：HTTP 与非媒体后台任务
$env:ASPNETCORE_ENVIRONMENT = 'Development'
$env:Worker__Mode = 'web'
dotnet run --project ShineMusicApi/ShineMusic.Api --no-launch-profile -- --urls http://0.0.0.0:5180
```

```powershell
# 终端二：媒体后台任务；与 API 使用同一开发环境配置
$env:DOTNET_ENVIRONMENT = 'Development'
dotnet run --project ShineMusicApi/ShineMusic.Worker
```

禁用 API 的 launch profile 后，也不会继承其中的监听端口；示例因此显式指定 `--urls`，避免回退到框架默认地址。

Worker 固定运行媒体组，复用 API 内容根目录。媒体组负责 Outbox、下载与导入消费、相关重试、租约恢复及音源健康监控；API `web` 组负责歌词、点歌归档、歌单待补齐、临时播放清理和私有库工作流扫描。`none` 可关闭 API 的这些后台任务；未知模式回落到 `all`，应核对配置值。恢复单进程部署时移除 `Worker__Mode` 或设为 `all`。

拆分后的进程须连接相同业务数据库和 RabbitMQ，并访问同一批原件、隔离文件和曲库资产。Worker 当前依赖源码仓库布局定位配置，部署布局应遵守 [Worker 入口](ShineMusic.Worker/Program.cs) 的查找方式。分组实际注册见 [ServiceCollectionExtensions](ShineMusic.Api/Extensions/ServiceCollectionExtensions.cs)，不要沿用旧源码注释中的任务数量。

## 评分、发布与失败恢复

评分 V2 是元数据及核验证据评分。默认权重为曲名 20、艺人 20、专辑 10、时长 15、地区 5、发行年 10、封面 10、歌词 10，总和 100；它不表示音质、匹配正确率或成功概率。明细记录策略版本、权重快照、输入指纹与核验状态，管理员明确确认针对当前字段内容生效。

当前配置区分两个自动发布入口：`SourceDownload:AutoPublishThreshold=90` 用于音源下载，`LibraryImport:AutoPublishThreshold=75` 用于管理员文件导入；`LibraryImportOptions` 的类型缺省为 70。实际以有效配置为准，两个入口分别受自己的 `AutoPublishEnabled` 控制。用户上传走个人私有库工作流。

分数达标之后仍须通过独立发布校验：元数据齐全且无阻断冲突、身份核验、原件存在、实测完整性/编码/码率/时长以及实际交付资产检查。通用发布闸门还要求 `ready_to_publish`、处理成功、元数据已审核和有效产物。自动发布会在探测结果变化后重新评分；不能通过提高分数绕过身份或音频校验。

任务认领使用数据库租约、心跳和 `WorkerId + AttemptId` 写入约束；Outbox 在业务事务提交后投递 RabbitMQ，采用至少一次消息语义。启动及周期恢复只接管已过期租约，避免另一个实例启动时重置正在执行的任务。音频处理重试、Outbox 投递重试和发布重试分别管理。发布暂时性失败持久化重试时间，同一输入最多尝试三次；规则冲突或重试耗尽交给人工处理。

对应实现见 [租约服务](ShineMusic.Service/Media/MediaTaskLeaseService.cs)、[Outbox](ShineMusic.Service/Infrastructure/Messaging/MessageOutbox.cs)、[恢复任务](ShineMusic.Service/Media/MediaQueueRecoveryJob.cs)、[评分策略](ShineMusic.Service/Media/ImportScoringPolicy.cs)、[发布服务](ShineMusic.Service/Media/ImportPublishService.cs) 与 [发布重试策略](ShineMusic.Service/Media/ImportPublicationRetryPolicy.cs)。

管理端按 ID 获取元数据时，`GET /api/v1/admin/source-providers/{provider}/tracks/{trackId}` 区分正常无曲目（404）、未启用元数据能力（409）、上游请求失败（502）、来源暂不可调度或熔断（503）和上游超时（504）。故障响应使用固定文案和 `source_unavailable`，保留 traceId，不返回上游地址、凭据或异常详情。内部允许快照回退的元数据读取仍可在失败时返回空值。

2026-12-07 退役的旧平台实现与配置保持移除；新增 `NeteaseEnhancedSourceProvider` 和共享实例的 V2 适配器，将仓库内 api-enhanced 源码服务接入 `netease` 搜索、详情及下载链。源码版本、完整性摘要、启动命令和依赖安装见 [源码服务说明](../services/netease-enhanced/README.md)。仓库 `SourceDownload:NeteaseEnhanced` 默认启用，服务地址为 `http://127.0.0.1:3001`；可用 `SourceDownload__NeteaseEnhanced__Enabled=false` 关闭，Cookie 通过 `SourceDownload__NeteaseEnhanced__Cookie` 提供。旧 `SourceDownload:Netease` 配置不参与新实现。独立歌词、歌单和榜单的元数据读取继续保留。

网易平台账号可在 Web/App「音源抓歌」页扫码连接，四个账号管理接口位于 `/api/v1/admin/source-providers/netease` 下的 `GET/DELETE account`、`POST login/qr` 和 `GET login/qr/{key}`，均要求 ShineMusic 管理员会话。响应的 `configured` 只表示服务器已有平台凭据，`authenticated` 才表示当前登录有效；首次无凭据也可创建二维码。Cookie 仅由服务端加密保存；API/Worker 需要共享 `SourceDownload:NeteaseEnhanced:CredentialDirectory` 及密钥，断开后旧环境变量 Cookie 不会重新生效。

管理员即时播放接口为 `GET /api/v1/admin/source-providers/{provider}/tracks/{trackId}/stream`，受 `Features:SourceDownload`、来源下载开关和健康准入约束。请求携带管理员 Bearer 会话，按需获取完整音频并使用无平台凭据的公网 HTTP 客户端转发，支持单段 Range/If-Range；超时、非音频、私网目标、试播及超大响应会被拒绝。播放不创建下载任务或曲库条目；Web「音源抓歌」页完整加载音频后播放，需要入库时使用「下载选中」。

来源不存在的历史任务仅供查询，不被下载消费者认领，定时补投和租约恢复也跳过；手动重试返回 409/source_unavailable，不修改状态或重试次数。已落盘并交给导入的文件仍按导入流程处理，已入库媒体与正常上传/播放能力不受音源目录为空影响。

## 评分 V2 预览与应用

CLI 默认只预览已完成处理的未发布条目，输出 JSON 汇总，不启动 Web 或后台服务，也不执行正常启动的数据初始化。先确认当前进程连接目标数据库以及 `SourceDownload:ScoreWeights` 配置，再执行。以下示例使用 API 的开发启动配置；对其他环境操作时显式配置连接与签名键，并使用 `--no-launch-profile`，避免开发 profile 改变目标环境。

```powershell
# 预览未发布条目的变化
dotnet run --project ShineMusicApi/ShineMusic.Api -- --rescore-imports

# 预览包含已发布条目
dotnet run --project ShineMusicApi/ShineMusic.Api -- --rescore-imports --include-published

# 应用未发布条目的 V2 评分
dotnet run --project ShineMusicApi/ShineMusic.Api -- --rescore-imports --apply-score-v2

# 明确需要时，应用范围包含已发布条目
dotnet run --project ShineMusicApi/ShineMusic.Api -- --rescore-imports --apply-score-v2 --include-published
```

应用操作仅更新评分和评分明细，不改变发布状态、媒体文件或工作流；已发布记录保留原发布评分快照。持有有效租约的条目会跳过，并发修改通过条件更新检测，旧快照不会覆盖新内容。预览与应用之间若内容或配置变化，结果也会变化，应查看 `updated` / `skipped` 等汇总。

管理员也可调用 `POST /api/v1/admin/import-items/rescore`，请求支持 `dryRun`（默认 `true`）、`page`、`pageSize`、`includePublished` 和可选 `itemIds`。明确字段核验使用 `POST /api/v1/admin/import-items/{itemId}/verify-score`，携带展示记录的 `expectedUpdatedAt`，冲突时刷新后重试。依据为 [ImportScoringController](ShineMusic.Api/Controllers/Admin/ImportScoringController.cs)、[ImportScoringService](ShineMusic.Service/Media/ImportScoringService.cs) 和 [ImportRescoreCommand](ShineMusic.Api/Services/ImportRescoreCommand.cs)。

## 私有库、歌单与审计边界

个人上传原件、播放、原件导出、回收站和恢复受用户所有权约束；哈希相同不代表可访问其他用户的私有原件。管理员候选试听采用独立审核入口。原件导出返回保留的原始字节，不能用兼容副本替代。

后台歌单接口可检索用户歌单、查看已入库和待补齐条目、修改信息及移出关联；移出歌单不删除曲目，不取消共享下载任务。详情读取和写操作记录审计，见 [AdminPlaylistsController](ShineMusic.Api/Controllers/Admin/AdminPlaylistsController.cs)。

日志中的请求来源来自服务端连接和受信任代理链。客户端直连出口与局域网 IPv4 是辅助审计信息，不用于鉴权或限流；探测失败保留原因与状态。专用探测入口受开关和限流控制，同域探测不能证明已绕过代理，见 [ClientNetworkController](ShineMusic.Api/Controllers/Shared/ClientNetworkController.cs) 和 [ClientNetworkAudit](ShineMusic.Common/ClientNetworkAudit.cs)。

## 构建与测试

后端启用编译器和分析器警告闸门。日常全模块预检使用[根 README 的统一 CI 入口](../README.md#提交前-ci-预检)。下面的后端专项脚本用于单独复现问题，测试构建使用隔离输出，避免覆盖正在运行的 API/Worker 程序集，见 [Directory.Build.props](Directory.Build.props)。命令从仓库根目录执行：

```powershell
# 先准备一次；测试脚本自身不会下载镜像
docker pull postgres:16-alpine
# 主测试项目全部用例，包含规模测试；不等于完整 CI
./scripts/Test-Backend.ps1

# 针对评分、发布与消息恢复执行已有回归
./scripts/Test-Backend.ps1 -TestFilter 'FullyQualifiedName~SourceScoreCalculatorTests|FullyQualifiedName~ImportPublication|FullyQualifiedName~MediaTaskLeaseTests|FullyQualifiedName~MessageOutboxTests'
```

脚本不带 `-TestFilter` 时默认执行主测试项目的全部用例（包含规模测试）；按需使用 `-TestFilter` 筛选，它没有 `-Full` 参数。运行时要求 Docker 可用，以及能定位同时包含 `ffmpeg` 和 `ffprobe` 的目录；可通过 `-FfmpegBin` 指定。它建立独立临时 PostgreSQL 实例与测试库，结束后清理，不读取开发 `.env`。也可直接使用带 `--filter` 的 `dotnet test`，相关真实数据库测试可配置 `SHINEMUSIC_TEST_POSTGRES_CONNECTION`，数据库名必须以 `shinemusic_test` 开头；详细环境、筛选与测试边界见 [测试说明](ShineMusic.Tests/Acceptance/README.md)、[脚本说明](../scripts/Test-Backend.README.md) 和 [FFmpeg 工具说明](tools/ffmpeg/README.md)。

`Test-Backend.ps1` 针对 `ShineMusic.Tests` 执行，不包含独立的 C# 工具回归。工具测试无需数据库，可从仓库根目录另运行 `dotnet test ShineMusicApi/tools/ToolTests/ToolTests.csproj --configuration Release`。统一 CI 的 `api` 模块先构建整个 `ShineMusic.slnx`，再分别运行按计划筛选的主项目非规模测试和 `ToolTests`；规模测试由独立的 `scale` 模块执行。需要真实账号与测试音频的 `ApiProbe upload-to-stream` 不在 CI 中运行。

外部在线音源是否可用、平台 Cookie、可选 yt-dlp/bgutil 和上游网络，不由离线回归结果保证。部署依赖准备和仓库跟踪边界见根 README；测试结果、缓存、二进制依赖与本机日志保留为本地生成内容。
