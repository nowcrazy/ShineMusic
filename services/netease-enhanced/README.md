# api-enhanced 源码接入

ShineMusic 使用本目录 `upstream/` 中的源码运行网易云 API 服务。上游是 `NeteaseCloudMusicApiEnhanced/api-enhanced`，从项目官方 npm 发布包获取 `4.42.0` JavaScript 源码，已核验 SHA-512 并保留 MIT 许可。`UPSTREAM.json` 记录下载地址、摘要和源码范围；发行包未提供 `gitHead`，其中的仓库协议核对提交不作为源码包构建提交。上游源码不包含安装后的依赖、Git 历史和文档截图。

## 启动

推荐从仓库根目录构建并启动独立的本机服务：

```powershell
docker compose up -d --build netease-enhanced
docker compose ps netease-enhanced
```

镜像采用多阶段构建：依赖安装只由 `package.json` 和 `pnpm-lock.yaml` 决定，普通源码修改可复用依赖层；最终镜像不包含 pnpm 安装器。容器使用非 root 用户、移除 Linux capabilities、禁止提权，并将 Docker JSON 日志限制为每个 10 MiB、保留 3 个文件。健康检查通过本机 HTTP 请求验证 API 首页可响应；这只代表服务进程及 HTTP 页面已就绪，不代表外部网易接口或某首歌曲可用。宿主仅开放 `127.0.0.1:3001`，不会发布到局域网。

也可使用本机 Node.js 22 或更新版本，首次安装依赖后在后台启动源码：

```powershell
.\scripts\Start-NeteaseEnhanced.ps1 -InstallDependencies
# 后续启动复用已安装依赖：
.\scripts\Start-NeteaseEnhanced.ps1
```

该脚本只绑定回环地址，日志写入 `logs/local/netease-enhanced.*.log`。`Start-LocalServices.ps1` 会在启动 API 前确保此服务就绪；可用 `-Service netease-enhanced` 单独启动。Docker 与本机 Node 运行方式共用同一端口，选择其中一种。

### 后台直接使用

在已有本机基础设施和管理员账号的环境中，从仓库根目录运行 `.\scripts\Start-LocalServices.ps1`，即可启动网易源码服务、API 和 Web，并等待就绪。使用管理员账号访问 `http://127.0.0.1:5174/source-download`，选择网易云后搜索；点击结果行「播放」加载完整音频，或勾选后点击「下载选中」将歌曲交给下载和入库队列。播放本身不创建曲库条目。

其他受信任程序可带 ShineMusic 管理员会话的 `Authorization: Bearer ...` 请求 `GET /api/v1/admin/source-providers/netease/tracks/{歌曲ID}/stream` 取得音频数据，支持单段 `Range` 和 `If-Range`。该接口在每次请求时重新取链，只传输公开网络音频，响应不缓存；请勿把登录令牌放在 URL 中。网页使用带鉴权的请求完整加载音频后播放，首次起播时间包括音频传输时间。

## ShineMusic 配置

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

接入点为 `/cloudsearch`、`/song/detail` 和 `/song/url/v1`，逻辑来源标识保留 `netease`。取链显式使用 `unblock=false`，不自动换到其他平台。搜索、元数据和下载可通过 `ProviderFramework:Providers:netease` 独立控制。

## 下载与验证边界

搜索成功或返回直链不代表音频已经下载或入库。单曲资源仍受版权、登录权限及网络影响；适配器拒绝试听片段，默认请求 320K，按下载器给出的质量链逐档取链。文件落地后继续使用 ShineMusic 原有的身份、实际码率、时长、完整解码和发布校验。

升级上游时更新固定版本、来源摘要和依赖锁，先运行离线协议、来源注册及媒体回归，再对固定曲目做真实网络验证。不要把某首歌曲成功当作所有歌曲或账号权限均已验证。
