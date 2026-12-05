# Shine Music

> 文档核对日期：2026-12-05。说明以当前工作区源码、配置和 CI 为依据；核对日期不代表所有功能已完成线上或真机验收。

自建曲库音乐应用：**播放只走自有曲库的音频流**，不做第三方流媒体在线播放；导入与搜源环节会访问外部音乐平台抓取音频与歌单元数据。单服务器部署，Android 首发（uni-app，为 HarmonyOS NEXT 保留打包位）。产品原则：**匿名可听、登录才互动、邀请制注册**。

本 README 提供系统总览与本地运行入口。分项目说明见 [后端与 Worker](ShineMusicApi/README.md)、[App](ShineMusicApp/README.md)、[Web 管理后台](ShineMusicWeb/README.md)。

## 仓库结构

一个共享后端 + 两个独立前端工程（各自独立构建产物，互不依赖）；App 另有一种**不发布**的浏览器调试形态 H5。

- `ShineMusicApi/`：ASP.NET Core (.NET 10) + SqlSugar + PostgreSQL + Redis + RabbitMQ，模块化单体后端。历史前缀 `/api/v1`，另提供 `/admin/v1`、`/app/v1` 双栈兼容入口（路由前重写，旧前缀不变）；`GET /health` 为匿名存活探针；**同时同域托管 `ShineMusicWeb/dist`**（dist 存在时启用，含 SPA fallback）
- `ShineMusicApi/ShineMusic.Worker/`：可选的独立 Media Worker 宿主，只跑音源下载 / 导入转码及其重试扫描；与 Web 进程用 `Worker:Mode` 分组，避免重复消费队列
- `ShineMusicApp/`：uni-app + Vue 3 的 **App 前端**，只发 APK（`yarn build:app`）；`yarn dev:h5` 提供同源码的浏览器开发调试形态，**没有 H5 发版构建**
- `ShineMusicWeb/`：Vue 3 + Vite + Element Plus 的 **Web 管理后台**，独立工程与登录页；生产产物由后端同域托管，不单独部署站点
  Web 曲库管理支持单曲播放和播放本页，全局播放栏支持切歌、进度拖动与播放模式切换，切换后台页面持续播放。歌词入口可查看纯文本及同步高亮的 LRC 歌词，并切换语言/译文版本；曲库列表与播放栏均可下载已确认的音频原件到本机。退出登录或切换账号会停止并清空播放。鉴权播放通过会话请求加载临时 AAC 音频，完整加载后起播；首次加载可能需要等待转码和传输。
- `ShineMusicApi/tools/ContractGenerator`：C# 契约生成器，一次生成同时写入 App/Web 两份 `src/types/api.generated.ts`；`--check` 用于防漂移，替代原 Python 生成脚本
- `ShineMusicApi/tools/ApiProbe`：C# 真实 API 冒烟与私有上传到播放检查；运行命令、环境变量和验证边界见 [工具说明](ShineMusicApi/tools/README.md)
- `ShineMusicApi/tools/yt-dlp.exe`：YouTube Music / B 站下载桥接，路径见 `appsettings.json` 的 `SourceDownload:YtDlp`；可选本地 Cookie 不入库，空模板为 `ShineMusicApi/tools/youtube-cookies.example.txt`
- `config/hosts.json`：前后端共用的唯一地址配置（不入库，模板 `config/hosts.example.json` 已入库）
- `.github/workflows/ci.yml`：CI 分 `api`、`app`、`app-e2e`、`web` 四个独立 job。`api` 构建后端与 C# 工具，并运行业务及工具测试；`app` 检查契约、类型、会话、头像、文件传输、网络采集、歌词、通知栏、原件保存和 i18n 后构建 App 资源；`app-e2e` 单独运行 H5 Chromium 冒烟测试；`web` 检查契约、类型、会话、头像、播放/歌词、网络采集和原件导出后构建后台。具体步骤以工作流及分项目 README 为准

## 本地运行

前置：.NET 10 SDK、Node 22 + yarn、Docker Desktop、本机可执行 `ffmpeg` / `ffprobe`。

本地 Compose 基础设施只发布到宿主机 `127.0.0.1`，包括 API 管理任务所用的 RabbitMQ 管理端口；API / Worker 按仓库现有方式直接在宿主机运行，并使用下面的 `.env` 凭据连接本机服务。未来单独部署到服务器时的网络拓扑和对外监听方式尚待另行确定。

首次在仓库根目录运行 PowerShell 脚本 `scripts/New-LocalInfrastructureEnv.ps1`，它会在忽略的 `.env` 中为 PostgreSQL、Redis 和 RabbitMQ 分别生成独立的随机口令（默认 64 个十六进制字符），不显示口令，也不会覆盖已有文件。`.env.example` 只提供变量名模板；不要直接用空模板启动服务。

