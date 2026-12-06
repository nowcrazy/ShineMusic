# 历史失败音源任务：受控恢复

`Recover-FailedSourceDownloads.ps1` 面向 Windows PowerShell 5.1。只调用管理员接口：

- `GET /api/v1/admin/source-downloads/tasks/{id}`
- 显式 `-Execute` 时，`POST /api/v1/admin/source-downloads/tasks/{id}/retry`；旧模式继续无请求体，候选模式提交下文的可选 JSON，请求和响应均保留原任务 ID。旧 `-Observe` 始终只有 GET
- 候选模式额外调用 `GET /api/v1/admin/library/import-items/{id}` 核验导入状态；不调用审核或发布接口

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

`tasks` 必须为非空数组，每项必须有唯一、非空 GUID `id` 及显式 UTC 时间 `updatedAtUtc`（`Z` 或 `+00:00`）；按时间精度逐 tick 比对，不允许容差。Resume 的健康样本另需原清单 `category: "resolver_503"`；其余说明字段不复制到报告，完整文件仍参加字节摘要。实际 90 条 manifest `data/recovery/20261205-approved-90/manifest.json` 的首批字段为根对象的 `firstBatchTaskIds`，包含人工确认的首批 4 个优先样本及另 1 个单源任务；不是 `firstBatchIds`。调用方须显式读取该字段传给 `TaskIds`，脚本不会自动读取首批字段或按歌名猜测 ID。

从安全凭据来源向**当前进程**注入 `SHINEMUSIC_RECOVERY_TOKEN`，不要把 token 写进 manifest、命令行字面值、脚本、日志或 PowerShell transcript。`-Token` 仅为兼容显式传入保留，推荐完全省略，由环境变量读取。脚本不会输出或保存 token；不要对凭据调用启用外部 HTTP 跟踪。

以下示例为旧恢复模式：在仓库根目录运行，按实际 manifest 的 `firstBatchTaskIds` 读取首批。旧模式 `StatePath` 必须复用该批准批次的既有断点；既有 open checkpoint 只能通过下文的健康验证及有审计续跑恢复。候选模式使用独立的新断点并链接旧证据，见“已验证候选恢复”。当前进程环境须已提供真实服务 origin：

```powershell
$manifest = '.\data\recovery\20261205-approved-90\manifest.json'
$selection = Get-Content -LiteralPath $manifest -Raw -Encoding UTF8 | ConvertFrom-Json
$firstFive = @($selection.firstBatchTaskIds)
if ($firstFive.Count -ne 5) { throw 'firstBatchTaskIds must contain exactly five approved IDs.' }
$recovery = @{
    ManifestPath = $manifest
    BaseUri = $env:SHINEMUSIC_RECOVERY_BASE_URI
    TaskIds = $firstFive
    BatchSize = 5
    StatePath = '.\data\recovery\20261205-approved-90\recovery-state.json'
}
& .\scripts\Recover-FailedSourceDownloads.ps1 @recovery          # dry-run：只有 GET
& .\scripts\Recover-FailedSourceDownloads.ps1 @recovery -Execute # 逐条投递并等待终态
$LASTEXITCODE
```

`BaseUri` 必须是服务 origin（含端口，如有），只接受 HTTPS，或 HTTP 的 `localhost` / `127.0.0.1` / `::1`；不接受路径前缀、userinfo、query、fragment。不会跟随重定向，不关闭证书校验。环境变量 `SHINEMUSIC_RECOVERY_BASE_URI` 只是示例调用的输入，脚本参数本身仍为必填。

`-TaskIds` 必须全部属于 manifest，且不得重复或超过 `-BatchSize`。`BatchSize` 范围 1–10，默认 5；单次调用只处理所选一批，不自动遍历余下白名单。不传 `TaskIds` 时只选 manifest 顺序的前 `BatchSize` 条，包括其中已终态记录，不会自动跳到下一批。首批验收后，由操作人显式换成下一批 ID、继续使用**同一完整 manifest 和同一 StatePath**；每批最多 10 条，逐条等待结果，不改变 Worker 并发。

## 断点、报告与停止条件

默认报告兼断点路径为 `<manifest完整路径>.recovery-state.json`，可用 `-StatePath` 指定。父目录必须已存在，应放在有适当 ACL 的本地 NTFS 磁盘。状态文件以临时文件写入、Flush 和原子替换保存；同路径的 `.lock` 通过独占文件句柄防止并发，退出后空锁文件可保留。dry-run、Observe、Resume 与 Execute 使用同一把锁；dry-run 不写 checkpoint、不 POST。所有操作人必须复用同一状态路径；换路径、复制 manifest、跨主机运行或同时通过其他管理端重试，不在此锁的保护范围内。

