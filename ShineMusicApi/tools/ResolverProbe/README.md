# ResolverProbe

只读真实任务诊断工具。使用 API 的 `WebApplication.CreateBuilder` 默认配置链、相同 ApplicationName、显式环境及 content root，再调用 API 的 `AddLocalInfrastructureEnvironment`、`AddShineMusicOptions` 和原命名客户端注册。读取环境配置及 Development UserSecrets，保留实际 `IOptions<SourceDownloadOptions>` 的官方 Cookie、端点启用状态和质量策略；不再清空 Cookie，也不覆盖为旧 high/lossless 测试 profile。

官方请求使用原 Netease/Migu provider；网易候选使用生产惰性解析链和独立音频下载客户端，咪咕使用生产 provider 的 curl 解析及 `DownloadToFileAsync`。第三方解析请求不会继承官方客户端，音频下载不接受 Cookie/Authorization，并拒绝显式转发官方 Cookie 中的凭据值。所有日志 provider 已清空；报告只保留安全任务/曲目/端点标识、固定原因码、HTTP 状态、耗时、媒体参数和摘要。不记录配置明文、请求头值、URL、签名下载地址、响应正文或异常 message/stack。

输入为 UTF-8 JSON（`schemaVersion` 可省略，默认 1）：

```json
{
  "samples": [
    {
      "taskId": "11111111-1111-4111-8111-111111111111",
      "kind": "resolver_503",
      "provider": "netease",
      "providerTrackId": "21234462",
      "title": "We Belong Together",
      "artists": ["Mariah Carey"],
      "albumTitle": "We Belong Together",
      "durationMs": 200973,
      "prior503": true
    }
  ]
}
```

`kind` 接受 `resolver_503`、`legacy_unknown`、`migu_failure`、`completed_control`；`provider` 接受 `netease`、`migu`。taskId 必须是规范小写 GUID；providerTrackId 必须是字符串，网易为正整数、咪咕为版权 ID。每次 1–6 个不重复任务；时长必须为 1000–1800000 ms。只有 `resolver_503` 的 `prior503` 可以为 true，并且必须与原清单的 `category=resolver_503`、provider、期望标题/艺人/时长一致。失败任务必须同时存在于原 manifest/disposition。对照来自主代理只读 DB 查询；`--controls` 可选，指定时还会验证既有 `media-controls.json` 的 task_id/provider/passed，并保存文件摘要。

真实任务输入属于本地运行数据，不随仓库分发；`samples.selected.json` 也仅是本地副本，已由 Git 忽略。请通过 `--samples` 指定实际恢复输入，示例任务 ID 仅用于说明格式。本轮本地输入位于 `data/recovery/20261206-resolver503-followup/probe-input.json`。原断点绑定继续使用 `data/recovery/20261206-resolver503/manifest.json`，不要用 `manifest.current.json` 替换它。

从仓库根目录构建。构建、运行服务及部署由主代理统一安排；此工具不会启动、重启或修改 API：

```powershell
# $probeScratch 为主代理分配的会话 scratch 目录；每次使用新的构建子目录。
$probeArtifacts = Join-Path $probeScratch ('resolver-probe-build-' + [guid]::NewGuid().ToString('N'))
dotnet build ShineMusicApi/tools/ResolverProbe/ResolverProbe.csproj --configuration Release --artifacts-path $probeArtifacts --disable-build-servers -p:UseSharedCompilation=false
```

以下包装须与主代理启动实际 API 的包装一致。只在内存设置进程环境，不输出 profile/环境值；如后台使用其他凭据、代理、命令行配置或运行用户，应先匹配真实环境，不能用此示例声称自动一致。探测不自动读取 launchSettings，需在父进程加载同一 profile：