PostgreSQL 的 `POSTGRES_PASSWORD`、Redis 的 `REDIS_PASSWORD` 和 RabbitMQ 的 `RABBITMQ_DEFAULT_PASS` 均支持自行设置的非空短密码，不要求固定长度或十六进制字符；初始化脚本生成的长密码只是默认值。修改前先停止 API / Worker，修改后在它们各自的 PowerShell 窗口重新加载配置并启动应用。

PostgreSQL 连接字符串会自动处理密码中的分号和引号。Redis 当前使用逗号分隔的连接字符串，`REDIS_PASSWORD` 不支持逗号，加载器会明确提示；普通短密码无需特殊处理。

已有 PostgreSQL 用户需运行 `docker exec -it shinemusic-postgres psql -U shinemusic -d shinemusic`，在 `psql` 中输入 `\password shinemusic`，按提示输入新密码，完成后输入 `\q`，再将同一个值写入根 `.env` 的 `POSTGRES_PASSWORD`。Redis 则将新密码写入 `.env` 的 `REDIS_PASSWORD`，在仓库根目录执行 `docker compose up -d --no-deps --force-recreate redis`，让 Redis 重建容器后采用新值并继续使用原数据卷。已有 RabbitMQ 用户需先在本机管理台修改密码，再将同一个值写入 `.env`；仅修改 `.env` 不会更改 PostgreSQL 或 RabbitMQ 已有用户的密码。

Compose 自动读取仓库根目录 `.env`。启动前可用 `docker compose config --quiet` 验证配置；不要用普通的 `docker compose config`，它会显示解析后的值。API 和 Worker 在 `Development` 环境且能定位本仓库时，也会从根 `.env` 读取本地基础设施默认配置；`appsettings.Development.json`、User Secrets、环境变量和命令行的显式配置仍优先。API 的开发启动配置已指定 `Development`；其他环境不会自动读取此文件，可显式配置连接信息，或在各自 PowerShell 窗口先 dot-source `scripts/Load-LocalInfrastructureEnv.ps1`。该脚本将四项 .NET 连接配置注入当前进程及子进程，换终端后需重新加载。不要把口令放入命令参数、命令历史、日志或提交的配置文件。

```powershell
# 首次初始化；已有 .env 时脚本会拒绝覆盖
.\scripts\New-LocalInfrastructureEnv.ps1

# 非 Development 环境或需要显式加载时，在启动应用的同一终端执行
. .\scripts\Load-LocalInfrastructureEnv.ps1
```

下面按 PowerShell 编写，从仓库根目录执行；已存在的 `.env` 和 `config/hosts.json` 应保留，不覆盖为示例。

```powershell
# 1. 首次配置地址，再编辑 server.origin；纯本机开发可填 http://127.0.0.1:5180
if (-not (Test-Path -LiteralPath 'config/hosts.json')) {
    Copy-Item -LiteralPath 'config/hosts.example.json' -Destination 'config/hosts.json'
}

# 2. 按上一节生成 .env，然后启动仅限本机访问的基础设施
docker compose config --quiet
docker compose up -d

# 3. 首次初始化数据库、表和管理员；已有账号时不必重复创建
.\scripts\Initialize-LocalApplication.ps1

# 4. 启动本机 API；默认开发启动配置自动读取根 .env
dotnet run --project ShineMusicApi/ShineMusic.Api
```

另开终端，从仓库根目录启动 Web：

```powershell
Set-Location ShineMusicWeb
yarn install --frozen-lockfile
yarn dev
```

如果需要在后台启动 API 和 Web，并把控制台输出保存为本地日志，可从仓库根目录运行：

```powershell
.\scripts\Start-LocalServices.ps1
```

默认启动 API 与 Web；日志统一写入 `logs/local/`。可用 `-Service api`、`-Service web` 单独启动，或用 `-Service web-test` 在 `127.0.0.1:5175` 启动独立的 Web 测试实例。

App 使用另一个终端，从仓库根目录执行：

```powershell
Set-Location ShineMusicApp
yarn install --frozen-lockfile
yarn build:app
# 构建产物再经 HBuilderX 云打包出安装包

# 可选：同一目录内启动浏览器调试形态，默认 http://localhost:5173
yarn dev:h5
```

拆分 Worker 时，在 API 终端执行 `$env:Worker__Mode = 'web'` 后启动 API；在 Worker 的 PowerShell 终端 dot-source `scripts/Load-LocalInfrastructureEnv.ps1` 后再启动 Worker。独立 Worker 不使用 API 的开发启动 profile，还须通过它实际读取的配置来源安全提供 `Auth:SigningKey`（环境变量名 `Auth__SigningKey`，至少 32 字节），并与 API 保持一致；只加载根 `.env` 不会提供这个键。具体启动命令与配置前置见 [后端 README](ShineMusicApi/README.md)。两进程使用同一组本机基础设施凭据及媒体存储，只由 Worker 运行媒体任务。