`manifestHash` 沿用完整 manifest 全部 ID/UTC 时间的 canonical SHA-256：GUID 规范小写、时间转成 UTC `.ToString('o')`，按 ID 排序，每行 `id|updatedAtUtc`，用 LF 连接，无尾随 LF，以 UTF-8（无 BOM）计算。`targetHash` 沿用规范化 origin 加 `/api/v1/admin/source-downloads/tasks` 的 UTF-8 SHA-256。新断点及已 Resume 的旧断点另绑定 `manifestSha256`（完整 manifest 文件原始字节，包含 BOM、空白和其他字段）；不要修改已绑定的 manifest。执行前先 GET 整批，投递前再 GET 当前任务：未记录任务必须仍为 `failed` 且更新时间与 manifest 完全一致，否则整批停止。旧模式继续调用空请求体 `/retry`，没有客户端 If-Match 参数；候选模式通过可选 JSON 的 `expectedUpdatedAtUtc` 请求服务器事务比较。仍应禁止其他操作人并发修改恢复任务。

每条记录保留 `taskId`、`manifestUpdatedAtUtc`、`original`、`latest`、提交/观察/结束 UTC 时间。快照含 `status/provider/error/attempts/autoRetryCount/importItemId/createdAtUtc/updatedAtUtc/observedAtUtc`。`attempts` 保留 provider、attemptIndex、error、reasonCode、stage、fallbackDiscoveryOutcome 及安全投影 `diagnostics.resolution`；接受历史索引 `-1`，仍保留 `official_empty_url` 等原 reasonCode。

每个 attempt 的 resolution 最多保存 32 个事件：前 30 个非空事件，以及超出该前缀后首次遇到的限流和服务不可用事件（各至多 1 个），防止晚出现的 429/503 被数量上限遮蔽。省略事件时 `diagnostics.resolutionTruncated=true`。事件只含 `stage/code/httpStatus/candidateCount`，以及接口提供时的可选 `resolverId`：stage/code 使用 `Get-SafeCode`；httpStatus 只接受 JSON 整数 100–599，candidateCount 只接受 JSON 整数 0–1,000,000，缺失或非法值均记 null。resolverId 仅接受最长 128 字符的固定安全标识（`^[a-z][a-z0-9_.:-]{0,127}$`），非法值记 null，缺失属性不补造。未知属性全部丢弃；不保存异常消息、正文、URL、header 或完整 payload。非法错误码记为 `redacted`，未知 provider 记为 `unknown`。历史 original 中的这些失败证据只用于报告，不单独阻止 dry-run 或首次同 ID 诊断性 retry。

- `prepared`：投递意图已先落盘，但结果尚未可靠记录。即使 GET 仍为 failed，重跑也拒绝重新 POST，必须人工核对管理审计、任务及 outbox；不要删除状态绕过保护。
- `pending`：已确认同 ID 重试响应，未触发熔断时后续 Execute 只 GET/轮询，绝不再次 POST。显式 `-Observe` 在 circuit open 时也能 GET，并将已真实结束的 pending 更新为 terminal；原 `original`、`submittedAtUtc` 和旧 `latest` 证据保留。必须在下一次 `TaskIds` 中包含所有未解决记录，不能跳过它们投递新批。queued 新失败仍保留 pending，`finishedAtUtc` 为空。
- `terminal`：只在观察到 `failed` 或 `completed` 后推进完成断点，二者都会跳过后续投递，已有 terminal 记录保持原样。`queued`、`downloading`、`import_queued` 始终不是成功。重跑仍 GET 核验终态及更新时间，外部漂移则停止。有审计 Resume 只确认既有终态证据，不重新提交失败终态。

默认总预算 1800 秒、单任务轮询预算 900 秒、轮询间隔 5 秒、每请求超时最多 30 秒、总请求数最多 500（含 GET/POST）。参数分别为 `-BudgetSeconds/-TaskTimeoutSeconds/-PollSeconds/-RequestTimeoutSeconds/-MaxRequests`。网络调用的底层 DNS/连接可能略超出超时；普通 queued/import_queued 的预算耗尽非零退出，保留最近 pending 观察。若 `circuitOpen=false`，原参数再次运行只继续观察，解决 pending 后才投递新任务。每次调用有新的有限观察预算。

任意 HTTP 错误（包括 409、429、5xx）、传输结果不确定、字段异常、状态漂移立即停止后续投递。以下情况还会持久化熔断，后续 Execute 在任何 GET/POST 前拒绝继续：

- 新提交或恢复观察中的非终态任务，当前 `error` 非空且 `autoRetryCount > 0`，视为新观察到的重试失败。若带有下面的 503/429 证据，分别记录 `service_unavailable_stop` / `rate_limited_stop`；其他此类失败记录 `queued_retry_failure_stop`。只更新 pending 观察，不推进 terminal。
- 观察到终态 `failed` 或 `completed` 时，任务 error、attempt error/reasonCode、resolution code 明确表示服务不可用或限流，或 resolution httpStatus 为 503 / 429，分别停止并保留对应原因。外层 `source_unavailable` 不会单独被认作 503；内层 503 不会误标为 429。两类证据同时存在时优先记录限流原因，事件本身仍保留两类证据。
- API 请求本身返回 HTTP 503 / 429 时保留 `http_503` / `http_429`，并打开熔断；连续两条相同外层错误码失败时记录 `repeated_failure_stop`，计数跨调用保存。

`/retry` 可以保留旧 attempt 历史，同时清空当前 error 和自动重试计数。非终态观察只有满足当前 error 非空且计数大于 0 才评估失败；刚 POST 后 `error=null/autoRetryCount=0` 的旧 resolution 503 不会立刻误触发熔断。普通排队仍按预算继续 GET。失败结果不会自动再 retry。

