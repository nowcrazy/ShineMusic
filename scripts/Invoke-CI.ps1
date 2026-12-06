#Requires -Version 7.0
[CmdletBinding()]
param(
    [ValidateSet('preflight', 'full', 'scale')][string] $Profile = 'preflight',
    [string] $BaseRef = 'origin/main',
    [switch] $PlanOnly,
    [string] $OutputPath,
    [string] $PlanPath,
    [ValidateSet('api', 'app', 'web', 'contracts', 'e2e', 'scale')][string[]] $Module,
    [ValidateRange(1, 240)][int] $RunTimeoutMinutes = 60
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$ciRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$ciModuleNames = @('contracts', 'api', 'scale', 'app', 'web', 'e2e')

function Get-CISourceStamp {
    Push-Location $ciRoot
    try {
        $stampHead = & git rev-parse HEAD
        if ($LASTEXITCODE -ne 0) { throw 'CI requires a Git checkout with a HEAD commit.' }
        $stampDiff = @(& git diff --binary HEAD 2>$null)
        if ($LASTEXITCODE -ne 0) { throw 'Cannot fingerprint tracked source changes.' }
        $stampNew = @(& git -c core.quotepath=false ls-files --others --exclude-standard)
        if ($LASTEXITCODE -ne 0) { throw 'Cannot fingerprint untracked source changes.' }
        $stampParts = [Collections.Generic.List[string]]::new()
        $stampParts.Add(($stampDiff -join "`n"))
        foreach ($stampFile in ($stampNew | Sort-Object)) {
            # The shared plan is transport, not source. Artifacts are Git-ignored.
            if ($stampFile -eq 'ci-plan.json') { continue }
            $stampAbsolute = [IO.Path]::GetFullPath((Join-Path $ciRoot $stampFile))
            if ($OutputPath -and $stampAbsolute -eq [IO.Path]::GetFullPath($OutputPath)) { continue }
            if ($PlanPath -and $stampAbsolute -eq [IO.Path]::GetFullPath($PlanPath)) { continue }
            $stampParts.Add($stampFile + ':' + (Get-FileHash -LiteralPath $stampAbsolute -Algorithm SHA256).Hash)
        }
        $stampBytes = [Text.Encoding]::UTF8.GetBytes(($stampParts -join "`n"))
        $stampDigest = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stampBytes))
        return [pscustomobject]@{ head = "$stampHead"; digest = $stampDigest }
    }
    finally { Pop-Location }
}

function Get-CIChangedFiles {
    param([string] $Reference)
    Push-Location $ciRoot
    try {
        $baseCommit = & git merge-base HEAD $Reference 2>$null
        if ($LASTEXITCODE -ne 0 -or -not $baseCommit) { return [pscustomobject]@{ known = $false; files = @() } }
        $committed = @(& git -c core.quotepath=false diff --name-only "$baseCommit" HEAD)
        if ($LASTEXITCODE -ne 0) { throw 'Cannot inspect committed changes.' }
        $working = @(& git -c core.quotepath=false diff --name-only HEAD)
        if ($LASTEXITCODE -ne 0) { throw 'Cannot inspect working changes.' }
        $untracked = @(& git -c core.quotepath=false ls-files --others --exclude-standard)
        if ($LASTEXITCODE -ne 0) { throw 'Cannot inspect untracked files.' }
        $changedPaths = @($committed + $working + $untracked | Where-Object { $_ -and $_ -ne 'ci-plan.json' } | Sort-Object -Unique)
        if ($OutputPath) { $changedPaths = @($changedPaths | Where-Object { [IO.Path]::GetFullPath((Join-Path $ciRoot $_)) -ne [IO.Path]::GetFullPath($OutputPath) }) }
        return [pscustomobject]@{ known = $true; files = $changedPaths }
    }
    finally { Pop-Location }
}