### 停止本机 API

若 API 在前台终端运行，在该终端按 `Ctrl+C` 正常退出。若 API 已在后台运行，可在仓库根目录的 PowerShell 中按监听端口停止它：

```powershell
$apiPids = Get-NetTCPConnection -LocalPort 5180 -State Listen -ErrorAction SilentlyContinue |
    Select-Object -ExpandProperty OwningProcess -Unique

if ($apiPids) {
    $apiPids | ForEach-Object { Stop-Process -Id $_ }
} else {
    Write-Host '本机 API 未运行（5180 端口无监听进程）。'
}
```

拆分 Worker 时，也要在 Worker 的前台终端按 `Ctrl+C`；API 与 Worker 是独立进程，停止 API 不会自动停止 Worker。

媒体任务使用数据库租约：`MediaLease:LeaseSeconds` 默认 120 秒，`HeartbeatSeconds` 默认 15 秒；媒体组在启动时及每 15 秒只恢复租约过期任务，每轮最多恢复 `RecoveryBatchSize`（默认 100）条。Web-only 启动不再全局重置媒体队列。下载和导入每次认领生成新的 `AttemptId`，旧执行失去租约后不能提交结果；临时产物也按 attempt 隔离。

首次升级到租约版本时，先停止所有旧版媒体执行进程（包括 `Worker:Mode=all` 的 API），再启动新版 API/Worker；旧版进程不写租约，不能与新版混跑。两类主机启动都会补齐可空租约列和索引；存量处理中且无租约的任务由新媒体调度器恢复。多 Worker 必须连接同一个业务数据库和 RabbitMQ，并访问同一份隔离/媒体存储；运行节点的系统时间应保持同步。后续新版 Worker 重启后，未完成任务在租约过期并被扫描到后接管，不会立即夺取仍有有效心跳的任务。

如果已有命名卷，`.env` 的新口令不会自动替换 PostgreSQL 数据库角色或 RabbitMQ 用户中已保存的口令。安排维护窗口，先停止 API / Worker，保留并验证旧凭据；先做 PostgreSQL 一致性逻辑备份，再停止三个基础服务，对所有现有命名卷做一致性备份，并在隔离环境验证恢复。记录卷名和挂载关系，确认备份可恢复后才开始轮换。整个过程保留原数据卷，禁止执行 `docker compose down -v`。

首次重建已有 RabbitMQ 容器前，先记录它的 hostname：

```powershell
docker inspect --format '{{.Config.Hostname}}' shinemusic-rabbitmq
```

将此值写入下面生成的 `.env.next` 的 `RABBITMQ_HOSTNAME`，以保持 RabbitMQ 节点名及持久数据目录一致；若原来显式配置了 `RABBITMQ_NODENAME`，也必须保持原值。不要直接给已有节点换名，否则服务可能启动为一个新的空节点。新安装可省略该变量，使用稳定默认名 `shinemusic-rabbitmq`。

安全生成新的临时凭据文件（本机忽略规则也覆盖 `.env.next`），然后补上上述既有 hostname：

```powershell
.\scripts\New-LocalInfrastructureEnv.ps1 -Path .env.next
```

备份验证完成并补齐 `.env.next` 后，保持 API / Worker 停止，先按新配置重建三个服务，收敛旧容器的全部网卡监听，并让 Redis 启用新口令。不要先启动仍绑定全部网卡的旧容器；只重建 Redis 也无法更新 PostgreSQL / RabbitMQ 的旧端口映射。显式指定 `--env-file .env.next`，不依赖根目录 `.env` 是否存在：

```powershell
docker compose --env-file .env.next config --quiet
docker compose --env-file .env.next up -d --force-recreate --no-build --pull never postgres redis rabbitmq
```

确认三个服务健康、仍挂载原命名卷、RabbitMQ 节点名未变，且实际端口绑定仅为 `127.0.0.1`。此时 PostgreSQL / RabbitMQ 数据卷中保存的口令仍是旧值，新环境变量不会覆盖它们；Redis 已采用 `.env.next` 中的新口令。继续保持 API / Worker 停止，通过仅限本机的连接逐一轮换：

1. PostgreSQL：运行 `docker exec -it shinemusic-postgres psql -U shinemusic -d shinemusic` 进入交互终端，在 `psql` 输入 `\password shinemusic`。按提示安全输入 `.env.next` 中新的 `POSTGRES_PASSWORD`（不会在终端回显），完成后输入 `\q`。
2. RabbitMQ：只从本机打开 `http://127.0.0.1:15672`，使用当前账号口令登录；在管理台为 `shinemusic` 用户设置与 `.env.next` 中 `RABBITMQ_DEFAULT_PASS` 相同的新值。
3. 验证 PostgreSQL / RabbitMQ 新凭据可用、旧凭据失效，Redis 新凭据可用且拒绝未认证请求；核对原有数据库、队列和 Redis 数据仍在。只有这些检查通过后，才将 `.env.next` 完整复制为根目录 `.env`，保留其中的三个新口令及既有 `RABBITMQ_HOSTNAME`，并将 `.env` 与临时凭据文件的文件权限限制为当前维护用户和必要的系统管理员可读。若已有 `.env`，先安全保留原凭据供维护回滚；不要打印或提交任何凭据。