```powershell
$probeRepo = (Resolve-Path '.').Path
. (Join-Path $probeRepo 'scripts/Load-LocalInfrastructureEnv.ps1')
$probeLaunch = Get-Content -LiteralPath (Join-Path $probeRepo 'ShineMusicApi/ShineMusic.Api/Properties/launchSettings.json') -Raw | ConvertFrom-Json
foreach ($probeSetting in $probeLaunch.profiles.'ShineMusic.Api'.environmentVariables.PSObject.Properties) {
    [Environment]::SetEnvironmentVariable($probeSetting.Name, [string]$probeSetting.Value, [EnvironmentVariableTarget]::Process)
}
$env:ASPNETCORE_ENVIRONMENT = 'Development'
$env:DOTNET_ENVIRONMENT = 'Development'
$env:Worker__Mode = 'all'
$probeDll = (Get-ChildItem -LiteralPath (Join-Path $probeArtifacts 'bin/ResolverProbe') -Filter 'ResolverProbe.dll' -Recurse -File | Select-Object -First 1).FullName
$probeRoot = Join-Path $probeRepo 'data/recovery/20261206-resolver503-followup/probe'
$probeStamp = [DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss')
$probeBackendPid = 23472 # 必须改为主代理刚刚核验的实际服务 PID；部署后不要复用旧 PID。
$probeProcess = Get-Process -Id $probeBackendPid -ErrorAction Stop
$probeRuntimeDirectory = Split-Path -Parent $probeProcess.Path
$probeBaseUri = 'http://127.0.0.1:5180' # 必须与恢复脚本 -BaseUri 完全相同。
$probeCommon = @(
    '--repository', $probeRepo,
    '--content-root', (Join-Path $probeRepo 'ShineMusicApi/ShineMusic.Api'),
    '--environment', 'Development',
    '--runtime-directory', $probeRuntimeDirectory,
    '--target', $probeBaseUri
)
$probeInput = @(
    '--samples', (Join-Path $probeRepo 'data/recovery/20261206-resolver503-followup/probe-input.json'),
    '--manifest', (Join-Path $probeRepo 'data/recovery/20261206-resolver503/manifest.json'),
    '--disposition', (Join-Path $probeRepo 'data/recovery/20261206-resolver503/disposition.json')
)
```

先生成无网络的有效配置/版本说明。使用配置中真实的 FFmpeg/ffprobe 路径，在 API content root 解析相对路径；缺少工具会失败，不会替换为另一个配置。输出目录必须全新，避免覆盖已有证据：

```powershell
$probeDescribeOutput = Join-Path $probeRoot ('runtime-' + $probeStamp)
& dotnet $probeDll @probeCommon '--output' $probeDescribeOutput '--describe-runtime'
if ($LASTEXITCODE -ne 0) { throw 'probe_runtime_description_failed' }
$probeDescription = Get-Content -LiteralPath (Join-Path $probeDescribeOutput 'runtime-description.json') -Raw | ConvertFrom-Json
```

单轮诊断可先不提供 runtime attestation。它会明确保留 `runtime.verified=false`，不能产生 health.json：

```powershell
$probeDiagnosticOutput = Join-Path $probeRoot ('diagnostic-' + $probeStamp)
& dotnet $probeDll @probeCommon @probeInput '--output' $probeDiagnosticOutput '--rounds' '1' '--check-configured-endpoints'
$probeDiagnosticExit = $LASTEXITCODE
# 查看该目录 report.json；非零退出为真实不健康/未验证结果，不应改写为通过。
```

加 `--resolve-only` 可省去音频传输，但一定非零退出、`acceptancePassed=false`，且不会产生 health.json。`--check-configured-endpoints` 在样本轮次前额外检查最多两个已启用配置端点（GD Studio 优先），每个最多一个配置档位、30 秒；不启用禁用端点、不改配置。额外检查只作当前 HTTP/解析诊断，不计入媒体健康样本。若未实际发出请求，例如熔断、超时或预算耗尽，不推断上游是 503/403。

主代理在完成部署后，必须独立核验实际运行进程与 probe 的环境、内容根、访问出口及构建源码一致。`--runtime-evidence` 是这份信任边界明确的主代理证明：单独的本地 config hash 无法读取另一个进程的实际环境。完成核验之后再生成如下无凭据 attestation（不能为仅运行了 describe 就把三项设置为 true）：

