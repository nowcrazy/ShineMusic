# 开发与回归工具

以下命令从仓库根目录执行，需要 .NET 10 SDK。`ContractGenerator` 和 `ApiProbe` 是原有三个 Python 脚本的 C# 替代工具，运行它们不需要 Python。首次运行会还原 NuGet 包。

## 前端契约生成：ContractGenerator

```powershell
# 同时生成 App / Web 的 src/types/api.generated.ts
dotnet run --project ShineMusicApi/tools/ContractGenerator

# 只检查两份生成文件是否与当前后端一致，不写文件
dotnet run --project ShineMusicApi/tools/ContractGenerator -- --check
```

也可以在 `ShineMusicApp/` 或 `ShineMusicWeb/` 目录运行 `yarn gen:contracts`、`yarn check:contracts`。命令仍同时生成或校验两个前端。

工具通过 Roslyn 解析 `public sealed record`，扫描 `ShineMusic.Model/Contracts/`、`ShineMusic.Api/Controllers/` 和 Service 项目中的 `TokenService.cs`，跳过 `bin/`、`obj/`、`Migrations/`。支持主构造参数及 record 内公开实例属性、泛型、集合、字典、可空类型和类型别名；来源注释保留稳定目录名。它不启动 API，也不连接数据库或消息队列。

退出码：`0` 表示生成成功或两份契约均一致；`1` 表示发现漂移或读写、解析流程失败；`2` 表示命令参数错误。`--help` 显示说明并返回 `0`。

## 真实 API 检查：ApiProbe

工具连接已经运行的 API。默认地址为 `http://127.0.0.1:5180`，可以通过 `SMOKE_BASE` 环境变量或 `--base` 参数覆盖，参数优先。工具禁用系统代理及自动重定向；不会自行启动后端或基础设施。

管理员凭据从当前进程的 `SMOKE_ADMIN_USERNAME`、`SMOKE_ADMIN_PASSWORD` 环境变量读取。输出仅包含检查步骤、状态码和固定诊断说明，不打印密码、访问令牌或原始响应正文。

### smoke：业务冒烟检查

```powershell
dotnet run --project ShineMusicApi/tools/ApiProbe -- smoke
dotnet run --project ShineMusicApi/tools/ApiProbe -- smoke --base http://127.0.0.1:5180
```

无凭据时，只检查健康状态、匿名管理接口拒绝访问、曲库分页查询，并以 `2` 退出，表示尚未完成鉴权后的检查。

提供管理员凭据后，还会验证登录、错误密码拒绝、管理端业务查询、测试歌单创建与读回及删除、上传预检、聚合搜索。测试歌单使用随机后缀，读取结束后会尝试删除。此模式会实际写入并清理测试歌单，应连接供回归检查使用的环境。

提供凭据且所有步骤均通过才返回 `0`；连接失败、断言失败、已有凭据但登录失败、任意步骤返回 `5xx` 均返回 `1`。未提供凭据时始终返回 `2`，并在报告中保留匿名部分的失败项，不能视为检查通过。队列及外部搜索允许代码列出的部分非 `5xx` 状态，但不会将服务端错误认定为通过。

### upload-to-stream：上传至音频流检查

```powershell
# 将 SMOKE_TEST_AUDIO 设置为本机测试音频的绝对路径后执行
dotnet run --project ShineMusicApi/tools/ApiProbe -- upload-to-stream
```

此模式需要管理员凭据、可用的上传及媒体处理链路，以及测试音频。音频路径优先读取 `SMOKE_TEST_AUDIO`；未设置时，工具从自身运行目录向上寻找 `logs/e2e-smoke.flac`。

检查流程为：健康检查、登录、multipart 上传、轮询本人上传批次、核对本人私有曲库、普通音频流请求和 `Range: bytes=0-15` 请求。上传响应必须返回 `batchId` 和 `queued[0].itemId`；轮询 `GET /api/v1/me/uploads/{batchId}`，按条目 ID 找到本次上传结果。默认最多等待 120 秒、间隔 3 秒；轮询收到 `4xx` 或 `5xx` 时立即记录失败，避免把失效登录态或错误批次当作仍在处理。条目必须到达 `published` 且包含 `trackId`，随后检查该曲目出现在 `GET /api/v1/me/library` 的列表中，并携带登录令牌访问其音频流。普通流必须返回非空音频，Range 请求必须返回 `206`、16 字节音频和对应的 `Content-Range`。

此模式会实际上传音频，生成的上传记录及曲目会留在本人私有曲库中；不会调用管理员元数据修改或公开发布接口。它遵循当前用户上传流程，结果仍受正式处理链路及权限约束。已经上传过的文件可能被直接复用而不产生 `queued` 条目；要验证完整处理链，请使用新的测试音频。条目虽标记 `published` 但缺少 `trackId` 时，也会判定失败，避免把需要人工确认的结果当作播放通过。

缺少凭据返回 `2`；凭据错误、测试文件不存在、处理超时、缺少批次/条目/曲目 ID、私有曲库未找到目标曲目、音频断言失败或 `5xx` 返回 `1`；完整流程全部通过返回 `0`。

