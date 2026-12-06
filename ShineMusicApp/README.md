# ShineMusic App

ShineMusic 的 uni-app + Vue 3 客户端，当前以 Android APK 为发布目标，复用共享 [.NET 后端](../ShineMusicApi/ShineMusic.slnx)。支持公开曲库浏览与播放、个人歌单、收藏、上传及私人曲库等用户流程；产品规则、基础设施、管理员初始化和完整部署说明见[根 README](../README.md)。正式 Web 管理后台位于[ShineMusicWeb](../ShineMusicWeb/README.md)。

## 安装与开发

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

这两个脚本先执行 `gen:icons` 生成 App 图标兼容层。`build:app` 输出 `dist/build/app/`，还需使用 HBuilderX 完成真机运行或云打包，才得到可安装 APK。命令行构建成功不代表 APK 原生能力已验收。安装包按根 README 的发布流程进入 GitHub Release，构建目录和安装包不纳入源码。

如果标准调试基座在启动时出现 `WXBridge.nativeResetWXBridge` / `UnsatisfiedLinkError`，可先在仓库根目录执行 `./scripts/Start-AndroidDebugBase.ps1`。脚本通过正常应用入口启动已安装的基座，确认 `libweexcore.so` 已加载后，再从 HBuilderX 运行项目；保持基座开启。多台设备时传入 `-Device <adb设备编号>`，ADB 不在默认位置时传入 `-AdbPath <adb.exe路径>`。这是针对冷启动调试路径的绕过方式，不会清除应用数据，也不代表已修复基座原生代码；超时后应检查设备日志。

## API 地址与配置优先级

首次在仓库根目录从 [config/hosts.example.json](../config/hosts.example.json) 复制 `config/hosts.json`，把 `server.origin` 改为实际 API 入口；本机配置文件不提交。手机中的 `localhost` 指向手机自身，所以真机必须使用手机可达的服务器或开发机 API 入口。

实际请求地址按以下次序选择：

1. App 设置页保存的服务器覆盖值，存储键为 `sm-server-base`；清空自定义地址后恢复构建内置地址。
2. [vite.config.ts](vite.config.ts) 注入的 `__SM_API_BASE__`。App 构建优先读取 `server.origin`，再兼容旧字段 `appApiOrigin`、`apiOrigin`、`webOrigin`，都未配置时回退 `http://127.0.0.1:<local.appApiPort>`，默认端口 `5180`。
3. `VITE_API_BASE_URL` 仅在没有注入 `__SM_API_BASE__` 的特殊环境作为代码兜底；常规 Vite 构建始终注入该常量，不用它覆盖 `hosts.json`。

H5 构建内置 API 基址为空，`/api` 和 `/health` 由开发代理转发到同一 `server.origin`；留空才回退本机 `5180`。因此配置了远端 origin 时，本机新启动的 API 不会自动成为代理目标。设置页的运行时覆盖值仍优先，跨域直连时需后端允许对应来源。

开发服务器监听 `hosts.json` 的新增或修改并重启。已打包 APK 的内置地址需要重新构建打包才更新，也可在设置页切换服务器。所有浏览器可见的 `VITE_*` 值都会进入前端构建，不放口令、JWT 签名密钥或平台 Cookie。公网出口 IP 当前通过第三方 IPv4 服务查询，最多等待 10 秒，遵循系统当前网络路由；WebRTC 内网候选可能包含虚拟网卡，完整能力限制见根 README 的日志说明。

## 播放、歌词和原生能力

播放使用自有曲库音频流。播放器显示已有原文及中文译文，自动获取译文的来源和缺失时行为见[双语歌词](../scripts/bilingual-lyrics.md)。歌单页面支持查看和播放个人歌单；管理后台的跨用户歌单维护及精选发布位于独立 Web 工程。

Android 使用系统文件选择器处理本地上传，并可将本人私有曲目的可用原件保存到用户指定位置。原件导出保留原始字节；是否可导出由后端资产状态和当前用户权限决定。iOS 原生原件保存、原生局域网接口采集尚未实现，HarmonyOS 配置位也不代表已完成真机验收。

Android 锁屏/通知栏控制依赖 `XZH-musicNotification` 原生插件。当前 manifest 没有配置该插件时会跳过加载；若要验证歌名、封面和通知控制，需要包含插件的 APK/自定义基座。缺少插件时基础播放降级可用，不等于通知功能通过验收。

后台播放、锁屏/通知栏、物理返回键、Android 系统文件选择与保存必须在真机验证；H5 和合成桥测试无法替代这些检查。发布前按 [Android 验收清单](ANDROID-ACCEPTANCE-CHECKLIST.md) 记录设备、系统、APK 版本和结果。浏览器首次播放还受用户手势及自动播放策略限制。

## 检查与回归命令

以下命令均已在 [package.json](package.json) 声明，可按改动范围执行：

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
yarn build:app
```

`test:requests` 覆盖文件传输的鉴权与取消，`test:client-local-ip` 同时覆盖本机局域网与直连探测辅助逻辑。CI 的 `app` job 还直接运行 `node --test scripts/test-avatar.mjs`，检查头像鉴权和资源释放；该命令目前没有对应的 Yarn 脚本。上述检查和 App 资源构建在同一 job 执行。

修改后端 DTO 时运行 `yarn gen:contracts`，一起检查并提交 App/Web 两份 `src/types/api.generated.ts`；不要手改生成契约。契约命令通过 .NET 10 的 `ContractGenerator` 同时生成或校验两个前端，不再调用 Python。

浏览器冒烟测试：

```sh
yarn playwright install chromium
yarn test:e2e
```

[playwright.config.ts](playwright.config.ts) 会启动 `127.0.0.1:5173` 的 H5 服务，覆盖 Chromium 手机与桌面配置；非 CI 可复用同端口的已有服务。失败截图和 trace 保存在忽略的测试输出中。Linux CI 在独立的 `app-e2e` job 安装浏览器（`yarn playwright install --with-deps chromium`）并执行 `yarn test:e2e`，失败时上传已有报告；该 job 与 App 资源构建分别运行。浏览器冒烟通过只确认相应浏览器流程。

本 README 的命令以 `package.json` 为准，地址行为以 `vite.config.ts` 和 [HTTP 基础设施](src/services/http.ts) 为准；全仓 CI 检查见[根 README](../README.md)。