```powershell
# 以下三项来自主代理的部署/运行环境核验；没有依据时保持 false。
$probeEnvironmentVerified = $false
$probeEgressVerified = $false
$probeBuildVerified = $false
# 同一包装新启动并核验的实际后台才可将对应项改为 true。
$probeProcess = Get-Process -Id $probeBackendPid -ErrorAction Stop
$probeAttestation = [ordered]@{
    observedAtUtc = [DateTime]::UtcNow.ToString('o')
    processId = $probeProcess.Id
    processStartedAtUtc = $probeProcess.StartTime.ToUniversalTime().ToString('o')
    configurationHash = $probeDescription.configurationHash
    configurationContextHash = $probeDescription.configurationContextHash
    targetHash = $probeDescription.targetHash
    sourceHash = $probeDescription.sourceHash
    version = $probeDescription.probeVersion
    environmentName = $probeDescription.environmentName
    contentRootHash = $probeDescription.contentRootHash
    environmentMatchesRunningBackend = $probeEnvironmentVerified
    networkEgressMatchesRunningBackend = $probeEgressVerified
    buildSourceVerified = $probeBuildVerified
}
$probeEvidencePath = Join-Path $probeRoot ('runtime-evidence-' + $probeStamp + '.json')
$probeUtf8 = New-Object System.Text.UTF8Encoding($false)
[IO.File]::WriteAllText($probeEvidencePath, ($probeAttestation | ConvertTo-Json -Depth 8), $probeUtf8)
$probeHealthOutput = Join-Path $probeRoot ('health-' + $probeStamp)
& dotnet $probeDll @probeCommon @probeInput '--output' $probeHealthOutput '--rounds' '2' '--runtime-evidence' $probeEvidencePath
$probeHealthExit = $LASTEXITCODE
# 只有退出 0、report.healthEvidencePassed=true 且新 health.json 存在才有健康依据。
```

运行进程须为 `--runtime-directory` 中的 ShineMusic.Api apphost；工具只读核对 PID、进程启动时间及实际 apphost 路径。四个已加载 API/Service/Model/Common DLL 与运行目录中的同名 DLL 必须逐字节 SHA-256 相同，且 attestation 中的版本/配置/源码摘要必须匹配。`runtime.version`/`probeVersion` 是 Service DLL 的 SHA-256，可用作恢复脚本的 ExpectedRuntimeVersion。dotnet-hosted API 在当前严格进程检查下不授予健康证明，仍可生成诊断报告。开始和结束均核验运行身份，变更绑定、过期证明、非同一版本均拒绝健康证明。

`configurationHash`（兼容别名 `effectiveConfigHash`）是实际 `IOptions<SourceDownloadOptions>.Value` 的稳定序列化 SHA-256：camelCase 属性、所有对象/字典键按 Ordinal 排序、数组顺序保留、紧凑 UTF-8 JSON、默认 System.Text.Json 转义与数值表示。包含实际凭据值但只在内存计算，绝不输出序列化明文。`configurationContextHash` 另外绑定环境、content root 摘要、Worker 模式、FFmpeg 配置及二进制、代理/证书/PATH 环境摘要。`runtimeArtifactHash` 是运行目录四个同名 DLL 的 `{fileName:sha256}` 对象按同一规则计算的摘要。

`targetHash` 严格复用恢复脚本：SHA256(UTF8(`Uri.GetLeftPart(Authority) + '/api/v1/admin/source-downloads/tasks'`))。`manifestHash` 严格复用旧断点 canonical：规范 GUID 小写、`updatedAtUtc` 转成 UTC `yyyy-MM-ddTHH:mm:ss.fffffffZ`，按 ID 排序，每行 `id|timestamp`，以 LF 连接且无末尾 LF，再计算 SHA-256。`manifestSha256` 另外记录原文件字节摘要，不与 canonical manifestHash 混用。Probe 不请求该 admin API，也不需要管理员 token。

健康合同位于 `health.schema.json`。根固定 `schemaVersion=1`、`probeKind=source-download-recovery-health`、UTC generatedAtUtc、canonical manifestHash/targetHash、configurationHash、runtimeArtifactHash。两轮 `round=1/2` 均需同至少两个原 manifest category=resolver_503 的不同 taskId，provider=netease，status=accepted；每个样本 identityAccepted/resolutionAccepted/downloadAccepted/durationAccepted/qualityAccepted 都为 true，decodeIntegrity=passed，sha256 为完整下载文件摘要，downloadedBytes 为正整数。对照/咪咕不伪装为 PRIOR503。为对齐现有脚本还输出 purpose/effectiveConfigHash/manifestSha256/runtime/roundId 和逐样本的 resolutionSucceeded/downloadSucceeded/mediaValidated/observedAtUtc。