支持重试轮次的新版后台应仅将当前轮次 attemptErrors 投影到管理 DTO，同时在数据库完整保留历史；脚本沿既有 DTO 契约读取，不需要 Round 字段。原 checkpoint 的 original、旧观察及归档继续保留旧 503。旧版后台或历史 DTO 若在 completed 中仍暴露 503，脚本保守熔断；不能据此删除原证据或将旧失败当成当前成功。核验后以有审计 Resume 确认既有终态，后续 Execute 才跳过该条旧停止证据。

报告同时持久化 `stopReason`、`circuitOpen` 和 `circuitReason`；终态证据与熔断标记在同一次原子写入中保存。普通 Execute 在任何 GET/POST 前拒绝越过 open circuit；重启、更改所选 ID、dry-run 或 Observe 均不能清除熔断。Observe 保持最初的 circuit/stop reason，后续不同停止原因追加到 `stopHistory`。兼容 schema 1 缺少 circuit 字段的旧 checkpoint：旧停止原因或连续失败计数仍锁存，dry-run 不改写旧字节。只有显式 `-Execute -Resume` 完成下文全部校验和归档后才能转换，不提供 force/reset 开关。

退出码：dry-run 核验通过为 `0`；Execute/Resume 的所选任务全部 completed 为 `0`，所选批已结束但含 failed 为 `2`；Observe 的所选已记录任务均完成时为 `0`，含 failed 终态为 `2`，仍有 pending 为 `1`。Observe 的 `0/2` 不代表 circuit 已关闭。预算、冲突、熔断、校验或 I/O 等停止均为 `1`。写入失败时保留旧状态及可能的 `.tmp` 供核对。

## 只观察与有审计续跑

先使用同一组基础参数核对旧 pending（不要同时传 Execute）：

```powershell
& .\scripts\Recover-FailedSourceDownloads.ps1 @recovery -ObserveOnly
$LASTEXITCODE
```

Observe 每个所选任务仅 GET 一次，可反复运行。第一次修改本次 checkpoint 前，以 `CreateNew` 创建同目录 `<StatePath>.observe-<UTC>-<随机ID>.json`，保留加载时的完整原始字节；写入并 Flush 对应 `.sha256` 文件，重读确认归档摘要后才允许原子更新状态。`observationAudit` 追加归档文件名、摘要和原停止原因。既有 pending 的旧观察追加保存于 `observationHistory`，`original/submittedAtUtc` 不变；实际为 failed 仍如实记 failed。prepared 不能仅凭 GET 猜测是否提交，Observe 保持阻断。Observe 需要既有 checkpoint。

Resume 必须显式提供近期 probe 报告、独立核验的实际有效配置摘要及固定原因码；以下路径与值须来自本次批准的真实核验，不能直接复制示例作为健康证明：

```powershell
& .\scripts\Recover-FailedSourceDownloads.ps1 @recovery -Execute -ResumeAfterHealthCheck `
    -HealthReportPath $verifiedHealthPath `
    -ExpectedConfigurationHash $verifiedConfigurationHash `
    -ResumeReason resolver_chain_verified