运行 `docker compose config --quiet` 确认根目录 `.env` 可用，再在 API / Worker 各自终端重新 dot-source 加载脚本并启动应用，验证应用连接；仅改 `.env` 或重建容器不会更新已运行进程的配置。全部验证完成后删除 `.env.next`，安全保管备份。若 PostgreSQL 或 RabbitMQ 口令更新中断，保持 API / Worker 停止，先核实每个服务当前接受的口令，完成轮换、认证验证与 `.env` 同步后再恢复；不要通过删卷重新初始化来解决。初次部署若命名卷已有数据，也按本节处理。

`--create-admin` 会交互式询问邮箱 / 用户名 / 显示名 / 密码；非交互场景可用环境变量 `ADMIN_EMAIL`、`ADMIN_USERNAME`、`ADMIN_NAME`、`ADMIN_PASSWORD`。库尚未创建时可先加 `--create-database`。

本机默认开发环境可直接使用上面的 `dotnet run` 初始化命令。也可在 PowerShell 运行下面的脚本，显式加载现有根 `.env`，确保数据库存在，然后建表并交互创建管理员，完成后退出，不启动 API/Worker：

```powershell
.\scripts\Initialize-LocalApplication.ps1
# 仅检查/创建数据库本体，不建表或创建管理员：
.\scripts\Initialize-LocalApplication.ps1 -DatabaseOnly
```

如果终端当前位于 `ShineMusicApi/ShineMusic.Api`，可直接执行 `..\..\scripts\Initialize-LocalApplication.ps1`；也可用脚本的绝对路径，从任意目录调用。

也可从仓库根目录在**同一个 PowerShell 窗口**手工依次执行（换窗口后需重新加载）：

```powershell
. .\scripts\Load-LocalInfrastructureEnv.ps1
dotnet run --project .\ShineMusicApi\ShineMusic.Api -- --create-database --create-admin
```

单独的 `--create-database` 只确保数据库本体存在，然后退出，不创建业务表或管理员；组合命令会继续建表、播种角色并询问管理员信息。没有交互终端时，须为当前进程提供完整的 `ADMIN_*`，缺失时会提示并退出。数据库客户端应连接 `127.0.0.1:5432`，数据库与用户名均为 `shinemusic`，密码使用根 `.env` 中的 `POSTGRES_PASSWORD`；这是基础设施凭据，与应用管理员密码不同，重建卷后需更新客户端中保存的旧密码。

| 服务 | 地址 | 说明 |
|---|---|---|
| API | `http://localhost:5180` | `launchSettings.json` 绑定 `0.0.0.0:5180`；`/health` 返回 `{"status":"ok"}`；开发环境另有 `/swagger` |
| Web 后台 dev | `http://localhost:5174` | Vite 默认监听 localhost，实际地址以启动输出为准；`/api`、`/health` 走代理 |
| App H5 dev | `http://localhost:5173` | `server.host: true` 绑定 `0.0.0.0`，同 Wi-Fi 可访问；`/api`、`/health` 走代理 |
| 基础设施 | `127.0.0.1:5432` / `:6379` / `:5672` / `:15672` | PostgreSQL / Redis / RabbitMQ AMQP / 管理台，只从本机访问；管理台不开放给局域网 |

> **dev 代理默认指向 `server.origin`**：只要 `hosts.json` 里配了 origin，Web 与 H5 的 `/api`、`/health` 默认转发到该地址；origin 留空才回退本机 API 端口。Web 可由启动进程的 `SM_DEV_API_TARGET` 显式覆盖代理目标，App H5 不读取该变量。若本机后端与远程不同步，请先核对代理目标。
> **Web dev 默认监听 localhost**，具体 IPv4/IPv6 地址取决于系统解析和启动参数，以终端输出为准。H5 无法验收 Android 原生后台保活、通知栏及 SAF 选文件能力，这些项目以包含目标原生能力的 HBuilderX APK/自定义基座真机结果为准。

## 提交前必做

检查清单以 [.github/workflows/ci.yml](.github/workflows/ci.yml) 为准，不再按固定的“十一道闸门”计数。各命令都应检查退出码，任何检查失败都不能按通过记录。