所有所选真实样本必须通过，临时音频必须删除，绑定必须稳定，版本及 runtime attestation 必须有效，整次运行必须在 15 分钟内，才原子生成 health.json。只解析、任何下载/音质/时长/完整解码失败、仅一轮、少于两个 PRIOR503 或未核验 runtime 均没有 health.json。失败仍保存安全 report.json（参数不合法、输出已存在或输出无法写入除外）。恢复消费者仍须验证生成时间、两轮时间、当前运行目标/配置/版本、旧 manifest 绑定及相同样本交集，不能只看文件存在。

媒体验收使用真实 `QualityGate`、`ProbeAsync` 和 `ValidateCompleteAsync`。实际音频时长同时对比原任务期望时长与可用的 provider 时长（容差为 max(3 秒, 5%)），记录编码/容器/码率/采样参数。完整解码消费每一帧；原生 FLAC 使用生产 PCM 样本数/MD5 验证。HTTP 200、后缀、无损编码本身都不能证明整曲身份或原始无损录音。

边界：最多 6 样本×2 轮、每 case 120 秒、网易最多 4 候选、最多 64 次受控 HttpClient 请求、16 次传输操作、64 MiB/文件、512 MiB 总计。咪咕内部 curl 重试/音质阶梯沿用生产实现，不能逐次截获 HTTP 状态；如实记录 null 和 `not_exposed_by_production_migu_curl_downloader`，不捏造 HTTP 200。下载期间每 100 ms 检查 scratch 文件大小，取消可能短暂超限；总字节统计对咪咕只包含完成文件，不包含 provider 已删除的失败档位。临时音频在系统临时目录创建并删除，不导入、不发布、不写曲库，不执行 Range 续传验收。

退出码：`0` 为 describe 成功、单轮完整诊断全部通过，或两轮健康门槛全部通过；`1` 为致命执行/报告写入/清理失败；`2` 为参数或尚未创建运行报告前的前置条件错误；`3` 为不健康或不构成请求的健康证明（包括 resolve-only）；`130` 为取消。单轮诊断退出 0 仍不是续跑健康依据。

候选发现与独立候选健康模式（批准计划 B）：

原样保留上述旧样本及 `health.json`/`health.schema.json` 合同。新增模式复用 `AddShineMusicMediaModule` 已注册的生产 `ISearchAggregator`、`ProviderAccessService`、Registry/Orchestrator 和 provider 命名客户端，无新增 NuGet 包、数据库访问或后台常驻组件。运行环境、有效配置、运行程序集、源码、FFmpeg/ffprobe、出口及 operator attestation 的要求与旧模式相同；主代理负责冻结、部署并核验实际服务。新增源码/文档本身不代表任何歌曲已实测成功。

发现输入可为完整 375 条安全快照；每次只探测明确选择的 1–6 条。推荐输入如下，所有身份字段均为原任务当前 `Expected*`，provider/track ID 为该任务的原来源，时间为主代理刚读取的预期更新时间：

```json
{
  "schemaVersion": 1,
  "samples": [
    {
      "taskId": "3ab5ec4d-17a9-4630-9dd1-a078d4877455",
      "provider": "netease",
      "providerTrackId": "21234462",
      "title": "We Belong Together",
      "artists": ["Mariah Carey"],
      "albumTitle": "We Belong Together",
      "durationMs": 200973,
      "expectedUpdatedAtUtc": "2026-12-06T10:30:00.0000000Z"
    }
  ]
}
```

也接受 `{ "tasks": [...] }` 的安全快照：`id` 对应 taskId、`expectedTitle` 对应 title、`expectedArtists` 对应 artists（JSON 数组或 JSON 数组字符串均可）、`expectedAlbumTitle`/`expectedAlbum` 对应 albumTitle、`expectedDurationMs` 对应 durationMs、`updatedAtUtc` 对应 expectedUpdatedAtUtc。存在 `status` 时所选条目必须为 `failed`。版本装饰必须完整保留在原 expectedTitle 中，不能剥离 Live/Remix/Remastered 等信息。输入最多 4 MiB；全快照任务 ID 必须唯一且为规范小写 GUID；仅所选批次要求有效的来源 ID、1–20 个完整艺人、1000–1800000 ms 时长和 UTC 预期更新时间。不再要求新模式的 `kind` 或 `prior503`。