两个模式均支持 `--help`。命令参数或地址不合法时返回 `2`，按 Ctrl+C 取消返回 `130`。

## 自动回归

```powershell
dotnet build ShineMusicApi/tools/ContractGenerator/ContractGenerator.csproj --configuration Release
dotnet build ShineMusicApi/tools/ApiProbe/ApiProbe.csproj --configuration Release
dotnet test ShineMusicApi/tools/ToolTests/ToolTests.csproj --configuration Release
```

`ToolTests` 使用受控的 HTTP 响应验证探针行为，并验证契约解析与输出规则。模拟测试不连接真实数据库，不创建业务曲目；通过模拟测试不能代替真实环境的上传、转码、发布验收。真实探针的退出码和逐步输出应与自动回归结果一起判断。

## Python 迁移验收记录

本机核验日期：2026-12-05。以下是本次工作区的实际验证结果，不代表其他部署环境或未来提交的验收结论。

- 完整解决方案 Release 构建通过，0 警告、0 错误；`ToolTests` 21 项测试全部通过，无跳过。
- App/Web 的 TypeScript 类型检查及两个前端目录下的契约检查均通过。临时修改生成文件后，`--check` 正确返回 `1`；恢复后返回 `0`。
- 使用旧 Python 生成结果作为基准，比对当前 160 个契约。除工具命令说明外，唯一的契约内容修正是 `UpdateRecommendationStrategyRequest`：旧脚本输出空接口，新工具正确生成其 12 个公开字段。新工具另覆盖可空集合元素、嵌套数组及主构造参数与显式属性重名去重的回归场景。
- 独立 PostgreSQL 测试库上的 `UserUploadChainTests`、`ApiBusinessScenarioTests`、`UserUploadProcessingTests` 共 9 项通过，无跳过。其中上传链路使用实际 FFmpeg 与 HTTP 接口验证私有入库和音频交付，身份认证、消息总线及外部平台调用使用测试替身，不等同于正式账号登录和 RabbitMQ 消费验收。
- 正在运行的本机 API 匿名检查 3/3 通过：健康状态、匿名管理接口拒绝访问、曲库分页。当前进程未提供 `SMOKE_ADMIN_USERNAME` / `SMOKE_ADMIN_PASSWORD`，两个真实探针均按约定返回 `2`。当前服务的真实账号登录、上传到播放全流程尚未验收，不能将匿名检查或集成测试通过记为该流程通过。

`ContractGenerator`、`ApiProbe`、`ToolTests` 已加入 `ShineMusic.slnx`；现有后端 CI 的解决方案构建与测试覆盖这些项目，App/Web CI 使用 .NET 10 执行契约检查。上述测试数量仅描述本次结果，后续以实际测试发现与执行输出为准。

## 迁移后的复核记录

复核日期：2026-12-06。两个解决方案入口 `ShineMusicApi/ShineMusic.slnx` 和 `ShineMusicApi/ShineMusic.Api/ShineMusic.Api.slnx` 均已纳入迁移工具及其测试项目。

复核修正了契约 XML 注释提取：生成器现在从 Roslyn 语法 trivia 读取文档，避免遗漏位于文件开头或无缩进 record 声明之前的类型说明与参数说明，并已重新生成两份前端契约中的相应注释。语法解析并不等于完整模拟 C# 和 JSON 序列化语义：目前不处理 `JsonPropertyName` 重命名或 `JsonIgnore` 忽略规则，本次扫描的生产 DTO 中也没有这些特性；具有默认值的非可空参数在 TypeScript 中仍生成为必填字段，调用者不能据此认为后端的所有可省略输入都会自动变成 TypeScript 可选字段。

ApiProbe 对已存在的本人私有原件复用返回给出明确说明：这种响应不产生新的处理条目，不能证明上传处理链路通过，因此仍返回 `1` 并提示更换测试音频。上传批次轮询遇到 `4xx` 立即失败，不再一直等待到处理超时。新增的复用及 `401`、`403`、`404` 回归与文档注释回归均已验证；最终 `ToolTests` Release 运行共 27 项通过，0 失败、0 跳过。前述初次迁移的 21 项记录保留为当次验收历史。另使用与 CI 一致的 .NET 10.0.401 SDK 复验，27 项工具测试及解决方案入口下的工具测试发现均通过；第二份解决方案 Release 构建为 0 警告、0 错误，重新生成契约后的 App/Web 类型检查均通过。

其他工具的独立说明见 [ProviderProbe](ProviderProbe/README.md)、[PlaylistProbe](PlaylistProbe/README.md)、[ResolverProbe](ResolverProbe/README.md) 和 [FFmpeg](ffmpeg/README.md)。根目录 `tools/` 下的元数据诊断与歌单监控说明见 [MetadataProbe](../../tools/MetadataProbe/README.md) 及 [monitor-playlist.ps1](../../tools/monitor-playlist.ps1)。