- **App**：`app` job 运行 `yarn check:contracts`、`yarn typecheck`、`yarn test:session`、`node --test scripts/test-avatar.mjs`、`yarn test:requests`、`yarn test:client-public-ip`、`yarn test:client-local-ip`、`yarn test:music-notification`、`yarn test:lyrics`、`yarn test:import-lyrics`、`yarn test:original-audio`、`yarn check:i18n`、`yarn build:app`。独立的 `app-e2e` job 执行 `yarn test:e2e`；首次本机运行浏览器测试先执行 `yarn playwright install chromium`，Linux CI 使用 `--with-deps`。H5 测试覆盖浏览器行为，Android 原生能力仍须真机验证。
- **Web**：`yarn check:contracts`、`yarn typecheck`、`yarn test:session`、`yarn test:avatar`、`yarn test:player`、`yarn test:public-ip`、`yarn test:local-ip`、`yarn test:original-audio`、`yarn build:only` 均由 `web` job 执行；头像和播放/歌词回归已经纳入 CI。`yarn test:files` 可按需本机运行，当前不在工作流中。
- **后端**：在 `ShineMusicApi/` 运行 `dotnet restore ShineMusic.slnx`、`dotnet build ShineMusic.slnx --configuration Release --no-restore`，并按下述隔离脚本执行业务测试；工具回归另运行 `dotnet test tools/ToolTests/ToolTests.csproj --configuration Release`。CI 使用专用 PostgreSQL 服务及已安装的 FFmpeg，对整个解决方案执行 Release 测试，同时包含业务和工具测试。

本地后端验证从仓库根目录执行，支持 Windows PowerShell 5.1 和 PowerShell 7：

```powershell
powershell.exe -NoProfile -File .\scripts\Test-Backend.ps1
```

需要 Docker 已启动、本机已有 `postgres:16-alpine` 镜像，以及可用的 `ffmpeg` / `ffprobe`。脚本仅构建隔离的 Release 测试项目及其依赖，再运行全量测试；自动分配空闲本机端口、创建并清理独立 PostgreSQL 测试容器，TRX 报告位于忽略的 `ShineMusicApi/.artifacts/test-results/`。仅在当前源码、配置及输出目录对应的 Release 测试构建已经成功时使用 `-SkipBuild`；不确定时使用默认完整命令，避免运行旧产物。参数与环境说明见 [后端隔离测试说明](scripts/Test-Backend.README.md)。

API 和 Test 可独立、同时运行：API 使用 VS 的 F5/Ctrl+F5 或原来的 `dotnet run` 启动；测试可直接在 VS 测试资源管理器运行，或执行 `dotnet test ShineMusicApi/ShineMusic.Tests/ShineMusic.Tests.csproj`（也支持 `dotnet test ShineMusicApi/ShineMusic.slnx`）。测试构建使用独立输出目录，不覆盖运行中 API 的 DLL；测试 HTTP 宿主使用内存 TestServer，不占用 API 的 5180 端口。

本地直接运行数据库测试时，未设置连接变量则由测试进程自动准备独立 PostgreSQL 容器，仍需 Docker 和本机镜像可用；设置了 `SHINEMUSIC_TEST_POSTGRES_CONNECTION` 时优先使用该专用 `shinemusic_test*` 测试库，不回退开发库。CI 已提供 `shinemusic_test_ci` 专用测试库并安装 FFmpeg，可直接运行 Release 配置的 `dotnet test --no-build`。脚本不会永久修改父终端环境。

## 地址配置

**主要业务 API 地址在 `config/hosts.json` 的 `server.origin` 维护**：换成自己的服务器时，把这个值改成域名或 `http://服务器IP:端口`，App 默认内置地址、H5 dev 代理、Web 后台 dev 代理与生产 API 基址、后端 CORS 白名单、邀请邮件链接、Swagger 服务器地址由此派生。前端显式环境配置和运行时地址覆盖的优先级见各项目 README；公网出口查询方式见下方日志说明。配置里不需要填写随 DHCP / 网卡变化的客户端内网 IP。修改构建时地址后，需要重启开发服务或重新构建发布对应前端。

| 字段 | 作用 |
|---|---|
| `server.origin` | **唯一服务器地址**（域名或 `http://服务器IP:端口`）。改后重跑 `yarn build:app` 再打 APK；App dev server 监听该文件会自动重启，Web dev server 需手动重启 |
| `local.apiPort` / `local.appApiPort` | 后端端口（默认 5180）；仅在 `origin` 未配置、纯本地开发（无服务器）时作为回退使用 |
| `local.webPort` | Web 前端 dev server 端口（默认 5174，后端据此放行 CORS） |

旧版字段 `local.lanIp` / `apiHost` / `server.webOrigin` / `apiOrigin` / `appApiOrigin` 已从模板移除，代码仅作兼容回退读取；新部署不需要填写它们。若只想纯本地跑（后端就在本机、没有公网入口），把 `origin` 填成 `http://127.0.0.1:5180`，或留空让代码回退到 `127.0.0.1:appApiPort`。

