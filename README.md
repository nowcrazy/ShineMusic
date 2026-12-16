# Shine Music

> 总体说明原核对日期：2026-12-05；文档入口整理日期：2026-12-11。说明以对应核对时的工作区源码、配置和 CI 为依据；上述日期不代表全部业务已完成线上、真实账号或真机验收。

自建曲库音乐应用：**播放只走自有曲库的音频流**，不做第三方流媒体在线播放；导入与搜源环节会访问外部音乐平台抓取音频与歌单元数据。单服务器部署，Android 首发（uni-app，为 HarmonyOS NEXT 保留打包位）。产品原则：**匿名可听、登录才互动、邀请制注册**。

本 README 统一维护系统总览、运行配置及各项目与工具说明。各子项目不再单独维护 README。每次代码修改同步更新本文，具体规则见[文档维护约定](#文档维护约定)。

快速导航：[本地运行](#本地运行) · [检查与验证](#提交前-ci-预检) · [后端与 Worker](#backend) · [App](#app) · [Web](#web) · [工具与服务目录](#项目与工具导航)

## 仓库结构

一个共享后端 + 两个独立前端工程（各自独立构建产物，互不依赖）；App 另有一种**不发布**的浏览器调试形态 H5。

- `ShineMusicApi/`：ASP.NET Core (.NET 10) + SqlSugar + PostgreSQL + Redis + RabbitMQ，模块化单体后端。历史前缀 `/api/v1`，另提供 `/admin/v1`、`/app/v1` 双栈兼容入口（路由前重写，旧前缀不变）；`GET /health` 为匿名存活探针；**同时同域托管 `ShineMusicWeb/dist`**（dist 存在时启用，含 SPA fallback）
- `ShineMusicApi/ShineMusic.Worker/`：可选的独立 Media Worker 宿主，只跑音源下载 / 导入转码及其重试扫描；与 Web 进程用 `Worker:Mode` 分组，避免重复消费队列
- `ShineMusicApp/`：uni-app + Vue 3 的 **App 前端**，只发 APK（`yarn build:app`）；`yarn dev:h5` 提供同源码的浏览器开发调试形态，**没有 H5 发版构建**
- `ShineMusicWeb/`：Vue 3 + Vite + Element Plus 的 **Web 管理后台**，独立工程与登录页；生产产物由后端同域托管，不单独部署站点
  Web 曲库管理支持单曲播放和播放本页，全局播放栏支持切歌、进度拖动与播放模式切换，切换后台页面持续播放。歌词入口可查看纯文本及同步高亮的 LRC 歌词，并切换语言/译文版本；曲库列表与播放栏均可下载已确认的音频原件到本机。退出登录或切换账号会停止并清空播放。鉴权播放通过会话请求加载临时 AAC 音频，完整加载后起播；首次加载可能需要等待转码和传输。
- `ShineMusicApi/tools/ContractGenerator`：C# 契约生成器，一次生成同时写入 App/Web 两份 `src/types/api.generated.ts`；`--check` 用于防漂移，替代原 Python 生成脚本
- `ShineMusicApi/tools/ApiProbe`：C# 真实 API 冒烟与私有上传到播放检查；运行命令、环境变量和验证边界见 [工具说明](#contracts)
- `yt-dlp` 仅用于独立歌单元数据解析。默认查找 `PATH`，Windows 可以回退到 `ShineMusicApi/tools/yt-dlp.exe`。项目不提供 YouTube Music / B 站音乐下载来源。
- `services/netease-enhanced/`：固定版本的 api-enhanced 发布源码及运行配置，作为网易音源的本地 API 服务；源码位于 `upstream/`，宿主默认 `127.0.0.1:3001`
- `config/hosts.json`：前后端共用的唯一地址配置（不入库，模板 `config/hosts.example.json` 已入库）
- `.github/workflows/ci.yml`：按改动选择检查，推送 main 时跑完整功能矩阵。命令见[提交前 CI 预检](#提交前-ci-预检)。

## 本地运行

前置：.NET 10 SDK、Node 22 + yarn、Docker Desktop、本机可执行 `ffmpeg` / `ffprobe`。

### macOS、Windows 和 Linux 本机入口

在仓库根目录先运行 [本机预检](scripts/local.mjs)。可从 zsh、Bash 或 PowerShell 调用，无需先安装 JS 依赖。

```sh
node scripts/local.mjs
node scripts/local.mjs --help
```

不传参数等同于 `doctor`。它显示 Node 的平台和架构，检查当前 .NET SDK、.NET 与 ASP.NET Core 10 运行时、FFmpeg 和 ffprobe。缺少必需工具时退出 1，缺少可选的 yt-dlp 只提示。预检只运行版本命令，不加载 `.env`、不建库、不启动服务，也不验证数据库或上游连接。未知命令或多余参数退出 2。

Mac 上先用 `uname -m` 和 `dotnet --info` 核对架构。Apple Silicon 原生环境对应 `osx-arm64`，Intel Mac 对应 `osx-x64`。使用本机 SDK 和媒体工具，在目标机器重新还原依赖，避免复制 Windows 的 `bin`、`obj` 或 `node_modules`。若使用 Homebrew，可运行 `brew install ffmpeg`，需要歌单解析时另装 `yt-dlp`。

API、Worker 和两个离线探针都能识别 `Ffmpeg__ExecutablePath`、`Ffmpeg__ProbeExecutablePath`。API 与 Worker 的歌单解析另读 `SourceDownload__YtDlp__ExecutablePath`。带目录的相对路径基于应用内容根，显式路径失效时应修正配置。裸命令优先查找 `PATH`，默认命令找不到时再查 `ShineMusicApi/tools/ffmpeg/bin` 或 `ShineMusicApi/tools` 下的本机文件，仅 Windows 自动追加 `.exe`。独立服务另用 `Archive__*` 和 `Jamendo__*` 配置。

完成下节配置后，按需选择一行执行。每条启动命令占用一个终端，按 `Ctrl+C` 停止。API 和 Worker 启动时会访问配置的数据库并初始化表，请先核对开发环境。

| 命令 | 运行内容 |
|---|---|
| `node scripts/local.mjs api` | 常用单进程开发，`127.0.0.1:5180`，运行全部后台任务。未提供 `Auth__SigningKey` 时使用开发启动配置 |
| `node scripts/local.mjs api-web` | 拆分开发的第一步，同一回环地址，只运行 HTTP 和非媒体任务 |
| `node scripts/local.mjs worker` | 拆分开发的第二步，等 `api-web` 完成初始化后再启动媒体任务 |
| `node scripts/local.mjs archive` 或 `node scripts/local.mjs jamendo` | 分别启动 [Archive](#archive-现场-flac-独立服务) 或 [Jamendo](#jamendo-独立艺人-flac-服务)，回环端口分别为 5192、5193 |
| `node scripts/local.mjs unm` | 运行本机 3010 端口的 UNM。首次使用先执行 `npm --prefix services/unm-playback ci` |

拆分前先停止单进程 API。在两个终端通过受控环境提供同一个 `Auth__SigningKey`，至少 32 个 UTF-8 字节。入口将这两个进程设为 `Development` 并禁用启动配置，保留传入的签名键。不要把签名键写在命令参数里。局域网真机联调请使用下节的原生 API 启动命令并核实监听地址。

### 基础设施与首次启动

本地 Compose 基础设施只发布到宿主机 `127.0.0.1`，包括 API 管理任务所用的 RabbitMQ 管理端口；API / Worker 按仓库现有方式直接在宿主机运行，并使用下面的 `.env` 凭据连接本机服务。生产环境使用[单机部署模板](#single-host)，API 和独立 Worker 读取同一份显式配置。

首次使用时，参照 `.env.example` 在仓库根目录创建忽略的 `.env`，为 PostgreSQL、Redis 和 RabbitMQ 分别填写独立的随机口令。已有 `.env` 应保留；不要直接用空模板启动服务。旧凭据生成脚本已移除。

PostgreSQL 的 `POSTGRES_PASSWORD`、Redis 的 `REDIS_PASSWORD` 和 RabbitMQ 的 `RABBITMQ_DEFAULT_PASS` 均支持自行设置的非空短密码，不要求固定长度或十六进制字符；使用长随机密码是建议做法。修改前先停止 API / Worker，修改后在它们各自的 PowerShell 窗口重新加载配置并启动应用。

PostgreSQL 连接字符串会自动处理密码中的分号和引号。Redis 当前使用逗号分隔的连接字符串，`REDIS_PASSWORD` 不支持逗号，加载器会明确提示；普通短密码无需特殊处理。

已有 PostgreSQL 用户需运行 `docker exec -it shinemusic-postgres psql -U shinemusic -d shinemusic`，在 `psql` 中输入 `\password shinemusic`，按提示输入新密码，完成后输入 `\q`，再将同一个值写入根 `.env` 的 `POSTGRES_PASSWORD`。Redis 则将新密码写入 `.env` 的 `REDIS_PASSWORD`，在仓库根目录执行 `docker compose up -d --no-deps --force-recreate redis`，让 Redis 重建容器后采用新值并继续使用原数据卷。已有 RabbitMQ 用户需先在本机管理台修改密码，再将同一个值写入 `.env`；仅修改 `.env` 不会更改 PostgreSQL 或 RabbitMQ 已有用户的密码。

Compose 自动读取仓库根目录 `.env`。启动前可用 `docker compose config --quiet` 验证配置；不要用普通的 `docker compose config`，它会显示解析后的值。API 和 Worker 在 `Development` 环境且能定位本仓库时，也会从根 `.env` 读取本地基础设施默认配置；`appsettings.Development.json`、User Secrets、环境变量和命令行的显式配置仍优先。API 的开发启动配置已指定 `Development`；其他环境须通过实际配置来源显式提供连接信息。旧环境加载脚本已移除。不要把口令放入命令参数、命令历史、日志或提交的配置文件。

macOS / Linux 首次运行时，准备好上述 `.env`，复制 `config/hosts.example.json` 到尚不存在的 `config/hosts.json`，编辑 `server.origin`，纯本机可用 `http://127.0.0.1:5180`。运行 `docker compose config --quiet && docker compose up -d`。仅在需要建库和交互创建管理员时运行 `dotnet run --project ShineMusicApi/ShineMusic.Api/ShineMusic.Api.csproj -- --create-database --create-admin`。随后使用上表的 `api` 命令。

下面按 PowerShell 编写，从仓库根目录执行；已存在的 `.env` 和 `config/hosts.json` 应保留，不覆盖为示例。

```powershell
# 1. 首次配置地址，再编辑 server.origin；纯本机开发可填 http://127.0.0.1:5180
if (-not (Test-Path -LiteralPath 'config/hosts.json')) {
    Copy-Item -LiteralPath 'config/hosts.example.json' -Destination 'config/hosts.json'
}

# 2. 按上一节准备 .env，然后启动仅限本机访问的基础设施
docker compose config --quiet
docker compose up -d

# 3. 首次初始化数据库、表和管理员；已有账号时不必重复创建
.\scripts\Initialize-Database.ps1

# 4. 启动本机 API；默认开发启动配置自动读取根 .env
dotnet run --project ShineMusicApi/ShineMusic.Api
```

另开终端，从仓库根目录启动 Web：

```powershell
Set-Location ShineMusicWeb
yarn install --frozen-lockfile
yarn dev
```

旧后台一键启动脚本已移除；按上述步骤在各自终端启动 API 和 Web，服务地址以实际启动输出为准。

App 使用另一个终端，从仓库根目录执行：

```powershell
Set-Location ShineMusicApp
yarn install --frozen-lockfile
yarn build:app
# 正式构建需要真实 HTTPS 地址，再经 HBuilderX 云打包。若使用本地 HTTP，改运行 yarn build:app:debug。

# 可选：同一目录内启动浏览器调试形态，默认 http://localhost:5173
yarn dev:h5
```

拆分 Worker 时，在 API 终端执行 `$env:Worker__Mode = 'web'` 后启动 API；在 Worker 的 PowerShell 终端设定 Development 环境后再启动 Worker。独立 Worker 不使用 API 的开发启动 profile，还须通过它实际读取的配置来源安全提供 `Auth:SigningKey`（环境变量名 `Auth__SigningKey`，至少 32 字节），并与 API 保持一致；只加载根 `.env` 不会提供这个键。具体启动命令与配置前置见 [后端与媒体 Worker](#backend)。两进程使用同一组本机基础设施凭据及媒体存储，只由 Worker 运行媒体任务。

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

参照 `.env.example` 安全创建临时凭据文件 `.env.next`（本机忽略规则覆盖该文件），为三个服务填写各自的新口令，再补上上述既有 hostname。不要输出文件内容。

备份验证完成并补齐 `.env.next` 后，保持 API / Worker 停止，先按新配置重建三个服务，收敛旧容器的全部网卡监听，并让 Redis 启用新口令。不要先启动仍绑定全部网卡的旧容器；只重建 Redis 也无法更新 PostgreSQL / RabbitMQ 的旧端口映射。显式指定 `--env-file .env.next`，不依赖根目录 `.env` 是否存在：

```powershell
docker compose --env-file .env.next config --quiet
docker compose --env-file .env.next up -d --force-recreate --no-build --pull never postgres redis rabbitmq
```

确认三个服务健康、仍挂载原命名卷、RabbitMQ 节点名未变，且实际端口绑定仅为 `127.0.0.1`。此时 PostgreSQL / RabbitMQ 数据卷中保存的口令仍是旧值，新环境变量不会覆盖它们；Redis 已采用 `.env.next` 中的新口令。继续保持 API / Worker 停止，通过仅限本机的连接逐一轮换：

1. PostgreSQL：运行 `docker exec -it shinemusic-postgres psql -U shinemusic -d shinemusic` 进入交互终端，在 `psql` 输入 `\password shinemusic`。按提示安全输入 `.env.next` 中新的 `POSTGRES_PASSWORD`（不会在终端回显），完成后输入 `\q`。
2. RabbitMQ：只从本机打开 `http://127.0.0.1:15672`，使用当前账号口令登录；在管理台为 `shinemusic` 用户设置与 `.env.next` 中 `RABBITMQ_DEFAULT_PASS` 相同的新值。
3. 验证 PostgreSQL / RabbitMQ 新凭据可用、旧凭据失效，Redis 新凭据可用且拒绝未认证请求；核对原有数据库、队列和 Redis 数据仍在。只有这些检查通过后，才将 `.env.next` 完整复制为根目录 `.env`，保留其中的三个新口令及既有 `RABBITMQ_HOSTNAME`，并将 `.env` 与临时凭据文件的文件权限限制为当前维护用户和必要的系统管理员可读。若已有 `.env`，先安全保留原凭据供维护回滚；不要打印或提交任何凭据。

运行 `docker compose config --quiet` 确认根目录 `.env` 可用，再在 API / Worker 各自终端确认配置来源与环境并启动应用，验证应用连接；仅改 `.env` 或重建容器不会更新已运行进程的配置。全部验证完成后删除 `.env.next`，安全保管备份。若 PostgreSQL 或 RabbitMQ 口令更新中断，保持 API / Worker 停止，先核实每个服务当前接受的口令，完成轮换、认证验证与 `.env` 同步后再恢复；不要通过删卷重新初始化来解决。初次部署若命名卷已有数据，也按本节处理。

`--create-admin` 会交互式询问邮箱 / 用户名 / 显示昵称 / 密码 / 确认密码；非交互场景可用环境变量 `ADMIN_EMAIL`、`ADMIN_USERNAME`、`ADMIN_NAME`、`ADMIN_PASSWORD`、`ADMIN_PASSWORD_CONFIRMATION`，两次密码必须一致。库尚未创建时可先加 `--create-database`。

本机默认开发环境可直接使用上面的 `dotnet run` 初始化命令。也可在 PowerShell 运行下面的脚本，由后端在 Development 环境读取现有根 `.env`，确保数据库存在，然后建表并交互创建管理员，完成后退出，不启动 API/Worker：

```powershell
.\scripts\Initialize-Database.ps1
```

脚本兼容 Windows 自带的 PowerShell 5.1 和 PowerShell 7，采用 UTF-8 BOM 保存以正确读取中文。初始化失败时会显示错误，交互终端等待按回车后结束；自动化调用可加 `-NoPause`，成功返回 0，失败返回非零退出码。

如果右键运行后窗口立即消失，或提示“禁止运行脚本”，先打开 PowerShell，再执行以下命令。`-NoExit` 保留窗口，`-ExecutionPolicy Bypass` 仅用于新启动的这一个进程，不修改系统或当前用户的永久执行策略：

```powershell
powershell.exe -NoProfile -NoExit -ExecutionPolicy Bypass -File "C:\Learn\ShineMusic\scripts\Initialize-Database.ps1"
```

其他检出位置请替换上述绝对路径。若错误仍存在，保留窗口中的错误信息再排查数据库或 SDK 配置；脚本不会自动启动数据库。

如果终端当前位于 `ShineMusicApi/ShineMusic.Api`，可直接执行 `..\..\scripts\Initialize-Database.ps1`；也可用脚本的绝对路径，从任意目录调用。

也可从仓库根目录在**同一个 PowerShell 窗口**手工依次执行（换窗口后需重新加载）：

```powershell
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

## 提交前 CI 预检

[GitHub 工作流](.github/workflows/ci.yml) 直接执行各工程现有命令。PR 到 main 使用 `quick`，比较基线与检出提交。后端改动运行后端测试，前端改动同时检查 App 和 Web，App 变更还运行 H5。UNM 改动会选中后端和 UNM。公共配置、未知路径或无法判定差异时执行全部功能检查。推送 main 使用 `full`，手动 `preflight` 与其等价。手动 `scale` 只运行后端规模专项及公共检查，其他模式均检查契约并排除规模用例。

`ShineMusicApi/` 变更和全功能检查会在 Windows、macOS 运行本机入口测试、`doctor` 预检、.NET 10 构建与离线专项。Ubuntu 继续运行后端集成测试。三个系统均检查媒体工具和测试报告，编译两个探针并执行 `--check-tools`，随后用独立包目录按运行器本机 RID 还原和发布 Archive、Jamendo。两种 Mac 架构的交叉发布可按下方命令分别验证。

从根目录运行以下命令。计划只比较已提交的版本，工作树中的新增和修改需另跑对应专项。可以在 `quick` 后加 40 位基线提交 SHA。检查计划、链接、部署预检测试和结果汇总独立于业务测试。

```powershell
node scripts/ci/plan.mjs quick
node --test scripts/ci/plan.test.mjs
node --test scripts/local.test.mjs
node --test deploy/check-host.test.mjs
node scripts/check-readme-links.mjs
npm --prefix services/unm-playback ci
npm --prefix services/unm-playback test
```

提交前检查 `git status --short`、`git diff --check` 以及待提交的新文件清单。链接检查接受未忽略的新文件，仍要从独立检出复跑，避免本机存在而漏交。UNM 需同时交付源码、测试、包描述和锁文件。不要整目录加入本地报告、音源调研副本或运行数据。

用 VS Code 打开仓库根目录时，[工作区设置](.vscode/settings.json) 默认选择 [ShineMusic.slnx](ShineMusicApi/ShineMusic.slnx)。如果 C# Dev Kit 的还原日志里出现 `logs/local/` 下的旧项目副本，先运行 `Developer: Reload Window`。若仍加载临时解决方案，用 `.NET: Open Solution` 选择 `ShineMusicApi/ShineMusic.slnx`。可从仓库根目录运行 `dotnet restore ShineMusicApi/ShineMusic.slnx --force` 单独复核正式项目。

日常改动按范围执行现有命令，从仓库根目录运行后端检查：

```powershell
dotnet build ShineMusicApi/ShineMusic.slnx
dotnet test ShineMusicApi/ShineMusic.Tests/ShineMusic.Tests.csproj
dotnet test ShineMusicApi/tools/ToolTests/ToolTests.csproj --configuration Release
dotnet run --project ShineMusicApi/tools/ContractGenerator -- --check
dotnet run --project ShineMusicApi/tools/NeteaseProbe/NeteaseProbe.csproj -c Release -- --check-tools
dotnet run --project ShineMusicApi/tools/PlaybackProbe/PlaybackProbe.csproj -c Release -- --check-tools
```

两个独立服务在主解决方案之外。[Archive 包源](services/archive-lossless/NuGet.Config) 和 [Jamendo 包源](services/jamendo-lossless/NuGet.Config) 已配置 nuget.org，以便 SDK 获取目标架构包。以下框架依赖发布示例使用 Apple Silicon。Intel Mac 将两处 `osx-arm64` 换成 `osx-x64`。对 Jamendo 使用 `services/jamendo-lossless/JamendoLossless.csproj`。目标机需要 .NET 与 ASP.NET Core 10。

```sh
dotnet restore services/archive-lossless/ArchiveLossless.csproj -r osx-arm64 -p:SelfContained=false
dotnet publish services/archive-lossless/ArchiveLossless.csproj -c Release -r osx-arm64 --self-contained false --no-restore
```

复验本轮上传、播放与元数据并发修复时，先按“后端验收与测试隔离”节准备一次性测试库和媒体依赖。在根目录运行 `dotnet build ShineMusicApi/ShineMusic.slnx -c Release` 后执行以下命令。

```powershell
$filter = 'FullyQualifiedName~CatalogMetadataMaintenanceTests|FullyQualifiedName~LibraryUploadIdempotencyTests|FullyQualifiedName~UploadFileIdentityTests|FullyQualifiedName~PlaybackTicket|FullyQualifiedName~ApiEndpointCoverageTests|FullyQualifiedName~StreamDeliveryReadbackTests|FullyQualifiedName~OperationLoggingPrivacyTests|FullyQualifiedName~AdminImportUserUploadIsolationTests|FullyQualifiedName~AdminImportRematchTests|FullyQualifiedName~LocalCatalogRoundTripTests'
dotnet test ShineMusicApi/ShineMusic.Tests/ShineMusic.Tests.csproj -c Release --no-build --filter $filter
```

本轮 P1 数据回归在同一测试隔离环境中运行；先构建最新测试程序集，再核对点歌并发写入、API/Worker 初始化锁与个人曲库稳定分页：

```powershell
dotnet build ShineMusicApi/ShineMusic.Tests/ShineMusic.Tests.csproj -c Release
dotnet test ShineMusicApi/ShineMusic.Tests/ShineMusic.Tests.csproj -c Release --no-build --filter 'FullyQualifiedName~SongRequestWriteIntegrityTests|FullyQualifiedName~SongRequestPublicationConflictTests|FullyQualifiedName~SchemaInitializationConcurrencyTests|FullyQualifiedName~UserLibraryPaginationTests'
```

客户端新增专项分别为 Web 的 `node --test scripts/test-catalog-editor.mjs` 与 App 的 `node --test scripts/test-player-lifecycle.mjs scripts/test-user-library.mjs`，均在对应工程目录执行，现有 CI 的 `scripts/test-*.mjs` 入口会自动包含它们。

前端检查在对应工程目录执行 `yarn typecheck`，并按受影响流程选择 `package.json` 中现有回归命令。App 构建用 `yarn build:app`，Web 构建用 `yarn build`；App 的 `yarn test:e2e` 提供 H5 浏览器回归。后文各工程说明列出专项命令。

环境要求：.NET 10、Node 22、Yarn；数据库或媒体检查需要 FFmpeg／ffprobe。设置 `SHINEMUSIC_TEST_POSTGRES_CONNECTION` 时必须使用专用测试库；未设置时，相关测试需要 Docker 已启动且本机已有 `postgres:16-alpine` 镜像。前端依赖按锁文件安装，浏览器检查另需安装相应 Chromium。不要使用开发数据库运行破坏性测试。

验证必须针对最新源码执行；单独使用 `dotnet test --no-build` 可能运行旧程序集。报告实际执行的命令、通过/失败情况及未验证的范围。Windows 本地检查不能替代 Linux、真实账号、APK 原生能力或真机验收。

<a id="single-host"></a>

## 单机生产部署与恢复

这套模板面向一台 Linux 服务器。Caddy 终止 HTTPS，转发到 `127.0.0.1:5180`。API 同域托管 Web，后台模式为 `web`。独立 Worker 固定运行媒体组。两个进程共享 PostgreSQL、Redis、RabbitMQ、持久文件和网易凭据目录。Compose 只运行四个回环服务，UNM 由宿主机单独运行。公网只开放站点的 HTTPS 和证书签发、跳转所需的 HTTP 入口。

**升级前注意**　Production 默认监听从所有网卡改为回环。先准备反向代理、显式 Redis 和正确的后台模式再升级。其他已规划好网络隔离的拓扑可以显式覆盖 `Kestrel__Endpoints__Http__Url`，同时需调整本模板的回环检查。没有指定模式时 API 仍以单体运行。禁止把 `all` 的 API 与独立 Worker 一起启动。

### 目录与配置

使用非特权用户和组 `shinemusic`。每版放在独立目录，`/opt/shinemusic/current` 指向当前版根目录。

使用现有 systemd 模板时，发行目录保留 `deploy/check-host.mjs`、`ShineMusicApi/ShineMusic.slnx`、API 项目中的 appsettings、`config/hosts.json`、Web 产物和下方 publish 输出。模板的启动预检依赖此布局。两个 .NET 进程均从 API 项目目录启动。服务用户只需读取发行目录，并能写入 API 项目下的 `logs/` 和下表中的运行目录。独立分发 Worker 时的配置方式见[后端与媒体 Worker](#backend)。

| 配置来源 | 部署值及用途 |
|---|---|
| [站点地址](config/hosts.example.json) 与 [Caddyfile](deploy/Caddyfile) | 每个版本从受控配置提供 `config/hosts.json`，将 `server.origin` 设为实际 HTTPS 源。Caddy 站点名改成同一个域名，DNS 指向本机，持久化证书目录。 |
| [基础设施模板](.env.example) | 复制到仓库外的 `/etc/shinemusic/infra.env`。分别设置 PostgreSQL、Redis、RabbitMQ 的随机口令，升级沿用原 RabbitMQ 节点名和 Compose 项目名。 |
| [运行模板](deploy/runtime.env.example) | 复制到 `/etc/shinemusic/runtime.env`，供两个 .NET 单元读取。两份 env 文件仅 root 可读写，逐项替换占位符，systemd 不会展开另一份文件的变量。可选用独立随机十六进制串避免连接串分隔符。签名键至少 32 个 UTF-8 字节，跨进程、跨版本保持一致。 |
| 连接与缓存 | `Database__ConnectionString`、`Redis__ConnectionString`、`RabbitMQ__Password` 与上述口令对应。默认均连接回环。除 Development、Testing 和一次性管理命令外，缺 Redis 配置会阻止启动。启动日志记录缓存实现，未配置时开发与测试使用各自的进程内缓存。配置存在并不证明服务在线。 |
| 共享持久目录 | `/var/lib/shinemusic/{library,quarantine,netease}` 分别用于曲库、隔离文件与加密凭据。将 `/var/lib/shinemusic` 和 `/var/cache/shinemusic` 配置为独立持久挂载点，先完成磁盘及 `/etc/fstab` 或等效的挂载配置，再启动服务。API 和 Worker 会在启动前检查实际挂载状态，避免向根盘下意外创建的空目录写入曲库。两个进程必须看到同一批文件。凭据目录及其密钥一并保护，不能放在静态站点中。 |
| 可重建缓存 | `/var/cache/shinemusic/{source-playback,temporary-playback}` 两目录独立，替代播放目录仅供一个 API 使用。Redis 持久卷保留，按 TTL、命中率与内存占用监控容量，缓存不计入曲库备份。 |
| 辅助服务 | 网易增强服务使用回环端口 3001，UNM 使用 3010。停用时将对应的 `SourceDownload__NeteaseEnhanced__Enabled` 或 `SourceDownload__PlaybackFallback__Enabled` 设为 `false` 并跳过该服务。 |

### 构建与启动

构建机需 .NET 10 SDK、Node 22、Yarn 1 和 npm。服务机安装 ASP.NET Core 10 运行时、Node 22、FFmpeg/ffprobe、Docker Compose、systemd 和 Caddy。核对单元文件中的 `/usr/bin/node` 与 `/usr/bin/dotnet`。从新版本根目录构建，保留产物相对路径。不要在运行中的版本里重装依赖。

```bash
dotnet publish ShineMusicApi/ShineMusic.Api/ShineMusic.Api.csproj -c Release -o publish/api
dotnet publish ShineMusicApi/ShineMusic.Worker/ShineMusic.Worker.csproj -c Release -o publish/worker
(cd ShineMusicWeb && yarn install --frozen-lockfile && yarn build)
npm --prefix services/unm-playback ci
node --test deploy/check-host.test.mjs
```

首次部署先创建用户、配置上表各项并准备数据盘，确认两个挂载点确已挂载。以下为启用全部服务时的示例，在当前版根目录由管理员执行。`/etc/shinemusic` 和环境文件由 root 所有，环境文件权限为 `0600`，只在仓库外编辑并填入真实值。发行目录必须包含 `deploy/check-host.mjs`、`deploy/runtime-paths.mjs` 和 `deploy/backup-files.mjs`。采用自定义持久目录或缓存目录时，同时调整 API、Worker 两个 systemd 单元中的 `mountpoint` 检查，使其检查真实数据盘挂载点。已有站点应合并 Caddy 配置，避免覆盖其他域名。Caddy 域名与 `config/hosts.json` 的正式 `server.origin` 必须相同，`music.example.org` 仅为示例值。

```bash
install -d -o root -g root -m 0700 /etc/shinemusic
install -o root -g root -m 0600 .env.example /etc/shinemusic/infra.env
install -o root -g root -m 0600 deploy/runtime.env.example /etc/shinemusic/runtime.env
# 由管理员编辑上述两个 /etc 文件，填入独立随机凭据
mountpoint --quiet /var/lib/shinemusic
mountpoint --quiet /var/cache/shinemusic
install -d -o shinemusic -g shinemusic -m 0700 ShineMusicApi/ShineMusic.Api/logs \
  /var/lib/shinemusic/library /var/lib/shinemusic/quarantine /var/lib/shinemusic/netease \
  /var/cache/shinemusic/source-playback /var/cache/shinemusic/temporary-playback
docker compose --env-file /etc/shinemusic/infra.env config --quiet
docker compose --env-file /etc/shinemusic/infra.env up -d --build --wait
install -m 0644 deploy/shinemusic-*.service /etc/systemd/system/
systemctl daemon-reload
systemctl enable --now shinemusic-unm.service
curl -fsS http://127.0.0.1:3010/health
systemctl enable --now shinemusic-api.service
curl -fsS --retry 15 --retry-connrefused http://127.0.0.1:5180/health
systemctl enable --now shinemusic-worker.service
caddy validate --config /etc/caddy/Caddyfile
systemctl reload caddy
# 从外部网络核对实际域名、证书和反向代理后再接入真实流量
curl --fail --show-error https://music.your-real-domain.example/health
```

首次建管理员时，Production 不读取仓库 `.env`，不要直接在登录 shell 中运行程序创建账号。使用 systemd transient service 安全加载 root-only 环境文件并分配交互终端。密码通过提示输入，不放入 shell 历史、命令参数或环境文件。

```bash
sudo systemd-run --wait --pty --collect --unit=shinemusic-create-admin \
  --property=User=shinemusic --property=Group=shinemusic \
  --property=WorkingDirectory=/opt/shinemusic/current/ShineMusicApi/ShineMusic.Api \
  --property=EnvironmentFile=/etc/shinemusic/runtime.env \
  /usr/bin/dotnet /opt/shinemusic/current/publish/api/ShineMusic.Api.dll --create-admin
```

Compose 首次创建业务库，已有数据库升级前先备份。Caddy 需提前安装并启动。外部健康检查同时验证域名、DNS、TLS 证书与反向代理，不成功时不要切入流量。启动校验不代替网络依赖检查.

[启动预检](deploy/check-host.mjs) 以服务账号检查生产环境、域名、监听地址、模式、必要配置及五个目录的权限和相互隔离，只报告错误键名。它和 `/health` 都不能代替依赖验收。检查 Compose 的健康状态和三个命名卷、API 与 Worker 启动日志中的模式和缓存类型，再用专用测试账号验证登录、上传、隔离区读取、Outbox 派发、单次消费、落库与 HTTPS Range 播放。在预发环境分别重启进程，核实任务只在租约过期后恢复，检查重试和死信，并用第二个测试 API 验证 Redis 缓存失效传播。

### 备份、演练与回退

1. 升级前暂停入口，排空队列并记录未完成任务、Outbox 和死信数量。先停止 API，再停止 Worker，确认写入停止。记录版本、镜像标识、数据卷和节点名，保存上一版配置。保留 `postgres-data`、`redis-data`、`rabbitmq-data`，不要执行删除卷的操作。需要卷快照时先按服务要求完成一致性停机。
2. 在受限备份目录使用下列 Linux 命令。把数据库归档与同一时间点的曲库、隔离区及凭据一起保存。对站点和运行配置另作加密备份，连同校验清单异地留存。缓存可以重建。未排空的 RabbitMQ 卷需保留同一节点身份，不能只靠数据库归档假定已发布消息仍在。

```bash
set -eu
umask 077
backup=$(mktemp -d /srv/backups/shinemusic.XXXXXXXX)
docker exec shinemusic-postgres pg_dump -U shinemusic -Fc shinemusic > "$backup/db.dump"
docker exec -i shinemusic-postgres pg_restore --list < "$backup/db.dump" > "$backup/contents.txt"
sudo systemd-run --wait --pipe --collect --unit=shinemusic-file-backup \
  --property=EnvironmentFile=/etc/shinemusic/runtime.env \
  /usr/bin/node /opt/shinemusic/current/deploy/backup-files.mjs "$backup"
(cd "$backup" && sha256sum db.dump library.tar quarantine.tar netease.tar roots.json > SHA256SUMS)
```

3. 在隔离演练机用同一 PostgreSQL 大版本、独立空卷及同名数据库角色，先校验备份，再恢复到全新数据库和空目录。以下在备份目录操作，容器名专指演练实例。测试配置只连接演练数据库、隔离 Redis/RabbitMQ 和恢复目录，重新核对目录属主和权限，不启用真实账号或外发任务。

```bash
set -eu
sha256sum -c SHA256SUMS
docker exec shinemusic-drill-postgres createdb -U shinemusic -T template0 shinemusic_restore
docker exec -i shinemusic-drill-postgres pg_restore -U shinemusic --exit-on-error -d shinemusic_restore < db.dump
restore=$(mktemp -d /srv/restore/shinemusic.XXXXXXXX)
mkdir -p "$restore/library" "$restore/quarantine" "$restore/netease"
tar -xf library.tar -C "$restore/library"
tar -xf quarantine.tar -C "$restore/quarantine"
tar -xf netease.tar -C "$restore/netease"
```

文件备份读取与服务相同的运行配置，分别归档实际生效的曲库、隔离区和网易凭据根目录，包含目录链接指向的内容；临时播放缓存不归档。`roots.json` 记录备份来源。恢复演练时将 `Storage__LibraryRoot`、`Storage__QuarantineRoot`、`SourceDownload__NeteaseEnhanced__CredentialDirectory` 指向上述全新目录，并依据清单核对来源；不要直接写回旧主机的绝对路径。备份输出必须在所有持久目录及其内部链接目标之外。

4. 对照备份时的记录核查曲目和任务数量、抽样文件哈希、登录、播放、重启与租约恢复。升级失败时先停两端，兼容的数据库可切回旧版和对应配置。若结构或文件已不兼容，切换到同一快照恢复出的数据库、文件及队列，核对任务后再开放入口。保留失败现场和新写入数据，避免覆盖原库。

## 地址配置

**主要业务 API 地址在 `config/hosts.json` 的 `server.origin` 维护**：换成自己的服务器时，生产填写 `https://域名`，开发联调可用 `http://开发机IP:端口`，App 默认内置地址、H5 dev 代理、Web 后台 dev 代理、后端 CORS 白名单、邀请邮件链接、Swagger 服务器地址由此派生。API 托管的 Web 生产构建默认使用当前访问来源，独立站点可用 `SM_WEB_API_BASE` 显式指定 API。前端显式环境配置和运行时地址覆盖的优先级见本文 App 与 Web 章节；公网出口查询方式见下方日志说明。配置里不需要填写随 DHCP / 网卡变化的客户端内网 IP。修改构建时地址后，需要重启开发服务或重新构建发布对应前端。

| 字段 | 作用 |
|---|---|
| `server.origin` | 共享的服务器地址。正式 App 必须使用 HTTPS，可用 `SM_APP_RELEASE_ORIGIN` 单独指定。改后重跑 `yarn build:app` 再打 APK；App dev server 监听该文件会自动重启，Web dev server 需手动重启 |
| `local.apiPort` / `local.appApiPort` | 后端端口（默认 5180）；仅在 `origin` 未配置、纯本地开发（无服务器）时作为回退使用 |
| `local.webPort` | Web 前端 dev server 端口（默认 5174，后端据此放行 CORS） |

旧版字段 `local.lanIp` / `apiHost` / `server.webOrigin` / `apiOrigin` / `appApiOrigin` 已从模板移除，代码仅作兼容回退读取；新部署不需要填写它们。若只想纯本地跑（后端就在本机、没有公网入口），把 `origin` 填成 `http://127.0.0.1:5180`，或留空让代码回退到 `127.0.0.1:appApiPort`。

## 外部下载来源与保留工具

2026-12-07 退役了原有 12 个音乐下载实现。本次按源码方式新增网易接入：`services/netease-enhanced/upstream` 保存 api-enhanced 官方发布的 `4.42.0` JavaScript 源码，版本与已核验的 SHA-512 记录在 `UPSTREAM.json`。ShineMusic 的新适配器复用 `netease` 标识，接通搜索、详情、按需取链和现有下载/校验/导入流水线；其他旧提供方仍保持退役。

仓库运行配置启用 `SourceDownload:NeteaseEnhanced`，默认请求 `http://127.0.0.1:3001`。先运行 `docker compose up -d --build netease-enhanced` 从本仓库源码构建服务，再启动 API/Worker。镜像构建与健康检查见 [源码服务说明](#netease-service)。不含该配置节时新实现默认关闭，旧 `SourceDownload:Netease` 键不能启用它。

本机使用：按“本地运行”节分别启动基础设施、API 和 Web，以管理员登录 Web 后台（默认 `http://127.0.0.1:5174`），进入「音源采集 → 音源抓歌」，选择网易云并搜索。结果行的「播放」直接加载外部完整音频，不创建曲库条目；完整加载后可暂停和拖动，切换歌曲、离页或退出账号会停止并清理。勾选后点击「下载选中」则创建下载/入库任务；未自动发布的条目到「入库审核 → 导入审核」处理。

需要登录态时，在 Web 或 App 的「音源抓歌」页面点击「扫码连接」，使用网易云音乐扫码并确认。Cookie 由服务器加密保存，前端只收到账号状态；「断开连接」会清除已保存登录态，并屏蔽配置中的旧 Cookie。API 与独立 Worker 必须共用 `SourceDownload:NeteaseEnhanced:CredentialDirectory` 目录及其中的密钥，默认路径相对后端 ContentRoot 解析。首次保存前仍兼容进程环境变量 `SourceDownload__NeteaseEnhanced__Cookie`，配置变更后需重启相应进程。凭据不写入仓库或请求 URL，也不转发到音频 CDN。接入使用网易接口，显式关闭上游自动换源。资源仍受账号权限、单曲版权及网络影响；试听片段被拒绝，完整音频继续经过实际码率、时长和完整解码校验，搜索成功或取得直链不代表已入库。

已有曲库、媒体文件和上传/播放流程保留。缺失来源的历史任务不再认领、自动补投或手动重试；启用新 `netease` 来源后，网易任务按现有调度与重试规则处理。独立的歌词、歌单及榜单元数据读取仍可使用。

`ShineMusicApi/tools/yt-dlp.exe` 仅保留给独立歌单元数据解析器；`SourceDownload:YtDlp:CookiesFile` 默认留空，提供 Cookie 不会注册音乐下载来源。相对路径按后端 ContentRoot 解析；缺少文件时告警后继续匿名解析。本地 Cookie 文件受 Git 忽略，退役操作不读取或删除操作者已有凭据。

未使用的通用 HTTP 取链解析器及端点健康配置、yt-dlp 的音乐搜索/详情/下载方法和旧音源名称映射已移除；独立歌单解析、iTunes 补全与启用的歌词链继续使用。网易匿名搜索、详情和免费曲目下载可分别验证，但无需 Cookie 不代表商业曲目普遍可下载；无损能力以实际文件探测为准。下载取链与播放取链使用不同接口，详见[源码服务说明](#netease-service)。

## 原件导出与私有存储

Web 管理后台曲库列表可“下载原件”；App 的本人私有曲目列表也提供下载入口，Android 通过系统保存选择器写入用户指定位置。管理员接口为 `GET /api/v1/admin/tracks/{trackId}/original`（仅公开曲目），本人接口为 `GET /api/v1/me/library/{trackId}/original`（仅本人有效私有曲目）。两者保留原始字节和已有标签，支持 Range/条件请求；历史未标记原件不会自动开放导出。Android 保存流程已做合成原生桥回归，仍须 HBuilderX 真机验收；iOS 原生保存尚未实现。

`LibraryWorkflow:MaxPrivateOriginalBytesPerUser` 默认 `0`，表示不限额；设为正整数则按每用户保留的原件字节限额，支持环境变量 `LibraryWorkflow__MaxPrivateOriginalBytesPerUser`。计量读取实际文件长度并按同用户内容去重，回收站、退休原件和待审快照在释放前仍计入。`GET /api/v1/me/library/storage` 可查询本人占用和剩余量。该限额不包含转码副本及下载隔离区。

HTTP 下载通过不可变前缀快照支持跨 Worker 恢复，强 ETag、资源上下文或前缀校验不满足时从头下载；多 Worker 需要共享数据库和隔离存储。检查点快照总量默认上限 1 GiB、单文件 256 MiB、最长保留 24 小时，不包含硬退出遗留的其他隔离文件。

## 管理员删除曲库歌曲

曲库管理的删除接口 `DELETE /api/v1/admin/tracks/{trackId}` 仅管理员可调用。删除歌曲本身、歌词、媒体资产记录、收藏、歌单曲目关系、评论及点赞等直接业务关联，并在数据库提交后删除未被共享引用的正式音频及封面；其他歌曲、专辑或审核快照仍引用的文件保留。播放历史、导入记录、审核记录、点歌匹配和通知按管理员确认的范围保留，不执行历史关联清理。导入审核页的“移除”仅隐藏导入记录，与删除正式曲目不同。文件清理失败会记录日志，残留可通过存储治理处理。

## 导入评分、发布与恢复

当前导入信息评分采用 V2 八维规则：标题 20、艺人 20、专辑 10、时长 15、地区 5、发行年份 10、封面 10、歌词 10，合计 100。权重来自 `SourceDownload:ScoreWeights`，启动时要求各项非负且总和为 100；匹配证据、资料来源与人工核验共同影响得分，存在文本或文件不等于内容已核实。分数表示信息评分，不是音质分或正确率。

仓库 `appsettings.json` 当前为音源抓歌配置 `SourceDownload:AutoPublishThreshold=90`。管理员本地上传完成媒体处理后等待手动入库，不再由后台按分数自动发布或自动发布重试；保留的 `LibraryImport:AutoPublishThreshold=75` 配置不再触发本地上传直通。外部音源的自动发布仍按有效配置及身份、质量规则执行。

达到阈值后仍需通过独立的发布条件：信息来源和目标身份核验、阻断冲突检查、必要资料、转码及音频交付检查、有效执行租约等。人工发布与自动发布共用发布服务；`forceFulfill` 只影响点歌联动，不能跳过发布前置条件。公开曲库的“核心资料缺失”筛选检查标题、艺人、专辑、有效年份和曲目或专辑封面，曲序、碟序及流派属于可选资料。

点歌创建、两条重开入口、撤回、管理员状态更新及发布联动共用 [SongRequestWrites](ShineMusicApi/ShineMusic.Service/Library/SongRequestWrites.cs)。同一归一化标题、艺人和专辑只允许一条非 `declined`/`withdrawn` 需求，未填专辑的 NULL 与空字符串使用同一键；创建或重开冲突返回 409。两条重开入口均要求原因并清除旧管理员备注。管理更新与发布竞争时，只有获胜事务写入事件、通知和审计；相同管理更新或同曲发布重试不重复产生副作用。发布联动与曲目发布共用事务，已关闭需求和已满足需求的其他曲目不能被覆盖。

评分变更支持先预览、再显式应用：管理员接口为 `POST /api/v1/admin/import-items/rescore`，字段核验为 `POST /api/v1/admin/import-items/{itemId}/verify-score`；命令行入口见 [后端与媒体 Worker](#backend)。重评分更新评分与证据，不直接修改公开曲目或触发发布；已发布条目的原发布评分留存供追溯，变更中的并发条目会跳过或返回冲突。

自动发布的临时存储、数据库或处理器故障有独立的持久化重试记录。同一份输入最多记录 3 次失败，前两次按 5 分钟、10 分钟安排重试；业务条件不满足时转人工审核，耗尽后停止自动重试。相关元数据修改会使旧失败决定失效，发布重试不会混用音频处理重试计数。下载诊断按解析、候选筛选、下载和音频校验阶段记录固定错误码与计数；没有候选时不凭空认定版权或权限原因。

通用下载框架保留有界重试、租约、诊断和候选恢复；新接入的 `netease` 只提供资源候选，身份、媒体质量和发布判定仍由现有规则执行。其余退役来源的历史任务继续只读保护。

## 日志输出

后端控制台默认输出带时间的单行轻量日志：启动环境、Worker 模式、初始化耗时和日志目录，以及宿主报告的实际监听地址、就绪与正常停止提示。普通成功请求、Debug 打点和逐条 SQL 不输出到控制台；Warning / Error（包括后台任务失败与重试）仍可见。修改后需重启 API；独立 Worker 复用同一份配置，启动提示同样可见。

失败请求和普通慢请求复用一条操作摘要，包含方法、安全路径、状态码、耗时和 `TraceId`，可用来关联文件日志及接口错误响应。慢请求阈值默认 2000 毫秒，可通过 `Logging:Requests:SlowRequestThresholdMs` 或环境变量 `Logging__Requests__SlowRequestThresholdMs` 设置为正整数。音视频、二进制及带下载/Range 响应头的文件传输、multipart 上传不按完整传输耗时触发慢请求告警，失败仍按状态记录。

API 分类文件位于 `ShineMusicApi/ShineMusic.Api/logs/` 下的 `operations/`、`auth/`、`errors/`、`debug/` 和 `app/`，继续按日期滚动，默认保留 30 天。普通操作摘要仍写 `operations/`，异常栈聚合到 `errors/`；独立 Worker 保持原有控制台日志机制，不额外注册文件提供器。

逐条 SQL 已改为 Debug，默认不写控制台或文件。需要排查时，可在启动 API 的 PowerShell 窗口临时只开启文件 SQL 日志（写入 `logs/data/`，不放开控制台）：

```powershell
$env:Logging__File__LogLevel__DataExecution = 'Debug'
dotnet run --project ./ShineMusicApi/ShineMusic.Api
# 排查结束后 Ctrl+C 停止，再移除开关并重新启动：
Remove-Item Env:Logging__File__LogLevel__DataExecution
```

单独把 `DataExecution` 设为 `Information` 不会开启 SQL 明细，需显式允许 Debug。文件 SQL 日志仍只记录参数化语句和参数名，不记录参数值；不要长期打开明细日志。

管理后台登录与操作日志将“访问 IP”“公网出口 IP”“本机内网地址”分列展示，并保存、展示两类采集的状态、实际采集时间及可确定的失败原因。“访问 IP”固定使用后端经可信代理处理的请求来源 `client_ip`，可能是代理出口。原有字段名 `direct_ip`、`public_ipv4` 保留兼容，公网探测不覆盖访问来源。客户端辅助信息不用于身份校验或限流。

Web 与 App 通过 `https://ipv4.icanhazip.com` 查询该次请求的公网 IPv4 出口，不携带业务认证头或 Cookie，最多等待 10 秒。查询遵循客户端当前网络路由，可能得到代理或 VPN 出口；成功不代表已经绕过代理。当前客户端不使用 `VITE_DIRECT_IP_PROBE_URL`。后端保留可选的受保护探测凭据接口，供兼容客户端使用。

公网探测成功结果缓存 60 秒、失败结果缓存 5 秒，复用缓存保留实际采集时间，并在登录/写请求中上报地址、状态及时间。探测失败后业务请求继续，首次采集较慢时会增加等待时间。只保存实际取得的合法地址，不以请求来源或旧缓存冒充本次公网出口。

Web / H5 收集 WebRTC 公开的本机 host 候选，直到采集结束或达到 500 毫秒时限，按收到的顺序去重，最多保留 16 个地址；达到时限时保留已取得的候选。仅接受 `192.168/16`、`10/8`、`172.16/12` 的规范 IPv4，不使用 STUN/TURN、媒体权限、网段扫描或 mDNS 解析。浏览器可能隐藏部分地址，候选可能包含虚拟网卡，不能据此确定 Wi-Fi 或默认网卡。原生 Android 沿用启用且非虚拟的 Wi-Fi/以太网接口采集，iOS 原生未提供该能力。新列表通过 `X-Client-Local-IPv4s` 上报并存入 `local_ipv4s_json`，日志 API 输出 `localIpv4s`；旧 `local_ipv4` 及其请求头保留首个地址兼容，历史记录回退展示旧单地址。后端不从请求来源推断本机内网地址。

历史日志保持原值，新加元数据为空时显示“历史未记录”，不回填或推断旧记录。更新并重启 API 后会幂等补齐两张审计表的可空列；重新构建发布 Web 后刷新页面，原生 App 需重新构建安装。只有更新后的新登录/操作才会保存新采集状态。

操作日志和 `Debug.Request` 仅记录请求路径及有效的正整数 `page` / `pageSize`，其余查询参数（包括媒体 `access_token`、搜索词等）不写入这两类日志；原始请求仍正常传递给业务和鉴权。SQL 执行日志保留参数化语句及参数名，不记录参数值；原始 SQL 中自行拼接的字面量不在此处解析，数据访问仍应使用参数化查询。方法、用户标识、状态码、耗时及操作日志的 traceId 保留，既有历史日志不会因修改自动清理。

## 本地批量上传与内置歌词

在 App「我的曲库 → 上传」或管理员导入页面，一次选择音频和对应的 `.lrc` / `.txt` 歌词。例如 `刘诗诗 - 等你的季节.flac` 与 `刘诗诗 - 等你的季节.lrc`，文件顺序不限。服务端按忽略大小写的同名主干配对；同一主干出现多份歌词（包括同时提供 LRC 和 TXT）或多个音频争用歌词时返回 400，请先消除歧义。歌词文件当前上限为 512 KB，未配对歌词不会入库；没有歌词也可上传音频。

本地导入取得歌词后，会把原文（包括 LRC 时间轴）写进音频标签，并补齐缺失的歌名和歌手标签；已有歌名、歌手保留。缺少身份标签时，从原始上传文件名的 `歌手 - 歌曲名` 解析入库，界面仍分别展示歌名与歌手。内部存储使用隔离 ID / 内容哈希键，避免同名覆盖，不用展示名作物理唯一键。歌词来源沿用「已有内嵌 → 同名旁挂 → 外部补全」顺序；已有内嵌原文优先于新旁挂歌词。

合成只改标签，保留音频编码；成功写入后读回歌词、完整解码校验、重算最终 SHA-256 与大小，再存储一个包含歌词的原始音频文件，配对用 LRC 临时文件随后清理。数据库保留歌词索引供播放器读取，无需用户另行维护旁挂文件。播放兼容缓存仍按现有规则生成，不属于第二份原始文件。不能保留歌词标签的格式会处理失败，不会冒充合成成功；已用真实 FLAC、MP3、M4A 验证，其他格式未逐一验收。第三方播放器是否滚动显示取决于其对内置 LRC 文本的支持。

本人私人歌曲重新上传相同音频并携带同名歌词时，不再被上传阶段的哈希去重直接跳过。确认同曲、同音质且采用旁挂歌词后，会保留曲目 ID、替换活动原始音频并同步播放器歌词；旧资产进入现有回收流程。带歌词但音质更低的版本进入私人确认，避免降低已有原件音质。管理员上传完成后停在待入库，保留去重和评分信息。

Web 与 App 管理员导入页提供「重新匹配入库」按钮。确认后调用 `POST /api/v1/admin/library/import-items/rematch-publish`，仅重新检查状态为“未审核”的管理员导入记录，不受当前分页、筛选或勾选限制。处理会重新补全歌词与元数据、重算并持久化评分，并检查媒体、身份冲突及发布条件，再尝试入库；逐条失败继续，并在结果中显示具体原因。已审核（可发布）、已发布、已拒绝、用户私人上传和正在处理的条目不在本次处理范围。仅点击确认才执行，上传与打开页面不会触发。本地管理员导入需要达到 `LibraryImport:AutoPublishThreshold` 并具备歌名、艺人、专辑、发行年份、封面、时长和有效音频；外部音源还须满足身份匹配与来源评分门槛。歌词为可选项，不伪造人工审核或外部平台匹配状态。FLAC 等质量足够且可直接流式播放的原始资产不会重复保存 M4A 兼容副本；必须依赖 AAC 主资产的来源仍会保留兼容文件。整批校验可能较久，请保持页面打开；请求最长等待 15 分钟，中断后先刷新核对已经完成的结果再重试。

原生 App 管理员上传已改为音频和歌词同批提交；Android 选择器缓存保留原文件名。使用新功能需重新构建前端并让 API / Worker 加载新版本。本轮完成构建及自动回归，尚未进行 Android 系统选择器真实上传验收。

### 管理员上传重试

Web 导入页为每个逻辑批次生成独立的 `Idempotency-Key`（非空 UUID）。响应丢失时，恢复同一登录会话并点击「重试未确认批次」，已确认的批次不会重传。待重试文件和键只保存在页面内存中。关闭上传框、刷新页面、更换账号或服务器、改选文件或修改点歌需求都会清除这份记录。此后请先核对已有批次。

API 将发起人和键作为复合主键，把请求指纹、批次、导入条目和 outbox 消息放在同一事务内提交。文件名、顺序、长度、内容（含旁挂歌词）及关联点歌需求须保持一致。同键同内容返回原批次的当前状态（202），同键不同内容返回 409，原批次已清空返回 404。不同键或未传键的旧客户端仍执行音频查重。批次列表和详情只显示本人发起的记录，跨管理员审核仍使用导入条目列表。

升级时先备份数据库，让一个 API 实例启动并补建 `library_upload_receipts`，确认成功后再启动其他实例、Worker 和新版 Web。回执长期保留，不复用过期批次的键。回放、拒绝和提交前取消会清理本次临时目录。提交确认丢失时保留目录，运维应按告警中的批次 ID 核对数据库及隔离区后再处理。回退先恢复旧 Web，再恢复旧服务并保留新表，暂停自动重试，手工核对结果不明的批次。

## 双语歌词

外语歌曲支持获取平台已有中文译文、后台人工补充及播放器原文/译文对照。当前自动译文使用可信网易云歌曲 ID；缺少译文不影响入库和播放。播放器展示已有原文和译文；后台可人工补充。旧双语歌词专项说明已移除，以当前源码和接口行为为准。

## 接口契约与文档

- 契约单一来源：`ShineMusicApi/tools/ContractGenerator` 从后端 C# `record` 生成 App/Web 两份 `src/types/api.generated.ts`。改动 DTO 后在任一前端执行 `yarn gen:contracts` 并提交两份产物；CI 的共享契约步骤调用生成器一次，同时校验两份文件防漂移。
- API 历史前缀 `/api/v1`；双栈兼容入口 `/admin/v1/<rest>` → `/api/v1/admin/<rest>`、`/app/v1/<rest>` → `/api/v1/<rest>`，仅在路由前重写路径，鉴权、限流、错误体与 DTO 完全共用；`GET /health` 匿名存活探针；`GET /api/v1/system/capabilities` 返回非敏感能力开关快照。Swagger 仅开发环境在 `/swagger` 暴露。
- 鉴权三级：未标 `[Authorize]` 匿名、`[Authorize]` 需登录、`[Authorize(Roles="admin")]` 仅管理员。`capabilities` 只控制前端入口显隐，**授权始终由 API 执行**。
- **用户上传与曲库审核**：登录用户的上传可保留为私人曲目；疑似重复或质量冲突进入私人审核，用户可查看、确认或提交公开曲库候选。曲目移出个人曲库会进入可恢复回收站，默认保留 7 天；管理员在 `/api/v1/admin/library-candidates` 审核公开候选。候选试听使用受限的临时兼容音频缓存，不改写原始音频资产。
- **Web 歌单管理**：后台「内容管理 → 歌单管理」（`/playlists`）集中管理用户歌单和精选歌单。管理员可检索所属用户、查看及维护私人歌单，详情访问和修改均记录审计；普通用户仍只能通过 `/me/playlists` 访问自己的歌单。精选标签支持公开/草稿筛选，包括空歌单；历史 `/collections` 地址自动跳转到精选标签。
- **媒体消息可靠性**：下载和导入状态更新会在数据库事务中写入 outbox，再由后台派发到 RabbitMQ；死信及派发失败记录可在管理端查看并审计重放，恢复扫描通过租约接管超时任务。管理接口位于 `/api/v1/admin/mq/dead-letters` 及其 `outbox/failed` 子路径。

### 文档维护约定

根目录 `README.md` 是本项目自有说明的唯一 README。每次更改代码，必须在同一组变更中更新本文档，使功能行为、配置、运行、构建和验证说明与实际代码一致。仅内部实现调整也应在维护记录中简要记录改动与实际验证结果。删除或移动文件时同步修正链接；不在子项目新增 README。第三方上游自带文档保留原样。

本机 `docs/` 继续用于接续摘要与本地研究记录，并被 Git 忽略；正式使用说明以本文为准。[链接检查](scripts/check-readme-links.mjs) 核对本地文件路径、大小写及 Git 忽略规则，跳过网页和页内锚点。历史研究、临时验收证据与接续记录不随克隆分发。

### 项目与工具导航

- [后端与媒体 Worker](#backend)
- [App 开发与验收](#app)
- [Web 管理后台开发与发布](#web)
- [契约生成与工具回归](#contracts)
- [ApiProbe 真实 API 检查](#apiprobe)
- [歌单与消息队列巡检](#playlistprobe)
- [网易真实链路验证](#neteaseprobe)
- [FFmpeg 测试依赖](#ffmpeg)
- [元数据诊断工具](#metadataprobe)
- [后端验收与测试隔离](#acceptance)
- [网易源码服务](#netease-service)
- [Archive 现场 FLAC 独立服务](#archive-service)

### 仓库文件边界

业务源码、正式测试、项目和 CI 配置、两份 `src/types/api.generated.ts`、前端锁文件以及不含真实凭据的示例配置需要提交。更新后端 DTO 后，应重新生成并提交两份契约。

`.codex-cache/`、`.artifacts/`、`bin/`、`obj/`、Python 缓存、测试与 Playwright 报告、根目录 `.tmp-*` 脚本和本机验证页均由 [.gitignore](.gitignore) 隔离。GitHub Actions 在工作区生成 `ci-plan.json`，把后端测试结果写入 `$RUNNER_TEMP/results` 并上传报告。编译缓存位于已有的 `obj/` 目录。GitHub 保存结果摘要和测试报告，本机缓存及编译输出不作为源文件提交。根 `.env`、`config/hosts.json`、下载器 Cookie、运行数据和 APK 也保持本机或独立分发。

修改忽略规则不会自动移除已跟踪文件；清理历史误入库产物需使用仅取消跟踪的方式，保留本机依赖。提交前分别审查暂存区和工作区，按目标文件选择性暂存。取消跟踪不抹除 Git 历史；曾公开的有效口令需要更换。

## 构建与发布

- **App**：在 `ShineMusicApp` 执行 `npm run build:app`（也可 `yarn build:app`）→ `ShineMusicApp/dist/build/app` → HBuilderX 云打包 → 安装包**仅通过 GitHub Release 分发**，不入仓库。图标生成步骤使用 npm，不再要求另外安装 Yarn。H5 无发版构建。
- **Web 后台**：`yarn build:only` → `ShineMusicWeb/dist`；后端在 dist 存在时同域托管，与 API 同源，无需额外站点或跨域配置。
- **后端**：按“提交前 CI 预检”执行现有构建与专项测试。专项验证只覆盖实际执行的范围。`Directory.Build.props` 开启 `TreatWarningsAsErrors` + NetAnalyzers。数据库与媒体功能回归不能用纯内存测试替代；受控工具测试也不替代真实账号上传播放验收。


<a id="backend"></a>

## 后端与媒体 Worker

后端工程位于 `ShineMusicApi/`，包含 .NET 10 API、可独立运行的媒体 Worker，以及模型、业务、持久化、公共组件、后台任务和测试工程。产品概览、前端与仓库依赖准备见 [项目总览](#shine-music)；本文集中说明后端运行、任务恢复、发布规则和运维命令。

### API 与媒体 Worker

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

Worker 固定运行媒体组，在仓库布局下默认复用 API 内容根目录。媒体组负责 Outbox、下载与导入消费、相关重试、租约恢复及音源健康监控。API `web` 组负责歌词、点歌归档、歌单待补齐、临时播放清理和私有库工作流扫描。`none` 可关闭 API 的这些后台任务。API 模式只接受 `all`、`web`、`media` 和 `none`，忽略大小写及两侧空格。缺省为 `all`，显式空白或未知值在启动时失败。`media` 只限制 API 后台任务，HTTP 仍可用。恢复单进程部署时移除 `Worker__Mode` 或设为 `all`。

API 与 Worker 的数据库结构初始化共用按数据库/schema 隔离的 PostgreSQL 会话 advisory lock；并行启动时后来的宿主等待前一个完成，初始化失败或连接关闭后释放锁。启动还检查有效点歌业务键并补建部分唯一索引。存量同键重复会阻止启动并保留全部记录：先按 `normalized_title`、`normalized_artist_name`、`COALESCE(normalized_album_title, '')` 核对 `song_requests` 中非 `declined`/`withdrawn` 的记录，由运维确认保留哪条有效需求后再启动，程序不自动合并或删除需求。

拆分后的进程须连接相同业务数据库和 RabbitMQ，并访问同一批原件、隔离文件、曲库资产和加密凭据。按 [Worker 内容根规则](ShineMusicApi/ShineMusic.Common/Configuration/WorkerContentRootExtensions.cs)，显式设置的 `SHINEMUSIC_WORKER_CONTENT_ROOT` 优先，必须是含 `appsettings.json` 的绝对目录。未指定时从 Worker 程序集目录向上查找 `ShineMusicApi/ShineMusic.slnx`。找到后复用 API 目录及仓库配置，否则使用 Worker 发布目录。显式目录和独立发布模式均不自动加载仓库 `.env` 和 `config/hosts.json`，请直接提供所需配置。内容根不同的进程应使用指向相同持久目录的绝对路径。分组注册见 [ServiceCollectionExtensions](ShineMusicApi/ShineMusic.Api/Extensions/ServiceCollectionExtensions.cs)。

管理端按 ID 获取元数据时，`GET /api/v1/admin/source-providers/{provider}/tracks/{trackId}` 区分正常无曲目（404）、未启用元数据能力（409）、上游请求失败（502）、来源暂不可调度或熔断（503）和上游超时（504）。故障响应使用固定文案和 `source_unavailable`，保留 traceId，不返回上游地址、凭据或异常详情。内部允许快照回退的元数据读取仍可在失败时返回空值。

2026-12-07 退役的旧平台实现与配置保持移除；新增 `NeteaseEnhancedSourceProvider` 和共享实例的 V2 适配器，将仓库内 api-enhanced 源码服务接入 `netease` 搜索、详情及下载链。源码版本、完整性摘要、启动命令和依赖安装见 [源码服务说明](#netease-service)。仓库 `SourceDownload:NeteaseEnhanced` 默认启用，服务地址为 `http://127.0.0.1:3001`；可用 `SourceDownload__NeteaseEnhanced__Enabled=false` 关闭，Cookie 通过 `SourceDownload__NeteaseEnhanced__Cookie` 提供。旧 `SourceDownload:Netease` 配置不参与新实现。独立歌词、歌单和榜单的元数据读取继续保留。

网易平台账号可在 Web/App「音源抓歌」页扫码连接，四个账号管理接口位于 `/api/v1/admin/source-providers/netease` 下的 `GET/DELETE account`、`POST login/qr` 和 `GET login/qr/{key}`，均要求 ShineMusic 管理员会话。响应的 `configured` 只表示服务器已有平台凭据，`authenticated` 才表示当前登录有效；首次无凭据也可创建二维码。Cookie 仅由服务端加密保存；API/Worker 需要共享 `SourceDownload:NeteaseEnhanced:CredentialDirectory` 及密钥，断开后旧环境变量 Cookie 不会重新生效。

管理员即时播放接口为 `GET /api/v1/admin/source-providers/{provider}/tracks/{trackId}/stream`，受 `Features:SourceDownload`、来源下载开关和健康准入约束。请求携带管理员 Bearer 会话，按需获取完整音频并使用无平台凭据的公网 HTTP 客户端转发，支持单段 Range/If-Range；超时、非音频、私网目标、试播及超大响应会被拒绝。播放不创建下载任务或曲库条目；Web「音源抓歌」页完整加载音频后播放，需要入库时使用「下载选中」。

管理员即时播放另支持独立的匿名替代与验证缓存。网易原生三档均没有完整音频后，按网易公开元数据请求 `services/unm-playback`，依次查询咪咕官方匿名 PQ、酷狗显式来源。替代候选必须通过统一标题、艺人、专辑、版本和时长匹配，完整下载后再以 ffprobe 测真实容器/编码及原曲时长（±5秒），并用 ffmpeg 完整解码；解析器的音质标签不作为证明。已验证文件以本地 Range 输出，响应提供 `X-Audio-Source`、`X-Audio-Quality`、`X-Audio-Bitrate-Kbps`。替代路径不转发网易账号、Cookie 或浏览器凭据，不启用上游默认聚合模块，也不修改下载入库的无损门禁。普通用户播放器仍只播放自有曲库。

运行替代服务需要 Node.js 20+ 和 npm 9+。独立部署使用本服务的[依赖锁](services/unm-playback/package-lock.json)。开发环境仍可复用上游已安装的 SDK。

```powershell
npm --prefix services/unm-playback ci
node services/unm-playback/server.mjs
```

服务仅绑定 `127.0.0.1:3010`；`GET /health` 只证明进程存活，不代表所有来源和歌曲可用。单次解析使用隔离 Worker，20秒总预算、客户端断开终止、16KiB请求上限、单并发忙时429；两源候选有界合并，保留预算内已完成结果，不打印音频链接。仓库 API 配置显式启用 `SourceDownload:PlaybackFallback`；缺少该配置时默认关闭，可用 `SourceDownload__PlaybackFallback__Enabled=false` 关闭，配置变更后重启 API。`BaseUrl` 默认3010回环地址，远端必须HTTPS；`TimeoutSeconds` 默认60，`CacheDirectory` 默认`data/source-playback`（相对API内容根），`CacheMinutes` 默认60，`MaxEntryBytes` 默认100MiB，`MaxCacheBytes` 默认512MiB。缓存按绝对TTL及最近使用清理，当前进程内复用；生成串行并预留临时文件容量，目录使用独占锁，多API实例须配置独立目录。重启后清除遗留缓存并重新验证，不属于永久曲库。

Web「音源抓歌」新增播放替代与缓存面板，可查看配置启用、候选来源、条目与容量，并刷新或清空可释放的缓存；配置启用不等于实时来源可用，正在播放的文件可能暂时保留。管理接口 `GET /api/v1/admin/source-playback/status`、`DELETE /api/v1/admin/source-playback/cache` 均要求管理员与音源功能开启，不返回缓存路径或上游音频URL。

专项验证：`npm --prefix services/unm-playback test`；后端使用 `dotnet test ShineMusicApi/ShineMusic.Tests/ShineMusic.Tests.csproj --no-restore --filter "FullyQualifiedName~PlaybackFallbackServiceTests|FullyQualifiedName~VerifiedPlaybackCacheTests|FullyQualifiedName~SourcePlaybackTests|FullyQualifiedName~NeteaseEnhancedProviderTests"`。真实匿名探针 `dotnet run --project ShineMusicApi/tools/PlaybackProbe` 不加载应用凭据，验证固定三曲的替代获取、真实编码、完整解码、缓存复用与官方优先集成路径，在`logs/local/playback-probe`保留脱敏报告并清理临时音频；退出0仅表示至少一首真实替代成功且缓存复用/清理通过，不表示三曲或全曲库全部可用。

来源不存在的历史任务仅供查询，不被下载消费者认领，定时补投和租约恢复也跳过；手动重试返回 409/source_unavailable，不修改状态或重试次数。已落盘并交给导入的文件仍按导入流程处理，已入库媒体与正常上传/播放能力不受音源目录为空影响。

### 评分 V2 预览与应用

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

管理员也可调用 `POST /api/v1/admin/import-items/rescore`，请求支持 `dryRun`（默认 `true`）、`page`、`pageSize`、`includePublished` 和可选 `itemIds`。明确字段核验使用 `POST /api/v1/admin/import-items/{itemId}/verify-score`，携带展示记录的 `expectedUpdatedAt`，冲突时刷新后重试。依据为 [ImportScoringController](ShineMusicApi/ShineMusic.Api/Controllers/Admin/ImportScoringController.cs)、[ImportScoringService](ShineMusicApi/ShineMusic.Service/Media/ImportScoringService.cs) 和 [ImportRescoreCommand](ShineMusicApi/ShineMusic.Api/Services/ImportRescoreCommand.cs)。

### 私有库、歌单与审计边界

个人上传原件、播放、原件导出、回收站和恢复受用户所有权约束；哈希相同不代表可访问其他用户的私有原件。管理员候选试听采用独立审核入口。原件导出返回保留的原始字节，不能用兼容副本替代。

后台歌单接口可检索用户歌单、查看已入库和待补齐条目、修改信息及移出关联；移出歌单不删除曲目，不取消共享下载任务。详情读取和写操作记录审计，见 [AdminPlaylistsController](ShineMusicApi/ShineMusic.Api/Controllers/Admin/AdminPlaylistsController.cs)。

日志中的请求来源来自服务端连接和受信任代理链。客户端直连出口与局域网 IPv4 是辅助审计信息，不用于鉴权或限流；探测失败保留原因与状态。专用探测入口受开关和限流控制，同域探测不能证明已绕过代理，见 [ClientNetworkController](ShineMusicApi/ShineMusic.Api/Controllers/Shared/ClientNetworkController.cs) 和 [ClientNetworkAudit](ShineMusicApi/ShineMusic.Common/ClientNetworkAudit.cs)。

### 构建与测试

后端启用编译器与分析器警告闸门，见 [Directory.Build.props](ShineMusicApi/Directory.Build.props)。测试环境与筛选命令见[后端验收与测试隔离](#acceptance)，工具测试见[契约生成与工具回归](#contracts)。离线回归不能保证上游音源、平台账号权限及网络实时可用。

<a id="app"></a>

## App 开发与验收

H5 再次选择当前歌曲时，播放中和暂停中都会从头开始。暂停后点继续或显式恢复播放会保留进度。安装项目依赖和 Playwright Chromium 后，在 App 目录运行 `npm run test:lyrics` 和 `npm run test:e2e -- --grep "H5 replay" --workers=1`，可同时核对实际音频位置与界面进度。

ShineMusic 的 uni-app + Vue 3 客户端，当前以 Android APK 为发布目标，复用共享 [.NET 后端](ShineMusicApi/ShineMusic.slnx)。支持公开曲库浏览与播放、个人歌单、收藏、上传及私人曲库等用户流程；产品规则、基础设施、管理员初始化和完整部署说明见[项目总览](#shine-music)。正式 Web 管理后台位于[ShineMusicWeb](#web)。

### 安装与开发

命令在 `ShineMusicApp/` 中执行。建议使用与 CI 一致的 Node.js 22、Yarn，以及 .NET 10 SDK；C# 工具用于生成、校验 API 类型契约。保留 `yarn.lock`，按锁文件安装：

```sh
yarn install --frozen-lockfile
yarn dev:h5
```

`dev:h5` 使用同一套 App 源码提供浏览器调试，默认地址为 `http://localhost:5173`，实际端口以终端输出为准。它适合检查页面、登录、歌单及歌词等共用业务流程；本项目没有 H5 发版构建脚本。正式浏览器管理后台应构建 `ShineMusicWeb`。

App 开发与资源构建：

```sh
yarn dev:app
yarn build:app
```

打包前先设置真实 HTTPS 服务地址。允许本地 HTTP 的离线调试请用 `yarn build:app:debug`，输出 `dist/debug/app/`，不要用于分发。开发基座还受其原生网络策略限制。发布构建与调试构建均先执行 `gen:icons` 生成 App 图标兼容层。依赖已经安装时，可用 `npm run dev:app`、`npm run build:app`、`npm run dev:h5` 运行同一入口，无需另装 Yarn；仍保留现有 `yarn.lock` 及按锁文件安装约定。`build:app` 输出 `dist/build/app/`，还需使用 HBuilderX 完成真机运行或云打包，才得到可安装 APK。命令行构建成功不代表 APK 原生能力已验收。安装包按根 README 的发布流程进入 GitHub Release，构建目录和安装包不纳入源码。

正式包的源清单和 CLI 输出都应禁用明文 HTTP。将 Android SDK 的 `apkanalyzer` 加入 PATH 后，在 App 目录核对最终 APK。把示例路径及域名替换为本次实际值。脚本会核对包名、网络策略、调试标志和包内 `app-service.js` 与本次构建的哈希。原生包覆盖网络策略、资源加密或布局不符时需单独核对，不能据此认定通过。

```powershell
pwsh -File scripts/Test-ReleaseApk.ps1 -Apk ../Apk/release.apk -Origin https://music.example.org
```

真机验收需覆盖旧版保存 HTTP 地址后的升级、HTTPS 登录、封面、播放与拖动、上传和切服，确认 HTTP 请求无法在正式包中继续使用。

### API 地址与配置优先级

首次在仓库根目录从 [config/hosts.example.json](config/hosts.example.json) 复制 `config/hosts.json`，把 `server.origin` 改为实际 API 入口；本机配置文件不提交。手机中的 `localhost` 指向手机自身，所以真机必须使用手机可达的服务器或开发机 API 入口。

实际请求地址按以下次序选择：

1. App 设置页保存的服务器覆盖值，存储键为 `sm-server-base`；正式包忽略历史 HTTP 覆盖值，新地址只允许 HTTPS，清空后恢复内置地址。
2. [vite.config.ts](ShineMusicApp/vite.config.ts) 注入的 `__SM_API_BASE__`。正式 App 优先读取 `SM_APP_RELEASE_ORIGIN`，未设置时读取 `server.origin`。要求 HTTPS 源地址，不带路径、查询串或用户信息，拒绝回环地址和未替换的示例地址。只在调试时兼容旧字段 `appApiOrigin`、`apiOrigin`、`webOrigin`，都未配置时回退 `http://127.0.0.1:<local.appApiPort>`，默认端口 `5180`。
3. `VITE_API_BASE_URL` 仅在没有注入 `__SM_API_BASE__` 的特殊环境作为代码兜底；常规 Vite 构建始终注入该常量，不用它覆盖 `hosts.json`。

H5 构建内置 API 基址为空，`/api` 和 `/health` 由开发代理转发到同一 `server.origin`；留空才回退本机 `5180`。因此配置了远端 origin 时，本机新启动的 API 不会自动成为代理目标。设置页的运行时覆盖值仍优先，跨域直连时需后端允许对应来源。

开发服务器监听 `hosts.json` 的新增或修改并重启。已打包 APK 的内置地址需要重新构建打包才更新，也可在设置页切换服务器。所有浏览器可见的 `VITE_*` 值都会进入前端构建，不放口令、JWT 签名密钥或平台 Cookie。公网出口 IP 当前通过第三方 IPv4 服务查询，最多等待 10 秒，遵循系统当前网络路由；WebRTC 内网候选可能包含虚拟网卡，完整能力限制见根 README 的日志说明。

### 播放、歌词和原生能力

App 在 `manifest.json` 的 `app-plus.error.url` 配置自定义 404 错误页 `hybrid/html/error.html`，这是 HBuilderX「安卓/iOS 常用其它设置 → 自定义404等错误页面」对应的字段。HTML 放在项目根 `hybrid/html/error.html`，供 HBuilderX 配置表单及打包读取；`src/hybrid/html/error.html` 保留同一份文件，供本仓库 CLI 构建复制。WebView 窗口加载失败时显示此页；它不处理 uni-app 内部未注册路由。

空曲库时，站内榜单合并为单一音乐引导区，提供网易云、QQ 榜单浏览入口；已有新上架或其他榜单内容仍正常展示，不再展开无歌曲的榜单。发现页在精选、推荐、艺人均成功返回且为空时显示统一空布局；曲库保留搜索与分类，提供榜单浏览和按功能开关显示的本地上传入口。无个人歌单时可以直接创建歌单。歌曲上线后对应内容区自动恢复；请求失败继续显示错误和重试，不当作空曲库。

App 首页的榜单、发现、曲库和“我的”支持在页面顶部下拉刷新：榜单刷新当前平台，发现刷新推荐内容，曲库刷新当前目录、搜索结果或概览，“我的”刷新个人收藏、歌单及当前私人曲库。榜单与目录刷新失败保留已有列表并提供重试；刷新期间其他标签暂不启动新的下拉任务。榜单详情和每日推荐也支持下拉刷新；每日推荐会重新请求服务，同一天的推荐内容仍可能保持一致。

播放使用自有曲库音频流。播放器显示已有原文及中文译文，自动获取译文的来源和缺失时行为见[双语歌词](#双语歌词)。全屏播放页跟随当前主题背景；启用自定义图片主题时延续用户壁纸，不用固定播放器底色覆盖。竖屏封面按可视高度收放，歌词滚动区使用主题表面和模糊令牌保留阅读对比度，歌词行数随屏幕空间、译文与文本折行自适应。歌单页面支持查看和播放个人歌单；管理后台的跨用户歌单维护及精选发布位于独立 Web 工程。

Android 使用系统文件选择器处理本地上传，并可将本人私有曲目的可用原件保存到用户指定位置。原件导出保留原始字节；是否可导出由后端资产状态和当前用户权限决定。iOS 原生原件保存、原生局域网接口采集尚未实现，HarmonyOS 配置位也不代表已完成真机验收。

Android 锁屏/通知栏控制依赖 `XZH-musicNotification` 原生插件。当前 manifest 没有配置该插件时会跳过加载；若要验证歌名、封面和通知控制，需要包含插件的 APK/自定义基座。缺少插件时基础播放降级可用，不等于通知功能通过验收。

后台播放、锁屏/通知栏、物理返回键、Android 系统文件选择与保存必须在真机验证；H5 和合成桥测试无法替代这些检查。发布前按 [Android 验收清单](ShineMusicApp/ANDROID-ACCEPTANCE-CHECKLIST.md) 记录设备、系统、APK 版本和结果。浏览器首次播放还受用户手势及自动播放策略限制。

### 检查与回归命令

以下命令均已在 [package.json](ShineMusicApp/package.json) 声明，可按改动范围执行：

```sh
yarn check:contracts
yarn typecheck
yarn check:i18n
yarn test:session
yarn test:requests
yarn test:client-public-ip
yarn test:client-local-ip
yarn test:lyrics
yarn test:import-lyrics
yarn test:original-audio
yarn test:music-notification
yarn test:release
yarn build:app
```

`test:requests` 覆盖文件传输的鉴权与取消，`test:client-local-ip` 同时覆盖本机局域网与直连探测辅助逻辑。CI 的 `app` 任务运行 `node --test --test-concurrency=1 scripts/test-*.mjs`，其中 `scripts/test-avatar.mjs` 检查头像鉴权和资源释放。随后使用保留域名 `https://ci.example.invalid` 验证构建。该资源包仅用于 CI。

修改后端 DTO 时运行 `yarn gen:contracts`，一起检查并提交 App/Web 两份 `src/types/api.generated.ts`；不要手改生成契约。契约命令通过 .NET 10 的 `ContractGenerator` 同时生成或校验两个前端，不再调用 Python。

浏览器冒烟测试：

```sh
yarn playwright install chromium
yarn test:e2e
```

[playwright.config.ts](ShineMusicApp/playwright.config.ts) 会启动 `127.0.0.1:5173` 的 H5 服务，覆盖 Chromium 手机与桌面配置；非 CI 可复用同端口的已有服务。失败截图和 trace 保存在忽略的测试输出中。独立的 `app-e2e` 任务运行 `./node_modules/.bin/playwright install --with-deps chromium` 和 `npm run test:e2e`，失败时上传已有报告。浏览器冒烟通过只确认相应浏览器流程。

本机已安装依赖时，也可执行 `npx playwright install chromium`、`npm run test:e2e`；Playwright 的 H5 启动命令使用 npm。若需把浏览器放在项目缓存，安装与测试两步都设置相同的 `PLAYWRIGHT_BROWSERS_PATH`（例如项目的 `.codex-cache/playwright-browsers`），不能仅安装时设置。

已有完整 Chromium 但默认 headless shell 尚未安装时，可设置可选的 `PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH` 指向实际 `chrome.exe`；未设置时沿用 Playwright 默认浏览器查找。本机本轮复跑示例（在 `ShineMusicApp` 目录执行，其他机器需替换真实路径）：

```powershell
$env:PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH = 'C:\Learn\ShineMusic\.codex-cache\playwright-browsers\chromium-1161\chrome-win\chrome.exe'
npx --no-install playwright test home-redesign content-state charts profile-drawer-redesign functional --workers 2
```

2026-12-12 本轮该专项手机/桌面共52项通过，包含发现页、统一内容状态、榜单、身份抽屉和播放器壁纸/歌词布局；API与音频由测试mock，不能替代真实后端或APK原生验收。测试图片是合成样本，播放器显示约5行上下文（按屏幕与折行变化），12行测试歌词并非同时可见。类型检查、i18n、歌词16项和 `npm run build:app` 也已实际通过。

本 README 的命令以 `package.json` 为准，地址行为以 `vite.config.ts` 和 [HTTP 基础设施](ShineMusicApp/src/services/http.ts) 为准；全仓 CI 检查见[项目总览](#shine-music)。

<a id="web"></a>

## Web 管理后台开发与发布

独立的 Vue 3 + Vite + Element Plus 管理后台，使用 Vue Router 和 Pinia，面向管理员登录、曲库与歌词维护、导入审核、歌单管理、点歌需求、用户邀请、存储与审计等工作。它与 [App 工程](#app) 分别安装依赖和构建；App 的 H5 仅作开发调试。产品规则、共享后端和基础设施配置见[项目总览](#shine-music)。

### 安装与本地运行

命令在 `ShineMusicWeb/` 中执行。建议使用与 CI 一致的 Node.js 22、Yarn，以及 .NET 10 SDK；C# 工具用于生成、校验后端类型契约。

```sh
yarn install --frozen-lockfile
yarn dev
```

开发端口取根 `config/hosts.json` 的 `local.webPort`，默认 `5174`，使用 `http://localhost:5174` 访问，实际监听地址以终端输出为准。开发服务器默认不显式开启全网卡访问。API 和首个管理员初始化步骤见根 README；前端登录后校验管理员身份，后端接口继续执行角色授权。

### 曲库渐进播放

Web 播放器用登录会话调用 `POST /api/v1/tracks/{trackId}/playback-ticket`，随后由浏览器直接对 `GET /api/v1/tracks/{trackId}/stream?ticket=…` 发起 Range 请求，支持 HEAD、206 和拖动定位。优先播放原始音频，解码失败时尝试 `format=aac`，首次转码可能增加等待时间。外部音源试听仍走独立接口。

票据仅限单曲和签发会话，有效期最多 300 秒，且受登录令牌和临时授权到期时间限制。每次媒体请求重新核对会话和曲目可见性。过期后恢复或拖动时重新签发，切歌、退出时释放旧播放器。代理须透传 Range、保留查询参数，访问日志和遥测应排除查询串。多实例共享 ASP.NET Core Data Protection 密钥环和应用名 `ShineMusic`。跨域时配置 `Cors:AllowedOrigins` 为实际 Web 源。回退先恢复原 Web 播放器，再回退 API，保留原有授权播放通道。

在 Web 目录运行 `npm run test:player`、`npm run test:files` 和 `node --test scripts/test-import-upload-batches.mjs`。安装相邻 App 的 Playwright 与 Chromium 后，`node scripts/verify-range.mjs` 使用回环模拟服务、合成 WAV 和测试票据，比较整曲 Blob 与 Range 的首播时间、已发送字节及浏览器工作集峰值。

### 地址选择和本机配置

首次在仓库根目录从 [config/hosts.example.json](config/hosts.example.json) 复制 `config/hosts.json`，填写实际 `server.origin`。这个本机文件不提交。

开发代理目标的优先级为：启动 Vite 进程时的 `SM_DEV_API_TARGET`、`server.origin`、旧字段 `apiOrigin` / `appApiOrigin` / `webOrigin`，最后回退 `http://127.0.0.1:<local.apiPort>`，默认 `5180`。例如临时将开发代理指向本机 API，可在 PowerShell 中执行：

```powershell
$env:SM_DEV_API_TARGET = 'http://127.0.0.1:5180'
yarn dev
```

开发模式内置 API 基址为空，`/api` 和 `/health` 通过 Vite 代理；配置了远端 origin 后，默认请求会落到远端实例。修改 `hosts.json` 后重启 Web 开发服务器，`SM_DEV_API_TARGET` 只改变开发代理，不改变生产内置地址。

生产构建默认把空 API 基址注入 `__SM_API_BASE__`，由 API 同域托管时请求当前访问来源的 `/api`：本机回环、局域网和 HTTPS 反代可使用同一份产物。独立部署 Web 到另一个站点时，构建前显式设置 `SM_WEB_API_BASE` 并配置 API 的 CORS 白名单。[HTTP 模块](ShineMusicWeb/src/services/http.ts) 仍保留 `sm-server-base` 本地存储覆盖机制，已有覆盖值优先于内置地址。当前管理员登录页没有服务器设置表单，排查请求打错实例时也需检查浏览器中是否遗留这个覆盖值。

`VITE_API_BASE_URL` 仅在没有注入 `__SM_API_BASE__` 的特殊执行环境作为兜底；常规 Vite 构建的外部 API 地址由 `SM_WEB_API_BASE` 显式指定。公网出口 IP 当前通过第三方 IPv4 服务查询，最多等待 10 秒，遵循浏览器当前网络路由；内网候选可能包含虚拟网卡，能力限制见根 README 的日志说明。前端构建配置会进入产物，不放数据库口令、签名密钥或平台 Cookie。

### 构建与同域托管

Web 品牌图标使用紫色错位唱片，中心圆孔内含低对比路径文字 `Zzz`。登录页、管理侧栏与歌单分享页使用 [动画 SVG](ShineMusicWeb/public/brand/shine-music-animated.svg)：仅三个字母以4秒周期依次轻微向右上漂浮、改变透明度，唱片保持静止；系统开启“减少动态效果”时停止动画。浏览器标签页使用 [静态 SVG](ShineMusicWeb/public/brand/shine-music.svg)。两份素材均不依赖字体、脚本或外部资源，修改图形时应同步维护，构建后复制到 `dist/brand/`。

```sh
yarn build
```

`build` 先执行 TypeScript 类型检查，再构建到 `dist/`。已有独立类型检查步骤时，可用 `yarn build:only` 只执行 Vite 构建；`yarn preview` 用于本机预览产物，不代替正式 API 托管，也不提供开发代理。

正式部署由 API 同域托管 `ShineMusicWeb/dist/`。后端按其内容根目录定位该目录，目录存在时启用静态文件和 SPA fallback，`/api`、`/swagger`、`/health` 保留后端处理。发布时保留仓库约定的目录关系，或确认部署路径与后端代码一致；构建后启动/重启 API，再从 API 入口访问后台。

构建会保留 `dist/assets/` 中已有的带哈希文件，避免仍打开旧版本页面的用户点击菜单时遇到页面 JS 404。发布复制也应保留这些历史资源，不要在运行中的站点先清空 `dist` 或使用删除旧文件的镜像同步；先上传完整新资源，再替换入口 HTML。历史资源清理应安排在旧标签页退出或维护窗口内。API 对直接入口、默认入口和 SPA 回退返回的 `index.html` 统一设置禁止缓存。

页面懒加载失败会明确提示，并由用户选择是否刷新后前往目标页面；取消时保留当前页面。刷新会丢失未保存内容和歌单解析/勾选状态，因此不会静默刷新；同一目标短时间刷新后仍失败会停止重复恢复并显示错误。已运行的旧版页面需要先手动刷新一次，才能加载这套新处理逻辑。

同域部署使用相对 API 路径，`server.origin` 继续用于开发代理、App 内置地址及公开分享链接。若使用 `SM_WEB_API_BASE` 将生产 API 地址设成另一个来源，浏览器会跨域直连，需要匹配的 API CORS 配置。`dist/` 不进入 Git，跟随发布产物部署。

### 曲库播放、歌词与歌单管理

- 曲库页面支持单曲播放及播放本页。全局播放栏在切换后台页面时保留当前队列，可暂停/继续、切上一首/下一首、拖动进度，并切换顺序、随机或单曲循环。
- 点击封面或歌词按钮展开歌词视图，支持版本选择、逐句定位及已有原文/译文对照。缺少译文时保持原文可读，不把未匹配译文强行对齐；来源与后台补充流程见[双语歌词](#双语歌词)。
- 播放只取自有曲库，管理员原件下载由受保护接口提供；浏览器首次播放需要用户手势，后台/锁屏保活能力取决于浏览器和系统，不能按 Android 原生能力承诺。
- `/playlists` 集中管理“用户歌单”和“精选歌单”。用户歌单可按名称和所属用户检索、查看、编辑及删除；管理员对私人歌单的访问与修改由后端授权并记录审计。删除歌单移除其关联，不删除曲库音频。
- 精选标签支持公开/草稿筛选及空歌单维护，历史 `/collections` 自动跳转到精选标签。歌单可整单顺序或随机播放，从某一曲开始播放时保留整单队列，下一首继续在该歌单中播放。

界面入口及可用操作以当前管理员权限、能力开关和后端资源状态为准。

### 检查与维护命令

以下命令均已在 [package.json](ShineMusicWeb/package.json) 声明：

```sh
yarn check:contracts
yarn typecheck
yarn test:session
yarn test:chunk-recovery
yarn test:avatar
yarn test:public-ip
yarn test:local-ip
yarn test:original-audio
yarn test:player
yarn build:only
```

工作流的 `web` job 运行 `scripts/test-*.mjs` 和生产构建。这些专项检查覆盖头像鉴权与资源释放、播放器及歌词回归。`test:public-ip` 覆盖公网地址、客户端地址与辅助信息，`test:local-ip` 包含局域网及直连探测回归，`test:player` 同时覆盖播放和歌词逻辑。`yarn test:files` 另提供文件辅助逻辑回归。脚本测试通过不能替代浏览器中实际播放、拖动、歌单操作和网络异常验收；Web job 当前没有 Playwright 或 i18n 残留检查。

后端 DTO 改动后可运行 `yarn gen:contracts`，同时检查 App/Web 两份生成契约。本地可用 `yarn check:contracts` 校验。CI 从根目录运行等效命令 `dotnet run --project ShineMusicApi/tools/ContractGenerator -- --check`。

`yarn import:from-app` 是源码迁移辅助工具，会复制或更新 Web 文件，不属于普通安装、构建或发布步骤。只有明确需要同步迁移源码时使用，并检查差异。前端地址和代理实现见 [vite.config.ts](ShineMusicWeb/vite.config.ts)，完整提交与部署要求见[项目总览](#shine-music)。

<a id="contracts"></a>

## 契约生成与工具回归

以下命令从仓库根目录执行，需要 .NET 10 SDK。`ContractGenerator` 和 `ApiProbe` 是原有三个 Python 脚本的 C# 替代工具，运行它们不需要 Python。首次运行会还原 NuGet 包。

### 前端契约生成：ContractGenerator

```powershell
# 同时生成 App / Web 的 src/types/api.generated.ts
dotnet run --project ShineMusicApi/tools/ContractGenerator

# 只检查两份生成文件是否与当前后端一致，不写文件
dotnet run --project ShineMusicApi/tools/ContractGenerator -- --check
```

也可以在 `ShineMusicApp/` 或 `ShineMusicWeb/` 目录运行 `yarn gen:contracts`、`yarn check:contracts`。命令仍同时生成或校验两个前端。

工具通过 Roslyn 解析 `public sealed record`，扫描 `ShineMusic.Model/Contracts/`、`ShineMusic.Api/Controllers/` 和 Service 项目中的 `TokenService.cs`，跳过 `bin/`、`obj/`、`Migrations/`。支持主构造参数及 record 内公开实例属性、泛型、集合、字典、可空类型和类型别名；来源注释保留稳定目录名。它不启动 API，也不连接数据库或消息队列。

退出码：`0` 表示生成成功或两份契约均一致；`1` 表示发现漂移或读写、解析流程失败；`2` 表示命令参数错误。`--help` 显示说明并返回 `0`。

真实 API 的参数、退出码及写操作边界见 [ApiProbe](#apiprobe)。

### 自动回归

```powershell
dotnet build ShineMusicApi/tools/ContractGenerator/ContractGenerator.csproj --configuration Release
dotnet build ShineMusicApi/tools/ApiProbe/ApiProbe.csproj --configuration Release
dotnet test ShineMusicApi/tools/ToolTests/ToolTests.csproj --configuration Release
```

`ToolTests` 使用受控的 HTTP 响应验证探针行为，并验证契约解析与输出规则。模拟测试不连接真实数据库，不创建业务曲目；通过模拟测试不能代替真实环境的上传、转码、发布验收。真实探针的退出码和逐步输出应与自动回归结果一起判断。

契约解析不等于完整模拟 JSON 序列化语义：当前不处理 `JsonPropertyName` / `JsonIgnore`；具有默认值的非可空参数仍生成为必填字段。不要据此推断后端可省略字段全部映射为 TypeScript 可选字段。

<a id="apiprobe"></a>

## ApiProbe 真实 API 检查

.NET 10 控制台工具，替代 `smoke_real_api.py` 和 `e2e_upload_to_stream.py`，不依赖 Python 或应用项目程序集。

从仓库根目录运行：

```powershell
dotnet run --project ShineMusicApi/tools/ApiProbe -- smoke
dotnet run --project ShineMusicApi/tools/ApiProbe -- smoke --base http://127.0.0.1:5180
dotnet run --project ShineMusicApi/tools/ApiProbe -- upload-to-stream
```

`--base` 优先于环境变量 `SMOKE_BASE`，默认 `http://127.0.0.1:5180`。HTTP 请求禁用系统代理及自动重定向，凭据仅从环境变量 `SMOKE_ADMIN_USERNAME`、`SMOKE_ADMIN_PASSWORD` 读取；报告不打印密码、令牌或响应正文。Ctrl+C 取消当前检查。

### smoke

检查健康、匿名管理接口拒绝、正确/错误密码、管理查询、歌单创建读取清理、上传预检、聚合搜索和公共曲库分页。有凭据时使用唯一命名的测试歌单并在 finally 中删除。无凭据时执行三个匿名检查后退出 2；登录失败退出 1，不继续匿名执行写请求。外部依赖可接受原脚本中的非 5xx 降级状态，但所有 5xx 均失败。

### upload-to-stream

需要正在运行的 API、数据库、消息队列、处理上传的 Worker 和测试音频。通过 `SMOKE_TEST_AUDIO` 指定文件；未设置时向上查找仓库的 `logs/e2e-smoke.flac`。此模式会上传文件并保留本人曲库中的导入结果，建议在测试环境使用独有的测试音频。

旧 Python 脚本将用户上传项送到管理员导入审核/发布接口；当前管理员接口显式排除 `IsUserUpload`，因此该旧流程已无法适用当前业务。C# 工具按当前接口检查：

1. `POST /api/v1/me/uploads` 上传，确认 202、`batchId` 和 `queued.itemId`。
2. `GET /api/v1/me/uploads/{batchId}` 在最多 120 秒内轮询对应 item，要求 `published` 和有效 `trackId`。处理失败、人工确认或超时均失败。
3. `GET /api/v1/me/library` 确认新曲目出现在本人曲库。
4. 以登录身份请求新曲目的音频流，确认成功状态、音频 Content-Type 和非空内容。
5. 发送规范的 `Range: bytes=0-15`，要求 206、正确的 `Content-Range` 和恰好 16 字节。

该模式验证用户上传的私有入库和播放；公共候选审核/发布属于另一条业务流程，不把旧脚本的错误管理端调用移植过来。缺失 `trackId`、JSON 错误页或服务器忽略 Range 都不会算作通过。

退出码：0 = 所有步骤通过；1 = 验证失败、登录失败或缺少测试音频；2 = 缺少凭据或参数错误；130 = 用户取消。缺少凭据时退出 2，即使匿名部分失败，报告仍保留失败步骤。

自动回归测试位于 `ShineMusicApi/tools/ToolTests`，使用受控 HTTP 响应验证请求、multipart、状态断言、轮询、清理及 Range；不向真实曲库写入：

```powershell
dotnet test ShineMusicApi/tools/ToolTests/ToolTests.csproj
```

<a id="playlistprobe"></a>

## 歌单与消息队列巡检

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

### 消息队列巡检

```powershell
dotnet run --project .\ShineMusicApi\tools\PlaylistProbe\QueueProbe.csproj -c Release -- .\ShineMusicApi\.artifacts\step4-queue-new
```

原 ChainProbe 下载巡检已随内置下载来源退役移除；歌单元数据解析工具独立保留。

QueueProbe加载appsettings.json中的RabbitMQ连接，使用GUID唯一的 `shinemusic.probe.*` durable队列，结束删除自己的队列；总预算90秒。通过真实RabbitMessageBus.CreateChannelAsync与RabbitQueueConsumerService子类验证并发1/2/3，每组9条中主动失败1条，其余8条完成。普通异常按生产路径nack(requeue:false)，无DLX配置时是丢弃，不声称自动重试。另以关闭未ack通道验证相同消息Redelivered=true。发布直接使用生产创建的隔离通道，避免RabbitMessageBus.PublishAsync附带声明业务队列；不消费、清理或投递正式队列。此测试不涉及数据库认领、业务恢复扫描或歌曲入库。

QueueProbe 仅加载 API 的 `appsettings.json`，不加载开发配置、User Secrets、`.env` 或环境变量覆盖，不启动业务 Host、不写曲库，也不改生产并发配置。它要求该配置中的 RabbitMQ 连接对当前机器可用；不会自动复用本机覆盖配置中的凭据。不要为运行探针把实际部署凭据写回受版本控制的配置文件。该目录中的项目通过 `Directory.Build.props` 使用独立 bin/obj 目录，避免依赖解析互相污染。队列报告 `queue.json` 的每项 passed 字段才是结果，进程成功退出不代表所有检查通过。

<a id="neteaseprobe"></a>

## 网易真实链路验证

这是显式运行的联网验证工具，直接调用生产 `NeteaseEnhancedSourceProvider`，不加入测试套件，也不创建下载任务或导入曲库。

在仓库根目录执行：

```powershell
dotnet run --project ShineMusicApi/tools/NeteaseProbe/NeteaseProbe.csproj
```

仅检查媒体工具时，在命令后加 `-- --check-tools`。它与 `PlaybackProbe` 的同名参数都会验证 ffmpeg、ffprobe 能否运行并正确响应版本命令，无需音源或账号。定位规则见[本机入口](#macoswindows-和-linux-本机入口)。执行实际音源检查前启动本地 api-enhanced 服务，默认地址 `http://127.0.0.1:3001`，可用 `--base-url` 指定。`--help` 显示参数，`--track-ids` 接受最多 20 个逗号分隔 ID。

### 验证内容

工具默认匿名，不加载应用配置、环境中的平台 Cookie 或已保存凭据。

1. 默认逐曲验证 `5275429,66842,186016,347230`；读取标题、艺人、专辑与时长，供核对正确版本。
2. 每首仅请求 Lossless 候选，不接受320K或其他有损回退。
3. 用生产公网隔离传输下载完整 FLAC，不向 CDN 发送平台 Cookie；单文件上限100 MiB，每首总预算4分钟。
4. 核对字节数与 Content-Length，计算 SHA-256；ffprobe检查单音轨FLAC及完整时长，ffmpeg `-xerror` 完整解码。
5. 每首独立记录成功或失败；商业样本缺资源也计入失败，不再只以免费样本主链路判断整体通过。

每次报告写入仓库 `logs/local/netease-probe/<UTC时间>/report.json`。验证期间下载的每曲FLAC在正常完成或异常退出流程中自动删除，报告保留字节数、哈希和媒体检测证据；清理失败会记录 `temporaryAudioCleanup` 并返回失败。强制结束进程或断电仍可能留下文件。这些输出不入 Git，也不进入曲库。报告不包含 Cookie、授权头或完整音频 URL；失败仅记录阶段与异常类型，避免异常消息暴露签名链接。

退出码0表示所选曲目全部通过，1表示有曲目或凭据准备失败，2表示参数无效；检查 `passedTracks/requestedTracks` 与每曲结果，不能只看报告文件存在。

登录对照必须先在 Web `/source-download` 扫码连接自己的网易账号，再显式使用 `--auth saved --credential-content-root` 指向 API 的实际内容目录。工具复用生产加密凭据存储，不要求手填Cookie；无保存凭据时失败，不能悄悄回退匿名。可用 `--credential-directory` 覆盖API实际配置目录；默认 `data/netease-enhanced`。示例：

```powershell
dotnet run --project ShineMusicApi/tools/NeteaseProbe -- --auth anonymous --track-ids 5275429,66842,186016,347230
dotnet run --project ShineMusicApi/tools/NeteaseProbe -- --auth saved --credential-content-root C:\Learn\ShineMusic\ShineMusicApi\ShineMusic.Api --track-ids 5275429,66842,186016,347230
```

saved 模式先复用账号服务核对网易登录，仅在报告中保留 `accountStatus.Configured/Authenticated` 布尔值，不保存用户资料；会话无效或状态查询失败时停止，不回退匿名。失败阶段 `credential_setup` 与 `account_status` 分别表示凭据准备和登录核对未完成。

登录有效不等于拥有每首歌的无损下载权益；对同一组ID分别运行两种模式，按完整文件结果比较。免费账号不会自动获得 VIP 权益，未取得资源也可能涉及版权、地域或具体版本，不能保证购买 VIP 后均可下载。当前采用持久保存、失效重新扫码，不承诺永久自动续期。生产下载的原有音质顺序保持不变，此工具的仅无损策略不修改生产配置。

### 实测边界

2026-12-11 的匿名实测中，免费样本完整下载 6,354,541 字节，ffprobe 检测为 FLAC、44,100 Hz、双声道、62.706667 秒，完整解码成功；三个商业样本均没有完整下载资源。

2026-12-12 使用已确认有效的用户免费账号，与同时间匿名请求对照四首歌曲：两种模式均为 1/4，5275429 完整下载 6,354,541 字节、FLAC 16bit/44.1kHz/双声道、62.706667 秒、完整解码退出 0，SHA-256 相同；66842《十年》、186016《晴天》、347230《海阔天空》均未取得无损资源。仅证明本组样本登录后没有改善，不代表全部曲库或 VIP 账号结果。脱敏证据见本机 `logs/local/netease-probe/20261212-094442-081-0031eae302a34e0092d1d5534495419a/report.json`（saved）及 `20261212-094506-788-1dda47e0718248bab739a762a1fadf89/report.json`（anonymous）；临时音频均已清理，未写曲库。

这些结果只证明该时间、该匿名会话及固定样本的可用性。FLAC 编码和完整解码不能证明上游从未进行有损转码，也不能据此推断其他曲目的版权权限、下载可用性或无损质量。

历史诊断曾临时关闭 NuGet 审计；该做法不是正常运行前提。后续运行保留默认审计，以当前依赖及实际还原输出为准。

<a id="ffmpeg"></a>

## FFmpeg 测试依赖

Real media tests accept a directory containing both `ffmpeg` and `ffprobe`, in this order:

1. `SHINEMUSIC_TEST_FFMPEG_BIN`.
2. `ShineMusicApi/tools/ffmpeg/bin/` in a repository checkout.
3. A directory on the process `PATH`.

On Windows the executable names end in `.exe`. The test helper supplies absolute paths to both the synthetic-audio generator and `FfmpegMediaService`; it does not change the system `PATH`.

The local Windows tools prepared on 2026-11-25 are Gyan's FFmpeg 9.1 essentials build. [FFmpeg's download page](https://ffmpeg.org/download.html#build-windows) lists Gyan as a Windows build provider. The source archive was downloaded from [Gyan's release essentials ZIP](https://www.gyan.dev/ffmpeg/builds/ffmpeg-release-essentials.zip), verified against its [published SHA-256](https://www.gyan.dev/ffmpeg/builds/ffmpeg-release-essentials.zip.sha256), and only the two executables plus the included license were extracted here.

Verified archive SHA-256:

```text
B9BBBB3ACECE000CBEEC994F856649354E52C773807841E78908374B24D658FD
```

The release URL can change when the provider publishes another version, so verify the checksum for a fresh download. Binaries and archives are local ignored dependencies. The extracted license is available locally as `ShineMusicApi/tools/ffmpeg/LICENSE.txt`.

To choose an existing installation for one PowerShell session:

```powershell
$env:SHINEMUSIC_TEST_FFMPEG_BIN = 'C:\path\to\ffmpeg\bin'
dotnet test ShineMusicApi/ShineMusic.Tests/ShineMusic.Tests.csproj
```

<a id="metadataprobe"></a>

## 元数据诊断工具

这个独立工具链接生产的封面获取、请求限流、元数据配置、封面编码接口、身份文本归一化和曲目匹配源码，用于小样本诊断。运行时不启动 API、数据库、RabbitMQ 或业务导入任务。

### 构建与测试

安装 .NET 10 SDK 或支持 `net10.0` 的更新 SDK，从仓库根目录运行：

```powershell
dotnet build tools/MetadataProbe/MetadataProbe.csproj
dotnet test tools/MetadataProbe/MetadataProbe.Tests.csproj
```

测试项目链接正式的 `ArtworkFetcherMatchingTests.cs`，使用受控 HTTP 响应，不向真实 iTunes 发起请求。测试用例数量以当前测试发现结果为准。

### 真实网络诊断

从仓库根目录执行：

```powershell
dotnet run --project tools/MetadataProbe/MetadataProbe.csproj -- .artifacts/diagnostics/metadata-probe
```

工具按内置小样本匿名调用 iTunes，报告写入指定目录的 `metadata-probe.json`，封面可能写入其 `artwork/` 子目录。输出目录由调用者指定；示例目录已被 Git 忽略。需要保留既有证据时使用新目录。

报告中的 `success`、`error` 及返回元数据描述本次请求结果。网络、目录差异、曲目本地化、专辑或时长差异均可能影响结果；不将单次未命中解释为平台永久不可用，也不将小样本成功外推为全曲库正确率。

### 项目目录隔离

两个项目共享源码目录，`Directory.Build.props` 按项目名分别使用 `obj/MetadataProbe/`、`obj/MetadataProbe.Tests/` 及对应的 `bin/` 子目录，避免 NuGet 的 `project.assets.json` 相互覆盖。整个 `obj/`、`bin/` 被排除出默认源码收集，旧生成文件不会混入编译。

若 VS Code 的 C# Doctor 仍保留修复前的还原提示，先确认上面的构建与测试成功，再重新检查；必要时运行 `Developer: Reload Window` 刷新项目状态。

系统运行与配置说明见 [项目总览](#shine-music)。

<a id="acceptance"></a>

## 后端验收与测试隔离

更新日期：2026-12-05。

从仓库根目录执行（需要 .NET 10 SDK）：

API 可以继续由 Visual Studio 或命令行运行；测试使用自己的内存 HTTP 宿主，不占用 API 的监听端口。直接从 VS 测试资源管理器或下面的命令启动测试即可。

未设置数据库连接时，测试进程会按需自动创建一个独占的 `postgres:16-alpine` 临时容器，使用 Docker 随机分配的 localhost 端口、随机测试库和随机密码；正常退出时只清理自己拥有的容器。需要已启动的 Docker 和本地已有的 `postgres:16-alpine` 镜像；首次使用可先显式执行 `docker pull postgres:16-alpine`，测试本身不会下载镜像。

也可以显式指定现有的专用测试数据库（库名以 `shinemusic_test` 开头）；此时不会启动 Docker。不要使用开发库。所有数据库 Fixture 都会为每个实例创建并清理独立 schema：

```powershell
$env:SHINEMUSIC_TEST_POSTGRES_CONNECTION = 'Host=127.0.0.1;Database=shinemusic_test_local;Username=<test-user>;Password=<test-password>'
```

```powershell
dotnet test ShineMusicApi/ShineMusic.Tests/ShineMusic.Tests.csproj --filter "Category=SourceDownloadAcceptance"
```

全量回归：

```powershell
dotnet test ShineMusicApi/ShineMusic.Tests/ShineMusic.Tests.csproj
```

全量回归中的 `RealDatabaseStartupTests` 和 `SourceDownloadAcceptance` 验收筛选统一使用上述连接选择规则。显式 `SHINEMUSIC_TEST_POSTGRES_CONNECTION` 优先，连接目标须为专用测试数据库且数据库名以 `shinemusic_test` 开头；格式错误或指向开发库时直接报错，不会自动忽略错误配置，也不会读取仓库 `.env`。连接串包含测试凭据，应由本地环境或 CI 注入，不提交实际部署凭据。

数据库替身与 API 集成测试显式使用 `Testing` 环境，避免加载本地开发基础设施配置。真实启动测试也使用独立 schema 和临时媒体目录，并禁用后台任务，能够与其他测试进程并存。CI 可继续注入独立的 `shinemusic_test_ci` 数据库并安装 FFmpeg；本地真实媒体测试的工具定位方式见下一节。

### API 接口与业务场景覆盖

`ApiEndpointCoverageTests` 从 Controller 路由元数据枚举接口，并要求与 Swagger、运行时 EndpointDataSource 完全一致。当前操作数量以该测试中的清单和运行时枚举结果为准，不在说明中维护另一份固定数量。每个操作都通过 TestServer 发请求，验证匿名/普通用户/管理员权限边界及返回状态是否符合 OpenAPI 响应定义。新增或改动路由导致清单数、Swagger 与运行时端点不一致时，清单测试会失败。

```powershell
dotnet test ShineMusicApi/ShineMusic.Tests/ShineMusic.Tests.csproj --filter 'FullyQualifiedName~ApiEndpointCoverageTests'
dotnet test ShineMusicApi/ShineMusic.Tests/ShineMusic.Tests.csproj --filter 'FullyQualifiedName~ApiBusinessScenarioTests'
```

API 场景测试覆盖邀请注册与会话轮换、歌单和收藏读写/所有权隔离、点歌投票与撤回、通知读写隔离，以及使用确定性假解析器的歌单导入/排队。TestServer 使用每次运行专属的 `shinemusic_test_*` 数据库和独立 schema；RabbitMQ 消息、队列管理 HTTP 和歌单解析使用测试替身，文件根目录位于临时目录，不访问正式数据或在线音源。逐接口覆盖主要验证 HTTP 路由、授权、请求绑定和文档响应契约；跨接口业务规则由相应场景测试及已有专用集成/验收测试验证。

真实媒体测试需要同时安装 `ffmpeg` 和 `ffprobe`。测试优先使用 `SHINEMUSIC_TEST_FFMPEG_BIN` 指定目录，其次使用仓库的 `ShineMusicApi/tools/ffmpeg/bin`，最后查找进程 `PATH`；不需要修改系统 `PATH`。Windows 工具来源及本地安装说明见 [FFmpeg 测试依赖](#ffmpeg)。

```powershell
$env:SHINEMUSIC_TEST_FFMPEG_BIN = 'C:\path\to\ffmpeg\bin'
dotnet test ShineMusicApi/ShineMusic.Tests/ShineMusic.Tests.csproj --filter 'Category=FfmpegIntegration|FullyQualifiedName~AssetLifecycleTests.Real_audio_upgrade|FullyQualifiedName~UserUploadChainTests'
```

### 12 项验收标准与测试映射

1. **无损验证**：`A01_A02_Probed_quality_and_metadata_survive_validation_and_import_handoff(true)` 验证完整 FLAC 通过、探测字段完整、文件与入库消息关联正确。
2. **320K 验证**：同一测试的 `false` 分支验证实测 MP3 320kbps 通过，并检查导入记录的真实文件 SHA-256。
3. **编码伪装拦截**：`A03_Mismatched_codec_cannot_create_import` 覆盖 FLAC/MP3 与 WAV/AAC 容器编码不符，拒绝后无导入条目、批次或消息，隔离文件已清理。
4. **试听与占位拦截**：`A04_Preview_including_consistently_mislabelled_source_is_cleaned` 覆盖 11 秒绝对下限、45 秒相对偏差、本源一致错标为 60 秒但跨源为 269 秒。`A04_Short_complete_song_matching_cross_source_is_not_rejected` 防止误伤跨源一致的短曲。
5. **文件完整性**：`A05_File_hash_match_passes_and_tampering_is_rejected` 对真实文件计算 SHA-256，验证匹配与 `hash_mismatch`；`A05_Tampered_download_never_reaches_import_queue` 在真实下载任务探测阶段注入文件修改，验证无法移交导入且清理产物。
6. **同源音质降级**：`A06_Sq_network_or_validation_failure_attempts_hq_in_order` 分别注入 SQ 网络错误和 SQ 试听产物，断言 SQ→HQ 请求顺序、采用 HQ、失败文件清理。
7. **低码率降级门槛**：`A07_Actual_low_bitrate_cannot_bypass_policy_using_high_quality_label` 防止 HQ 标签掩盖实测 128K；`A07_Low_candidate_is_only_downloaded_when_explicitly_allowed` 验证默认不下载 PQ、显式 `AllowLossyFallback=true` 才允许。
8. **多源换源降级**：`A08_Fallback_uses_priority_and_only_unambiguous_identity` 验证失败任务经真实换源服务和聚合器创建新任务，按音源优先级选择，排除原源/禁用源，跳过不同标题、Live 歧义和不同艺人。
9. **故障隔离与预算**：`Faults_and_uncooperative_timeout_are_isolated_from_healthy_sources` 验证单源异常、不配合取消的超时隔离；`Budget_or_external_cancellation_preserves_completed_results_without_penalizing_sources` 验证总预算/外部取消保留完成结果，等待并发槽的源不被误记故障。
10. **熔断触发与拦截**：`Consecutive_business_failures_open_at_default_or_custom_threshold_and_block_requests` 验证默认 5 次及自定义 2/7 次阈值、连续业务故障不被调用成功清零、Open 后不调用 Provider。
11. **冷却与恢复**：`Monitor_and_dispatch_recover_then_escalate_cooldown_with_a_cap` 经真实监控器巡检与调度验证 Open→HalfOpen→Closed、失败立即 Open、冷却 10→20→25→25 封顶、成功后重置；`Hosted_monitor_timer_uses_tracker_clock_and_never_enables_disabled_sources` 验证托管监控定时器也使用同一可控时钟。
12. **配置禁用与故障分类**：上述托管监控测试验证配置禁用不被自动启用；`Non_retriable_business_errors_neither_trip_nor_reset_existing_failures` 覆盖鉴权、无版权、不存在、重复等明确业务错误及大小写处理，不累计熔断，也不清零已有故障。

### 隔离与验证边界

- 所有数据库 Fixture 使用专用 PostgreSQL 测试库中的独立临时 schema；相关用例也使用隔离临时文件、受控 HTTP 响应及记录消息的总线替身。Fixture 结束时删除 schema 和文件，不会读取开发数据库，也不连接真实音源或 RabbitMQ。
- Registry、Orchestrator、HealthTracker、HealthMonitor、SearchAggregator、SourceDownloadJob、SourceDownloadService、SourceDownloadFallbackService、AudioValidator 和 QualityGate 使用生产实现。
- 媒体端口注入可控探测结果；测试验证探测后的业务行为，不验证外部 ffprobe 可用性或音源的实时资源。容器与编码不符检测不能识别所有已转为合法 FLAC 的有损来源。
- SHA-256 证明已下载字节与校验时文件一致；没有来自供应方的可信期望哈希时，不声称证明上游文件真实性。
- 冷却推进不等待真实分钟；故障隔离测试仍使用短秒级真实预算验证非协作超时。
- 未标记 `SourceDownloadAcceptance` 的既有测试不属于该筛选集；全量运行可能包含按环境变量启用的外部集成测试，跳过不能视为通过。

<a id="netease-service"></a>

## 网易源码服务

ShineMusic 使用`services/netease-enhanced/upstream/` 中的源码运行网易云 API 服务。上游是 `NeteaseCloudMusicApiEnhanced/api-enhanced`，从项目官方 npm 发布包获取 `4.42.0` JavaScript 源码，已核验 SHA-512 并保留 MIT 许可。`services/netease-enhanced/UPSTREAM.json` 记录下载地址、摘要和源码范围；发行包未提供 `gitHead`，其中的仓库协议核对提交不作为源码包构建提交。上游源码不包含安装后的依赖、Git 历史和文档截图。

### 启动

推荐从仓库根目录构建并启动独立的本机服务：

```powershell
docker compose up -d --build netease-enhanced
docker compose ps netease-enhanced
```

镜像采用多阶段构建：依赖安装只由 `package.json` 和 `pnpm-lock.yaml` 决定，普通源码修改可复用依赖层；最终镜像不包含 pnpm 安装器。容器使用非 root 用户、移除 Linux capabilities、禁止提权，并将 Docker JSON 日志限制为每个 10 MiB、保留 3 个文件。健康检查通过本机 HTTP 请求验证 API 首页可响应；这只代表服务进程及 HTTP 页面已就绪，不代表外部网易接口或某首歌曲可用。宿主仅开放 `127.0.0.1:3001`，不会发布到局域网。

在分别启动基础设施、API 和 Web 后，管理员可在 Web 的「音源抓歌」页面搜索、播放或下载选中曲目。Docker Compose 是本文维护的网易服务启动方式。

其他受信任程序可带 ShineMusic 管理员会话的 `Authorization: Bearer ...` 请求 `GET /api/v1/admin/source-providers/netease/tracks/{歌曲ID}/stream` 取得音频数据，支持单段 `Range` 和 `If-Range`。该接口在每次请求时重新取链，只传输公开网络音频，响应不缓存；请勿把登录令牌放在 URL 中。网页使用带鉴权的请求完整加载音频后播放，首次起播时间包括音频传输时间。

### ShineMusic 配置

仓库 `ShineMusicApi/ShineMusic.Api/appsettings.json`：

```json
{
  "SourceDownload": {
    "NeteaseEnhanced": {
      "Enabled": true,
      "BaseUrl": "http://127.0.0.1:3001",
      "Cookie": "",
      "TimeoutSeconds": 20
    }
  }
}
```

没有此配置节时新实现默认关闭。旧的 `SourceDownload:Netease` 配置不启用本实现。运行在其他主机的源码服务必须使用 HTTPS；更改地址或端口时同时更新 API 和 Worker 的配置。

需要账号权限时，在 Web 或 App 的「音源抓歌」页面主动点击扫码连接，使用网易云音乐扫码并确认；首次尚无凭据也可发起登录。页面支持查看账号状态、重新扫码与断开连接，二维码仅绑定当前管理员，过期后需要重新生成。平台 Cookie 不返回前端，也不写入浏览器或 App 存储。

API 将 Cookie 加密保存在 `SourceDownload:NeteaseEnhanced:CredentialDirectory`（默认 `data/netease-enhanced`，相对后端 ContentRoot 解析）。独立 Worker 每次请求重新读取该文件，因此须与 API 共用此目录及其中的 `keys/`，由部署目录权限控制访问，放在 Web 静态目录之外。断开连接持久化清除标记，同时屏蔽环境变量中遗留的 Cookie；重新扫码后恢复新登录态。

首次保存前仍可通过 API/Worker 的进程环境变量 `SourceDownload__NeteaseEnhanced__Cookie` 提供平台 Cookie，变更后重启对应进程。不要写入源码或上游 `.env`；适配器只把凭据放在发往配置服务的 POST JSON 中，音频下载客户端不携带 Cookie 或 Authorization。

搜索使用 `/cloudsearch`，歌曲详情使用 `/song/detail`，下载取链使用 `/song/download/url/v1`。页面播放另用 `/song/url/v1`，并显式传入 `unblock=false`；部署配置应关闭上游通用自动换源。下载任务来源标识保留 `netease`，不会把其他平台的音频当作网易资源。

生产来源按三项职责分别注册：`netease-search` 只实现搜索，`netease-metadata` 只实现元数据，`netease` 提供下载能力。三者明确共享 `TrackIdNamespace=netease`；请求筛选 `netease` 仍可找到搜索角色，搜索结果创建任务时由调度层映射到下载角色。新增来源可只实现 `IMusicSearchProvider`、`IMusicMetadataProvider` 或 `IMusicDownloadProvider`，生产下载不要求同时存在旧综合接口实例。旧综合适配基类仅用于过渡调用与测试，不是新来源的实现要求。

原 `SourceDownload:ProviderFramework:Providers:netease` 配置继续控制三项能力；也可显式配置 `netease-search` 或 `netease-metadata`。角色配置存在时整块优先于平台配置，省略字段采用配置类型的默认值，不逐字段继承。下载角色继续使用 `netease` 配置。

调度层只在明确共享编号空间时直接传递歌曲 ID；不同平台的相同 ID 不会被视为同一首歌。选中歌曲在原编号空间没有下载角色时，建任务流程会通过目标平台的独立搜索角色查找该平台自己的编号，以标题、艺人、版本、专辑及有效时长进行双向身份确认，再交给目标下载角色。元数据补全也可先查询元数据平台自己的编号，读取详情后再次核对身份；不确认则保留快照。任务中的原始目标身份与实际下载编号分别保存，目标平台的资料不会覆盖原始校验基准。

跨平台映射单次最多查询 5 个编号空间、共 10 个搜索角色、每源最多 10 条结果，共享 15 秒期限。同一目标空间出现多个不同匹配编号、搜索失败或超时，都不会自动选择第一条；缺少标题、艺人或正时长时也不猜测。目标平台必须存在启用的独立搜索实现才能自动找到其编号，只有下载实现而没有目标编号查询能力时不能凭空完成映射。同编号空间直通不增加搜索请求，后台搜索列表也不会为每条结果额外启动跨平台查询；映射发生在选曲建任务或资料补全过程。本版不持久化跨平台编号对照表。

下载接口可返回完整候选地址或当前任务隔离目录中的文件，公共流水线继续负责体积限制、哈希、实际媒体检查及入库移交；身份映射成功与取得地址都不等于文件已通过验证。

### 下载与验证边界

搜索成功或返回直链不代表音频已经下载或入库。单曲资源仍受版权、登录权限及网络影响；适配器拒绝试听片段，默认请求 320K，按下载器给出的质量链逐档取链。文件落地后继续使用 ShineMusic 原有的身份、实际码率、时长、完整解码和发布校验。

升级上游时更新固定版本、来源摘要和依赖锁，先运行离线协议、来源注册及媒体回归，再对固定曲目做真实网络验证。不要把某首歌曲成功当作所有歌曲或账号权限均已验证。

匿名调用不需要配置 Cookie，但可下载范围受单曲权限限制：免费曲目可能返回完整 MP3 或 FLAC，商业曲目也可能只返回资源不可用状态。请求 `lossless` 只是目标音质，仍须检查实际返回格式并对下载文件运行 ffprobe 和完整解码，不能把播放接口返回的低码率文件当作无损下载。

#### 真实网络验证

`ShineMusicApi/tools/NeteaseProbe` 直接调用生产 Provider，以匿名方式验证搜索、详情、文件下载和完整解码。运行前启动本服务，按[工具说明](#neteaseprobe)使用 `--check-tools` 确认 ffmpeg 和 ffprobe。该工具不创建曲库条目，脱敏报告写入 `logs/local`。样本结果只能证明这些曲目在本次请求时的可用情况。

<a id="archive-service"></a>

## Archive 现场 FLAC 独立服务

独立 C#/.NET 10 服务，不依赖网易、不需要 Node/Python 或第三方 NuGet 包。音源为 Internet Archive Live Music Archive 的公开艺人授权现场录音，**不是主流录音室曲库的替代品**。

从仓库根目录启动：

```powershell
dotnet run --project services/archive-lossless/ArchiveLossless.csproj
```

打开 http://127.0.0.1:5192 ，输入艺人名搜索演出，选择演出、选择 FLAC，等待完整下载和验证，然后点击保存链接。保持页面打开；中止请求会取消下载并删除未发布的文件。默认只有本机可以访问，不要把这个无登录的本机工具暴露到公网。

需要 .NET 10 SDK/runtime 和 ffmpeg、ffprobe。在 Windows 仓库中会自动向上查找 `ShineMusicApi/tools/ffmpeg/bin/*.exe`，其他环境使用 PATH。可通过环境变量 `Archive__FfmpegPath`、`Archive__FfprobePath` 指定工具，`Archive__DataDirectory` 指定数据目录。监听地址默认 `127.0.0.1:5192`，可用 ASP.NET Core `--urls` 参数调整，但仍拒绝远程客户端。

服务最多同时下载两首，单首上限 512 MiB，整次请求最多十分钟。它读取官方 metadata，要求公开的 `mediatype=etree`、`collection` 包含 `etree`，只列出带合法 MD5 的原始 `.flac` 文件；下载仅允许 Archive HTTPS 域和其子域的重定向。保存到随机 GUID 文件名，核对文件长度、官方 MD5、ffprobe FLAC 编码/采样率/位深/时长（有上游长度时允许5秒差值），再使用 ffmpeg `-xerror` 完整解码，全部通过后才发布下载链接。SHA-256 和实测媒体参数记录在响应中。

下载文件及验证清单保存在服务内容目录的 `data/`，重启后仍可通过原链接获取。它们由用户自行管理、删除；没有后台自动清理。强制结束宿主可能留下 `.part`，该文件没有对应下载接口。

FLAC、MD5 和完整解码证明传输完整、容器编码有效，不证明录音来源从未有损转码。页面会返回录音 source/lineage 供检查（API `/items`）；应优先选有明确无损录制链路的录音，MiniDisc、MP3、广播来源不能视为源头无损。官方集合的艺人许可可从对应 Archive 艺人集合页查看。

API 示例见 `ArchiveLossless.http`。`GET /search` 搜索的是演出级元数据和文本，**不是歌曲级目录**，未命中不代表整个网站没有该艺人作品；返回结果仍需 `/items/{identifier}` 筛选可下载 FLAC。错误使用 Problem Details；没有音源可用性承诺，测试结果需要以逐首下载证据为准。

该服务保持独立，未注册进 ShineMusic Provider、未自动导入曲库、未修改现有音质策略。启动服务不意味着上游互联网和所有录音都可用，`/health` 只检查宿主。

## Jamendo 独立艺人 FLAC 服务

独立 C#/.NET 10 源码在 `services/jamendo-lossless`。直接访问 Jamendo 官方元数据和音频域，本地生成 `X-Jam-Call`，无需账号、Node/Python 或作者远程解析服务。只请求平台当前允许下载、带 Creative Commons 许可的曲目；下载前重新读取权限，请遵守返回的署名、非商业、禁止改编等具体条款。

从仓库根目录启动：

```powershell
dotnet run --project services/jamendo-lossless/JamendoLossless.csproj -c Release
```

打开 [Jamendo 本机服务](http://127.0.0.1:5193)，搜索艺人/歌曲，或输入曲目 ID（已验收样本 `31427`），查看许可后下载。搜索结果的权限字段可能不完整，必须以单曲详情和下载时重新校验为准。下载请求完成前保持页面打开；成功后点击保存 FLAC。此服务保持独立，未注册到 ShineMusic Provider，也不自动导入曲库。

页面提供 Shearer《Dummy》（31427）一键示例，并说明 ID 来自搜索结果或官方 `/track/31427` 链接，不能使用网易/QQ的ID；同时明确显示独立艺人曲库边界、未接入国内平台及中文热门通常搜不到的限制。

开发启动需要 .NET 10 SDK；Windows 自包含发布可直接运行 `services/jamendo-lossless/publish/verified-win-x64/JamendoLossless.exe`，仍需 ffmpeg、ffprobe。发布命令：

```powershell
dotnet publish services/jamendo-lossless/JamendoLossless.csproj -c Release -r win-x64 --self-contained true -o services/jamendo-lossless/publish/verified-win-x64
```

Windows 会从服务内容目录向上寻找 `ShineMusicApi/tools/ffmpeg/bin`；其他环境使用 PATH。配置项为 `Jamendo__FfmpegPath`、`Jamendo__FfprobePath`、`Jamendo__DataDirectory`。默认监听 `127.0.0.1:5193`，并拒绝非 loopback 客户端。日志写控制台，避免 Windows 事件日志写入权限影响错误响应。端口占用等启动 I/O 失败会输出提示并以退出码1结束，避免未处理异常触发应用程序错误弹窗；不要重复启动已监听的实例。`/health` 仅表示宿主运行，不能证明上游可用。

API 示例见 `services/jamendo-lossless/JamendoLossless.http`：`GET /search?query=Shearer`、`GET /tracks/31427`、`POST /downloads`（JSON `{"trackId":31427}`），成功返回 201、Location 和验证结果；`GET /downloads/{id}/file` 支持完整下载和 Range。非法输入400，资源不存在或未允许下载404，媒体验证失败422，上游失败502，服务内部超时504。上游可用性会变化，不做自动重试承诺。

单首上限512 MiB，最多同时两首，整个下载最多十分钟。每次重定向限制在官方 Jamendo HTTPS 域；有 Content-Length 时要求实际长度一致，随后检查 FLAC 单音轨、采样率/位深/时长，并用 ffmpeg `-xerror` 以原位深流式解码 PCM，核对 STREAMINFO 的总采样数及非零 MD5，再发布随机文件名与清单。MD5 未提供时仍须通过精确采样计数；总采样数缺失、位深不属于 8/16/24/32 或头部与探测结果不一致时返回 422。SHA-256 用于标识本次文件，Jamendo 未提供官方文件校验和；FLAC 和完整解码不能证明录音母源从未经过有损转码。取消时先等待验证子进程退出再清理。文件默认存放在服务内容目录 `data/`，重启后链接仍可用，由用户管理；强制终止宿主可能留下无下载链接的 `.part`。GET 信任本机文件和清单，不重复解码。

2026-12-12 实测：最终 Windows 自包含服务真实下载 Shearer《Dummy》（31427），21,260,833字节，FLAC 16bit/44.1kHz双声道，158.426667秒；SHA-256 与历史上游样本一致。完整 GET 200且哈希一致、完整解码退出0，Range 206返回1024字节，非法ID400、真实禁止下载曲目1785578返回404、不存在资源404、越界Range416。另一次隔离实例遇到上游失败，正确返回502且无临时文件。后续同一禁止下载曲目复查遇上游超时返回504，不能保证每次都能完成权限查询。详细验收报告仅保存在本机。这些是专项验证，不是完整CI。

历史上游矩阵另有8首/4位独立艺人完整FLAC下载通过，艺人profile涉及 DEU/ESP/USA/FRA；这是profile地区，不代表国籍或四国网络出口。Maya Filipič profile为ESP，官方简介记载生于斯洛文尼亚。六组主流曲目对照均未命中原唱，**主流商业曲库广覆盖仍未达标**，不能用独立艺人成功样本替代该目标。历史证据位于 `logs/local/third-source/public/matrix-report.json`、`artist-evidence.json`、`mainstream-controls.json`。

2026-12-12 后续当前可用性复验：Jamendo 搜索200，曲目31427下载201，完整文件GET200（21,260,833字节）、FLAC16bit/44.1kHz双声道、158.426667秒，完整解码退出0，Range206/1024字节。网易匿名免费样本5275429也完整下载6,354,541字节并解码通过，但66842、186016、347230均无下载URL；国内主流匿名广覆盖仍未完成。证据在本机 `logs/local/current-jamendo/live-report.json` 与 `netease-live.json`。本次初始Jamendo502来自受限执行环境的出网，正常宿主网络重启后复测成功；健康200本身不能证明上游下载能力。

音源调研资料仅保存在本机，克隆仓库不包含这些归档、解压副本和离线依赖。固定参考源码、commit、许可证和哈希保存在 `services/source-candidates/public`，.NET运行不依赖归档的yt-dlp/Python。Qobuz/Tidal源码备选在 `services/source-candidates/commercial`；hifi-api的61个wheel（17,350,039字节）已核验哈希并有Windows CPython3.11离线重建记录，不包括Python安装器，也不能推导qobuz-dl依赖已离线重建。商业备选尚无有效账号音频下载验收，不满足匿名下载交付。

## 维护记录

- 2026-12-16 完成深度审查剩余 22 项 P2 的本地完整整合验收，保留全部 P1。包含根 `shared` 的完整安全源码快照离线还原及 Release 全解决方案构建通过（0 警告、0 错误）；一次性 PostgreSQL 16.16 最终非规模回归 **2,635/2,635、0 失败、0 跳过、退出 0**，另有 F6 Scale 3/3。相关定向 105/105 与配置/路径专项 41/41 是重叠验证，不与全套累加。整合构建修正流读取内部 helper 的取消参数顺序、Unix 权限调用显式 UTF-8 NUL 字节、测试计时器释放及测试流异步实现；下载默认配置测试复用已有源码路径 helper。首轮全套的 18 条失败来自隔离快照缺三个已提交配置和一条旧测试路径，补齐安全配置并修正路径后完整重跑通过，原断言未放宽。点歌写入 40/40、资产生命周期 26/26、重新匹配 2/2 均纳入最终全套；本轮临时数据库已正常停止。未执行 Git 暂存、提交或推送。
- 2026-12-16 继续处理深度审查 P2。收听历史仅以 `play` 事件统计次数与最近时间，在计数和分页前过滤不可见曲目，并以曲目 ID 稳定处理同时间戳；歌单下载队列索引在新库和已有表重启时均补齐。到期资产按存储键统一回收，保护引用仍阻止删除，分页扫描可继续处理前 100 条之后的资产。导入后台任务与发布流程共用结算规则，身份拒绝计入带错完成，重复结算保留首次完成时间。该数据批次隔离 Release 全解决方案构建为 0 警告、0 错误，一次性 PostgreSQL 16.16 新回归 26/26、0 跳过；相同测试运行于保留 P1 的旧实现为 14 失败、12 通过。首次运行发现的结算锁参数格式错误已修正并重新构建、复验。可按 `ListeningHistoryIntegrityTests|PlaylistDownloadQueueSchemaTests|StorageRetentionIntegrityTests|ImportBatchSettlementIntegrityTests` 选择回归。
- 同轮 App 收藏读写共享版本，同曲写入按顺序执行，读取会等待包括等待期间新增的所有写入；账号切换使旧响应及回滚失效。暂停保留当前曲目尚未返回的歌词，原生切歌正确接受 0 秒进度，队列外单曲播放建立并选中单曲队列。播放进度单独保存小记录，兼容原有账号隔离的队列快照；5,000 首队列的进度回归不再遍历队列。本轮完整 App Node 回归 243/243、类型与 i18n、排除 `.env*` 的安全副本调试资源包构建均通过；H5 移动/桌面 mock 76/76，2 workers、0 retries，运行器退出 0。本轮端口归属核实后清理了阻碍 Windows 收尾的测试服务器；未生成 APK或验收真机。专项入口为 `node --test ShineMusicApp/scripts/test-library-races.mjs ShineMusicApp/scripts/test-player-state.mjs ShineMusicApp/scripts/test-player-lifecycle.mjs`。
- 同轮 Web 曲库编辑区分省略与清空，PATCH 增加可选 `clearTrackNumber`、`clearDiscNumber`、`clearReleaseYear`；地区以空字符串清空，数字输入先检查整数与范围，同时设置和清空同一字段返回验证错误。已播放后缓冲的共享播放器进入试听时暂停并保留进度，首次加载仍可取消。本轮完整 Web Node 回归 263/263、类型与生产构建、双端生成契约检查通过；后端 `CatalogMetadataPatchIntegrityTests` 13/13 已在完整 P2 快照和一次性数据库上验收。
- 同轮 AAC 缓存使用增量容量记账，初始化与周期清理核对磁盘；外部歌单响应以流读取，单响应最多 16 MiB，缺失或虚报长度头同样受限；JSON 直接解析 UTF-8 流，API 成功响应封装复用有效文档中的元素。本地目录映射建立 ID 字典，保留可见性及映射证据检查。歌单解析快照默认最多 128 份、每用户 8 份，总曲目 100,000、每用户 20,000，保留 15 分钟且每分钟清理；超过预算的单份结果不保留快照，后续依赖该快照的选择性导入可能需要重新预览。本轮缓存预算 4/4、解析缓存 7/7、HTTP 正文上限/超时/取消 11/11、响应封装 29/29（含两条 4 MiB 分配预算）、目录批量映射非规模 4/4 均通过；F6 的 500/1,000/5,000 首合成规模回归 3/3 通过；预热一次后五次中位耗时分别为 92.525/100.201/561.624 毫秒，进程 CPU 为 93.750/109.375/500.000 毫秒，托管分配为 15,260,968/29,777,472/147,712,856 字节。数据包含 SQL、身份和文件读取；CPU/分配不含独立 PostgreSQL 与原生分配，没有时间阈值、旧版改善比例或生产吞吐结论。
- 同轮三个宿主共用媒体工具路径解析；Unix 按当前有效身份检查候选可执行权限，不可用的 PATH 候选继续回退。两独立媒体服务新增共用工具样本和本机 HTTP 下载/Range 回归，CI 在三系统独立发布前执行两套 harness 并保留日志。Windows 本轮 Archive 10/10、Jamendo 24/24 及两套 Release 发布通过，发布物无测试目录或 harness 程序集。修正工具测试的 Windows 路径比较，新增 Jamendo 预取消与正文读取取消后清理、槽位归还及后续下载恢复检查。两端生产 HTTP 路由实测下载 201、Range 206 和字节；截断与取消通过真实 service 直接调用验证，未覆盖 HTTP 异常/取消端到端路径。CI 计划/本机入口/部署 28/28、工具 32/32、元数据工具 10/10 与 README 链接通过；Unix 原生权限和远端 CI 未执行。数据阶段曾缺配置的 `AdminImportRematchTests` 在本轮完整安全快照上 2/2 通过。

- 2026-12-16 完成深度审查中 12 项 P1 的修复与本地集成验收。Web 曲库编辑、封面、维护与歌词异步操作绑定当前曲目和编辑版本，歌词删除确认后再次核对归属，艺人使用独立输入并保留未改关系；Web 脚本回归 254/254、类型检查与生产构建通过。App 停止播放及原生暂停使旧校验失效，个人曲库按总数分页收齐，同时间戳按引用 ID 稳定排序；App 脚本回归 222/222、类型检查、i18n 与调试构建通过（未生成 APK）。H5 移动/桌面 mock 回归 76/76、退出 0；断言完成后清理了阻塞 Windows 测试收尾的本轮开发服务器子进程。
- 同轮点歌创建、重开、撤回、管理更新与发布联动集中到共用写入服务，投票和关注仅对目标重复键幂等，数据库初始化加入跨宿主锁。本轮隔离 Release 全解决方案构建 0 警告、0 错误；临时 PostgreSQL 16.16 上非规模回归 2566/2566、工具回归 32/32、元数据工具回归 10/10 均通过，0 跳过。末次补齐复用已有曲目的并发冲突映射为 409 后，以最新隔离构建再次运行点歌、初始化锁、曲库分页、发布重试/复用、重新匹配与目录映射等相关回归 88/88，包含实际发布入口的事务回滚验证。双端契约一致，CI 计划及本机入口 18 项、README 链接与差异检查通过。隔离旧基线对照中，D1/D2/B2/U2 的 28 项有 20 项失败，追加 B1 控制器 7 项有 6 项失败，证实回归能检出原行为。
- 同轮 Jamendo 增加 FLAC 原位深 PCM 采样计数与可用 MD5 校验，专项 20/20，通过 Release 构建及独立发布；缺总采样数或不支持的位深拒绝发布。Archive 清理异常仍归还下载名额，取消时等待子进程退出，专项 8/8、独立 Release 发布通过。两项均使用模拟上游和本地故障验证。部署备份按有效持久目录生成三个归档及来源清单，部署专项 10/10；Windows 临时目录的目录链接备份与恢复通过。Linux/systemd、真实上游、真机和真实大曲库恢复尚未验证。独立专项入口为 `dotnet run --project services/jamendo-lossless/tests/JamendoLossless.IntegrityTests.csproj -c Release`、`dotnet run --project services/archive-lossless/tests/ArchiveLossless.RegressionTests.csproj -c Release` 和 `node --test deploy/check-host.test.mjs`。

- 2026-12-15 补齐独立服务的目标架构包源，统一媒体工具定位，支持独立发布 Worker，增加本机预检、按服务启动和三系统 CI 检查。Windows 隔离副本中 20 个 .NET 项目 Release 构建 0 警告、0 错误。离线后端 346 项、工具 32 项、元数据 10 项通过，双端契约和两个媒体探针的离线检查通过。Archive、Jamendo 在 `osx-arm64`、`osx-x64`、`linux-x64` 和 `win-x64` 共 8 份框架依赖发布物均通过架构检查。macOS、Linux 原生运行和远程 CI 仍待验证。
- 同日验证本机入口 11 项、CI 计划 7 项、部署预检 5 项通过。覆盖目录链接启动、媒体工具执行权限回退和 Windows 环境变量大小写冲突。Git Bash 直接执行工作流中的独立服务发布步骤，在含空格的目录下通过两项 Windows 发布。

- 2026-12-14 修复 App H5 同曲重播、Web 批量上传重试和曲库渐进播放。元数据维护遇到活动租约或并发更改时返回冲突，撤销也会复核租约。Release 构建 0 警告、0 错误，双端契约、类型检查、App H5 与 Web 构建通过。一次性 PostgreSQL 16 专项 299/299 通过，包含 `CatalogMetadataMaintenanceTests` 10 项、`LibraryUploadIdempotencyTests` 6 项和播放票据 4 项，接口清单共 198 项。App 和 Web 的 Node 测试分别通过 204 和 239 项，App 国际化检查通过。H5 桌面与移动 Chromium 串行重播测试 2/2 通过。

- 同日使用一次性 PostgreSQL 16 执行完整非规模回归，2,503/2,503 通过，未跳过。独立白名单检出的 CI 计划与部署检查 11 项、README 链接、工具 32 项、元数据探针 10 项及 UNM 12 项通过。App 测试资源包构建通过。H5 首次并行专项曾在桌面首页超时，串行复验通过后，使用隔离端口、两个 worker 和零自动重试完整运行移动与桌面 Chromium，76/76 通过。H5 使用模拟 API，未验证真机 APK、生产部署或规模专项。

- 2026-12-14 本地 Chromium 134 模拟同一份 18,432,044 字节 WAV，每 25 毫秒发送 64 KiB。整曲 Blob 在 9,525 毫秒首播，Range 在 374 毫秒、已发送 720,896 字节时首播，206、拖动、暂停恢复、切歌和清空均通过。截至首播后一秒，两组浏览器进程工作集采样峰值分别为 273.9 和 249.9 MiB。共享页可能重复计算，单次模拟不能证明实际部署的内存降幅。

- 2026-12-14 修复先从歌单发布、再上传同曲不同码率文件时的导入失败。艺人、专辑艺人和流派查询现在为联表、筛选和投影使用相同的 SqlSugar 别名。两个入库方向都通过了包含 FFmpeg、发布、复用和播放的回归。
- 同日用 Windows 隔离副本验证。主解决方案 Release 构建 0 警告、0 错误。一次性 PostgreSQL 16 上的非规模测试 2,485 项全过，无跳过。工具测试 32 项、元数据探针 10 项、CI 计划与部署预检 11 项、UNM 12 项均通过。Archive、Jamendo、NeteaseProbe 和 PlaybackProbe 的 Release 构建通过，双端契约及文档链接检查通过。
- App 和 Web 复用本机依赖，类型检查和构建通过，脚本测试分别通过 202 项和 231 项。App 文案检查通过，17 张打包图标还原后哈希一致。H5 首轮有一项移动端榜单首屏超时，保留原超时与断言、关闭自动重试后整套复跑 74 项全部通过。使用本机 .NET SDK 11.0.101、Node 24.16.0 和离线缓存，未运行规模专项、全新 Yarn 安装、GitHub Actions 或真机 APK 验收。

- 2026-12-14 修正部署命令，显式指定 API 和 Worker 的 `.csproj`，避免将同目录解决方案中的测试和工具发布到 API 目录。两个项目在空目录发布成功，启动文件与 systemd 配置一致。同步更新 CI、契约和网易服务说明。隔离复验通过了 Release 构建、双端契约、一次性 PostgreSQL 16 专项 299 项、工具 32 项、元数据探针 10 项、CI 计划与部署检查 11 项、README 链接及 UNM 12 项。App 和 Web 从空缓存按锁文件还原，类型检查与构建通过，Node 测试分别通过 204 和 239 项。H5 首轮移动端榜单首屏超时，保留原超时和断言并关闭自动重试后，整套复跑 76 项通过。

- 2026-12-14 修复歌单匹配与结算、导入诊断和元数据探针的编译问题。导入作业在外部查询前用本地曲库补齐缺失字段，原文一致时才复用译文。管理员重新匹配跳过已关联曲目，写回时复查租约与关联状态。曲库映射查询和审计事务移入应用服务。接口清单覆盖 196 项，新增曲库映射和元数据维护的管理员权限断言。独立副本的 Release 构建为 0 警告、0 错误，歌单相关的 19 个原失败用例已全部复测通过。

- 2026-12-14 排除本机音源研究归档和开发通知脚本，同步整理根文档，清除 Jamendo 服务文件末尾的多余空行。在排除这些文件的独立副本中复查 README 链接和新增文件的空白差异。

- 2026-12-14 为 VS Code 指定正式后端解决方案，避免自动还原历史测试副本。开启直接和传递依赖审计后，11 个项目全部强制还原成功。新生成的依赖清单中，`Microsoft.Extensions.Identity.Core` 和 `Microsoft.Bcl.Cryptography` 均为 `10.0.16`。未修改包版本或警告策略，未在 VS Code 窗口中复测。

- 2026-12-14 补充免登录音乐元数据实测（本地报告）。QQ 音乐一次取回 100/100 个已知歌曲 ID 的详情。用网易公开新歌榜抽样跨平台搜索，20 首中首条严格命中 13 首，前 20 条内命中 15 首。另用 QQ 新歌榜抽样，网易与 iTunes 台湾区合计命中 13/20。批量详情需要已有 ID，尚未验证长期高频额度。只调研并核对本地证据，未接入新来源、未改数据库、未跑构建或全仓 CI。

- 2026-12-13 单独保存 App 紫色耳机猫候选图 [ShineMusic-2.png](ShineMusicApp/ShineMusic-2.png)（1024 × 1024）及 [SVG 源图](ShineMusicApp/ShineMusic-2.svg)。保留原图 `ShineMusic.png` 和原打包图标。App 的 `npm run typecheck` 与 `npm run build:app` 均通过，已核对源码和构建产物中的 22 处原图标引用及本机 17 张 PNG 的尺寸。未生成安装包。

- 2026-12-13：将 Web 品牌标识更新为紫色 C2 唱片，中心低对比 `Zzz` 以4秒周期、0/250/500ms错峰轻浮，favicon保持静态。`prefers-reduced-motion: reduce` 下完全停止动画。验证：`npm run build`（含类型检查）通过，SVG XML解析与专项diff检查通过；本机登录页38px图标加载成功、资源HTTP200，浏览器实际读取到3个4000ms动画及预期位移/透明度，模拟减少动态后动画数为0、三个字母animation-name均为none。侧栏/分享页引用经源码核对；未执行全仓CI。

- 2026-12-14 拆分封面编码器接口并补齐元数据探针引用。离线副本中两个探针项目 Release 编译通过，模拟请求测试 10 项通过。该验证仅覆盖独立探针。

- 2026-12-13：为 Web 设计统一的「音符 + 闪光」SVG 品牌图标，替换登录页、管理侧栏与歌单分享页的临时音符字符，并补浏览器 favicon。验证：`npm run build`（含 TypeScript 检查）通过；本机 `http://127.0.0.1:5180/login` 刷新后图标实际加载为 38×38，SVG 返回 HTTP 200 / `image/svg+xml`，favicon 引用正确，已人工查看登录页截图；图标相关 `git diff --check` 通过（仅换行提示）。侧栏及分享页通过源码复查，未登录验收这两处；未执行全仓 CI。

- 2026-12-12：App 通过 HBuilderX manifest 的「自定义404等错误页面」配置，指向 `hybrid/html/error.html`，提供加载失败提示和重试操作；项目根及 CLI 源目录各保留同一份 HTML，以适配 HBuilderX 与 CLI 构建输入目录。验证：App typecheck、i18n 残留检查和 App 构建通过；确认 CLI 构建产物包含配置路径与 HTML 错误页。HBuilderX 界面现场仍显示空值，manifest 源码已配置该值，需重新载入 manifest 表单确认显示。

- 2026-12-12：新增 Web/App 管理员「重新匹配入库」按钮和全量逐项校验接口，本地上传改为等待显式操作；外部音源保持严格准入。处理使用租约与心跳，失败保留原因，歌词写入最终副本后校验并重算哈希，不伪造人工审核。实际验证：Web 生产构建、App 类型与多语言检查通过；后端首组 217/217 通过。最终身份/回滚保护修正后最新源码编译通过，最终 17 项数据库回归在沙箱因 Docker 不可见全部初始化失败；宿主复测两次自动审批超时未启动，不能称最终回归通过。新 API 尚未加载到运行服务，未触发真实 20 首入库，未执行完整 CI。

- 2026-12-12：重新匹配入库缩小为仅处理 `pending_review`（未审核）状态；重算评分会在准入失败时留存，本地管理员来源需通过配置分数门槛和完整核心元数据校验；FLAC 等可直接作为主资产的音频不再额外保留未使用的转码副本；点歌需求后台统一使用「点歌需求」名称。验证：Web `npm run typecheck` 与 App `npm run check:i18n` 通过，后端测试项目成功编译；`AdminImportRematchTests` 两项集成测试因环境找不到 Docker CLI、且未配置专用测试数据库而无法初始化，业务断言未执行。`git diff --check` 通过。

- 2026-12-12：完成 UNM 播放管理的运行验收，补充管理员状态/清空接口的 7 项 HTTP 回归（匿名401、普通用户403、功能关闭404、缓存清理及响应脱敏），同步 API 路由清单为188项。后端播放专项167/167、路由与接口回归197/197、解析服务12/12、Web播放21/21及生产构建通过。恢复3010解析服务后，真实匿名《十年》取得MP3 128kbps/205.6秒并通过完整解码与缓存复用；已登录管理页实际播放、暂停/继续、进度跳转、停止重播与缓存清零通过。《海阔天空》《晴天》本轮仍无合格资源；列表音质是元数据，不代表替代播放实测音质。当前API使用本机专用运行副本，避免占用测试输出；UNM 播放验收明细仅保存在本机。未执行完整CI，未新增LX脚本或播放音质选择。

- 2026-12-12：将生产来源拆为独立搜索、元数据和下载职责，网易分别注册 `netease-search`、`netease-metadata`、`netease`；调度层按明确编号空间连接角色，已有身份的元数据补全必须匹配，生产下载不再要求旧综合接口实例。保留原网易配置、下载任务标识、延迟候选、链接刷新、隔离传输和媒体质量检查，支持独立下载实现返回地址或当前隔离任务文件。最新源码构建及专项测试执行成功：宿主统一回归 411/411；最后增加下载超时与结果归属校验后，定向复测 118/118（范围与前组重叠），包括独立三角色真实 PostgreSQL 任务/文件/入库移交验收。报告 `logs/local/provider-roles/roles-combined-host.trx`、`roles-final.trx`；沙箱数据库首次因不可见 Docker 初始化失败，宿主复测已通过。未执行完整 CI 或真实平台账号下载验收。

- 2026-12-12：将后端、App、Web、工具、验收及自有服务的有效说明集中到根 README；删除 12 份子目录自有 README，保留第三方上游文档。清理已删除脚本的使用说明，增加每次代码修改同步更新本文的规则。本次仅调整文档，验证本地链接、剩余 README 清单及差异格式，未运行应用构建或业务测试。
- 2026-12-12：App 全屏播放器沿用当前主题页面背景，图片主题下保留自选壁纸，并移除覆盖主题变量的固定深色配色；歌词区增加令牌化半透表面，竖屏缩减封面与提示占位以展示更多滚动歌词。实现和回归结果见同日接续记录。

- 2026-12-12：补齐Jamendo独立服务运行、覆盖边界及真实HTTP验收说明；修复验证子进程取消后的退出等待，改用控制台日志避免Windows事件日志权限中断错误响应。Release构建0警告/0错误，自包含发布成功；真实下载/GET/Range/错误、30次受控取消与非零退出拒绝已执行，详细结果见Jamendo验收报告。
- 2026-12-12：处理用户报告的JamendoLossless启动错误弹窗；确认重复启动导致5193端口冲突，捕获启动IOException并输出提示、退出1。新发布verified-win-x64已实际复测同端口冲突退出1，Release构建0警告/0错误。

- 2026-12-12：补齐本轮UI验收，修复App构建/Playwright启动对Yarn的隐式依赖，增加可选Chromium路径及壁纸播放器回归。typecheck/i18n通过（33条旧提示），歌词16/16、App构建通过；等价临时浏览器配置52/52，正式配置播放器2/2。截图与复跑细节见本机logs/local/ui-completion/RESULT.txt；未做真机或真实后端联调。Jamendo页面补充来源范围、ID说明和一键样本；Release构建/发布通过，当前真实下载与文件校验见本机logs/local/current-jamendo。
- 2026-12-12：网易探针新增显式anonymous/saved、最多20曲与仅无损完整下载验收，复用服务端加密凭据存储；无保存凭据不回退匿名，音频校验后清理且不入库。构建0警告0错误，匿名四曲1/4（免费样本通过，十年/晴天/海阔天空无无损资源）；参数拒绝和空隔离凭据失败检查符合预期。账号后端55/55、Web24/24、App13/13通过；真实扫码后账号权限对照待用户授权操作完成，未宣称已通过。

- 2026-12-12：网易探针saved模式新增真实登录状态前置核对，仅保留两个布尔值；构建0警告0错误。有效免费账号与匿名同曲完整验收均1/4，成功FLAC大小/哈希一致、解码0，三首商业样本无无损资源；不能据此保证VIP权益或主流曲库覆盖。

- 2026-12-12：新增无账号来源调研（本地报告），按搜索、元数据、播放与完整下载区分证据。Audius匿名单曲完整WAV下载36478976字节、PCM16bit/44.1kHz双声道、解码0；未注册新Provider，未证明国内主流广覆盖。本轮未使用个人登录态、未改业务代码、未运行构建或全仓CI。

- 2026-12-12：实现管理员即时试听的独立匿名替代、实测完整音频缓存及Web管理面板。网易原来源缺资源/协议故障后按公开身份匹配咪咕/酷狗候选，候选身份、原曲时长、真实编码与完整解码通过才播放；下载无损门禁与普通用户自有曲库播放保留。相关后端166/166、解析服务12/12、Web现有播放回归21/21通过，Web生产构建成功。匿名生产探针《十年》完整MP3 128k/205.6秒/3290803B、解码及缓存复用通过；《海阔天空》《晴天》未获严格身份合格资源，另一次全失败表明上游有波动。最终报告`logs/local/playback-probe/20261212-125306-54b147a995c84b7a96c56d23ce4ededf/report.json`，临时音频0。未执行全仓CI、浏览器视觉验收或重启既有API进程；独立解析服务3010已运行。
- 2026-12-12：补充YesPlayMusic 与 UWP 音源核对（本地报告）：区分当前Flutter插件版与旧1.x Electron的缓存→网易→UNM链路；确认HyPlayer及官方网易UWP配合UNM代理的公开方案，核对本项目播放固定禁用unblock与上游音质标签边界。本轮仅文档/源码调查，未实际播放或下载音频，未改业务代码、未构建或执行全仓CI。
- 2026-12-12：补充更多无账号方法实测（本地报告）。咪咕官方PC匿名普通音质路径完整验证陈奕迅《十年》及Beyond《海阔天空》MP3 128k、时长匹配、解码0；《晴天》无URL，HQ/SQ未取得资源。酷狗样本虽完整读取但严格解码失败；公开视频/官方嵌入仅部分能力验证。未改生产Provider或音质策略，本轮无构建/全仓CI。
- 2026-12-12：App 首页四标签新增下拉刷新，按当前榜单平台、目录、搜索或个人内容重新请求；榜单详情新增原生下拉，每日推荐刷新绕过缓存。修复跨标签刷新状态及目录失败内容保留。typecheck、i18n（33条旧基线提示）、App构建通过，移动浏览器内容状态7/7通过（含下拉失败保留及恢复）；MuMu Android15已执行真实下拉并核对动画收起、榜单恢复。未执行全仓CI或后台/通知验收。
- 2026-12-12：整理空曲库 UI，新增使用主题令牌的唱片引导组件，合并空站内榜单与发现推荐，曲库保留导航并给出浏览/上传入口，无歌单时可直接创建。最终typecheck/i18n/App构建通过，移动浏览器榜单、内容状态、首页22/22通过；覆盖空内容、部分内容、错误与刷新恢复。已人工核对浏览器空态截图；MuMu新版曾同步启动，但当前真实接口失败显示错误页，未把错误冒充正常空态。

- 2026-12-12：实现本地批量音频与同名 LRC/TXT 自动配对、从“歌手 - 歌曲名”补齐缺失身份、内置歌词写回原始音频及最终哈希重算；修复原生管理员上传漏歌词和 Android 随机前缀破坏配对，歧义返回 400，本人私有同曲同音质补歌词保留曲目 ID。验证：独立产物目录最新后端相关 118/118 通过（含真实批量上传、补歌词、FLAC/MP3/M4A 标签读回及 PCM 一致）；隔离输出 solution build 0 警告/0 错误；App 上传专项 10/10、请求 25/25、typecheck、i18n、build:app，以及 Web typecheck/build 均通过。初次扩大回归遇到 Docker 启动超时，后续又遇其他运行中 API 占用测试 DLL；使用独立构建目录后完整重跑通过。未执行全仓 CI、未重启既有 API/Worker，未进行 Android 实际选文件上传验收。

批量上传补充（管理员导入）：一次可选择超过 10 首歌曲，页面按每批最多 10 首、每批不超过 1 GiB（预留 multipart 开销）顺序提交，同名歌词与音频始终在同一批。单首仍不超过 250 MiB。页面显示批次进度；某批失败时停止后续上传，保留未确认文件供重试，已确认成功批次从待上传列表移除。整轮上传绑定同一登录会话，账号变化时停止。整组选曲会先检查同名歧义和孤儿歌词，不能靠分批绕过配对校验。此能力用于管理员导入；普通用户上传仍沿用现有单批入口。
- 2026-12-12：修复管理员一次选择 20 首歌曲触发每批 10 首限制的问题，Web/App 增加按数量与总字节自动分批、歌与歌词绑定、进度和仅重试未确认文件、整轮会话绑定。Web 新专项 5/5、App 导入专项 13/13，两个工程 typecheck、App i18n、Web 生产构建及 App build:app 均通过。已实际 HTTP 确认运行中 5180 服务返回新版 index 和含自动分批逻辑的 import 资源；Web 刷新生效，未重新上传用户的大文件进行实测，原生 App 需更新运行构建。
