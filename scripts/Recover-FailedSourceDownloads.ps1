#Requires -Version 5.1
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)] [string] $ManifestPath,
    [Parameter(Mandatory = $true)] [string] $BaseUri,
    [string[]] $TaskIds,
    [ValidateRange(1, 10)] [int] $BatchSize = 5,
    [string] $StatePath,
    [string] $Token = $env:SHINEMUSIC_RECOVERY_TOKEN,
    [ValidateRange(10, 86400)] [int] $BudgetSeconds = 1800,
    [ValidateRange(10, 86400)] [int] $TaskTimeoutSeconds = 900,
    [ValidateRange(1, 60)] [int] $PollSeconds = 5,
    [ValidateRange(1, 120)] [int] $RequestTimeoutSeconds = 30,
    [ValidateRange(1, 10000)] [int] $MaxRequests = 500,
    [switch] $Execute,
    [Alias('ObserveOnly')] [switch] $Observe,
    [Alias('ResumeAfterHealthCheck')] [switch] $Resume,
    [Alias('HealthReportPath')] [string] $HealthPath,
    [Alias('ExpectedConfigurationHash')] [string] $EffectiveConfigHash,
    [string] $ExpectedRuntimeArtifactHash,
    [string] $ResumeReason,
    [string] $SubmissionAuditPath,
    [string] $CandidateHealthPath,
    [string] $ParentCheckpointPath,
    [string] $ParentManifestPath
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$taskClock = [Diagnostics.Stopwatch]::StartNew()
$taskRequests = 0
$taskLock = $null
$taskState = $null
$taskStateValidated = $false
$taskResumeCommitted = $false
$taskObserveArchived = $false
$taskCheckpointBytes = $null
$taskHealth = $null
$taskSubmissionAudit = $null
$taskHealthMaxAgeSeconds = 900
$taskCandidateMode = $PSBoundParameters.ContainsKey('CandidateHealthPath') -or
    $PSBoundParameters.ContainsKey('ParentCheckpointPath') -or $PSBoundParameters.ContainsKey('ParentManifestPath')
$taskCandidateHealth = $null
$taskCandidates = @{}
$taskParentLock = $null
$taskParentFile = $null
$taskParentManifestFile = $null
$taskCandidateHealthFile = $null
$taskManifestFile = $null
$taskExit = 1
$taskReason = 'validation_failed'
$taskUtf8 = New-Object System.Text.UTF8Encoding($false)
$taskBreakerReasons = @('rate_limited_stop', 'service_unavailable_stop', 'queued_retry_failure_stop',
    'repeated_failure_stop', 'http_429', 'http_503')

function Get-UtcStamp {
    param($Value, [switch] $AllowUnspecified)
    if ($Value -is [DateTime]) {
        if ($Value.Kind -eq [DateTimeKind]::Unspecified) {
            if (-not $AllowUnspecified) { throw 'invalid_utc_time' }
            $Value = [DateTime]::SpecifyKind($Value, [DateTimeKind]::Utc)
        }
        return $Value.ToUniversalTime().ToString('o')
    }
    $text = [string]$Value
    # DTO *AtUtc fields may be serialized from an Unspecified database DateTime.
    # Only those API fields may omit the zone; manifest timestamps must explicitly be UTC.
    if ($AllowUnspecified -and $text -match '^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d{1,7})?$') { $text += 'Z' }
    if ($text -notmatch '(Z|[+]00:00)$') { throw 'invalid_utc_time' }
    $parsed = [DateTimeOffset]::MinValue
    if (-not [DateTimeOffset]::TryParse($text, [Globalization.CultureInfo]::InvariantCulture,
            [Globalization.DateTimeStyles]::None, [ref]$parsed)) { throw 'invalid_utc_time' }
    return $parsed.UtcDateTime.ToString('o')
}

function Get-BytesHash {
    param([byte[]] $Bytes)
    $hash = [Security.Cryptography.SHA256]::Create()
    try { return ([BitConverter]::ToString($hash.ComputeHash($Bytes))).Replace('-', '').ToLowerInvariant() }
    finally { $hash.Dispose() }
}

function Get-Hash {
    param([string] $Value)
    return Get-BytesHash $taskUtf8.GetBytes($Value)
}

function Read-EvidenceJson {
    param([string] $Path)
    try {
        $bytes = [IO.File]::ReadAllBytes([IO.Path]::GetFullPath($Path))
        $document = $taskUtf8.GetString($bytes).TrimStart([char]0xfeff) | ConvertFrom-Json
        return [pscustomobject]@{ document = $document; sha256 = Get-BytesHash $bytes }
    }
    catch { throw 'invalid_evidence_file' }
}

function Assert-FreshEvidenceTime {
    param($Value, [switch] $AllowExpired)
    try { $stamp = [DateTimeOffset]::Parse((Get-UtcStamp $Value)) }
    catch { throw 'invalid_health_evidence' }
    $age = ([DateTimeOffset]::UtcNow - $stamp).TotalSeconds
    if (($age -gt $taskHealthMaxAgeSeconds -and -not $AllowExpired) -or $age -lt -30) { throw 'expired_health_evidence' }
    return $stamp
}

function Assert-ResumeHealth {
    if ([string]::IsNullOrWhiteSpace($HealthPath)) { throw 'missing_health_evidence' }
    if ($EffectiveConfigHash -cnotmatch '^[a-f0-9]{64}$' -or
        (-not [string]::IsNullOrEmpty($ExpectedRuntimeArtifactHash) -and $ExpectedRuntimeArtifactHash -cnotmatch '^[a-f0-9]{64}$') -or
        $ResumeReason -cnotmatch '^[a-z][a-z0-9_]{0,79}$' -or
        (Get-SafeCode $ResumeReason) -eq 'redacted') { throw 'invalid_resume_binding' }
    $script:taskHealth = Read-EvidenceJson $HealthPath
    $health = $taskHealth.document
    foreach ($name in @('targetHash', 'manifestHash', 'configurationHash')) {
        if ($health.$name -isnot [string] -or $health.$name -cnotmatch '^[a-f0-9]{64}$') { throw 'health_binding_mismatch' }
    }
    if ($health.schemaVersion -ne 1 -or $health.probeKind -cne 'source-download-recovery-health' -or
        $health.targetHash -cne $targetHash -or $health.manifestHash -cne $manifestHash -or
        $health.configurationHash -cne $EffectiveConfigHash -or
        ($null -ne $health.PSObject.Properties['manifestSha256'] -and $health.manifestSha256 -cne $manifestSha256)) {
        throw 'health_binding_mismatch'
    }
    if (($null -ne $health.PSObject.Properties['runtimeArtifactHash'] -and
            ($health.runtimeArtifactHash -isnot [string] -or $health.runtimeArtifactHash -cnotmatch '^[a-f0-9]{64}$')) -or
        (-not [string]::IsNullOrEmpty($ExpectedRuntimeArtifactHash) -and $health.runtimeArtifactHash -cne $ExpectedRuntimeArtifactHash)) {
        throw 'health_runtime_mismatch'
    }
    $generated = Assert-FreshEvidenceTime $health.generatedAtUtc
    if ($health.rounds -isnot [Array] -or @($health.rounds).Count -lt 2) { throw 'invalid_health_evidence' }
    $common = $null
    $previousEnd = $null
    $roundIndex = 0
    foreach ($round in $health.rounds) {
        $roundIndex++
        if ((Get-DiagnosticInteger $round.round 1 1000) -ne $roundIndex -or $round.samples -isnot [Array] -or
            ($null -ne $round.PSObject.Properties['configurationHash'] -and $round.configurationHash -cne $EffectiveConfigHash)) {
            throw 'invalid_health_evidence'
        }
        $start = Assert-FreshEvidenceTime $round.startedAtUtc
        $end = Assert-FreshEvidenceTime $round.completedAtUtc
        if ($end -lt $start -or $end -gt $generated -or ($null -ne $previousEnd -and $start -lt $previousEnd)) {
            throw 'invalid_health_evidence'
        }
        $roundIds = @{}
        foreach ($sample in $round.samples) {
            $id = [string]$sample.taskId
            if (-not $taskAllow.ContainsKey($id) -or $taskCategories[$id] -cne 'resolver_503' -or
                $roundIds.ContainsKey($id) -or $sample.provider -isnot [string] -or (Get-SafeProvider $sample.provider) -ceq 'unknown' -or
                $sample.status -isnot [string] -or $sample.status -cne 'accepted' -or
                $sample.decodeIntegrity -isnot [string] -or $sample.decodeIntegrity -cne 'passed' -or
                $sample.sha256 -isnot [string] -or $sample.sha256 -cnotmatch '^[a-f0-9]{64}$' -or
                ($sample.downloadedBytes -isnot [int] -and $sample.downloadedBytes -isnot [long]) -or
                $sample.downloadedBytes -le 0) { throw 'invalid_health_samples' }
            foreach ($flag in @('prior503', 'identityAccepted', 'resolutionAccepted', 'downloadAccepted', 'durationAccepted', 'qualityAccepted')) {
                if ($sample.$flag -isnot [bool] -or -not $sample.$flag) { throw 'invalid_health_samples' }
            }
            $roundIds[$id] = $true
        }
        if ($roundIds.Count -lt 2) { throw 'invalid_health_samples' }
        if ($null -eq $common) { $common = @($roundIds.Keys) }
        else { $common = @($common | Where-Object { $roundIds.ContainsKey($_) }) }
        $previousEnd = $end
    }
    if (@($common).Count -lt 2) { throw 'invalid_health_samples' }
}

function Assert-SubmissionAudit {
    param([array] $Prepared)
    if ($Prepared.Count -eq 0) { return }
    if ([string]::IsNullOrWhiteSpace($SubmissionAuditPath)) { throw 'ambiguous_submission_manual_review' }
    $script:taskSubmissionAudit = Read-EvidenceJson $SubmissionAuditPath
    $audit = $taskSubmissionAudit.document
    if ($audit.schemaVersion -ne 1 -or $audit.targetHash -cne $targetHash -or
        $audit.manifestHash -cne $manifestHash -or $audit.manifestSha256 -cne $manifestSha256 -or
        $audit.checkpointSha256 -cne (Get-BytesHash $taskCheckpointBytes) -or
        $audit.reviewer -cnotmatch '^[a-z][a-z0-9_]{0,79}$' -or (Get-SafeCode $audit.reviewer) -eq 'redacted' -or
        $audit.records -isnot [Array] -or @($audit.records).Count -ne $Prepared.Count) { throw 'invalid_submission_audit' }
    $null = Assert-FreshEvidenceTime $audit.verifiedAtUtc
    $seen = @{}
    foreach ($entry in $audit.records) {
        $id = [string]$entry.taskId
        if ($seen.ContainsKey($id) -or $id -notin @($Prepared | ForEach-Object { $_.taskId }) -or
            $entry.outcome -cne 'submission_confirmed' -or
            $entry.adminAuditVerified -isnot [bool] -or -not $entry.adminAuditVerified -or
            $entry.outboxVerified -isnot [bool] -or -not $entry.outboxVerified -or
            $entry.adminAuditEvidenceSha256 -cnotmatch '^[a-f0-9]{64}$' -or
            $entry.outboxEvidenceSha256 -cnotmatch '^[a-f0-9]{64}$') { throw 'invalid_submission_audit' }
        $seen[$id] = $true
    }
}