if ($PlanPath) {
    if ($PlanOnly) { throw '-PlanPath and -PlanOnly cannot be combined.' }
    $ciPlan = Get-Content -LiteralPath $PlanPath -Raw | ConvertFrom-Json
    if ($ciPlan.version -ne 1 -or $ciPlan.profile -notin @('preflight','full','scale')) { throw 'Unsupported CI plan.' }
    foreach ($ciName in $ciModuleNames) {
        if ($ciPlan.modules.$ciName -isnot [bool]) { throw "Invalid module in CI plan: $ciName" }
    }
    $ciSource = Get-CISourceStamp
    if ($ciPlan.source.head -ne $ciSource.head -or $ciPlan.source.digest -ne $ciSource.digest) {
        throw 'The saved CI plan is stale: source or checkout changed. Generate a new plan before executing.'
    }
}
else {
    $ciSelected = [ordered]@{ api = $false; app = $false; web = $false; contracts = $false; e2e = $false; scale = $false }
    $ciFiles = @()
    $ciReasons = [Collections.Generic.List[string]]::new()
    if ($Profile -eq 'full') {
        foreach ($ciName in @('api','app','web','contracts','e2e')) { $ciSelected[$ciName] = $true }
        $ciReasons.Add('Explicit full functional regression; scale is a separate profile.')
    }
    elseif ($Profile -eq 'scale') {
        $ciSelected.scale = $true
        $ciReasons.Add('Explicit database scale regression.')
    }
    else {
        $ciDetected = Get-CIChangedFiles $BaseRef
        if (-not $ciDetected.known) {
            foreach ($ciName in $ciModuleNames) { $ciSelected[$ciName] = $true }
            $ciReasons.Add("Cannot resolve comparison base '$BaseRef'; conservatively select all checks including scale.")
        }
        else {
            $ciFiles = @($ciDetected.files)
            foreach ($ciFile in $ciFiles) {
                if ($ciFile -match '\.md$|^docs/') { continue }
                if ($ciFile -match '^ShineMusicApp/') {
                    $ciSelected.app = $true; $ciSelected.e2e = $true
                    if ($ciFile -match '/api\.generated\.ts$') { $ciSelected.contracts = $true }
                    continue
                }
                if ($ciFile -match '^ShineMusicWeb/') {
                    $ciSelected.web = $true
                    if ($ciFile -match '/api\.generated\.ts$') { $ciSelected.contracts = $true }
                    continue
                }
                if ($ciFile -match '^ShineMusicApi/') {
                    $ciSelected.api = $true
                    # Match all source locations scanned by ContractGenerator.
                    if ($ciFile -match '^ShineMusicApi/(ShineMusic.Model/|tools/|ShineMusic.Api/Controllers/|ShineMusic.Service/TokenService\.cs$)') {
                        $ciSelected.contracts = $true; $ciSelected.app = $true; $ciSelected.web = $true
                        $ciSelected.e2e = $true
                    }
                    if ($ciFile -match 'ShineMusic.Repository/|ShineMusic.Model/|Metadata/PlaylistImport/|PlaylistBatch|UnmatchedTrackPagination|Controllers/.*/(PlaylistImport|SourceDownload)Controller\.cs$|Directory\.(Build|Packages)\.|\.slnx$|\.csproj$') { $ciSelected.scale = $true }
                    continue
                }
                # Unknown and shared configuration changes must never silently skip coverage.
                foreach ($ciName in $ciModuleNames) { $ciSelected[$ciName] = $true }
                $ciReasons.Add("Shared or unclassified path: $ciFile; select all checks.")
            }
            if ($ciFiles.Count -eq 0) { $ciReasons.Add('No changes relative to the selected base or working tree.') }
            elseif (-not ($ciSelected.Values -contains $true)) { $ciReasons.Add('Documentation-only changes; no runtime checks selected.') }
            else { $ciReasons.Add('Changed modules selected; backend retains all non-scale database/media functionality. App selects its full current browser suite.') }
        }
    }
    $ciPlan = [pscustomobject]@{
        version = 1; profile = $Profile; baseRef = $BaseRef; source = Get-CISourceStamp
        modules = [pscustomobject]$ciSelected; changedFiles = $ciFiles; reasons = @($ciReasons.ToArray())
    }
}