`--manifest` 一直绑定原完整清单（canonical manifestHash 加原文件 manifestSha256），不是本批子集。所选 ID 还须存在于 `--disposition`，并与 manifest 的原标题、全部艺人、时长及原 provider 一致；原 manifest 带有 expectedAlbumTitle/expectedAlbum、providerTrackId 时也核对，旧清单未保存这些字段时使用主代理刷新的输入。当前 expectedUpdatedAtUtc 不要求等于历史 manifest 时间，但必须是主代理刚读取的真实值；工具不查询任务 API/DB，服务重试时仍须校验该时间。快照/选择文件的完整字节额外绑定 samplesHash，选择文件同时绑定 candidateSelectionsHash；原清单不可被小批子集替换。

在上述 `$probeCommon` 的环境包装下调用，替换为主代理实际创建的证据文件路径。`--sample-offset` 从 0 开始，`--sample-count` 为 1–6、默认 6；每批使用全新 output 目录：

```powershell
$candidateRoot = Join-Path $probeRepo 'data/recovery/20261206-available-source-recovery'
$candidateManifest = Join-Path $candidateRoot 'manifest.json' # 主代理核验的原完整 375 条清单。
$candidateDisposition = Join-Path $candidateRoot 'disposition.json'
$candidateSnapshot = Join-Path $candidateRoot 'probe-snapshot.json'
& dotnet $probeDll @probeCommon '--manifest' $candidateManifest '--disposition' $candidateDisposition `
    '--discover-candidates' '--samples' $candidateSnapshot '--sample-offset' '0' '--sample-count' '6' `
    '--output' (Join-Path $candidateRoot ('discover-' + $probeStamp))
# --original-only 可追加至发现命令，只核对原 provider/track ID，保留不跨来源的选择。
```

发现先核对每个任务的真实原 ID，再经生产聚合器搜索当前允许下载、且搜索能力放行的来源；网易、咪咕优先，其余依生产优先级。先搜索所有允许来源，再按来源轮流核对候选详情，避免前序来源独占额度。只调用当前配置及 Registry 健康允许的下载 provider，不启用禁用源。每源最多保留 6 个搜索结果，每任务最多重新获取 8 个唯一候选详情（包含原 ID），任务预算 120 秒。候选必须重新按 ID获取元数据并核对 provider/track ID，再将**每个期望艺人**分别交给生产 `TrackIdentityMatcher`，同时核对专辑、时长和标题中的版本；只有每次判定均为 Matched 才能入选。provider 的 CanDownloadAsync 仅作保守预判。仅标题相似、缺少必要元数据、部分艺人命中、错误专辑/版本或时长模糊均不能入选。

输出 `report.json` 和 `candidate-discovery.json`。后者的 `samples[]` 含原 taskId、预期更新时间、`discoveryComplete`、`outcomes[]`（安全 provider/track ID、原候选标记、状态、matcher 原因码及各字段状态），以及 `acceptedMatches[]`。每个 acceptedMatches 项已包含下一阶段需要的完整原任务输入与 `candidate:{provider,providerTrackId}`。无结果、不可调度、当前禁用、元数据不符、不可下载、超时、请求/详情预算耗尽均记录为独立结果；不输出 URL、请求头、Cookie、响应正文或异常文本。额度截断或查询失败时 `discoveryComplete=false`；此时无匹配返回 `candidate_discovery_incomplete`，有匹配仍保留 accepted 状态但不声称查完。`no_accepted_candidate` 仅表示本次有界候选已检查且未入选，不代表搜索页之外或其他配置下无资源。发现退出 0 仅表示有界发现调用完成且绑定稳定，必须查看各任务完整性和 outcomes，不能据此宣称媒体健康或恢复成功。发现不会下载音频或产生任何健康文件。

主代理从 acceptedMatches 中**每个原任务明确选择一个**候选，形成 1–6 条、不重复 taskId 的 UTF-8 JSON 选择文件。多个候选不能整批直接拼入同一任务；保留原 metadata，candidate 可与原 provider/track ID 相同：