## 下载器本地 Cookie

`ShineMusicApi/tools/youtube-cookies.txt` 仅保存在本机，已加入 Git 忽略规则。仓库提供 Netscape 格式空模板；首次需要该文件时，可在仓库根目录执行以下 PowerShell 命令（已有文件不会被覆盖）：

```powershell
if (-not (Test-Path -LiteralPath 'ShineMusicApi/tools/youtube-cookies.txt')) {
    Copy-Item -LiteralPath 'ShineMusicApi/tools/youtube-cookies.example.txt' -Destination 'ShineMusicApi/tools/youtube-cookies.txt'
}
```

空模板没有任何 Cookie 记录；需要登录态时，由使用者在本机提供对应 Cookie。不要将实际 Cookie 写入模板或提交到仓库。

默认 `SourceDownload:YtDlp:CookiesFile` 为 `../tools/youtube-cookies.txt`，相对路径按后端应用内容根目录解析。也可通过 `SourceDownload__YtDlp__CookiesFile` 指定外部文件的绝对路径；留空表示不传 Cookie，配置文件不存在时记录警告并继续尝试无 Cookie 调用。`SourceDownload:YtDlp:Enabled` 默认关闭，提供 Cookie 不会自动启用音源，也不保证下载成功。

## 原件导出与私有存储

Web 管理后台曲库列表可“下载原件”；App 的本人私有曲目列表也提供下载入口，Android 通过系统保存选择器写入用户指定位置。管理员接口为 `GET /api/v1/admin/tracks/{trackId}/original`（仅公开曲目），本人接口为 `GET /api/v1/me/library/{trackId}/original`（仅本人有效私有曲目）。两者保留原始字节和已有标签，支持 Range/条件请求；历史未标记原件不会自动开放导出。Android 保存流程已做合成原生桥回归，仍须 HBuilderX 真机验收；iOS 原生保存尚未实现。

`LibraryWorkflow:MaxPrivateOriginalBytesPerUser` 默认 `0`，表示不限额；设为正整数则按每用户保留的原件字节限额，支持环境变量 `LibraryWorkflow__MaxPrivateOriginalBytesPerUser`。计量读取实际文件长度并按同用户内容去重，回收站、退休原件和待审快照在释放前仍计入。`GET /api/v1/me/library/storage` 可查询本人占用和剩余量。该限额不包含转码副本及下载隔离区。

HTTP 下载通过不可变前缀快照支持跨 Worker 恢复，强 ETag、资源上下文或前缀校验不满足时从头下载；多 Worker 需要共享数据库和隔离存储。检查点快照总量默认上限 1 GiB、单文件 256 MiB、最长保留 24 小时，不包含硬退出遗留的其他隔离文件。

## 导入评分、发布与恢复

当前导入信息评分采用 V2 八维规则：标题 20、艺人 20、专辑 10、时长 15、地区 5、发行年份 10、封面 10、歌词 10，合计 100。权重来自 `SourceDownload:ScoreWeights`，启动时要求各项非负且总和为 100；匹配证据、资料来源与人工核验共同影响得分，存在文本或文件不等于内容已核实。分数表示信息评分，不是音质分或正确率。

仓库 `appsettings.json` 当前为音源抓歌配置 `SourceDownload:AutoPublishThreshold=90`，为管理员本地导入配置 `LibraryImport:AutoPublishThreshold=75`，两类自动发布开关均开启。`LibraryImportOptions` 类在没有该配置时的回退值为 70，不能把回退值当作仓库当前运行配置。实际部署以环境覆盖后的有效值为准。

达到阈值后仍需通过独立的发布条件：信息来源和目标身份核验、阻断冲突检查、必要资料、转码及音频交付检查、有效执行租约等。人工发布与自动发布共用发布服务；`forceFulfill` 只影响点歌联动，不能跳过发布前置条件。公开曲库的“核心资料缺失”筛选检查标题、艺人、专辑、有效年份和曲目或专辑封面，曲序、碟序及流派属于可选资料。

评分变更支持先预览、再显式应用：管理员接口为 `POST /api/v1/admin/import-items/rescore`，字段核验为 `POST /api/v1/admin/import-items/{itemId}/verify-score`；命令行入口见 [后端 README](ShineMusicApi/README.md)。重评分更新评分与证据，不直接修改公开曲目或触发发布；已发布条目的原发布评分留存供追溯，变更中的并发条目会跳过或返回冲突。

自动发布的临时存储、数据库或处理器故障有独立的持久化重试记录。同一份输入最多记录 3 次失败，前两次按 5 分钟、10 分钟安排重试；业务条件不满足时转人工审核，耗尽后停止自动重试。相关元数据修改会使旧失败决定失效，发布重试不会混用音频处理重试计数。下载诊断按解析、候选筛选、下载和音频校验阶段记录固定错误码与计数；没有候选时不凭空认定版权或权限原因。