function Add-StopHistory {
    param([string] $Reason)
    if ([string]::IsNullOrEmpty($Reason)) { return }
    if ($null -eq $taskState.PSObject.Properties['stopHistory']) {
        $taskState | Add-Member -NotePropertyName stopHistory -NotePropertyValue @()
    }
    $history = @($taskState.stopHistory)
    if ($history.Count -eq 0 -or $history[-1].reason -ne $Reason) {
        $taskState.stopHistory = $history + @([pscustomobject]@{
            reason = $Reason; observedAtUtc = [DateTime]::UtcNow.ToString('o')
        })
    }
}

function Set-CircuitEvidence {
    param([string] $Reason)
    Add-StopHistory $taskState.stopReason
    Add-StopHistory $Reason
    if (-not $taskState.circuitOpen) {
        $taskState.circuitOpen = $true
        $taskState.circuitReason = $Reason
    }
    $taskState.stopReason = $taskState.circuitReason
}

function Add-ObservationEvidence {
    param($Record, $Snapshot)
    if ($null -eq $Record.PSObject.Properties['observationHistory']) {
        $Record | Add-Member -NotePropertyName observationHistory -NotePropertyValue @($Record.latest)
    }
    if ($Record.latest.observedAtUtc -ne $Snapshot.observedAtUtc) {
        $Record.observationHistory = @($Record.observationHistory) + @($Snapshot)
    }
    $Record.latest = $Snapshot
}

function Test-AcknowledgedTerminal {
    param($Record)
    foreach ($audit in @($taskState.resumeAudit)) {
        if ($Record.taskId -in @($audit.acknowledgedTerminalTaskIds)) { return $true }
    }
    return $false
}