```json
{
  "schemaVersion": 1,
  "samples": [
    {
      "taskId": "3ab5ec4d-17a9-4630-9dd1-a078d4877455",
      "provider": "netease",
      "providerTrackId": "21234462",
      "title": "We Belong Together",
      "artists": ["Mariah Carey"],
      "albumTitle": "We Belong Together",
      "durationMs": 200973,
      "expectedUpdatedAtUtc": "2026-12-06T10:30:00.0000000Z",
      "candidate": { "provider": "migu", "providerTrackId": "REPLACE_WITH_DISCOVERED_REAL_ID" }
    }
  ]
}
```

示例 ID/时间只说明形状，不能当作可用曲目或健康证据。候选 ID 只能来自真实 provider，不能用标题生成。新模式允许当前生产已注册的下载来源，provider 为小写平台名，track ID 为 1–128 个字母、数字、下划线、冒号或连字符；网易仍须为正整数。

```powershell
$candidateSelections = Join-Path $candidateRoot 'candidate-selections.json'
# 按前述部署核验流程生成本轮新的 $probeEvidencePath；不能复用旧证明。
& dotnet $probeDll @probeCommon '--manifest' $candidateManifest '--disposition' $candidateDisposition `
    '--candidate-health' '--candidate-selections' $candidateSelections '--rounds' '2' `
    '--runtime-evidence' $probeEvidencePath '--output' (Join-Path $candidateRoot ('candidate-health-' + $probeStamp))
# 只有退出 0、report.candidateHealthEvidencePassed=true 且新 candidate-health.json 存在才可消费。
```

`--candidate-health` 与旧 `--samples`、`--controls`、`--check-configured-endpoints`、`--resolve-only` 互斥；严格要求两轮，不能以一轮取代。可省略 runtime-evidence 进行真实媒体诊断，但会明确保留 runtime.verified=false、退出 3，且无候选健康文件。选择文件每个 candidate 都会在每轮重新通过 ProviderAccessService 取详情、检查当前下载准入及完整身份，再执行生产 provider 解析/下载、实际 QualityGate、原任务与 provider 双重时长核验、ProbeAsync 及 ValidateCompleteAsync 完整解码。网易保留惰性官方/配置解析链；其他直接解析或质量阶梯 provider 使用原实现；自下载 provider 使用生产 DownloadToFileAsync，并监测 scratch 字节上限。解析器报告取生产 SourceDownloadInfo.ResolverId 的安全稳定标识，缺省使用 provider:official，自下载来源可为 provider:production-file-downloader。咪咕始终保留 httpStatus=null 与 not_exposed_by_production_migu_curl_downloader，不将 curl 隐藏状态伪造为 HTTP 200。

独立健康文件固定为 `candidate-health.json`，合同见 `candidate-health.schema.json`：schemaVersion=1、probeKind=source-download-candidate-health、generatedAtUtc、manifestHash、manifestSha256、targetHash、configurationHash、runtimeArtifactHash；rounds 必须恰好为 round=1/2。**每一轮都必须包含全部所选 taskId+candidate provider+track ID**，每项含实际 resolverId、status=accepted、identityAccepted/resolutionAccepted/downloadAccepted/durationAccepted/qualityAccepted=true、decodeIntegrity=passed、完整文件 sha256 与正 downloadedBytes。文件还保存 samplesHash/candidateSelectionsHash/dispositionHash、runtime、时间及逐样本 expectedUpdatedAtUtc/expectedIdentityHash；恢复消费者必须核对选择文件与当前安全快照，不能只取两轮中任意成功交集。无需旧 GD/PRIOR503 样本成功，且新模式不会产出旧 health.json。

任一所选身份、解析、下载、时长、音质或完整解码失败，未核验实际运行版本/环境，文件/源码/运行产物绑定变化，音频清理失败，整次运行或 attestation 超过 900 秒，均不生成候选健康文件。消费者仍须以使用时刻核验 generatedAtUtc 及两轮/attestation 的 900 秒有效期和相同目标/配置/版本；schema 只能验证形状。传输沿用每文件 64 MiB、总计 512 MiB、16 次传输、64 次受控 HttpClient 请求及最多并发 2 的边界；生产自下载内部子进程重试/音质阶梯不能逐次计数，报告保留该限制。临时音频只用于探测并删除，实际发现、媒体健康、同 ID 重试以及新增发布可播放数须由主代理分别核验。
