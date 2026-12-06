# ShineMusic Web 管理后台

独立的 Vue 3 + Vite + Element Plus 管理后台，使用 Vue Router 和 Pinia，面向管理员登录、曲库与歌词维护、导入审核、歌单管理、点歌需求、用户邀请、存储与审计等工作。它与 [App 工程](../ShineMusicApp/README.md) 分别安装依赖和构建；App 的 H5 仅作开发调试。产品规则、共享后端和基础设施配置见[根 README](../README.md)。

## 安装与本地运行

命令在 `ShineMusicWeb/` 中执行。建议使用与 CI 一致的 Node.js 22、Yarn，以及 .NET 10 SDK；C# 工具用于生成、校验后端类型契约。

```sh
yarn install --frozen-lockfile
yarn dev
```

开发端口取根 `config/hosts.json` 的 `local.webPort`，默认 `5174`，使用 `http://localhost:5174` 访问，实际监听地址以终端输出为准。开发服务器默认不显式开启全网卡访问。API 和首个管理员初始化步骤见根 README；前端登录后校验管理员身份，后端接口继续执行角色授权。

## 地址选择和本机配置

首次在仓库根目录从 [config/hosts.example.json](../config/hosts.example.json) 复制 `config/hosts.json`，填写实际 `server.origin`。这个本机文件不提交。

开发代理目标的优先级为：启动 Vite 进程时的 `SM_DEV_API_TARGET`、`server.origin`、旧字段 `apiOrigin` / `appApiOrigin` / `webOrigin`，最后回退 `http://127.0.0.1:<local.apiPort>`，默认 `5180`。例如临时将开发代理指向本机 API，可在 PowerShell 中执行：

```powershell
$env:SM_DEV_API_TARGET = 'http://127.0.0.1:5180'
yarn dev
```

开发模式内置 API 基址为空，`/api` 和 `/health` 通过 Vite 代理；配置了远端 origin 后，默认请求会落到远端实例。修改 `hosts.json` 后重启 Web 开发服务器，`SM_DEV_API_TARGET` 只改变开发代理，不改变生产内置地址。

生产构建默认把空 API 基址注入 `__SM_API_BASE__`，由 API 同域托管时请求当前访问来源的 `/api`：本机回环、局域网和 HTTPS 反代可使用同一份产物。独立部署 Web 到另一个站点时，构建前显式设置 `SM_WEB_API_BASE` 并配置 API 的 CORS 白名单。[HTTP 模块](src/services/http.ts) 仍保留 `sm-server-base` 本地存储覆盖机制，已有覆盖值优先于内置地址。当前管理员登录页没有服务器设置表单，排查请求打错实例时也需检查浏览器中是否遗留这个覆盖值。

`VITE_API_BASE_URL` 仅在没有注入 `__SM_API_BASE__` 的特殊执行环境作为兜底；常规 Vite 构建的外部 API 地址由 `SM_WEB_API_BASE` 显式指定。公网出口 IP 当前通过第三方 IPv4 服务查询，最多等待 10 秒，遵循浏览器当前网络路由；内网候选可能包含虚拟网卡，能力限制见根 README 的日志说明。前端构建配置会进入产物，不放数据库口令、签名密钥或平台 Cookie。

## 构建与同域托管

```sh
yarn build
```

`build` 先执行 TypeScript 类型检查，再构建到 `dist/`。已有独立类型检查步骤时，可用 `yarn build:only` 只执行 Vite 构建；`yarn preview` 用于本机预览产物，不代替正式 API 托管，也不提供开发代理。

正式部署由 API 同域托管 `ShineMusicWeb/dist/`。后端按其内容根目录定位该目录，目录存在时启用静态文件和 SPA fallback，`/api`、`/swagger`、`/health` 保留后端处理。发布时保留仓库约定的目录关系，或确认部署路径与后端代码一致；构建后启动/重启 API，再从 API 入口访问后台。

构建会保留 `dist/assets/` 中已有的带哈希文件，避免仍打开旧版本页面的用户点击菜单时遇到页面 JS 404。发布复制也应保留这些历史资源，不要在运行中的站点先清空 `dist` 或使用删除旧文件的镜像同步；先上传完整新资源，再替换入口 HTML。历史资源清理应安排在旧标签页退出或维护窗口内。API 对直接入口、默认入口和 SPA 回退返回的 `index.html` 统一设置禁止缓存。

页面懒加载失败会明确提示，并由用户选择是否刷新后前往目标页面；取消时保留当前页面。刷新会丢失未保存内容和歌单解析/勾选状态，因此不会静默刷新；同一目标短时间刷新后仍失败会停止重复恢复并显示错误。已运行的旧版页面需要先手动刷新一次，才能加载这套新处理逻辑。

同域部署使用相对 API 路径，`server.origin` 继续用于开发代理、App 内置地址及公开分享链接。若使用 `SM_WEB_API_BASE` 将生产 API 地址设成另一个来源，浏览器会跨域直连，需要匹配的 API CORS 配置。`dist/` 不进入 Git，跟随发布产物部署。

## 曲库播放、歌词与歌单管理

- 曲库页面支持单曲播放及播放本页。全局播放栏在切换后台页面时保留当前队列，可暂停/继续、切上一首/下一首、拖动进度，并切换顺序、随机或单曲循环。
- 点击封面或歌词按钮展开歌词视图，支持版本选择、逐句定位及已有原文/译文对照。缺少译文时保持原文可读，不把未匹配译文强行对齐；来源与后台补充流程见[双语歌词](../scripts/bilingual-lyrics.md)。
- 播放只取自有曲库，管理员原件下载由受保护接口提供；浏览器首次播放需要用户手势，后台/锁屏保活能力取决于浏览器和系统，不能按 Android 原生能力承诺。
- `/playlists` 集中管理“用户歌单”和“精选歌单”。用户歌单可按名称和所属用户检索、查看、编辑及删除；管理员对私人歌单的访问与修改由后端授权并记录审计。删除歌单移除其关联，不删除曲库音频。
- 精选标签支持公开/草稿筛选及空歌单维护，历史 `/collections` 自动跳转到精选标签。歌单可整单顺序或随机播放，从某一曲开始播放时保留整单队列，下一首继续在该歌单中播放。

界面入口及可用操作以当前管理员权限、能力开关和后端资源状态为准。

## 检查与维护命令

以下命令均已在 [package.json](package.json) 声明：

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

上述命令均由 CI 的 `web` job 执行，包括头像鉴权与资源释放、播放器及歌词回归。`test:public-ip` 覆盖公网地址、客户端地址与辅助信息，`test:local-ip` 包含局域网及直连探测回归，`test:player` 同时覆盖播放和歌词逻辑。`yarn test:files` 另提供文件辅助逻辑回归，当前未加入 CI。脚本测试通过不能替代浏览器中实际播放、拖动、歌单操作和网络异常验收；Web job 当前没有 Playwright 或 i18n 残留检查。

后端 DTO 改动后可运行 `yarn gen:contracts`，同时检查 App/Web 两份生成契约；CI 用 `check:contracts` 防止漂移。两个命令均调用 .NET 10 的 `ContractGenerator`，不再依赖 Python。

`yarn import:from-app` 是源码迁移辅助工具，会复制或更新 Web 文件，不属于普通安装、构建或发布步骤。只有明确需要同步迁移源码时使用，并检查差异。前端地址和代理实现见 [vite.config.ts](vite.config.ts)，完整提交与部署要求见[根 README](../README.md)。