## 日志输出

管理后台登录与操作日志将“访问 IP”“公网出口 IP”“本机内网地址”分列展示，并保存、展示两类采集的状态、实际采集时间及可确定的失败原因。“访问 IP”固定使用后端经可信代理处理的请求来源 `client_ip`，可能是代理出口。原有字段名 `direct_ip`、`public_ipv4` 保留兼容，公网探测不覆盖访问来源。客户端辅助信息不用于身份校验或限流。

Web 与 App 通过 `https://ipv4.icanhazip.com` 查询该次请求的公网 IPv4 出口，不携带业务认证头或 Cookie，最多等待 10 秒。查询遵循客户端当前网络路由，可能得到代理或 VPN 出口；成功不代表已经绕过代理。当前客户端不使用 `VITE_DIRECT_IP_PROBE_URL`。后端保留可选的受保护探测凭据接口，供兼容客户端使用。

公网探测成功结果缓存 60 秒、失败结果缓存 5 秒，复用缓存保留实际采集时间，并在登录/写请求中上报地址、状态及时间。探测失败后业务请求继续，首次采集较慢时会增加等待时间。只保存实际取得的合法地址，不以请求来源或旧缓存冒充本次公网出口。

Web / H5 收集 WebRTC 公开的本机 host 候选，直到采集结束或达到 500 毫秒时限，按收到的顺序去重，最多保留 16 个地址；达到时限时保留已取得的候选。仅接受 `192.168/16`、`10/8`、`172.16/12` 的规范 IPv4，不使用 STUN/TURN、媒体权限、网段扫描或 mDNS 解析。浏览器可能隐藏部分地址，候选可能包含虚拟网卡，不能据此确定 Wi-Fi 或默认网卡。原生 Android 沿用启用且非虚拟的 Wi-Fi/以太网接口采集，iOS 原生未提供该能力。新列表通过 `X-Client-Local-IPv4s` 上报并存入 `local_ipv4s_json`，日志 API 输出 `localIpv4s`；旧 `local_ipv4` 及其请求头保留首个地址兼容，历史记录回退展示旧单地址。后端不从请求来源推断本机内网地址。

历史日志保持原值，新加元数据为空时显示“历史未记录”，不回填或推断旧记录。更新并重启 API 后会幂等补齐两张审计表的可空列；重新构建发布 Web 后刷新页面，原生 App 需重新构建安装。只有更新后的新登录/操作才会保存新采集状态。

操作日志和 `Debug.Request` 仅记录请求路径及有效的正整数 `page` / `pageSize`，其余查询参数（包括媒体 `access_token`、搜索词等）不写入这两类日志；原始请求仍正常传递给业务和鉴权。SQL 执行日志保留参数化语句及参数名，不记录参数值；原始 SQL 中自行拼接的字面量不在此处解析，数据访问仍应使用参数化查询。方法、用户标识、状态码、耗时及操作日志的 traceId 保留，既有历史日志不会因修改自动清理。

## 双语歌词

外语歌曲支持获取平台已有中文译文、后台人工补充及播放器原文/译文对照。当前自动译文使用可信网易云歌曲 ID；缺少译文不影响入库和播放。来源范围、补充方式和更新说明见 [双语歌词](scripts/bilingual-lyrics.md)。

## 接口契约与文档

- 契约单一来源：`ShineMusicApi/tools/ContractGenerator` 从后端 C# `record` 生成 App/Web 两份 `src/types/api.generated.ts`。改动 DTO 后在任一前端执行 `yarn gen:contracts` 并提交两份产物；CI 用 `yarn check:contracts` 防漂移。
- API 历史前缀 `/api/v1`；双栈兼容入口 `/admin/v1/<rest>` → `/api/v1/admin/<rest>`、`/app/v1/<rest>` → `/api/v1/<rest>`，仅在路由前重写路径，鉴权、限流、错误体与 DTO 完全共用；`GET /health` 匿名存活探针；`GET /api/v1/system/capabilities` 返回非敏感能力开关快照。Swagger 仅开发环境在 `/swagger` 暴露。
- 鉴权三级：未标 `[Authorize]` 匿名、`[Authorize]` 需登录、`[Authorize(Roles="admin")]` 仅管理员。`capabilities` 只控制前端入口显隐，**授权始终由 API 执行**。
- **用户上传与曲库审核**：登录用户的上传可保留为私人曲目；疑似重复或质量冲突进入私人审核，用户可查看、确认或提交公开曲库候选。曲目移出个人曲库会进入可恢复回收站，默认保留 7 天；管理员在 `/api/v1/admin/library-candidates` 审核公开候选。候选试听使用受限的临时兼容音频缓存，不改写原始音频资产。
- **Web 歌单管理**：后台「内容管理 → 歌单管理」（`/playlists`）集中管理用户歌单和精选歌单。管理员可检索所属用户、查看及维护私人歌单，详情访问和修改均记录审计；普通用户仍只能通过 `/me/playlists` 访问自己的歌单。精选标签支持公开/草稿筛选，包括空歌单；历史 `/collections` 地址自动跳转到精选标签。
- **媒体消息可靠性**：下载和导入状态更新会在数据库事务中写入 outbox，再由后台派发到 RabbitMQ；死信及派发失败记录可在管理端查看并审计重放，恢复扫描通过租约接管超时任务。管理接口位于 `/api/v1/admin/mq/dead-letters` 及其 `outbox/failed` 子路径。

