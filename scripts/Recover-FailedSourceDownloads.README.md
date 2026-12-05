# 历史失败音源任务：受控恢复

`Recover-FailedSourceDownloads.ps1` 面向 Windows PowerShell 5.1。只调用管理员接口：

- `GET /api/v1/admin/source-downloads/tasks/{id}`
- 显式 `-Execute` 时，`POST /api/v1/admin/source-downloads/tasks/{id}/retry`（无请求体，保留原任务 ID）

路由和管理员要求见 `ShineMusicApi/ShineMusic.Api/Controllers/Admin/SourceDownloadController.cs`；前端调用见 `ShineMusicWeb/src/services/admin-source-download.ts`，Bearer 注入见同目录 `http.ts`。需要有效的 admin access token，且服务器已启用 SourceDownload。脚本不刷新 token。

## 输入与首批精确 5 条

先完成批准计划中的一致性备份、恢复方法核验、版本与依赖核验。人工从当前管理 API 固定真实白名单；下面仅为格式示例，ID 和时间必须全部替换，不代表已核实的生产任务：

```json
{
  "tasks": [
    { "id": "00000000-0000-0000-0000-000000000001", "updatedAtUtc": "2026-12-05T12:00:00.0000000Z", "title": "Luxurious" },
    { "id": "00000000-0000-0000-0000-000000000002", "updatedAtUtc": "2026-12-05T12:00:00.0000000Z", "title": "Babygirl" },
    { "id": "00000000-0000-0000-0000-000000000003", "updatedAtUtc": "2026-12-05T12:00:00.0000000Z", "title": "We Belong Together" },
    { "id": "00000000-0000-0000-0000-000000000004", "updatedAtUtc": "2026-12-05T12:00:00.0000000Z", "title": "Press Play" },
    { "id": "00000000-0000-0000-0000-000000000005", "updatedAtUtc": "2026-12-05T12:00:00.0000000Z", "note": "人工确认的另一个单源任务" }
  ]
}
```

`tasks` 必须为非空数组，每项必须有唯一、非空 GUID `id` 及显式 UTC 时间 `updatedAtUtc`（`Z` 或 `+00:00`）；按时间精度逐 tick 比对，不允许容差。其他字段可选，脚本忽略且不复制到报告。实际 90 条 manifest 可在根对象附加人工确认的 `firstBatchIds` 数组，明确指定首批 4 个优先样本及另 1 个单源任务；脚本不会按歌名猜测 ID。

从安全凭据来源向**当前进程**注入 `SHINEMUSIC_RECOVERY_TOKEN`，不要把 token 写进 manifest、命令行字面值、脚本、日志或 PowerShell transcript。`-Token` 仅为兼容显式传入保留，推荐完全省略，由环境变量读取。脚本不会输出或保存 token；不要对凭据调用启用外部 HTTP 跟踪。

在仓库根目录运行，以下假定实际 manifest 已含 `firstBatchIds`，且当前进程环境已提供真实服务 origin：

```powershell
$manifest = '.\data\recovery\approved-tasks.json'
$selection = Get-Content -LiteralPath $manifest -Raw -Encoding UTF8 | ConvertFrom-Json
$firstFive = @($selection.firstBatchIds)
if ($firstFive.Count -ne 5) { throw 'firstBatchIds must contain exactly five approved IDs.' }
$recovery = @{
    ManifestPath = $manifest
    BaseUri = $env:SHINEMUSIC_RECOVERY_BASE_URI
    TaskIds = $firstFive
    BatchSize = 5
    StatePath = '.\data\recovery\approved-tasks.recovery-state.json'
}
& .\scripts\Recover-FailedSourceDownloads.ps1 @recovery          # dry-run：只有 GET
& .\scripts\Recover-FailedSourceDownloads.ps1 @recovery -Execute # 逐条投递并等待终态
$LASTEXITCODE
```

`BaseUri` 必须是服务 origin（含端口，如有），只接受 HTTPS，或 HTTP 的 `localhost` / `127.0.0.1` / `::1`；不接受路径前缀、userinfo、query、fragment。不会跟随重定向，不关闭证书校验。环境变量 `SHINEMUSIC_RECOVERY_BASE_URI` 只是示例调用的输入，脚本参数本身仍为必填。

`-TaskIds` 必须全部属于 manifest，且不得重复或超过 `-BatchSize`。`BatchSize` 范围 1–10，默认 5；单次调用只处理所选一批，不自动遍历余下白名单。不传 `TaskIds` 时只选 manifest 顺序的前 `BatchSize` 条，包括其中已终态记录，不会自动跳到下一批。首批验收后，由操作人显式换成下一批 ID、继续使用**同一完整 manifest 和同一 StatePath**；每批最多 10 条，逐条等待结果，不改变 Worker 并发。

## 断点、报告与停止条件