function Write-DurableNewFile {
    param([string] $Path, [byte[]] $Bytes)
    $stream = [IO.File]::Open($Path, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
    try { $stream.Write($Bytes, 0, $Bytes.Length); $stream.Flush($true) }
    finally { $stream.Dispose() }
}

function Archive-Checkpoint {
    param([string] $Kind)
    # Preserve original bytes, including a legacy BOM, before any observation/resume checkpoint write.
    if ((Get-BytesHash ([IO.File]::ReadAllBytes($StatePath))) -cne (Get-BytesHash $taskCheckpointBytes)) {
        throw 'state_binding_mismatch'
    }
    $archive = $StatePath + '.' + $Kind + '-' + [DateTime]::UtcNow.ToString('yyyyMMddTHHmmssfffffffZ') + '-' + [Guid]::NewGuid().ToString('N')
    $checkpointHash = Get-BytesHash $taskCheckpointBytes
    Write-DurableNewFile ($archive + '.json') $taskCheckpointBytes
    Write-DurableNewFile ($archive + '.sha256') ($taskUtf8.GetBytes($checkpointHash + "`n"))
    if ((Get-BytesHash ([IO.File]::ReadAllBytes($archive + '.json'))) -cne $checkpointHash) { throw 'checkpoint_archive_failed' }
    return [pscustomobject]@{ checkpointArchive = [IO.Path]::GetFileName($archive + '.json'); checkpointSha256 = $checkpointHash }
}

function Start-ObservationAudit {
    if ($taskObserveArchived) { return }
    $archive = Archive-Checkpoint 'observe'
    if ($null -eq $taskState.PSObject.Properties['observationAudit']) {
        $taskState | Add-Member -NotePropertyName observationAudit -NotePropertyValue @()
    }
    $taskState.observationAudit = @($taskState.observationAudit) + @([pscustomobject]@{
        observedAtUtc = [DateTime]::UtcNow.ToString('o')
        checkpointArchive = $archive.checkpointArchive; checkpointSha256 = $archive.checkpointSha256
        priorStopReason = $taskState.stopReason; priorCircuitReason = $taskState.circuitReason
    })
    $script:taskObserveArchived = $true
}

function Resume-RecoveryCircuit {
    param($Observations)
    $archive = Archive-Checkpoint 'resume'
    $prior = [pscustomobject]@{
        resumedAtUtc = [DateTime]::UtcNow.ToString('o'); reason = $ResumeReason
        checkpointArchive = $archive.checkpointArchive; checkpointSha256 = $archive.checkpointSha256
        priorStopReason = $taskState.stopReason; priorCircuitReason = $taskState.circuitReason
        priorLastFailure = $taskState.lastFailure; priorFailureStreak = $taskState.failureStreak
        healthSha256 = $taskHealth.sha256; healthGeneratedAtUtc = $taskHealth.document.generatedAtUtc
        targetHash = $targetHash; manifestHash = $manifestHash; manifestSha256 = $manifestSha256; configurationHash = $EffectiveConfigHash
        runtimeArtifactHash = $taskHealth.document.runtimeArtifactHash
        submissionAuditSha256 = $(if ($null -ne $taskSubmissionAudit) { $taskSubmissionAudit.sha256 } else { $null })
        acknowledgedTerminalTaskIds = @($taskState.records | ForEach-Object { $_.taskId })
    }
    Add-StopHistory $taskState.stopReason
    foreach ($record in $taskState.records) {
        if ($record.phase -eq 'terminal') { continue }
        Add-ObservationEvidence $record $Observations[$record.taskId]
        $record.phase = 'terminal'
        $record.finishedAtUtc = [DateTime]::UtcNow.ToString('o')
    }
    if ($null -eq $taskState.PSObject.Properties['resumeAudit']) {
        $taskState | Add-Member -NotePropertyName resumeAudit -NotePropertyValue @()
    }
    if ($null -eq $taskState.PSObject.Properties['manifestSha256']) {
        $taskState | Add-Member -NotePropertyName manifestSha256 -NotePropertyValue $manifestSha256
    }
    $taskState.resumeAudit = @($taskState.resumeAudit) + @($prior)
    $taskState.circuitOpen = $false
    $taskState.circuitReason = $null
    $taskState.lastFailure = $null
    $taskState.failureStreak = 0
    $taskState.stopReason = 'audited_resume'
    Save-State
    $script:taskResumeCommitted = $true
}

function Get-SafeCode {
    param($Value)
    if ([string]::IsNullOrEmpty([string]$Value)) { return $null }
    $text = [string]$Value
    if ($text -cnotmatch '^[a-z][a-z0-9_]{0,79}$' -or
        (-not [string]::IsNullOrEmpty($Token) -and $text.IndexOf($Token, [StringComparison]::Ordinal) -ge 0)) {
        return 'redacted'
    }
    return $text
}

function Get-SafeProvider {
    param($Value)
    if ([string]$Value -cin @('audius', 'jamendo', 'kuwo', 'kugou', 'migu', 'netease', 'qishui', 'qq', 'bilibili', 'qianqian', 'ytmusic')) {
        return [string]$Value
    }
    return 'unknown'
}

function Get-SafeResolverId {
    param($Value)
    if ($Value -isnot [string] -or $Value.Length -gt 128 -or
        $Value -cnotmatch '^[a-z][a-z0-9_.:-]{0,127}$' -or
        (-not [string]::IsNullOrEmpty($Token) -and $Value.Contains($Token))) { return $null }
    return $Value
}

function Get-CodeStopReason {
    param($Code, [int] $HttpStatus = 0)
    if ($HttpStatus -eq 429 -or $Code -match 'rate_limit|throttl|too_many|(^|_)429($|_)') { return 'rate_limited_stop' }
    if ($HttpStatus -eq 503 -or $Code -match 'service_unavailable|(^|_)503($|_)') { return 'service_unavailable_stop' }
    return $null
}

function Get-DiagnosticInteger {
    param($Value, [int] $Minimum, [int] $Maximum)
    # JSON numbers only: strings, booleans, fractions and out-of-range values become null.
    if (($Value -isnot [int] -and $Value -isnot [long]) -or $Value -lt $Minimum -or $Value -gt $Maximum) { return $null }
    return [int]$Value
}

function Get-SafeDiagnostics {
    param($Diagnostics)
    $events = @()
    $extraRate = $null
    $extraService = $null
    $count = 0
    foreach ($event in @($Diagnostics.resolution)) {
        if ($null -eq $event) { continue }
        $safe = [pscustomobject]@{
            stage = Get-SafeCode $event.stage
            code = Get-SafeCode $event.code
            httpStatus = Get-DiagnosticInteger $event.httpStatus 100 599
            candidateCount = Get-DiagnosticInteger $event.candidateCount 0 1000000
        }
        if ($null -ne $event.PSObject.Properties['resolverId']) {
            $safe | Add-Member -NotePropertyName resolverId -NotePropertyValue (Get-SafeResolverId $event.resolverId)
        }
        $count++
        if ($events.Count -lt 30) { $events += $safe; continue }
        # Keep at most 32 events; reserve two overflow slots so a late 429/503 cannot hide behind the cap.
        $reason = Get-CodeStopReason $safe.code $(if ($null -eq $safe.httpStatus) { 0 } else { $safe.httpStatus })
        if ($reason -eq 'rate_limited_stop' -and $null -eq $extraRate) { $extraRate = $safe }
        if ($reason -eq 'service_unavailable_stop' -and $null -eq $extraService) { $extraService = $safe }
    }
    if ($null -ne $extraRate) { $events += $extraRate }
    if ($null -ne $extraService) { $events += $extraService }
    return [pscustomobject]@{ resolution = @($events); resolutionTruncated = ($count -gt $events.Count) }
}

function Get-OutcomeStopReason {
    param($Snapshot)
    $serviceUnavailable = $false
    $codes = @($Snapshot.error)
    foreach ($attempt in @($Snapshot.attempts)) {
        $codes += @($attempt.error, $attempt.reasonCode)
        foreach ($event in @($attempt.diagnostics.resolution)) {
            if ($null -eq $event) { continue }
            $reason = Get-CodeStopReason $event.code $(if ($null -eq $event.httpStatus) { 0 } else { $event.httpStatus })
            if ($reason -eq 'rate_limited_stop') { return $reason }
            if ($reason -eq 'service_unavailable_stop') { $serviceUnavailable = $true }
        }
    }
    foreach ($code in $codes) {
        $reason = Get-CodeStopReason $code
        if ($reason -eq 'rate_limited_stop') { return $reason }
        if ($reason -eq 'service_unavailable_stop') { $serviceUnavailable = $true }
    }
    if ($serviceUnavailable) { return 'service_unavailable_stop' }
    return $null
}

function Stop-RecoveryCircuit {
    param([string] $Reason)
    Set-CircuitEvidence $Reason
    Save-State
    throw $Reason
}

function Get-RecoveryStopReason {
    param($Snapshot)
    $terminal = $Snapshot.status -in @('failed', 'completed')
    # /retry retains attempt history but clears the current error and retry counter.
    # That historical evidence cannot establish a fresh failure while the retry is active.
    if (-not $terminal -and ([string]::IsNullOrEmpty($Snapshot.error) -or $Snapshot.autoRetryCount -le 0)) { return $null }
    $reason = Get-OutcomeStopReason $Snapshot
    if ($null -ne $reason) { return $reason }
    if (-not $terminal) { return 'queued_retry_failure_stop' }
    return $null
}

function Assert-RecoveryOutcome {
    param($Snapshot)
    $reason = Get-RecoveryStopReason $Snapshot
    if ($null -ne $reason) { Stop-RecoveryCircuit $reason }
}

function Save-Observation {
    param($Record, $Snapshot)
    Add-ObservationEvidence $Record $Snapshot
    $reason = Get-RecoveryStopReason $Snapshot
    if ($null -ne $reason) { Set-CircuitEvidence $reason }
    Save-State # Persist new failure evidence and its breaker together, including active queued failures.
}

function Get-Snapshot {
    param($Dto, [string] $ExpectedId)
    $id = [Guid]::Empty
    if ($null -eq $Dto -or -not [Guid]::TryParse([string]$Dto.id, [ref]$id) -or $id.ToString() -ne $ExpectedId) {
        throw 'invalid_task_response'
    }
    if ([string]$Dto.status -cnotin @('failed', 'completed', 'queued', 'downloading', 'import_queued')) {
        throw 'unknown_task_status'
    }
    $importId = $null
    if (-not [string]::IsNullOrWhiteSpace([string]$Dto.importItemId)) {
        $importGuid = [Guid]::Empty
        if (-not [Guid]::TryParse([string]$Dto.importItemId, [ref]$importGuid)) { throw 'invalid_import_id' }
        $importId = $importGuid.ToString()
    }
    $attempts = @()
    foreach ($attempt in @($Dto.attemptErrors)) {
        if ($null -eq $attempt) { continue }
        $index = 0
        if (-not [int]::TryParse([string]$attempt.attemptIndex, [ref]$index) -or $index -lt -1) { throw 'invalid_attempt' }
        $attempts += [pscustomobject]@{
            provider = Get-SafeProvider $attempt.provider
            attemptIndex = $index
            error = Get-SafeCode $attempt.errorCode
            reasonCode = Get-SafeCode $attempt.reasonCode
            stage = Get-SafeCode $attempt.stage
            fallbackDiscoveryOutcome = Get-SafeCode $attempt.fallbackDiscoveryOutcome
            diagnostics = Get-SafeDiagnostics $attempt.diagnostics
        }
    }
    $retryCount = 0
    if (-not [int]::TryParse([string]$Dto.autoRetryCount, [ref]$retryCount) -or $retryCount -lt 0) { throw 'invalid_retry_count' }
    return [pscustomobject]@{
        taskId = $ExpectedId
        status = [string]$Dto.status
        provider = Get-SafeProvider $Dto.provider
        error = Get-SafeCode $Dto.errorCode
        attempts = $attempts
        autoRetryCount = $retryCount
        importItemId = $importId
        createdAtUtc = Get-UtcStamp $Dto.createdAtUtc -AllowUnspecified
        updatedAtUtc = Get-UtcStamp $Dto.updatedAtUtc -AllowUnspecified
        observedAtUtc = [DateTime]::UtcNow.ToString('o')
    }
}

function Save-State {
    $taskState.updatedAtUtc = [DateTime]::UtcNow.ToString('o')
    if ($taskCandidateMode -and $taskState.mode -ceq 'candidate') { Update-CandidateSummary }
    $json = $taskState | ConvertTo-Json -Depth 20
    $temp = $StatePath + '.tmp'
    $bytes = $taskUtf8.GetBytes($json)
    $stream = [IO.File]::Open($temp, [IO.FileMode]::Create, [IO.FileAccess]::Write, [IO.FileShare]::None)
    try { $stream.Write($bytes, 0, $bytes.Length); $stream.Flush($true) }
    finally { $stream.Dispose() }
    if ([IO.File]::Exists($StatePath)) { [IO.File]::Replace($temp, $StatePath, [NullString]::Value) }
    else { [IO.File]::Move($temp, $StatePath) }
}

function Invoke-TaskApi {
    param([string] $Id, [switch] $Retry, $CandidateBody, [switch] $ImportItem)
    if ($taskCandidateMode -and $Observe -and $Retry) { throw 'invalid_recovery_mode' }
    $remaining = [Math]::Floor($BudgetSeconds - $taskClock.Elapsed.TotalSeconds)
    if ($remaining -lt 1 -or $script:taskRequests -ge $MaxRequests) { throw 'budget_exhausted' }
    $script:taskRequests++
    $uri = $taskApiRoot + '/' + $Id
    $method = 'GET'
    if ($ImportItem) { $uri = $taskImportApiRoot + '/' + $Id }
    if ($Retry) { $uri += '/retry'; $method = 'POST' }
    try {
        # Never follow redirects with an administrator credential; never log response bodies/headers.
        $bodyArguments = @{}
        if ($null -ne $CandidateBody) {
            $bodyArguments = @{ ContentType = 'application/json; charset=utf-8';
                Body = $taskUtf8.GetBytes(($CandidateBody | ConvertTo-Json -Depth 5 -Compress)) }
        }
        $reply = Invoke-RestMethod -Uri $uri -Method $method -Headers @{ Authorization = 'Bearer ' + $Token } `
            -TimeoutSec ([int][Math]::Min($remaining, $RequestTimeoutSeconds)) -MaximumRedirection 0 `
            -ErrorAction Stop -Verbose:$false -Debug:$false @bodyArguments
        return $reply
    }
    catch {
        $status = 0
        try { if ($null -ne $_.Exception.Response) { $status = [int]$_.Exception.Response.StatusCode } } catch { }
        if ($status -ge 100 -and $status -le 599) { throw ('http_' + $status) }
        throw 'transport_unknown'
    }
}

function Assert-Observation {
    param($Snapshot, $Record)
    if ([DateTime]::Parse($Snapshot.updatedAtUtc).Ticks -lt [DateTime]::Parse($Record.latest.updatedAtUtc).Ticks) {
        throw 'external_drift'
    }
    if ($Record.phase -eq 'terminal' -and
        ($Snapshot.status -ne $Record.latest.status -or $Snapshot.updatedAtUtc -ne $Record.latest.updatedAtUtc)) {
        throw 'external_drift'
    }
    if ($Record.phase -eq 'pending' -and $Snapshot.updatedAtUtc -eq $Record.original.updatedAtUtc) {
        throw 'retry_not_observed'
    }
}

function Set-Terminal {
    param($Record, $Snapshot)
    Add-ObservationEvidence $Record $Snapshot
    $Record.phase = 'terminal'
    $Record.finishedAtUtc = [DateTime]::UtcNow.ToString('o')
    if ($Snapshot.status -eq 'failed') {
        # Conservative breaker: two consecutive identical failures of ANY class stop subsequent work.
        $code = $Snapshot.error
        if ([string]::IsNullOrEmpty($code)) { $code = 'unknown_failure' }
        if ($taskState.lastFailure -eq $code) { $taskState.failureStreak = [int]$taskState.failureStreak + 1 }
        else { $taskState.lastFailure = $code; $taskState.failureStreak = 1 }
    }
    else { $taskState.lastFailure = $null; $taskState.failureStreak = 0 }
    # Persist terminal evidence and its breaker in the same atomic checkpoint write.
    $reason = Get-OutcomeStopReason $Snapshot
    if ($null -eq $reason -and [int]$taskState.failureStreak -ge 2) { $reason = 'repeated_failure_stop' }
    if ($null -ne $reason) { Set-CircuitEvidence $reason }
    Save-State
}

function Update-CandidateSummary {
    # Prepared is an uncertain intent, never a confirmed submission or a new download failure.
    $confirmed = @($taskState.records | Where-Object { $_.phase -ne 'prepared' })
    $completed = @($confirmed | Where-Object { $_.latest.status -eq 'completed' })
    $observed = @($completed | Where-Object { $null -ne $_.importItem })
    $published = @($observed | Where-Object { $_.importItem.status -eq 'published' })
    $review = @($observed | Where-Object { $_.importItem.status -eq 'pending_review' })
    $importCompleted = @($observed | Where-Object { $_.importItem.status -in @('published', 'pending_review', 'ready_to_publish') })
    $importFailed = @($observed | Where-Object { $_.importItem.status -in @('rejected', 'identity_rejected', 'processing_failed') })
    $taskState.summary = [pscustomobject]@{
        selected = @($taskState.candidates).Count; submitted = $confirmed.Count
        submissionIntents = @($taskState.records).Count; prepared = @($taskState.records | Where-Object { $_.phase -eq 'prepared' }).Count
        downloadCompleted = $completed.Count; importCompleted = $importCompleted.Count
        importUnverified = $completed.Count - $observed.Count; importFailed = $importFailed.Count
        importProcessing = $observed.Count - $importCompleted.Count - $importFailed.Count
        published = $published.Count; pendingReview = $review.Count
        otherImportStatus = $observed.Count - $published.Count - $review.Count
        publishedImportItems = @($published | ForEach-Object { $_.importItem.importItemId } | Sort-Object -Unique).Count
        failed = @($confirmed | Where-Object { $_.latest.status -eq 'failed' }).Count
        pending = @($confirmed | Where-Object { $_.phase -eq 'pending' }).Count; skipped = @($taskState.skippedCandidates).Count
        playableVerified = 0
    }
}

function Assert-CandidateHealth {
    param([array] $SelectedIds, [switch] $AllowExpired)
    if ([string]::IsNullOrWhiteSpace($CandidateHealthPath)) { throw 'missing_candidate_health' }
    if ($EffectiveConfigHash -cnotmatch '^[a-f0-9]{64}$' -or
        $ExpectedRuntimeArtifactHash -cnotmatch '^[a-f0-9]{64}$') { throw 'invalid_candidate_binding' }
    $evidence = Read-EvidenceJson $CandidateHealthPath
    $health = $evidence.document
    if ((Get-DiagnosticInteger $health.schemaVersion 1 1) -ne 1 -or $health.probeKind -cne 'source-download-candidate-health') {
        throw 'candidate_health_binding_mismatch'
    }
    foreach ($name in @('targetHash', 'manifestHash', 'manifestSha256', 'configurationHash', 'runtimeArtifactHash')) {
        if ($health.$name -isnot [string] -or $health.$name -cnotmatch '^[a-f0-9]{64}$') {
            throw 'candidate_health_binding_mismatch'
        }
    }
    if ($health.targetHash -cne $targetHash -or $health.manifestHash -cne $manifestHash -or
        $health.manifestSha256 -cne $manifestSha256 -or $health.configurationHash -cne $EffectiveConfigHash) {
        throw 'candidate_health_binding_mismatch'
    }
    if ($health.runtimeArtifactHash -cne $ExpectedRuntimeArtifactHash) { throw 'health_runtime_mismatch' }
    $generated = Assert-FreshEvidenceTime $health.generatedAtUtc -AllowExpired:$AllowExpired
    if ($health.rounds -isnot [Array] -or @($health.rounds).Count -lt 2) { throw 'invalid_health_evidence' }
    $candidates = @{}
    $safeRounds = @()
    $previousEnd = $null
    $index = 0
    foreach ($round in $health.rounds) {
        $index++
        if ((Get-DiagnosticInteger $round.round 1 1000) -ne $index -or $round.samples -isnot [Array] -or
            ($null -ne $round.PSObject.Properties['configurationHash'] -and $round.configurationHash -cne $EffectiveConfigHash)) {
            throw 'invalid_health_evidence'
        }
        $start = Assert-FreshEvidenceTime $round.startedAtUtc -AllowExpired:$AllowExpired
        $end = Assert-FreshEvidenceTime $round.completedAtUtc -AllowExpired:$AllowExpired
        if ($end -lt $start -or $end -gt $generated -or ($null -ne $previousEnd -and $start -lt $previousEnd)) {
            throw 'invalid_health_evidence'
        }
        $seen = @{}
        $safeSamples = @()
        foreach ($sample in $round.samples) {
            $guid = [Guid]::Empty
            if ($sample.taskId -isnot [string] -or -not [Guid]::TryParse($sample.taskId, [ref]$guid)) { throw 'invalid_candidate_samples' }
            $id = $guid.ToString()
            $resolver = Get-SafeResolverId $sample.resolverId
            $provider = Get-SafeProvider $sample.provider
            if (-not $taskAllow.ContainsKey($id) -or $seen.ContainsKey($id) -or $provider -ceq 'unknown' -or
                [string]::IsNullOrEmpty($resolver) -or -not $resolver.StartsWith($provider + ':', [StringComparison]::Ordinal) -or
                $sample.providerTrackId -isnot [string] -or $sample.providerTrackId -cnotmatch '^[A-Za-z0-9_:-]{1,128}$' -or
                (-not [string]::IsNullOrEmpty($Token) -and $sample.providerTrackId.Contains($Token)) -or
                $sample.status -isnot [string] -or $sample.status -cne 'accepted' -or
                $sample.decodeIntegrity -isnot [string] -or $sample.decodeIntegrity -cne 'passed' -or
                $sample.sha256 -isnot [string] -or $sample.sha256 -cnotmatch '^[a-f0-9]{64}$' -or
                ($sample.downloadedBytes -isnot [int] -and $sample.downloadedBytes -isnot [long]) -or $sample.downloadedBytes -le 0) {
                throw 'invalid_candidate_samples'
            }
            foreach ($flag in @('identityAccepted', 'resolutionAccepted', 'downloadAccepted', 'durationAccepted', 'qualityAccepted')) {
                if ($sample.$flag -isnot [bool] -or -not $sample.$flag) { throw 'invalid_candidate_samples' }
            }
            $seen[$id] = $true
            if ($SelectedIds -notcontains $id) { continue }
            $candidate = [pscustomobject]@{
                taskId = $id; provider = $provider; providerTrackId = $sample.providerTrackId; resolverId = $resolver
            }
            if ($index -eq 1) { $candidates[$id] = $candidate }
            elseif (-not $candidates.ContainsKey($id) -or $candidates[$id].provider -cne $provider -or
                $candidates[$id].providerTrackId -cne $sample.providerTrackId -or $candidates[$id].resolverId -cne $resolver) {
                throw 'candidate_selection_mismatch'
            }
            $safeSamples += [pscustomobject]@{
                taskId = $id; provider = $provider; providerTrackId = $sample.providerTrackId; resolverId = $resolver
                status = 'accepted'; identityAccepted = $true; resolutionAccepted = $true; downloadAccepted = $true
                durationAccepted = $true; qualityAccepted = $true; decodeIntegrity = 'passed'
                sha256 = $sample.sha256; downloadedBytes = $sample.downloadedBytes
            }
        }
        foreach ($id in $SelectedIds) { if (-not $seen.ContainsKey($id)) { throw 'invalid_candidate_samples' } }
        $safeRounds += [pscustomobject]@{
            round = $index; startedAtUtc = Get-UtcStamp $round.startedAtUtc
            completedAtUtc = Get-UtcStamp $round.completedAtUtc; samples = @($safeSamples)
        }
        $previousEnd = $end
    }
    $script:taskCandidateHealth = [pscustomobject]@{
        sha256 = $evidence.sha256; generatedAtUtc = Get-UtcStamp $health.generatedAtUtc; rounds = @($safeRounds)
    }
    return $candidates
}

function Assert-CandidateEvidenceBinding {
    param([array] $SelectedIds)
    $freshCandidates = Assert-CandidateHealth $SelectedIds
    if ($taskCandidateHealth.sha256 -cne $taskState.healthSha256 -or
        (Get-CandidateHash $freshCandidates) -cne $taskState.candidateHash) { throw 'candidate_selection_mismatch' }
    if ((Get-BytesHash ([IO.File]::ReadAllBytes($ManifestPath))) -cne $manifestSha256) { throw 'state_binding_mismatch' }
}

function Get-CandidateHash {
    param($Candidates)
    return Get-Hash ((@($Candidates.Keys | Sort-Object | ForEach-Object {
        $item = $Candidates[$_]
        $item.taskId + '|' + $item.provider + '|' + $item.providerTrackId + '|' + $item.resolverId
    })) -join "`n")
}

function Assert-CandidatePaths {
    # Reject aliases/reparse points and all collisions with checkpoint sidecars before acquiring any lock.
    $inputs = @($ManifestPath, $CandidateHealthPath, $ParentManifestPath, $ParentCheckpointPath)
    $paths = @($inputs) + @($StatePath, ($StatePath + '.tmp'), ($StatePath + '.lock'),
        ($ParentCheckpointPath + '.lock'), ($ParentCheckpointPath + '.tmp'))
    $seen = @{}
    foreach ($path in $paths) {
        $full = [IO.Path]::GetFullPath($path)
        if ($seen.ContainsKey($full)) { throw 'state_path_collision' }
        $seen[$full] = $true
        $cursor = $full
        while (-not [string]::IsNullOrEmpty($cursor)) {
            if ((Test-Path -LiteralPath $cursor) -and
                ((Get-Item -LiteralPath $cursor -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
                throw 'candidate_path_alias'
            }
            $cursor = [IO.Path]::GetDirectoryName($cursor)
        }
    }
}

function Write-CandidateArchive {
    param([string] $Kind, [byte[]] $Bytes)
    $path = $StatePath + '.' + $Kind + '-' + [DateTime]::UtcNow.ToString('yyyyMMddTHHmmssfffffffZ') + '-' + [Guid]::NewGuid().ToString('N')
    $digest = Get-BytesHash $Bytes
    Write-DurableNewFile ($path + '.json') $Bytes
    Write-DurableNewFile ($path + '.sha256') ($taskUtf8.GetBytes($digest + "`n"))
    if ((Get-BytesHash ([IO.File]::ReadAllBytes($path + '.json'))) -cne $digest) { throw 'checkpoint_archive_failed' }
    return [IO.Path]::GetFileName($path + '.json')
}

function Assert-CandidateArchive {
    param($Name, [string] $Digest)
    if ($Name -isnot [string] -or [string]::IsNullOrEmpty($Name) -or [IO.Path]::GetFileName($Name) -cne $Name) {
        throw 'state_binding_mismatch'
    }
    $archive = [IO.Path]::Combine([IO.Path]::GetDirectoryName($StatePath), $Name)
    if ((Get-BytesHash ([IO.File]::ReadAllBytes($archive))) -cne $Digest -or
        [IO.File]::ReadAllText([IO.Path]::ChangeExtension($archive, '.sha256')).Trim() -cne $Digest) {
        throw 'state_binding_mismatch'
    }
}

function Get-CandidateSnapshot {
    param($Dto, [string] $Id, $Candidate)
    $snapshot = Get-Snapshot $Dto $Id
    if ($null -ne $Candidate -and ($Dto.provider -cne $Candidate.provider -or
        $Dto.providerTrackId -cne $Candidate.providerTrackId)) { throw 'candidate_response_mismatch' }
    if ($null -ne $Candidate) {
        $snapshot | Add-Member -NotePropertyName providerTrackId -NotePropertyValue $Candidate.providerTrackId
    }
    return $snapshot
}

function Get-CandidateLaneFailure {
    param($Record, $Snapshot)
    $terminal = $Snapshot.status -in @('failed', 'completed')
    if (-not $terminal -and ([string]::IsNullOrEmpty($Snapshot.error) -or $Snapshot.autoRetryCount -le 0)) { return $null }
    $failures = @{}
    foreach ($attempt in @($Snapshot.attempts)) {
        if ($attempt.diagnostics.resolutionTruncated) { throw 'unscoped_task_failure' }
        foreach ($event in @($attempt.diagnostics.resolution)) {
            if ($null -eq $event) { continue }
            $eventReason = Get-CodeStopReason $event.code $(if ($null -eq $event.httpStatus) { 0 } else { $event.httpStatus })
            if ($null -eq $eventReason -and $event.httpStatus -ge 400) { $eventReason = 'upstream_failure_stop' }
            if ($null -eq $eventReason) { continue }
            # The event names the failed upstream lane, which can differ from the ultimately successful resolver.
            $resolver = Get-SafeResolverId $event.resolverId
            $provider = Get-SafeProvider $attempt.provider
            if ($provider -ceq 'unknown' -or [string]::IsNullOrEmpty($resolver) -or
                -not $resolver.StartsWith($provider + ':', [StringComparison]::Ordinal)) { throw 'unscoped_task_failure' }
            $lane = $provider + '|' + $resolver
            if (-not $failures.ContainsKey($lane) -or $eventReason -eq 'rate_limited_stop') {
                $failures[$lane] = [pscustomobject]@{ lane = $lane; provider = $provider; resolverId = $resolver; reason = $eventReason }
            }
        }
    }
    $selectedLane = $Record.candidate.provider + '|' + $Record.candidate.resolverId
    if ($failures.Count -gt 0 -and ($Snapshot.status -eq 'completed' -or $failures.ContainsKey($selectedLane))) {
        return @($failures.Values)
    }
    if ($Snapshot.status -eq 'failed' -or (-not $terminal -and -not [string]::IsNullOrEmpty($Snapshot.error))) {
        throw 'unscoped_task_failure'
    }
    if ($null -ne (Get-OutcomeStopReason $Snapshot)) { throw 'unscoped_task_failure' }
    return $null
}

function Save-CandidateObservation {
    param($Record, $Snapshot)
    Add-ObservationEvidence $Record $Snapshot
    if ($Record.phase -ne 'terminal' -and $Snapshot.status -in @('failed', 'completed')) {
        $Record.phase = 'terminal'; $Record.finishedAtUtc = [DateTime]::UtcNow.ToString('o')
    }
    # Save the observed status even if a missing/unsafe resolver makes its failure global.
    try { $failures = @(Get-CandidateLaneFailure $Record $Snapshot) }
    catch { Save-State; throw }
    foreach ($failure in $failures) {
        if ($null -eq $failure) { continue }
        if (@($taskState.laneStops | Where-Object { $_.lane -ceq $failure.lane }).Count -eq 0) {
            $taskState.laneStops = @($taskState.laneStops) + @([pscustomobject]@{
                lane = $failure.lane; provider = $failure.provider; resolverId = $failure.resolverId
                taskId = $Record.taskId; reason = $failure.reason; observedAtUtc = [DateTime]::UtcNow.ToString('o')
            })
        }
    }
    Save-State # Observation, terminal status and lane latch are one atomic write.
}

function Update-CandidateImport {
    param($Record)
    if ($Record.latest.status -cne 'completed') { return }
    if ([string]::IsNullOrEmpty($Record.latest.importItemId)) { throw 'missing_completed_import' }
    $dto = Invoke-TaskApi $Record.latest.importItemId -ImportItem
    $guid = [Guid]::Empty
    if (-not [Guid]::TryParse([string]$dto.id, [ref]$guid) -or $guid.ToString() -cne $Record.latest.importItemId -or
        $dto.status -isnot [string] -or $dto.status -cnotin @('uploaded', 'validating', 'parsing_metadata',
            'transcoding', 'pending_review', 'ready_to_publish', 'published', 'rejected', 'identity_rejected', 'processing_failed')) {
        throw 'invalid_import_response'
    }
    $item = [pscustomobject]@{ importItemId = $guid.ToString(); status = $dto.status; observedAtUtc = [DateTime]::UtcNow.ToString('o') }
    if ($null -eq $Record.PSObject.Properties['importHistory']) {
        $Record | Add-Member -NotePropertyName importHistory -NotePropertyValue @()
    }
    if ($null -ne $Record.importItem) { $Record.importHistory = @($Record.importHistory) + @($Record.importItem) }
    $Record.importItem = $item
    Save-State
    if ($item.status -in @('rejected', 'identity_rejected', 'processing_failed')) { throw 'import_failed_stop' }
}

function Invoke-CandidateRecovery {
    param([array] $SelectedIds)
    $script:ParentCheckpointPath = [IO.Path]::GetFullPath($ParentCheckpointPath)
    $script:ParentManifestPath = [IO.Path]::GetFullPath($ParentManifestPath)
    $script:CandidateHealthPath = [IO.Path]::GetFullPath($CandidateHealthPath)
    Assert-CandidatePaths
    $script:taskCandidates = Assert-CandidateHealth $SelectedIds -AllowExpired:$Observe
    $candidateHash = Get-CandidateHash $taskCandidates
    # The parent lock serializes all child checkpoints against legacy Observe/Resume and other batches.
    try {
        $script:taskParentLock = [IO.File]::Open($ParentCheckpointPath + '.lock', [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
        $script:taskLock = [IO.File]::Open($StatePath + '.lock', [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
    }
    catch { throw 'state_lock_unavailable' }
    if ($Observe -and -not [IO.File]::Exists($StatePath)) { throw 'observation_requires_checkpoint' }
    # Deny writes/deletes to original evidence for the lifetime of this invocation.
    $script:taskParentFile = [IO.File]::Open($ParentCheckpointPath, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    $script:taskParentManifestFile = [IO.File]::Open($ParentManifestPath, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    $script:taskManifestFile = [IO.File]::Open($ManifestPath, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    $script:taskCandidateHealthFile = [IO.File]::Open($CandidateHealthPath, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    if ((Get-BytesHash ([IO.File]::ReadAllBytes($CandidateHealthPath))) -cne $taskCandidateHealth.sha256 -or
        (Get-BytesHash ([IO.File]::ReadAllBytes($ManifestPath))) -cne $manifestSha256) { throw 'state_binding_mismatch' }
    $parentBytes = [IO.File]::ReadAllBytes($ParentCheckpointPath)
    $parentManifestBytes = [IO.File]::ReadAllBytes($ParentManifestPath)
    $parentDigest = Get-BytesHash $parentBytes
    $parentManifestDigest = Get-BytesHash $parentManifestBytes
    $parent = $taskUtf8.GetString($parentBytes).TrimStart([char]0xfeff) | ConvertFrom-Json
    $parentManifest = $taskUtf8.GetString($parentManifestBytes).TrimStart([char]0xfeff) | ConvertFrom-Json
    if ($parent.schemaVersion -ne 1 -or $parent.targetHash -cne $targetHash -or
        $parent.records -isnot [Array] -or $parentManifest.tasks -isnot [Array]) { throw 'parent_binding_mismatch' }
    $parentAllow = @{}
    foreach ($entry in $parentManifest.tasks) {
        $guid = [Guid]::Empty
        if (-not [Guid]::TryParse([string]$entry.id, [ref]$guid) -or $guid -eq [Guid]::Empty -or
            $parentAllow.ContainsKey($guid.ToString())) { throw 'parent_binding_mismatch' }
        $parentAllow[$guid.ToString()] = Get-UtcStamp $entry.updatedAtUtc
    }
    $parentHash = Get-Hash ((@($parentAllow.Keys | Sort-Object | ForEach-Object { $_ + '|' + $parentAllow[$_] })) -join "`n")
    if ($parent.manifestHash -cne $parentHash -or $parentAllow.Count -ne $taskAllow.Count -or
        ($null -ne $parent.PSObject.Properties['manifestSha256'] -and $parent.manifestSha256 -cne $parentManifestDigest)) {
        throw 'parent_binding_mismatch'
    }
    foreach ($id in $taskAllow.Keys) { if (-not $parentAllow.ContainsKey($id)) { throw 'parent_binding_mismatch' } }
    $parentRecords = @{}
    foreach ($record in $parent.records) {
        $id = [string]$record.taskId
        if (-not $parentAllow.ContainsKey($id) -or $parentRecords.ContainsKey($id) -or
            $record.manifestUpdatedAtUtc -cne $parentAllow[$id] -or $record.phase -notin @('prepared', 'pending', 'terminal')) {
            throw 'parent_binding_mismatch'
        }
        # This includes unrelated old work. Reconcile it using the existing legacy checks first.
        if ($record.phase -eq 'prepared') { throw 'ambiguous_submission_manual_review' }
        if ($record.phase -eq 'pending') { throw 'parent_pending_unresolved' }
        if ($record.latest.status -notin @('failed', 'completed')) { throw 'parent_binding_mismatch' }
        $parentRecords[$id] = $record
    }
    $existing = [IO.File]::Exists($StatePath)
    if ($existing) {
        $script:taskCheckpointBytes = [IO.File]::ReadAllBytes($StatePath)
        $script:taskState = $taskUtf8.GetString($taskCheckpointBytes).TrimStart([char]0xfeff) | ConvertFrom-Json
        if ($taskState.schemaVersion -ne 2 -or $taskState.mode -cne 'candidate' -or
            $taskState.targetHash -cne $targetHash -or $taskState.manifestHash -cne $manifestHash -or
            $taskState.manifestSha256 -cne $manifestSha256 -or $taskState.candidateHash -cne $candidateHash -or
            $taskState.parent.checkpointSha256 -cne $parentDigest -or $taskState.parent.manifestSha256 -cne $parentManifestDigest -or
            $taskState.parent.manifestHash -cne $parentHash -or $taskState.healthSha256 -cne $taskCandidateHealth.sha256 -or
            $taskState.configurationHash -cne $EffectiveConfigHash -or $taskState.runtimeArtifactHash -cne $ExpectedRuntimeArtifactHash -or
            $taskState.records -isnot [Array] -or $taskState.laneStops -isnot [Array] -or
            $taskState.skippedCandidates -isnot [Array] -or $taskState.circuitOpen -isnot [bool]) { throw 'state_binding_mismatch' }
        $storedCandidates = @{}
        foreach ($candidate in $taskState.candidates) {
            if ($storedCandidates.ContainsKey([string]$candidate.taskId)) { throw 'invalid_state_record' }
            $storedCandidates[[string]$candidate.taskId] = $candidate
        }
        if ((Get-CandidateHash $storedCandidates) -cne $candidateHash) { throw 'state_binding_mismatch' }
        Assert-CandidateArchive $taskState.parent.checkpointArchive $parentDigest
        Assert-CandidateArchive $taskState.parent.manifestArchive $parentManifestDigest
        if ($taskState.circuitOpen -and -not $Observe) { throw 'circuit_open_manual_review' }
        $seen = @{}
        foreach ($record in $taskState.records) {
            $id = [string]$record.taskId
            if (-not $taskCandidates.ContainsKey($id) -or $seen.ContainsKey($id) -or
                $record.manifestUpdatedAtUtc -cne $taskAllow[$id] -or $record.phase -notin @('prepared', 'pending', 'terminal') -or
                $record.candidate.provider -cne $taskCandidates[$id].provider -or
                $record.candidate.providerTrackId -cne $taskCandidates[$id].providerTrackId -or
                $record.candidate.resolverId -cne $taskCandidates[$id].resolverId) { throw 'invalid_state_record' }
            $parentRecordHash = if ($parentRecords.ContainsKey($id)) { Get-Hash ($parentRecords[$id] | ConvertTo-Json -Depth 20 -Compress) } else { $null }
            if ($record.parentCheckpointSha256 -cne $parentDigest -or $record.parentRecordSha256 -cne $parentRecordHash -or
                $record.candidate.taskId -cne $id -or $record.original.taskId -cne $id -or $record.original.status -cne 'failed' -or
                $record.original.updatedAtUtc -cne $taskAllow[$id] -or $record.latest.taskId -cne $id -or
                ($record.phase -eq 'terminal' -and $record.latest.status -notin @('failed', 'completed'))) { throw 'invalid_state_record' }
            $seen[$id] = $true
            if ($record.phase -eq 'prepared') { throw 'ambiguous_submission_manual_review' }
        }
        foreach ($stop in $taskState.laneStops) {
            $resolver = Get-SafeResolverId $stop.resolverId
            $provider = Get-SafeProvider $stop.provider
            if (-not $taskCandidates.ContainsKey([string]$stop.taskId) -or $provider -ceq 'unknown' -or
                [string]::IsNullOrEmpty($resolver) -or -not $resolver.StartsWith($provider + ':', [StringComparison]::Ordinal) -or
                $stop.lane -cne ($provider + '|' + $resolver) -or
                $stop.reason -notin @('rate_limited_stop', 'service_unavailable_stop', 'upstream_failure_stop')) {
                throw 'invalid_state_record'
            }
        }
        $skippedSeen = @{}
        foreach ($skip in $taskState.skippedCandidates) {
            $id = [string]$skip.taskId
            if (-not $taskCandidates.ContainsKey($id) -or $skippedSeen.ContainsKey($id) -or $skip.reason -cne 'lane_open' -or
                $skip.provider -cne $taskCandidates[$id].provider -or $skip.providerTrackId -cne $taskCandidates[$id].providerTrackId -or
                $skip.resolverId -cne $taskCandidates[$id].resolverId -or
                @($taskState.laneStops | Where-Object { $_.lane -ceq ($skip.provider + '|' + $skip.resolverId) }).Count -eq 0) {
                throw 'invalid_state_record'
            }
            $skippedSeen[$id] = $true
        }
    }
    if ($existing) { $script:taskStateValidated = $true }
    if ($Observe) {
        # All original selection/bindings remain mandatory; unsubmitted selections never receive a GET or intent.
        foreach ($record in $taskState.records) {
            $id = [string]$record.taskId
            $snapshot = Get-CandidateSnapshot (Invoke-TaskApi $id) $id $taskCandidates[$id]
            Assert-Observation $snapshot $record
            Start-ObservationAudit # Preserve this candidate checkpoint's exact bytes before its first change.
            Save-CandidateObservation $record $snapshot
            Update-CandidateImport $record
        }
        Update-CandidateSummary
        $summary = $taskState.summary
        $result = if ($summary.pending -gt 0 -or $summary.importProcessing -gt 0 -or $summary.importUnverified -gt 0) { 1 }
            elseif ($summary.failed -gt 0 -or $summary.importFailed -gt 0) { 2 } else { 0 }
        Write-Host ('CANDIDATE OBSERVE: no POST; circuitOpen={0}; recorded={1}; pending={2}; published={3}; pending_review={4}.' -f
            $taskState.circuitOpen, $summary.submitted, $summary.pending, $summary.published, $summary.pendingReview)
        return $result
    }
    # Recheck parent terminals even outside this selection; a refreshed manifest may update their stamps only
    # when the selected ID already has its own durable candidate submission in this child checkpoint.
    foreach ($id in $parentRecords.Keys) {
        $child = @($taskState.records | Where-Object { $_.taskId -eq $id }) | Select-Object -First 1
        if ($existing -and $null -ne $child) { continue }
        $snapshot = Get-Snapshot (Invoke-TaskApi $id) $id
        Assert-Observation $snapshot $parentRecords[$id]
    }
    $observations = @{}
    foreach ($id in $SelectedIds) {
        $record = @($taskState.records | Where-Object { $_.taskId -eq $id }) | Select-Object -First 1
        $expectedCandidate = if ($null -ne $record) { $taskCandidates[$id] } else { $null }
        $snapshot = Get-CandidateSnapshot (Invoke-TaskApi $id) $id $expectedCandidate
        if ($null -eq $record) {
            if ($snapshot.status -cne 'failed' -or $snapshot.updatedAtUtc -cne $taskAllow[$id]) { throw 'external_drift' }
        }
        else { Assert-Observation $snapshot $record }
        $observations[$id] = $snapshot
    }
    if (-not $existing) {
        # Archive both immutable parents BEFORE the new checkpoint or any POST. No parent write is permitted.
        $parentArchive = Write-CandidateArchive 'parent' $parentBytes
        $manifestArchive = Write-CandidateArchive 'parent-manifest' $parentManifestBytes
        $references = @($parent.records | ForEach-Object {
            [pscustomobject]@{ taskId = $_.taskId; phase = $_.phase; latestUpdatedAtUtc = $_.latest.updatedAtUtc
                recordSha256 = Get-Hash ($_ | ConvertTo-Json -Depth 20 -Compress) }
        })
        $script:taskState = [pscustomobject]@{
            schemaVersion = 2; mode = 'candidate'; roundId = [Guid]::NewGuid().ToString()
            manifestHash = $manifestHash; manifestSha256 = $manifestSha256; targetHash = $targetHash
            candidateHash = $candidateHash; candidates = @($SelectedIds | ForEach-Object { $taskCandidates[$_] })
            configurationHash = $EffectiveConfigHash; runtimeArtifactHash = $ExpectedRuntimeArtifactHash
            healthSha256 = $taskCandidateHealth.sha256; healthGeneratedAtUtc = $taskCandidateHealth.generatedAtUtc
            healthRounds = @($taskCandidateHealth.rounds)
            parent = [pscustomobject]@{ checkpointSha256 = $parentDigest; manifestSha256 = $parentManifestDigest
                manifestHash = $parentHash; checkpointArchive = $parentArchive; manifestArchive = $manifestArchive
                priorStopReason = Get-SafeCode $parent.stopReason; priorCircuitReason = Get-SafeCode $parent.circuitReason
                records = @($references) }
            createdAtUtc = [DateTime]::UtcNow.ToString('o'); updatedAtUtc = [DateTime]::UtcNow.ToString('o')
            stopReason = $null; stopHistory = @(); circuitOpen = $false; circuitReason = $null
            laneStops = @(); skippedCandidates = @(); records = @(); summary = $null
        }
    }
    $script:taskStateValidated = $true
    Save-State
    # Resolve previously submitted records first, independently of the requested selection order.
    $recordedIds = @($taskState.records | ForEach-Object { $_.taskId })
    $orderedIds = @($SelectedIds | Where-Object { $recordedIds -contains $_ }) +
        @($SelectedIds | Where-Object { $recordedIds -notcontains $_ })
    foreach ($id in $orderedIds) {
        $candidate = $taskCandidates[$id]
        $lane = $candidate.provider + '|' + $candidate.resolverId
        $record = @($taskState.records | Where-Object { $_.taskId -eq $id }) | Select-Object -First 1
        if ($null -eq $record) {
            if (@($taskState.laneStops | Where-Object { $_.lane -ceq $lane }).Count -gt 0) {
                if (@($taskState.skippedCandidates | Where-Object { $_.taskId -eq $id }).Count -eq 0) {
                    $taskState.skippedCandidates = @($taskState.skippedCandidates) + @([pscustomobject]@{
                        taskId = $id; provider = $candidate.provider; providerTrackId = $candidate.providerTrackId
                        resolverId = $candidate.resolverId; reason = 'lane_open'; observedAtUtc = [DateTime]::UtcNow.ToString('o')
                    })
                    Save-State
                }
                continue
            }
            $snapshot = Get-CandidateSnapshot (Invoke-TaskApi $id) $id $null
            if ($snapshot.status -cne 'failed' -or $snapshot.updatedAtUtc -cne $taskAllow[$id]) { throw 'external_drift' }
            Assert-CandidateEvidenceBinding $SelectedIds
            $record = [pscustomobject]@{
                taskId = $id; manifestUpdatedAtUtc = $taskAllow[$id]; candidate = $candidate; phase = 'prepared'
                parentCheckpointSha256 = $parentDigest
                parentRecordSha256 = $(if ($parentRecords.ContainsKey($id)) { Get-Hash ($parentRecords[$id] | ConvertTo-Json -Depth 20 -Compress) } else { $null })
                original = $snapshot; latest = $snapshot; submittedAtUtc = [DateTime]::UtcNow.ToString('o')
                finishedAtUtc = $null; importItem = $null
            }
            $taskState.records = @($taskState.records) + @($record)
            Save-State # Durable intent BEFORE the only candidate POST for this task in this checkpoint.
            $body = [pscustomobject]@{ expectedUpdatedAtUtc = $snapshot.updatedAtUtc
                candidate = [pscustomobject]@{ provider = $candidate.provider; providerTrackId = $candidate.providerTrackId } }
            Assert-CandidateEvidenceBinding $SelectedIds # GET and durable intent writes must not consume the evidence freshness window.
            $reply = Get-CandidateSnapshot (Invoke-TaskApi $id -Retry -CandidateBody $body) $id $candidate
            if ([DateTime]::Parse($reply.updatedAtUtc).Ticks -le [DateTime]::Parse($snapshot.updatedAtUtc).Ticks) { throw 'retry_not_observed' }
            $record.phase = 'pending'
            Save-CandidateObservation $record $reply
        }
        else { Save-CandidateObservation $record $observations[$id] }
        $wait = [Diagnostics.Stopwatch]::StartNew()
        while ($record.phase -ne 'terminal') {
            if (@($taskState.laneStops | Where-Object { $_.lane -ceq $lane }).Count -gt 0) { break }
            $remaining = [Math]::Min(($BudgetSeconds - $taskClock.Elapsed.TotalSeconds), ($TaskTimeoutSeconds - $wait.Elapsed.TotalSeconds))
            if ($remaining -le 0 -or $taskRequests -ge $MaxRequests) { throw 'budget_exhausted' }
            Start-Sleep -Milliseconds ([int][Math]::Min($PollSeconds * 1000, [Math]::Max(1, $remaining * 1000)))
            if ($wait.Elapsed.TotalSeconds -ge $TaskTimeoutSeconds) { throw 'budget_exhausted' }
            $snapshot = Get-CandidateSnapshot (Invoke-TaskApi $id) $id $candidate
            Assert-Observation $snapshot $record
            Save-CandidateObservation $record $snapshot
        }
        Update-CandidateImport $record
        Write-Host ('Candidate task={0} status={1} provider={2} resolver={3}' -f $id, $record.latest.status, $candidate.provider, $candidate.resolverId)
    }
    Update-CandidateSummary
    $summary = $taskState.summary
    Add-StopHistory $taskState.stopReason
    $result = if ($summary.pending -gt 0 -or $summary.importProcessing -gt 0 -or $summary.importUnverified -gt 0) { 1 }
        elseif ($summary.failed -gt 0 -or $summary.importFailed -gt 0 -or $summary.skipped -gt 0) { 2 } else { 0 }
    $taskState.stopReason = if ($result -eq 0) { 'candidate_batch_completed' } else { 'candidate_batch_incomplete' }
    Save-State
    Write-Host ('CANDIDATE: submitted={0}; completed={1}; published={2}; pending_review={3}; pending={4}; skipped={5}; playable_verified=0.' -f
        $summary.submitted, $summary.downloadCompleted, $summary.published, $summary.pendingReview, $summary.pending, $summary.skipped)
    return $result
}

try {
    if ($taskCandidateMode) {
        if ([bool]$Execute -eq [bool]$Observe -or $Resume -or $HealthPath -or $ResumeReason -or $SubmissionAuditPath) {
            throw 'invalid_recovery_mode'
        }
        if ([string]::IsNullOrWhiteSpace($CandidateHealthPath)) { throw 'missing_candidate_health' }
        if ([string]::IsNullOrWhiteSpace($ParentCheckpointPath) -or [string]::IsNullOrWhiteSpace($ParentManifestPath) -or
            [string]::IsNullOrWhiteSpace($StatePath) -or -not $PSBoundParameters.ContainsKey('TaskIds')) { throw 'missing_candidate_parent_or_selection' }
    }
    elseif (($Observe -and ($Execute -or $Resume)) -or ($Resume -and -not $Execute) -or
        (-not $Resume -and ($HealthPath -or $EffectiveConfigHash -or $ExpectedRuntimeArtifactHash -or $ResumeReason -or $SubmissionAuditPath))) {
        throw 'invalid_recovery_mode'
    }
    $parsedUri = $null
    if (-not [Uri]::TryCreate($BaseUri, [UriKind]::Absolute, [ref]$parsedUri)) { throw 'invalid_base_uri' }
    if (-not [string]::IsNullOrEmpty($parsedUri.UserInfo) -or -not [string]::IsNullOrEmpty($parsedUri.Query) -or
        -not [string]::IsNullOrEmpty($parsedUri.Fragment) -or $parsedUri.AbsolutePath -ne '/' -or
        ($parsedUri.Scheme -ne 'https' -and -not ($parsedUri.Scheme -eq 'http' -and
            $parsedUri.DnsSafeHost -in @('localhost', '127.0.0.1', '::1')))) { throw 'invalid_base_uri' }
    if ([string]::IsNullOrWhiteSpace($Token) -or $Token -match '[\r\n]') { throw 'missing_or_invalid_token' }
    $taskApiRoot = $parsedUri.GetLeftPart([UriPartial]::Authority) + '/api/v1/admin/source-downloads/tasks'
    $taskImportApiRoot = $parsedUri.GetLeftPart([UriPartial]::Authority) + '/api/v1/admin/library/import-items'
    $targetHash = Get-Hash $taskApiRoot
    $ManifestPath = [IO.Path]::GetFullPath($ManifestPath)
    $manifestBytes = [IO.File]::ReadAllBytes($ManifestPath)
    $manifestSha256 = Get-BytesHash $manifestBytes
    $manifest = $taskUtf8.GetString($manifestBytes).TrimStart([char]0xfeff) | ConvertFrom-Json
    if ($null -eq $manifest.tasks -or $manifest.tasks -isnot [Array] -or @($manifest.tasks).Count -eq 0) {
        throw 'invalid_manifest'
    }
    $taskAllow = @{}
    $taskCategories = @{}
    $taskOrder = @()
    foreach ($entry in $manifest.tasks) {
        $guid = [Guid]::Empty
        if (-not [Guid]::TryParse([string]$entry.id, [ref]$guid) -or $guid -eq [Guid]::Empty) { throw 'invalid_manifest_id' }
        $id = $guid.ToString()
        if ($taskAllow.ContainsKey($id)) { throw 'duplicate_manifest_id' }
        $taskAllow[$id] = Get-UtcStamp $entry.updatedAtUtc
        $taskCategories[$id] = [string]$entry.category
        $taskOrder += $id
    }
    $canonical = @($taskAllow.Keys | Sort-Object | ForEach-Object { $_ + '|' + $taskAllow[$_] }) -join "`n"
    $manifestHash = Get-Hash $canonical
    $selected = @()
    if ($PSBoundParameters.ContainsKey('TaskIds')) {
        if (@($TaskIds).Count -eq 0) { throw 'empty_selection' }
        foreach ($value in $TaskIds) {
            $guid = [Guid]::Empty
            if (-not [Guid]::TryParse($value, [ref]$guid)) { throw 'invalid_selection' }
            $id = $guid.ToString()
            if (-not $taskAllow.ContainsKey($id) -or $selected -contains $id) { throw 'selection_not_unique_or_allowed' }
            $selected += $id
        }
    }
    else { $selected = @($taskOrder | Select-Object -First $BatchSize) }
    if ($selected.Count -gt $BatchSize) { throw 'selection_exceeds_batch_size' }
    if ([string]::IsNullOrWhiteSpace($StatePath)) { $StatePath = $ManifestPath + '.recovery-state.json' }
    $StatePath = [IO.Path]::GetFullPath($StatePath)
    if ($taskCandidateMode) { exit (Invoke-CandidateRecovery $selected) }
    if ($StatePath -eq $ManifestPath -or $StatePath + '.lock' -eq $ManifestPath -or $StatePath + '.tmp' -eq $ManifestPath) {
        throw 'state_path_collision'
    }
    # Keep this file on local NTFS. A persistent empty lock file is harmless; the open handle owns the lock.
    try { $taskLock = [IO.File]::Open($StatePath + '.lock', [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None) }
    catch { throw 'state_lock_unavailable' }
    if ([IO.File]::Exists($StatePath)) {
        $taskCheckpointBytes = [IO.File]::ReadAllBytes($StatePath)
        $taskState = $taskUtf8.GetString($taskCheckpointBytes).TrimStart([char]0xfeff) | ConvertFrom-Json
        if ($taskState.schemaVersion -ne 1 -or $taskState.manifestHash -ne $manifestHash -or
            $taskState.targetHash -ne $targetHash -or $taskState.records -isnot [Array] -or
            ($null -ne $taskState.PSObject.Properties['manifestSha256'] -and $taskState.manifestSha256 -cne $manifestSha256)) {
            throw 'state_binding_mismatch'
        }
        $seen = @{}
        foreach ($record in $taskState.records) {
            if (-not $taskAllow.ContainsKey([string]$record.taskId) -or $seen.ContainsKey([string]$record.taskId) -or
                $record.manifestUpdatedAtUtc -ne $taskAllow[[string]$record.taskId] -or
                $record.phase -notin @('prepared', 'pending', 'terminal')) { throw 'invalid_state_record' }
            $seen[[string]$record.taskId] = $true
            if ($record.phase -ne 'terminal' -and $selected -notcontains $record.taskId) { throw 'unresolved_task_outside_selection' }
        }
    }
    else {
        if ($Resume -or $Observe) { throw 'observation_requires_checkpoint' }
        $taskState = [pscustomobject]@{
            schemaVersion = 1; manifestHash = $manifestHash; targetHash = $targetHash; manifestSha256 = $manifestSha256
            createdAtUtc = [DateTime]::UtcNow.ToString('o'); updatedAtUtc = [DateTime]::UtcNow.ToString('o')
            lastFailure = $null; failureStreak = 0; stopReason = $null
            circuitOpen = $false; circuitReason = $null; records = @()
        }
    }
    # Schema 1 checkpoints remain readable. Latch legacy stop reasons without rewriting a dry-run checkpoint.
    $legacyCircuit = [int]$taskState.failureStreak -ge 2 -or $taskState.stopReason -in $taskBreakerReasons
    if ($null -eq $taskState.PSObject.Properties['circuitOpen']) {
        $taskState | Add-Member -NotePropertyName circuitOpen -NotePropertyValue $false
    }
    if ($null -eq $taskState.PSObject.Properties['circuitReason']) {
        $taskState | Add-Member -NotePropertyName circuitReason -NotePropertyValue $null
    }
    if ($taskState.circuitOpen -isnot [bool]) { throw 'invalid_state_record' }
    if (-not $taskState.circuitOpen -and $legacyCircuit) {
        $taskState.circuitOpen = $true
        $taskState.circuitReason = if ($taskState.stopReason -in $taskBreakerReasons) { $taskState.stopReason } else { 'repeated_failure_stop' }
    }
    if ($taskState.circuitOpen -and $taskState.circuitReason -notin $taskBreakerReasons) { throw 'invalid_state_record' }
    $taskStateValidated = $true
    if ($Execute -and -not $Resume -and $taskState.circuitOpen) { throw 'circuit_open_manual_review' }
    if ($Resume) {
        $prepared = @($taskState.records | Where-Object { $_.phase -eq 'prepared' })
        if (-not $taskState.circuitOpen -and $prepared.Count -eq 0) { throw 'resume_not_required' }
        Assert-ResumeHealth
        Assert-SubmissionAudit $prepared
    }
    # Resume also rechecks terminal records outside this selection before acknowledging their old evidence.
    $preflightIds = @($selected)
    if ($Resume) {
        $preflightIds += @($taskState.records | Where-Object { $preflightIds -notcontains $_.taskId } | ForEach-Object { $_.taskId })
    }
    $observations = @{}
    foreach ($id in $preflightIds) {
        $snapshot = Get-Snapshot (Invoke-TaskApi $id) $id
        $record = @($taskState.records | Where-Object { $_.taskId -eq $id }) | Select-Object -First 1
        if ($null -eq $record) {
            if ($snapshot.status -ne 'failed' -or $snapshot.updatedAtUtc -ne $taskAllow[$id]) { throw 'external_drift' }
        }
        elseif ($record.phase -eq 'prepared') {
            if (-not $Resume) { throw 'ambiguous_submission_manual_review' }
            if ($snapshot.updatedAtUtc -eq $record.original.updatedAtUtc) { throw 'retry_not_observed' }
            Assert-Observation $snapshot $record
        }
        else { Assert-Observation $snapshot $record }
        if ($Resume -and $null -ne $record -and $record.phase -ne 'terminal' -and $snapshot.status -notin @('failed', 'completed')) {
            throw 'resume_pending_observation_required'
        }
        if ($Observe -and $null -ne $record -and $record.phase -eq 'pending') {
            Start-ObservationAudit
            if ($snapshot.status -in @('failed', 'completed')) { Set-Terminal $record $snapshot }
            else { Save-Observation $record $snapshot }
        }
        elseif ($Execute -and -not $Resume -and $null -ne $record -and
            -not ($record.phase -eq 'terminal' -and (Test-AcknowledgedTerminal $record)) -and
            $null -ne (Get-RecoveryStopReason $snapshot)) {
            if ($record.phase -eq 'pending' -and $snapshot.status -in @('failed', 'completed')) { Set-Terminal $record $snapshot }
            elseif ($record.phase -eq 'pending') { Save-Observation $record $snapshot }
            Assert-RecoveryOutcome $snapshot
        }
        $observations[$id] = $snapshot
        Write-Host ('Preflight task={0} status={1}' -f $id, $snapshot.status)
    }
    if ($Observe) {
        $unresolved = @($taskState.records | Where-Object { $selected -contains $_.taskId -and $_.phase -ne 'terminal' })
        $failed = @($taskState.records | Where-Object { $selected -contains $_.taskId -and $_.latest.status -eq 'failed' })
        $taskExit = if ($unresolved.Count -gt 0) { 1 } elseif ($failed.Count -gt 0) { 2 } else { 0 }
        Write-Host ('OBSERVE: no POST; circuitOpen={0}; unresolved={1}.' -f $taskState.circuitOpen, $unresolved.Count)
    }
    elseif (-not $Execute) {
        Write-Host ('DRY-RUN: {0} selected; no POST or checkpoint change.' -f $selected.Count)
        $taskExit = 0
    }
    else {
        if ($Resume) {
            # GET preflight may consume the freshness budget: validate again immediately before archival.
            Assert-ResumeHealth
            Assert-SubmissionAudit $prepared
            Resume-RecoveryCircuit $observations
        }
        # Resolve every previously submitted task before any new work, regardless of caller selection order.
        $pendingIds = @($taskState.records | Where-Object { $_.phase -eq 'pending' } | ForEach-Object { $_.taskId })
        $selected = @($selected | Where-Object { $pendingIds -contains $_ }) +
            @($selected | Where-Object { $pendingIds -notcontains $_ })
        if ([int]$taskState.failureStreak -ge 2) { Stop-RecoveryCircuit 'repeated_failure_stop' }
        Add-StopHistory $taskState.stopReason
        $taskState.stopReason = $null
        foreach ($id in $selected) {
            $record = @($taskState.records | Where-Object { $_.taskId -eq $id }) | Select-Object -First 1
            if ($null -ne $record -and $record.phase -eq 'terminal') {
                if (-not (Test-AcknowledgedTerminal $record)) { Assert-RecoveryOutcome $observations[$id] }
                Write-Host ('Skip terminal task={0} status={1}' -f $id, $record.latest.status)
                continue
            }
            if ($null -eq $record) {
                # Recheck immediately before POST: the controller also does its own transaction/lease CAS.
                $snapshot = Get-Snapshot (Invoke-TaskApi $id) $id
                if ($snapshot.status -ne 'failed' -or $snapshot.updatedAtUtc -ne $taskAllow[$id]) { throw 'external_drift' }
                $record = [pscustomobject]@{
                    taskId = $id; manifestUpdatedAtUtc = $taskAllow[$id]; phase = 'prepared'
                    original = $snapshot; latest = $snapshot
                    submittedAtUtc = [DateTime]::UtcNow.ToString('o'); finishedAtUtc = $null
                }
                $taskState.records = @($taskState.records) + @($record)
                Save-State # Durable intent BEFORE POST: a crash/timeout can never cause an automatic re-POST.
                $reply = Get-Snapshot (Invoke-TaskApi $id -Retry) $id
                if ($reply.updatedAtUtc -eq $record.original.updatedAtUtc) { throw 'retry_not_observed' }
                $record.phase = 'pending'
                Save-Observation $record $reply
            }
            else {
                Save-Observation $record $observations[$id]
            }
            $taskWait = [Diagnostics.Stopwatch]::StartNew()
            while ($record.latest.status -notin @('failed', 'completed')) {
                Assert-RecoveryOutcome $record.latest
                $remaining = [Math]::Min(($BudgetSeconds - $taskClock.Elapsed.TotalSeconds),
                    ($TaskTimeoutSeconds - $taskWait.Elapsed.TotalSeconds))
                if ($remaining -le 0 -or $taskRequests -ge $MaxRequests) { throw 'budget_exhausted' }
                Start-Sleep -Milliseconds ([int][Math]::Min($PollSeconds * 1000, [Math]::Max(1, $remaining * 1000)))
                if ($taskWait.Elapsed.TotalSeconds -ge $TaskTimeoutSeconds) { throw 'budget_exhausted' }
                $snapshot = Get-Snapshot (Invoke-TaskApi $id) $id
                Assert-Observation $snapshot $record
                Save-Observation $record $snapshot # queued/import_queued remain pending.
            }
            Set-Terminal $record $record.latest
            Write-Host ('Terminal task={0} status={1} provider={2} error={3}' -f $id, $record.latest.status,
                $record.latest.provider, $record.latest.error)
            Assert-RecoveryOutcome $record.latest
            if ([int]$taskState.failureStreak -ge 2) { Stop-RecoveryCircuit 'repeated_failure_stop' }
        }
        $failures = @($taskState.records | Where-Object { $selected -contains $_.taskId -and $_.latest.status -eq 'failed' })
        $taskExit = if ($failures.Count -gt 0) { 2 } else { 0 }
        Add-StopHistory $taskState.stopReason
        $taskState.stopReason = if ($taskExit -eq 0) { 'batch_completed' } else { 'batch_contains_failed' }
        Save-State
    }
}
catch {
    # Use only our fixed reason codes. Never render exception objects, payloads, URLs or headers.
    $known = @('invalid_utc_time', 'invalid_task_response', 'unknown_task_status', 'invalid_import_id',
        'invalid_attempt', 'invalid_retry_count', 'budget_exhausted', 'external_drift', 'retry_not_observed',
        'invalid_base_uri', 'missing_or_invalid_token', 'invalid_manifest', 'invalid_manifest_id',
        'duplicate_manifest_id', 'empty_selection', 'invalid_selection', 'selection_not_unique_or_allowed',
        'selection_exceeds_batch_size', 'state_path_collision', 'state_lock_unavailable', 'state_binding_mismatch',
        'invalid_state_record', 'unresolved_task_outside_selection', 'ambiguous_submission_manual_review',
        'circuit_open_manual_review', 'rate_limited_stop', 'service_unavailable_stop', 'queued_retry_failure_stop',
        'repeated_failure_stop', 'transport_unknown', 'invalid_recovery_mode', 'observation_requires_checkpoint',
        'missing_health_evidence', 'invalid_resume_binding', 'invalid_evidence_file', 'invalid_health_evidence',
        'expired_health_evidence', 'health_binding_mismatch', 'health_runtime_mismatch', 'invalid_health_samples',
        'invalid_submission_audit', 'resume_not_required', 'resume_pending_observation_required', 'checkpoint_archive_failed')
    $known += @('missing_candidate_health', 'invalid_candidate_binding', 'candidate_health_binding_mismatch',
        'invalid_candidate_samples', 'candidate_selection_mismatch', 'candidate_response_mismatch', 'candidate_path_alias',
        'parent_binding_mismatch', 'parent_pending_unresolved', 'missing_candidate_parent_or_selection',
        'unscoped_task_failure', 'missing_completed_import', 'invalid_import_response', 'import_failed_stop')
    if ($_.Exception.Message -in $known -or $_.Exception.Message -match '^http_[1-5][0-9]{2}$') {
        $taskReason = $_.Exception.Message
    }
    else {
        # Unexpected failures expose only CLR type and source line, never a message or payload.
        Write-Host ('STOP detail_type={0}; detail_line={1}.' -f $_.Exception.GetType().Name, $_.InvocationInfo.ScriptLineNumber)
    }
    if (($Execute -or ($Observe -and $taskObserveArchived)) -and (-not $Resume -or $taskResumeCommitted) -and $taskStateValidated -and $null -ne $taskLock) {
        Add-StopHistory $taskState.stopReason
        if ($taskCandidateMode) {
            # Any API/conflict/transport/identity error stops ALL lanes. Only a bounded observation timeout can resume.
            if ($Observe) {
                Add-StopHistory $taskReason
                if (-not $taskState.circuitOpen -and $taskReason -ne 'budget_exhausted') {
                    $taskState.circuitOpen = $true; $taskState.circuitReason = $taskReason
                }
                # Observation adds evidence without replacing the checkpoint's original stop/circuit reasons.
            }
            else {
                $hasPrepared = @($taskState.records | Where-Object { $_.phase -eq 'prepared' }).Count -gt 0
                if ($taskReason -ne 'budget_exhausted' -or $hasPrepared) {
                    Add-StopHistory $taskReason
                    $taskState.circuitOpen = $true; $taskState.circuitReason = $taskReason
                }
                $taskState.stopReason = $taskReason
            }
        }
        else {
            if ($taskReason -in $taskBreakerReasons) { Set-CircuitEvidence $taskReason }
            if (-not $taskState.circuitOpen) { $taskState.stopReason = $taskReason }
        }
        try { Save-State } catch { Write-Host 'Checkpoint write failed; preserve the existing state and .tmp evidence.' }
    }
    Write-Host ('STOP reason={0}; no further tasks submitted. Review the existing checkpoint.' -f $taskReason)
    $taskExit = 1
}
finally {
    if ($null -ne $taskLock) { $taskLock.Dispose() }
    if ($null -ne $taskCandidateHealthFile) { $taskCandidateHealthFile.Dispose() }
    if ($null -ne $taskManifestFile) { $taskManifestFile.Dispose() }
    if ($null -ne $taskParentManifestFile) { $taskParentManifestFile.Dispose() }
    if ($null -ne $taskParentFile) { $taskParentFile.Dispose() }
    if ($null -ne $taskParentLock) { $taskParentLock.Dispose() }
    $Token = $null
}
exit $taskExit