$ciJson = $ciPlan | ConvertTo-Json -Depth 6
if ($OutputPath) {
    $ciOutput = [IO.Path]::GetFullPath($OutputPath)
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($ciOutput))
    [IO.File]::WriteAllText($ciOutput, $ciJson)
}
Write-Host "CI profile: $($ciPlan.profile); comparison base: $($ciPlan.baseRef)"
foreach ($ciReason in $ciPlan.reasons) { Write-Host "Reason: $ciReason" }
foreach ($ciName in $ciModuleNames) {
    Write-Host ("  {0}: {1}" -f $ciName, $(if ($ciPlan.modules.$ciName) { 'SELECTED' } else { 'SKIPPED' }))
}
if ($PlanOnly) { return }

$ciArtifacts = Join-Path $ciRoot '.artifacts/ci'
[void][IO.Directory]::CreateDirectory($ciArtifacts)
$ciLock = $null
try {
    # An OS-held file lock survives no crashes and cannot be mistaken for a stale PID file.
    $ciLock = [IO.File]::Open((Join-Path $ciArtifacts 'run.lock'), [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
}
catch { throw 'Another unified CI run owns this checkout. Wait for it to finish; do not start duplicate suites.' }
$ciSummary = [Collections.Generic.List[object]]::new()
$ciClock = [Diagnostics.Stopwatch]::StartNew()
$ciPriorEnvironment = $env:CI
try {
    # Match GitHub behavior, particularly Playwright server reuse and retries.
    $env:CI = 'true'
    . (Join-Path $PSScriptRoot 'CI-Steps.ps1')
    $script:CIBuiltRoots = @{}
    $script:CIRunClock = $ciClock
    $script:CIRunTimeoutSeconds = $RunTimeoutMinutes * 60
    $ciRequested = if ($Module) { @($Module) } else { $ciModuleNames }
    if ($Module) { Write-Host ('This invocation executes only these requested plan modules: ' + ($Module -join ', ')) }
    foreach ($ciName in $ciRequested) {
        if (-not $ciPlan.modules.$ciName) { Write-Host "Skip $ciName (not selected in plan)."; continue }
        if ($ciClock.Elapsed.TotalSeconds -ge $script:CIRunTimeoutSeconds) { throw 'The whole CI run deadline was reached before the next module.' }
        $ciModuleClock = [Diagnostics.Stopwatch]::StartNew()
        try {
            Invoke-CIModule -Module $ciName -Profile $ciPlan.profile -Root $ciRoot
            $ciSummary.Add([pscustomobject]@{module=$ciName; outcome='Passed'; seconds=$ciModuleClock.Elapsed.TotalSeconds})
        }
        catch {
            $ciSummary.Add([pscustomobject]@{module=$ciName; outcome='Failed'; seconds=$ciModuleClock.Elapsed.TotalSeconds; error=$_.Exception.Message})
            throw
        }
    }
    Write-Host 'Selected CI checks passed. Skipped modules and scale checks are not claimed as passed.'
}
finally {
    if ($null -eq $ciPriorEnvironment) { Remove-Item Env:CI -ErrorAction SilentlyContinue } else { $env:CI = $ciPriorEnvironment }
    $ciReport = [pscustomobject]@{profile=$ciPlan.profile; requestedModules=@($Module); plan=$ciPlan; results=@($ciSummary.ToArray()); seconds=$ciClock.Elapsed.TotalSeconds}
    $ciReport | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $ciArtifacts ('summary-' + [guid]::NewGuid().ToString('N') + '.json'))
    $ciLock.Dispose()
}