### 随仓库发布的文档

| 文件 | 内容 |
|---|---|
| [后端 README](ShineMusicApi/README.md) | API / Worker 启动、任务分组、租约恢复、评分及发布策略 |
| [App README](ShineMusicApp/README.md) | App 构建、H5 调试、配置优先级、浏览器测试和原生能力边界 |
| [Web README](ShineMusicWeb/README.md) | 管理后台功能、开发代理、同域托管、播放和回归命令 |
| [Test-Backend.README.md](scripts/Test-Backend.README.md) | 后端隔离测试入口、环境要求、参数与 TRX 报告 |
| [后端验收测试说明](ShineMusicApi/ShineMusic.Tests/Acceptance/README.md) | 媒体验证、音源降级、故障隔离及测试边界 |
| [bilingual-lyrics.md](scripts/bilingual-lyrics.md) | 中文译文来源、后台补充、双语播放与升级说明 |
| [MetadataProbe](tools/MetadataProbe/README.md) | 独立元数据工具及测试、NuGet 还原目录隔离 |
| [开发与回归工具](ShineMusicApi/tools/README.md) | C# 契约生成、真实 API 冒烟、私有上传到播放检查及工具回归 |

部署、功能与 CI 公共说明以本 README、分项目 README 及上述可跟踪文档为准。本机 `docs/` 中的连接说明、系统流程图和提交操作手册可辅助维护，整个目录继续由 Git 忽略，新克隆不包含这些本机文档。第三方 `tools/bgutil-pot/` 的 README 属于上游项目文档，不作为 ShineMusic 当前功能说明。

改变启动参数、配置优先级、接口流程、评分/重试策略或测试命令时，应在同一组变更中同步对应 README；本机操作流程变化时再同步 `docs/`。命令以 `package.json`、维护脚本和 CI 为依据，行为以源码及有效配置为依据。测试数量、端点数量和历史实测结果不作为长期不变的系统能力承诺。

### 仓库文件边界

业务源码、正式测试、项目和 CI 配置、两份 `src/types/api.generated.ts`、前端锁文件以及不含真实凭据的示例配置需要提交。更新后端 DTO 后，应重新生成并提交两份契约。

`.codex-cache/`、`.artifacts/`、`bin/`、`obj/`、Python 缓存、测试与 Playwright 报告、根目录 `.tmp-*` 脚本和本机验证页均由 [.gitignore](.gitignore) 隔离。测试报告可作为 CI artifact 保存；本机缓存及编译输出不作为源文件提交。根 `.env`、`config/hosts.json`、下载器 Cookie、运行数据和 APK 也保持本机或独立分发。

修改忽略规则不会自动移除已跟踪文件；清理历史误入库产物需使用仅取消跟踪的方式，保留本机依赖。提交前分别审查暂存区和工作区，按目标文件选择性暂存。取消跟踪不抹除 Git 历史；曾公开的有效口令需要更换。

## 构建与发布

- **App**：`yarn build:app` → `ShineMusicApp/dist/build/app` → HBuilderX 云打包 → 安装包**仅通过 GitHub Release 分发**，不入仓库。H5 无发版构建。
- **Web 后台**：`yarn build:only` → `ShineMusicWeb/dist`；后端在 dist 存在时同域托管，与 API 同源，无需额外站点或跨域配置。
- **后端**：本地使用上述 `scripts/Test-Backend.ps1` 完成 `ShineMusic.Tests` 的 Release 构建和隔离数据库测试；C# 工具回归另运行 `dotnet test ShineMusicApi/tools/ToolTests/ToolTests.csproj --configuration Release`。CI 在其独立 PostgreSQL 测试库环境中构建和测试整个 `ShineMusic.slnx`，同时覆盖业务测试与工具测试。`Directory.Build.props` 已开启 `TreatWarningsAsErrors` + NetAnalyzers，任何新增告警直接失败。业务测试含领域规则、路径安全、双栈路由、后台任务分组、架构约束与真实数据库启动测试；工具测试使用受控 HTTP 和契约样例，不代替真实账号的上传播放验收。