默认报告兼断点路径为 `<manifest完整路径>.recovery-state.json`，可用 `-StatePath` 指定。父目录必须已存在，应放在有适当 ACL 的本地 NTFS 磁盘。状态文件以临时文件写入、Flush 和原子替换保存；同路径的 `.lock` 通过独占文件句柄防止并发，退出后空锁文件可保留。dry-run 也会创建/打开该锁文件，但不写报告断点、不 POST。所有操作人必须复用同一状态路径；换路径、复制 manifest、跨主机运行或同时通过其他管理端重试，不在此锁的保护范围内。

状态绑定完整 manifest 的 ID/UTC 时间及目标 API 的 SHA-256 摘要；报告不存服务 URL。执行前先 GET 整批，投递前再 GET 当前任务：未记录任务必须仍为 `failed` 且更新时间与 manifest 完全一致，否则整批停止。服务器 `/retry` 自带状态、租约及更新时间事务竞争保护，但接口没有客户端 If-Match 参数；因此仍应禁止其他操作人并发修改恢复任务。

每条记录保留 `taskId`、`manifestUpdatedAtUtc`、`original`、`latest`、提交/观察/结束 UTC 时间。快照含 `status/provider/error/attempts/autoRetryCount/importItemId/createdAtUtc/updatedAtUtc/observedAtUtc`。`attempts` 只保留 provider、attemptIndex、error、reasonCode、stage 和 fallbackDiscoveryOutcome；接受历史索引 `-1`。不保存原始异常、错误消息、响应 header、完整 payload、源地址或封面地址。非法错误码记为 `redacted`，未知 provider 记为 `unknown`。

- `prepared`：投递意图已先落盘，但结果尚未可靠记录。即使 GET 仍为 failed，重跑也拒绝重新 POST，必须人工核对管理审计、任务及 outbox；不要删除状态绕过保护。
- `pending`：已确认同 ID 重试响应，后续重跑只 GET/轮询，绝不再次 POST。必须在下一次 `TaskIds` 中包含所有未解决记录，不能跳过它们投递新批。
- `terminal`：只在观察到 `failed` 或 `completed` 后推进完成断点，二者都会跳过后续投递。`queued`、`downloading`、`import_queued` 始终不是成功。已终态任务重跑仍 GET 核验状态及更新时间，外部漂移则停止。

默认总预算 1800 秒、单任务轮询预算 900 秒、轮询间隔 5 秒、每请求超时最多 30 秒、总请求数最多 500（含 GET/POST）。参数分别为 `-BudgetSeconds/-TaskTimeoutSeconds/-PollSeconds/-RequestTimeoutSeconds/-MaxRequests`。网络调用的底层 DNS/连接可能略超出超时；预算耗尽非零退出，保留最近 pending 观察，原参数再次运行只继续观察。每次调用有新的有限观察预算。

任意 HTTP 错误（包括 409、429、5xx）、传输结果不确定、字段异常、状态漂移立即停止后续投递。终态或 attempts 显示限流也停止；连续两条同错误码失败即触发更保守的熔断，计数跨调用保存，再次 Execute 拒绝继续，需负责人核验故障并制定后续处置；脚本不提供清空断点或强制越过熔断的开关。失败结果不会自动再 retry。日志只打印 ID、受限状态/provider/错误码及固定停止原因。

退出码：`0` 表示 dry-run 核验通过，或所选任务全部为已记录 completed；`2` 表示已走完所选批但仍有 failed；`1` 表示预算、冲突、熔断、校验或 I/O 等原因停止。报告的 `stopReason` 记录执行停止原因；写入失败时保留旧状态及可能的 `.tmp` 供核对。

## 能力边界与验证

不执行 SQL、不调用 switch-source、不删除任务或队列、不安装或重启服务、不访问数据库、不调用未经确认的歌单写 API。脚本无法仅凭下载任务 DTO 证明导入审核、发布、歌单结算、媒体完整性或实际播放成功；`completed` 仅表示该下载任务完成，必须依据 `importItemId` 另行核验批准计划中的业务与上线门槛。现有 DTO 未提供的逐阶段诊断、发布及歌单结果不会被编造。

2026-12-05 已在 Windows PowerShell 5.1 和本地隔离假 HTTP API 上验证 14 个场景：dry-run 零 POST 与历史索引 `-1`、精确 5 条同 ID 提交及终态去重、越权/重复 ID、时间漂移、409/429/500 停止、POST 已提交后断线及 prepared 阻断、queued/import_queued 预算耗尽后只观察续跑、pending 先于新任务且限流时停止新投递、未选入 pending 阻断、连续同类失败熔断、真实双进程锁；同时检查日志和 JSON 不含测试凭据或敏感 URL。测试发现并修复了 PowerShell 5.1 下 `File.Replace` 空备份路径必须使用 `[NullString]::Value` 的兼容性问题。真实首批 5 条 dry-run 已通过，未提交重试。模拟测试及 dry-run 不证明实际恢复、发布或歌单验收完成。