# 如需同时绑定已核验的部署二进制，可另传：
# -ExpectedRuntimeArtifactHash $verifiedRuntimeArtifactHash
```

`ObserveOnly/ResumeAfterHealthCheck/HealthReportPath/ExpectedConfigurationHash` 分别是 `Observe/Resume/HealthPath/EffectiveConfigHash` 的同义参数。`ResumeReason` 限小写固定原因码（`^[a-z][a-z0-9_]{0,79}$`）。`ExpectedConfigurationHash` 为独立提供的小写 SHA-256，来自已知部署环境下实际后台 `IOptions<SourceDownloadOptions>` 绑定后的稳定摘要；不能只散列未合并的 appsettings，也不能直接取待验报告自身值自比。后台内容根、环境、profile/env、代理及进程版本必须先与 probe 的实际访问环境核验一致；报告本身不能证明任意线上进程采用该配置。脚本不读取进程或数据库来替代核验。可选 `ExpectedRuntimeArtifactHash` 独立绑定报告的 `runtimeArtifactHash`；传入时必须精确匹配。

健康报告 schema 1 的字段契约如下；此处仅说明结构，SHA/任务/时间均为占位值，不能作为可执行证据：

```json
{
  "schemaVersion": 1,
  "probeKind": "source-download-recovery-health",
  "generatedAtUtc": "<UTC>",
  "manifestHash": "<existing full ID/UTC canonical SHA256>",
  "targetHash": "<existing normalized task API root SHA256>",
  "configurationHash": "<actual bound SourceDownload options SHA256>",
  "runtimeArtifactHash": "<optional actual deployed artifact SHA256>",
  "rounds": [
    {
      "round": 1,
      "startedAtUtc": "<UTC>",
      "completedAtUtc": "<UTC>",
      "samples": [
        { "taskId": "<resolver_503 task A>", "prior503": true, "provider": "netease", "status": "accepted", "identityAccepted": true, "resolutionAccepted": true, "downloadAccepted": true, "durationAccepted": true, "qualityAccepted": true, "decodeIntegrity": "passed", "sha256": "<downloaded audio SHA256>", "downloadedBytes": 12345678 },
        { "taskId": "<resolver_503 task B>", "prior503": true, "provider": "netease", "status": "accepted", "identityAccepted": true, "resolutionAccepted": true, "downloadAccepted": true, "durationAccepted": true, "qualityAccepted": true, "decodeIntegrity": "passed", "sha256": "<downloaded audio SHA256>", "downloadedBytes": 12345678 }
      ]
    },
    {
      "round": 2,
      "startedAtUtc": "<UTC>",
      "completedAtUtc": "<UTC>",
      "samples": [
        { "taskId": "<same task A>", "prior503": true, "provider": "netease", "status": "accepted", "identityAccepted": true, "resolutionAccepted": true, "downloadAccepted": true, "durationAccepted": true, "qualityAccepted": true, "decodeIntegrity": "passed", "sha256": "<downloaded audio SHA256>", "downloadedBytes": 12345678 },
        { "taskId": "<same task B>", "prior503": true, "provider": "netease", "status": "accepted", "identityAccepted": true, "resolutionAccepted": true, "downloadAccepted": true, "durationAccepted": true, "qualityAccepted": true, "decodeIntegrity": "passed", "sha256": "<downloaded audio SHA256>", "downloadedBytes": 12345678 }
      ]
    }
  ]
}
```

所有 UTC 必须显式带 Z 或 +00:00；报告及各轮起止距当前均不得超过 900 秒，最多容许时钟向未来偏移 30 秒。至少两轮，round 从 1 连续递增，顺序无重叠且各轮结束不晚于报告生成时间，所有轮次使用根配置摘要。每轮至少两个不同任务，至少相同两个 taskId 在全部轮中通过；ID 必须属于完整 manifest，且原 entry.category 必须为 `resolver_503`，不能只信报告的 prior503 布尔值。样本 provider 必须为已知来源，status 必须为 accepted；prior503、identityAccepted、resolutionAccepted、downloadAccepted、durationAccepted、qualityAccepted 都必须是 JSON true，decodeIntegrity 必须为 passed，sha256 为下载音频的小写 SHA-256，downloadedBytes 为正整数。仅取链、没有实际下载或完整解码不能出合格 health。失败轮不能通过删除失败样本拼成健康报告，须重新执行连续成功的完整轮次。可额外提供完整文件 `manifestSha256`，提供时也必须精确匹配；无论是否提供，新/已 Resume checkpoint 都绑定完整文件字节。

Resume 在任何 POST 前重检全部已记录任务（包括本批以外终态）；pending/经核验 prepared 必须已真实到达 failed/completed，仍活跃则拒绝转换，先继续 Observe/人工核验。通过校验后，先以 `<StatePath>.resume-<UTC>-<随机ID>.json` 和 `.sha256` 归档当前 checkpoint 精确字节并 Flush，校验归档摘要，再原子保存转换。归档或保存失败不 POST。`resumeAudit` 追加原因、原停止原因/计数、归档摘要、健康报告摘要、全清单/配置/目标绑定、可选部署 artifact 摘要和已确认终态 ID。旧 terminal 记录、原快照、submitted 时间和历史原因保留；只在这次成功审计转换中建立新的连续失败计数基线。此前确认的终态历史错误不反复熔断，但新的 503/429、queued 失败或连续同类失败仍立即重新锁存。

prepared 或提交结果不确定的条目，另需 `-SubmissionAuditPath`，由有权限的操作人核对现有管理审计与 outbox 后提供以下本地 attestation。脚本没有新增或虚构审计/outbox 读取接口，也不把 GET 当成投递证明：

```json
{
  "schemaVersion": 1,
  "targetHash": "<same targetHash>",
  "manifestHash": "<same manifestHash>",
  "manifestSha256": "<same full manifest SHA256>",
  "checkpointSha256": "<exact current checkpoint SHA256>",
  "verifiedAtUtc": "<fresh UTC>",
  "reviewer": "authorized_operator",
  "records": [
    {
      "taskId": "<prepared taskId>",
      "outcome": "submission_confirmed",
      "adminAuditVerified": true,
      "outboxVerified": true,
      "adminAuditEvidenceSha256": "<reviewed admin audit artifact SHA256>",
      "outboxEvidenceSha256": "<reviewed outbox artifact SHA256>"
    }
  ]
}
```

attestation 必须完整且恰好覆盖所有 prepared 条目，核验时间同样在 15 分钟内，摘要为小写 SHA-256，reviewer 为固定小写标识。只接受已由两类证据确认提交的结果，再以 GET 核验终态；未提交、未知或缺少任一证据继续阻断。不会将这些条目重新 POST，也不会重写原 submitted 时间。attestation 摘要写入 resumeAudit；原证据文件应与归档一起保留。

健康报告是受控的本地证据输入，不是密码学远程证明；其 SHA-256 用于关联和防止核验对象混淆。操作人必须保护证据文件权限，并如实提供真实运行环境和完整媒体校验结果。普通 `-Execute` 不接受单独附带健康参数绕过熔断，Resume 也不创建新 checkpoint。

## 已验证候选恢复（独立于旧 GD Resume）

新增参数为 `-CandidateHealthPath`、`-ParentCheckpointPath`、`-ParentManifestPath`。显式候选模式必须且只能选择 `-Execute` 或 `-Observe` 之一，并同时提供 `-TaskIds`、独立的 `-StatePath`、`-ExpectedConfigurationHash` 和 `-ExpectedRuntimeArtifactHash`，以及原有 `-ManifestPath/-BaseUri`。Execute 可以创建专用候选断点；Observe 必须复用已存在的候选断点，仅 GET 已记录任务。候选名单直接来自健康报告中的所选 taskId，不增加另一份候选清单或请求 DTO。两种候选模式均不能混用 `-Resume/-HealthPath/-ResumeReason/-SubmissionAuditPath`；旧空请求体、旧健康报告和旧 Resume 规则不变。Execute/Observe 两者均不启用时，不是候选 dry-run，而是无效模式。

由主代理先固定本轮刷新后的**完整** manifest：ID 集合必须与 `ParentManifestPath` 的原完整 manifest 一致，可以保留原 375 个 ID 并更新当前时间；不能仅传首批子集代替完整名单。Execute 中未记录的所选 ID，其当前 GET 状态必须为 failed，更新时间逐 tick 匹配刷新后的 manifest；Observe 只核对已记录任务的当前状态，不读取或创建未投递条目。ParentCheckpointPath 指向与原 manifest/target 匹配的 schema 1 旧 checkpoint。任意旧 parent 记录（包括本批以外）的 prepared 均拒绝，pending 也拒绝，即使当前 GET 可能已完成；先按原有 Observe/人工审计流程解决并保留其归档，再冻结本轮 parent 字节。原 terminal 记录在任何投递前全部 GET，精确核对 status/updatedAtUtc，漂移则拒绝；候选 Observe 继续验证完整 parent 绑定及归档摘要，但不额外查询未由该候选 checkpoint 投递的 parent 任务。

以下仅示意变量来源与参数，路径、任务及两个独立摘要必须来自主代理本轮实际核验，不能直接拿报告内的哈希自证配置/部署版本：

```powershell
$candidateRecovery = @{
    ManifestPath = $refreshedCompleteManifestPath
    BaseUri = $env:SHINEMUSIC_RECOVERY_BASE_URI
    TaskIds = $evidenceAcceptedTaskIds
    BatchSize = 5
    StatePath = $newCandidateCheckpointPath
    CandidateHealthPath = $verifiedCandidateHealthPath
    ParentCheckpointPath = $frozenOriginalCheckpointPath
    ParentManifestPath = $originalCompleteManifestPath
    ExpectedConfigurationHash = $independentlyVerifiedConfigurationHash
    ExpectedRuntimeArtifactHash = $independentlyVerifiedRuntimeArtifactHash
    Execute = $true
}
& .\scripts\Recover-FailedSourceDownloads.ps1 @candidateRecovery
$LASTEXITCODE
```

首批最多 5 条；主代理验证实际发布、播放等业务门槛后才选择后续最多 10 条。脚本保持 1–10 的 BatchSize 上限和全部原有请求/时间预算，只执行显式所选的一批，不改变 Worker 配置或并发。同一候选 checkpoint 的候选集合、证据文件字节和完整 manifest 均冻结；重跑须复用这些输入，可改变选择顺序，但不能追加或替换 task/provider/track/resolver。不同批准轮次独立保存，禁止删断点、换路径或复制新报告来绕过已存在的 prepared/global stop；候选模式没有 reset/force，也不接受 schema 2 作为新的 parent。后续轮次的既有候选记录与全局停止须由主代理先核验解决，本工具不自动开启下一轮。

候选健康报告使用下列独立 schema。所有字段均为必需（示例中 `<...>` 只表示占位符）；根 manifestSha256 和 runtimeArtifactHash 在候选模式不能省略：

```json
{
  "schemaVersion": 1,
  "probeKind": "source-download-candidate-health",
  "generatedAtUtc": "<UTC>",
  "manifestHash": "<refreshed complete ID/UTC canonical SHA256>",
  "manifestSha256": "<refreshed complete manifest raw-byte SHA256>",
  "targetHash": "<normalized task API root SHA256>",
  "configurationHash": "<independently verified bound effective options SHA256>",
  "runtimeArtifactHash": "<independently verified deployed artifact SHA256>",
  "rounds": [
    {
      "round": 1,
      "startedAtUtc": "<UTC>",
      "completedAtUtc": "<UTC>",
      "samples": [
        { "taskId": "<selected original ID>", "provider": "migu", "providerTrackId": "<candidate ID>", "resolverId": "migu:official", "status": "accepted", "identityAccepted": true, "resolutionAccepted": true, "downloadAccepted": true, "durationAccepted": true, "qualityAccepted": true, "decodeIntegrity": "passed", "sha256": "<audio SHA256>", "downloadedBytes": 12345678 }
      ]
    },
    {
      "round": 2,
      "startedAtUtc": "<UTC>",
      "completedAtUtc": "<UTC>",
      "samples": [
        { "taskId": "<same selected ID>", "provider": "migu", "providerTrackId": "<same candidate ID>", "resolverId": "migu:official", "status": "accepted", "identityAccepted": true, "resolutionAccepted": true, "downloadAccepted": true, "durationAccepted": true, "qualityAccepted": true, "decodeIntegrity": "passed", "sha256": "<audio SHA256>", "downloadedBytes": 12345678 }
      ]
    }
  ]
}
```

至少连续两个完整轮次，round 从 1 连续递增，起止不能重叠，完成不晚于 generatedAtUtc；Execute 要求报告和所有轮次起止距当前不超过 900 秒，未来时钟容差 30 秒。只有下文的既有候选 Observe 允许原报告超过 900 秒，仍检查显式 UTC、时间顺序、未来时钟上限以及全部其他证据条件。每个提供的轮次必须覆盖**所有所选任务**，每 ID 每轮恰好一个合格样本，且各轮 provider/providerTrackId/resolverId 完全相同；不允许用两首控制样本授权未测试的其他 ID。额外样本也须属于完整 manifest 且合格，重复 ID 拒绝。报告含多轮时全部校验，不能夹入失败轮。所有接受标志必须是 JSON true，status=accepted，decodeIntegrity=passed，sha256 为小写 64 位十六进制，downloadedBytes 为正 JSON 整数；不接受取链即成功、字符串 true 或试听片段。候选模式不要求 prior503 或原 category=resolver_503，一个真实所选任务两轮全通过即可执行这一条。

provider 使用脚本已有安全来源列表，服务器再次检查是否允许下载；providerTrackId 是 1–256 字符安全 ID（`^[A-Za-z0-9_-][A-Za-z0-9_.:-]{0,255}$`），不接受 URL。resolverId 为 1–128 字符安全标识，且须以精确的 `provider:` 开头，例如 `migu:official`、`netease:official`、`netease:fallback:gdstudio`。投递前重新读取并校验证据时效、摘要、候选名单和 manifest 原始字节。报告过期后不能凭同一旧证据继续投递；保留所有 checkpoint 并由主代理重新核验，不覆盖或重置旧轮次。

候选重试请求的唯一新增 JSON 契约为：

```json
{
  "expectedUpdatedAtUtc": "<exact current GET updatedAtUtc, normalized to UTC with all seven fractional digits>",
  "candidate": { "provider": "migu", "providerTrackId": "<accepted candidate ID>" }
}
```

脚本在整批 GET 之后、每次 POST 之前再次 GET，并确认 failed 与 manifest 时间完全一致；将当前精确 UTC 时间作为 expectedUpdatedAtUtc，不取秒级时间或容差比较。新 intent 先以 prepared 原子落盘，再发送同 ID POST；响应仍为 ExternalDownloadTaskDto，必须为相同 ID、精确的 candidate provider/track ID，且更新时间严格前进，才推进 pending。服务器负责独立获取候选元数据、核验原 Expected* 身份、下载开关、有效租约、唯一约束及事务内审计/outbox；客户端不发送标题、媒体地址或未经证明的身份字段。

新候选 checkpoint 为 schemaVersion=2、mode=candidate，每个固定批次有独立 roundId。它绑定完整新 manifest 的两个摘要、目标、配置、运行产物、candidateHash（按 taskId 排序，每行 `taskId|provider|providerTrackId|resolverId`，LF 连接无尾 LF，UTF-8 SHA-256）、候选列表、healthSha256，并分开保存每个 healthRounds 的安全样本。parent 绑定旧完整 manifest 的 canonical/raw 摘要、旧 checkpoint **精确原始字节**摘要、旧停止原因，以及每条原记录的 taskId/phase/latestUpdatedAtUtc/recordSha256。每个新任务记录另引用对应 parentRecordSha256（原 checkpoint 中尚未提交该 ID 时为 null）和 parentCheckpointSha256，不把它冒充旧记录的新一次投递。

创建新断点前，先用 CreateNew/Flush 写同目录 `<StatePath>.parent-<UTC>-<随机ID>.json`、`.parent-manifest-...json` 及对应 `.sha256`，保留 parent 的 BOM、空白及所有历史证据；重读核对后才原子保存新状态。归档或准备写失败不 POST。原 parent 文件、本轮完整 manifest 和候选健康报告全程只读，并持有禁止写入/删除的句柄；同时取得 parent checkpoint 的旧 `.lock` 和新 StatePath 的 `.lock`，避免与旧 Observe/Resume 或其他候选批次并发。新路径及其 `.tmp/.lock` 不得与任一输入或 parent sidecar 冲突；候选模式拒绝符号链接/junction 等 reparse 路径。重跑还核验两份归档和 parent 当前字节摘要；parent 变化即拒绝，不把新字节当成原证据。始终保护并保留整个恢复目录。

故障隔离只适用于当前重试轮次的**上游任务诊断**：后台必须只投影当前轮次 attempts，保留旧历史在数据库和原快照。事件经安全投影后，以固定 resolverId 与其精确 provider 前缀确认实际故障 lane；429/503 码或 HTTP 状态、其他上游 HTTP 4xx/5xx 可打开这一 `provider|resolverId` 的 laneStops。任务当前 failed/重试排队失败时必须包含所选候选 lane 的故障证据，否则仍全局停止，不能凭另一条无关解析器诊断解释该候选的失败。已完成任务可携带同轮官方失败后 fallback 成功的诊断，此时只停止失败的官方 lane，证据接受的独立 fallback 继续。该 lane 后续未投递任务记录 skippedCandidates，其他证据已接受的独立 lane 继续。排队中的新失败仍为 pending，finishedAtUtc 保持空；不会把它报成已失败终态。原先没有当前 error/自动重试计数的排队历史诊断不触发新故障。

缺失、非法、不匹配或截断的 resolver 诊断，无法归因的任务失败，以及管理员 API 自身任何 HTTP 错误（包括 409/429/503）、传输结果不确定、响应身份/时间不符或状态漂移均**停止全部 lane**，保留 global circuit。POST 结果未知保持 prepared，重复执行及候选 Observe 均在 GET/POST 前拒绝，必须核对管理审计/outbox，不能重新 POST。单纯预算耗尽且没有 prepared 时，同样绑定输入和仍新鲜的证据允许 Execute 先观察已有记录，再考虑新任务；证据过期后必须改用下文的 GET-only Observe，只核对已有记录，不能继续投递。所有已记录 ID 均不会再次 POST。laneStops、旧观察和停止历史跨调用保存，不提供清除开关。

下载 completed 后必须以 importItemId 调用已核对的 `GET /api/v1/admin/library/import-items/{id}`；路由定义在 `LibraryImportController.cs` 的 GetItem。missing import ID、未知状态、返回 ID 不符、导入 rejected/identity_rejected/processing_failed 或 API 错误全局停止。只保存安全的 importItemId/status/observedAtUtc，后续观察保留 importHistory。每次原子保存（包括全局停止）均更新 summary：submitted 仅计确认响应后的任务，submissionIntents/prepared 分开记录待审计的不确定意图，不能把 prepared 的原始 failed 算成本轮失败。另分列 downloadCompleted、importCompleted（published/pending_review/ready_to_publish）、published、pendingReview、其他导入状态、导入失败/处理中/未核验、下载 failed/pending 及 skipped；publishedImportItems 是去重后的已发布导入项数。以上大部分是**任务数**，都不能当成新增不同歌曲/Track 数。该 GET 的 LibraryImportItemDto 没有 TrackId，也不提供播放证明，因此 playableVerified 始终为 0，主代理仍须核验 Track、文件、解码、播放及关联结算。

候选退出码：下载均完成且导入已到 published/pending_review/ready_to_publish 为 0；含上游下载失败或被隔离跳过项且没有 pending 为 2；仍 pending/导入处理中或未核验、导入失败或任意全局停止为 1。0 不代表全部发布，更不代表已可播放。脚本只读取导入状态，不自动补全、审核或发布。

### 候选断点过期后的 GET-only Observe

候选任务可能在请求预算中断后仍处于 pending，而原健康报告已超过 900 秒。此时使用相同的完整 manifest、原 manifest/checkpoint、独立配置/runtime 摘要、**原健康报告文件**、完整候选选择及候选 StatePath，只将 Execute 改为 Observe：

```powershell
# 复用上文执行时的全部原始路径、摘要与 TaskIds；StatePath 此时必须已经存在。
$candidateObservation = $candidateRecovery.Clone()
$candidateObservation.Execute = $false
& .\scripts\Recover-FailedSourceDownloads.ps1 @candidateObservation -Observe
$LASTEXITCODE
```

`-ObserveOnly` 是相同开关。不能同时启用 Execute，不能省略两者，不能搭配 Resume。Observe 不创建新的 candidate checkpoint；schema 2、parent 的精确字节摘要及两份归档、完整新 manifest 的摘要、目标/配置/runtime、原候选集合，以及**最初绑定的 healthSha256 文件字节摘要**均须完全一致，并继续取得原 parent 与候选的双锁和证据只读句柄。只豁免证据“早于当前超过 900 秒”一项；非法 UTC、轮次重叠/倒序、缺失候选、失败标志或未来超过 30 秒仍拒绝。不得通过改写时间、换新报告、重写 healthSha256 或修改 checkpoint 续期。

在校验通过后，每个已记录任务最多一次 GET，completed 任务另一次 import-item GET；不轮询、不 POST，也不查询未投递的所选任务、添加 prepared/skipped 条目或自动触发新任务。仍受 BudgetSeconds、RequestTimeoutSeconds 和 MaxRequests 约束。候选选择必须继续包含原完整集合，不能仅改为 pending ID 子集规避绑定。globally stopped checkpoint 可以被 Observe 核对；任何 prepared 条目仍整体阻断，必须人工核对提交审计。

首次修改前，沿用旧 Observe 的 CreateNew/Flush/重读校验归档，将**候选 checkpoint 本身**的原始字节保存为 `<StatePath>.observe-<UTC>-<随机ID>.json` 及 `.sha256`，observationAudit 追加归档摘要和原 stop/circuit 原因。原 parent 文件与其归档不变。original、submittedAtUtc、roundId、原健康摘要/轮次和旧观察继续保留；新观察及导入状态安全追加，真实终态才能将 pending 推进 terminal。已有 global/lane circuit 不清除；新的已归因 lane 故障可追加，新的错误进入 stopHistory，不能替换既有 global circuit 或原 stopReason。

Observe 的 0/2 仅描述**已记录**任务的观察结果（0 为这些下载完成且导入到达 published/pending_review/ready_to_publish，2 为存在已核对的下载失败）；仍 pending/导入处理中/未核验或任何校验/API/写入错误为 1。未投递、之前 skipped 的所选项不会因此被执行；0 不代表整批恢复、circuit 关闭或全部发布。Execute 仍严格要求原健康证据新鲜，即使 Observe 已读到终态，也不能借过期报告 POST。本改动不提供证据轮换或重新绑定能力。

## 能力边界与验证

不执行 SQL、不调用 switch-source、不删除任务或队列、不安装或重启服务、不访问数据库、不调用未经确认的歌单写 API。旧模式只读取下载任务 DTO，completed 仅表示下载任务完成；候选模式额外读取真实导入项状态并分列已发布、待审核及其他结果。两种模式均不能证明 Track 身份、歌单结算、媒体完整性或实际播放成功，仍须核验批准计划中的完整业务与上线门槛。现有 DTO 未提供的 Track ID、播放或关联结果不会被编造。

2026-12-05 已在 Windows PowerShell 5.1 和本地隔离假 HTTP API 上验证 14 个场景：dry-run 零 POST 与历史索引 `-1`、精确 5 条同 ID 提交及终态去重、越权/重复 ID、时间漂移、409/429/500 停止、POST 已提交后断线及 prepared 阻断、queued/import_queued 预算耗尽后只观察续跑、pending 先于新任务且限流时停止新投递、未选入 pending 阻断、连续同类失败熔断、真实双进程锁；同时检查日志和 JSON 不含测试凭据或敏感 URL。测试发现并修复了 PowerShell 5.1 下 `File.Replace` 空备份路径必须使用 `[NullString]::Value` 的兼容性问题。真实首批 5 条 dry-run 已通过，未提交重试。模拟测试及 dry-run 不证明实际恢复、发布或歌单验收完成。

可复用回归测试为 `scripts/Test-RecoverFailedSourceDownloads.py`，只使用 Python 标准库和本机 Windows PowerShell 5.1；不要求真实服务或 token。在仓库根目录运行：

```powershell
# 使用已存在的隔离临时目录（本轮验证要求）：
python .\scripts\Test-RecoverFailedSourceDownloads.py --temp-directory $env:PI_SCRATCH_DIR
# 不指定 --temp-directory 时仍优先使用 PI_SCRATCH_DIR，其次系统临时目录：
python .\scripts\Test-RecoverFailedSourceDownloads.py
```

测试只启动 `127.0.0.1` 的随机端口假 API，将随机假管理员 token 注入子进程环境。所有 manifest、健康报告、audit/outbox attestation、状态、归档、锁及 PowerShell 包装文件仅生成在 `--temp-directory`、`PI_SCRATCH_DIR` 或系统临时目录下，退出时删除；不读写历史恢复 checkpoint。原有诊断/队列/熔断测试保留；新增覆盖 Observe 原字节归档及 pending 收敛、健康证据缺失/过期/目标或清单/配置/runtime 错配、两轮共享 prior503 样本及三阶段成功、prepared 双证据阻断、归档先于 POST、转换写入失败保持原断点、schema 1/BOM 兼容、Resume 后不重复 POST、新 503/429/queued 再熔断。日志、状态及归档均检查不含假凭据或敏感 URL。

上面的 2026-12-05 记录属于旧版脚本。2026-12-06 主代理已在 Windows PowerShell 5.1 主机执行本次回归，30 项全部通过，详见 data/recovery/20261206-resolver503-followup/verification/recovery-followup-tests.log。另已在真实旧 checkpoint 执行 ObserveOnly：原 pending 收敛为 failed，原字节已归档，circuitOpen 保持 true，未 POST。真实两轮探测未满足健康门槛，因此没有执行 Resume 或恢复投递。

主代理已报告本修复前的 55 项隔离测试通过。本次候选 Observe 缺陷修复另增加 9 个测试方法，共 64 项，覆盖过期 pending 单次 GET/终态收敛、待审核独立计数、原始 checkpoint 归档、global/lane 原因与历史保留、prepared 手工阻断、digest/候选集合/parent/manifest/config/runtime/双锁绑定、UTC/轮次/标志约束，以及原子写入失败。过期场景由仅测试用 fixture 将既有断点和报告时间统一向过去平移并一致更新其测试绑定，模拟已经过时的有效断点；随后每次 Observe 都冻结并断言该文件摘要和字节不变，不通过等待或真实恢复验证。本次新增测试**未由实现子代理运行**，主代理负责执行 `python .\scripts\Test-RecoverFailedSourceDownloads.py --temp-directory $env:PI_SCRATCH_DIR` 并记录结果；先前 55 项通过不能当成本次修复后的 64 项运行结果。未运行真实探测、恢复或服务操作。
