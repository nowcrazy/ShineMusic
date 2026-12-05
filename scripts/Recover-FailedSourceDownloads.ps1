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
    [switch] $Execute
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$taskClock = [Diagnostics.Stopwatch]::StartNew()
$taskRequests = 0
$taskLock = $null
$taskState = $null
$taskStateValidated = $false
$taskExit = 1
$taskReason = 'validation_failed'
$taskUtf8 = New-Object System.Text.UTF8Encoding($false)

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

function Get-Hash {
    param([string] $Value)
    $hash = [Security.Cryptography.SHA256]::Create()
    try { return ([BitConverter]::ToString($hash.ComputeHash($taskUtf8.GetBytes($Value)))).Replace('-', '').ToLowerInvariant() }
    finally { $hash.Dispose() }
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
    param([string] $Id, [switch] $Retry)
    $remaining = [Math]::Floor($BudgetSeconds - $taskClock.Elapsed.TotalSeconds)
    if ($remaining -lt 1 -or $script:taskRequests -ge $MaxRequests) { throw 'budget_exhausted' }
    $script:taskRequests++
    $uri = $taskApiRoot + '/' + $Id
    $method = 'GET'
    if ($Retry) { $uri += '/retry'; $method = 'POST' }
    try {
        # Never follow redirects with an administrator credential; never log response bodies/headers.
        $reply = Invoke-RestMethod -Uri $uri -Method $method -Headers @{ Authorization = 'Bearer ' + $Token } `
            -TimeoutSec ([int][Math]::Min($remaining, $RequestTimeoutSeconds)) -MaximumRedirection 0 `
            -ErrorAction Stop -Verbose:$false -Debug:$false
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
    $Record.latest = $Snapshot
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
    Save-State
}

try {
    $parsedUri = $null
    if (-not [Uri]::TryCreate($BaseUri, [UriKind]::Absolute, [ref]$parsedUri)) { throw 'invalid_base_uri' }
    if (-not [string]::IsNullOrEmpty($parsedUri.UserInfo) -or -not [string]::IsNullOrEmpty($parsedUri.Query) -or
        -not [string]::IsNullOrEmpty($parsedUri.Fragment) -or $parsedUri.AbsolutePath -ne '/' -or
        ($parsedUri.Scheme -ne 'https' -and -not ($parsedUri.Scheme -eq 'http' -and
            $parsedUri.DnsSafeHost -in @('localhost', '127.0.0.1', '::1')))) { throw 'invalid_base_uri' }
    if ([string]::IsNullOrWhiteSpace($Token) -or $Token -match '[\r\n]') { throw 'missing_or_invalid_token' }
    $taskApiRoot = $parsedUri.GetLeftPart([UriPartial]::Authority) + '/api/v1/admin/source-downloads/tasks'
    $targetHash = Get-Hash $taskApiRoot
    $ManifestPath = [IO.Path]::GetFullPath($ManifestPath)
    $manifest = Get-Content -LiteralPath $ManifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
    if ($null -eq $manifest.tasks -or $manifest.tasks -isnot [Array] -or @($manifest.tasks).Count -eq 0) {
        throw 'invalid_manifest'
    }
    $taskAllow = @{}
    $taskOrder = @()
    foreach ($entry in $manifest.tasks) {
        $guid = [Guid]::Empty
        if (-not [Guid]::TryParse([string]$entry.id, [ref]$guid) -or $guid -eq [Guid]::Empty) { throw 'invalid_manifest_id' }
        $id = $guid.ToString()
        if ($taskAllow.ContainsKey($id)) { throw 'duplicate_manifest_id' }
        $taskAllow[$id] = Get-UtcStamp $entry.updatedAtUtc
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
    if ($StatePath -eq $ManifestPath -or $StatePath + '.lock' -eq $ManifestPath -or $StatePath + '.tmp' -eq $ManifestPath) {
        throw 'state_path_collision'
    }
    # Keep this file on local NTFS. A persistent empty lock file is harmless; the open handle owns the lock.
    try { $taskLock = [IO.File]::Open($StatePath + '.lock', [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None) }
    catch { throw 'state_lock_unavailable' }
    if ([IO.File]::Exists($StatePath)) {
        $taskState = Get-Content -LiteralPath $StatePath -Raw -Encoding UTF8 | ConvertFrom-Json
        if ($taskState.schemaVersion -ne 1 -or $taskState.manifestHash -ne $manifestHash -or
            $taskState.targetHash -ne $targetHash -or $taskState.records -isnot [Array]) { throw 'state_binding_mismatch' }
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
        $taskState = [pscustomobject]@{
            schemaVersion = 1; manifestHash = $manifestHash; targetHash = $targetHash
            createdAtUtc = [DateTime]::UtcNow.ToString('o'); updatedAtUtc = [DateTime]::UtcNow.ToString('o')
            lastFailure = $null; failureStreak = 0; stopReason = $null; records = @()
        }
    }
    $taskStateValidated = $true
    # All selected tasks pass preflight before the first write to the business API.
    $observations = @{}
    foreach ($id in $selected) {
        $snapshot = Get-Snapshot (Invoke-TaskApi $id) $id
        $record = @($taskState.records | Where-Object { $_.taskId -eq $id }) | Select-Object -First 1
        if ($null -eq $record) {
            if ($snapshot.status -ne 'failed' -or $snapshot.updatedAtUtc -ne $taskAllow[$id]) { throw 'external_drift' }
        }
        elseif ($record.phase -eq 'prepared') { throw 'ambiguous_submission_manual_review' }
        else { Assert-Observation $snapshot $record }
        $observations[$id] = $snapshot
        Write-Host ('Preflight task={0} status={1}' -f $id, $snapshot.status)
    }
    if (-not $Execute) {
        Write-Host ('DRY-RUN: {0} selected; no POST or checkpoint change.' -f $selected.Count)
        $taskExit = 0
    }
    else {
        # Resolve every previously submitted task before any new work, regardless of caller selection order.
        $pendingIds = @($taskState.records | Where-Object { $_.phase -eq 'pending' } | ForEach-Object { $_.taskId })
        $selected = @($selected | Where-Object { $pendingIds -contains $_ }) +
            @($selected | Where-Object { $pendingIds -notcontains $_ })
        if ([int]$taskState.failureStreak -ge 2) { throw 'circuit_open_manual_review' }
        $taskState.stopReason = $null
        foreach ($id in $selected) {
            $record = @($taskState.records | Where-Object { $_.taskId -eq $id }) | Select-Object -First 1
            if ($null -ne $record -and $record.phase -eq 'terminal') {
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
                $record.latest = $reply
                Save-State
            }
            else {
                $record.latest = $observations[$id]
                Save-State
            }
            $taskWait = [Diagnostics.Stopwatch]::StartNew()
            while ($record.latest.status -notin @('failed', 'completed')) {
                $remaining = [Math]::Min(($BudgetSeconds - $taskClock.Elapsed.TotalSeconds),
                    ($TaskTimeoutSeconds - $taskWait.Elapsed.TotalSeconds))
                if ($remaining -le 0 -or $taskRequests -ge $MaxRequests) { throw 'budget_exhausted' }
                Start-Sleep -Milliseconds ([int][Math]::Min($PollSeconds * 1000, [Math]::Max(1, $remaining * 1000)))
                if ($taskWait.Elapsed.TotalSeconds -ge $TaskTimeoutSeconds) { throw 'budget_exhausted' }
                $snapshot = Get-Snapshot (Invoke-TaskApi $id) $id
                Assert-Observation $snapshot $record
                $record.latest = $snapshot
                Save-State # Observation only: queued/import_queued never advance the terminal checkpoint.
            }
            Set-Terminal $record $record.latest
            Write-Host ('Terminal task={0} status={1} provider={2} error={3}' -f $id, $record.latest.status,
                $record.latest.provider, $record.latest.error)
            $rateLimited = @($record.latest.attempts | Where-Object { $_.error -match 'rate_limit|throttl|too_many' }).Count -gt 0
            if ($record.latest.error -match 'rate_limit|throttl|too_many' -or $rateLimited) { throw 'rate_limited_stop' }
            if ([int]$taskState.failureStreak -ge 2) { throw 'repeated_failure_stop' }
        }
        $failures = @($taskState.records | Where-Object { $selected -contains $_.taskId -and $_.latest.status -eq 'failed' })
        $taskExit = if ($failures.Count -gt 0) { 2 } else { 0 }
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
        'circuit_open_manual_review', 'rate_limited_stop', 'repeated_failure_stop', 'transport_unknown')
    if ($_.Exception.Message -in $known -or $_.Exception.Message -match '^http_[1-5][0-9]{2}$') {
        $taskReason = $_.Exception.Message
    }
    if ($Execute -and $taskStateValidated -and $null -ne $taskLock) {
        $taskState.stopReason = $taskReason
        try { Save-State } catch { Write-Host 'Checkpoint write failed; preserve the existing state and .tmp evidence.' }
    }
    Write-Host ('STOP reason={0}; no further tasks submitted. Review the existing checkpoint.' -f $taskReason)
    $taskExit = 1
}
finally {
    if ($null -ne $taskLock) { $taskLock.Dispose() }
    $Token = $null
}
exit $taskExit
