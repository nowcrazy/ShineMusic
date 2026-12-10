#Requires -Version 7.0
# Shared command definitions for local preflight and GitHub Actions.
. (Join-Path $PSScriptRoot 'CI-TestResults.ps1')

function Get-CIArtifactsPath {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string] $Root)

    $ciCheckoutPath = [IO.Path]::GetFullPath($Root)
    if ($IsWindows) { $ciCheckoutPath = $ciCheckoutPath.ToUpperInvariant() }
    $ciCheckoutBytes = [Text.Encoding]::UTF8.GetBytes($ciCheckoutPath)
    $ciCheckoutKey = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($ciCheckoutBytes)).Substring(0, 16)
    $ciTemporaryRoot = if ([string]::IsNullOrWhiteSpace($env:RUNNER_TEMP)) { [IO.Path]::GetTempPath() } else { $env:RUNNER_TEMP }
    return [IO.Path]::GetFullPath((Join-Path $ciTemporaryRoot "shinemusic-ci/$ciCheckoutKey"))
}

function Invoke-CIStep {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string] $Name,
        [Parameter(Mandatory)][string] $FilePath,
        [string[]] $Arguments = @(),
        [Parameter(Mandatory)][string] $WorkingDirectory,
        [ValidateRange(1, 14400)][int] $TimeoutSeconds = 600
    )

    $ciCommand = Get-Command $FilePath -CommandType Application -ErrorAction Stop | Select-Object -First 1
    $ciExecutable = $ciCommand.Source
    $ciArguments = $Arguments
    # Windows batch launchers cannot be started directly with UseShellExecute=false.
    # Encode literal arguments into a PowerShell wrapper, without shell interpolation.
    if ($IsWindows -and [IO.Path]::GetExtension($ciExecutable) -in @('.cmd', '.bat')) {
        $ciLiterals = @($ciExecutable) + @($Arguments) | ForEach-Object { "'" + $_.Replace("'", "''") + "'" }
        $ciWrapper = '& ' + ($ciLiterals -join ' ') + '; exit $LASTEXITCODE'
        $ciExecutable = (Get-Process -Id $PID).Path
        $ciArguments = @('-NoProfile', '-NonInteractive', '-EncodedCommand', [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($ciWrapper)))
    }

    $ciInfo = [Diagnostics.ProcessStartInfo]::new()
    $ciInfo.FileName = $ciExecutable
    $ciInfo.WorkingDirectory = $WorkingDirectory
    $ciInfo.UseShellExecute = $false
    $ciInfo.CreateNoWindow = $true
    foreach ($ciArgument in $ciArguments) { $ciInfo.ArgumentList.Add($ciArgument) }

    $ciProcess = [Diagnostics.Process]::new()
    $script:CIStepSafeToCleanup = $true
    $ciProcess.StartInfo = $ciInfo
    $ciWatch = [Diagnostics.Stopwatch]::StartNew()
    $ciNextHeartbeat = 30
    $ciStepFailed = $false
    Write-Host "[CI START] $Name (deadline ${TimeoutSeconds}s)"
    try {
        $script:CIStepSafeToCleanup = $false
        if (-not $ciProcess.Start()) {
            $script:CIStepSafeToCleanup = $true
            throw "Could not start CI step: $Name"
        }
        while (-not $ciProcess.WaitForExit(500)) {
            $ciWholeRunExpired = $false
            $ciRunClockVariable = Get-Variable -Name CIRunClock -Scope Script -ErrorAction SilentlyContinue
            $ciRunTimeoutVariable = Get-Variable -Name CIRunTimeoutSeconds -Scope Script -ErrorAction SilentlyContinue
            if ($null -ne $ciRunClockVariable -and $null -ne $ciRunTimeoutVariable) {
                $ciWholeRunExpired = $ciRunClockVariable.Value.Elapsed.TotalSeconds -ge $ciRunTimeoutVariable.Value
            }
            if ($ciWatch.Elapsed.TotalSeconds -ge $TimeoutSeconds -or $ciWholeRunExpired) {
                Write-Host "[CI TIMEOUT] $Name; stopping its process tree before cleanup."
                $ciProcess.Kill($true)
                if (-not $ciProcess.WaitForExit(10000)) { throw "CI process tree did not exit after timeout: $Name" }
                $script:CIStepSafeToCleanup = $true
                if ($ciWholeRunExpired) { throw "CI run exceeded its whole-run deadline during: $Name" }
                throw "CI step exceeded ${TimeoutSeconds}s: $Name"
            }
            if ($ciWatch.Elapsed.TotalSeconds -ge $ciNextHeartbeat) {
                Write-Host ('[CI RUNNING] {0}: {1:N0}s elapsed' -f $Name, $ciWatch.Elapsed.TotalSeconds)
                $ciNextHeartbeat += 30
            }
        }
        $script:CIStepSafeToCleanup = $true
        if ($ciProcess.ExitCode -ne 0) { throw "CI step failed with exit code $($ciProcess.ExitCode): $Name" }
        Write-Host ('[CI PASS] {0}: {1:N1}s' -f $Name, $ciWatch.Elapsed.TotalSeconds)
    }
    catch {
        $ciStepFailed = $true
        Write-Host ('[CI FAIL] {0}: {1:N1}s' -f $Name, $ciWatch.Elapsed.TotalSeconds)
        throw
    }
    finally {
        # Includes Ctrl+C / pipeline cancellation. Never clean dependent resources
        # while this step's test host or media children are still executing.
        $ciCleanupError = $null
        try {
            if (-not $ciProcess.HasExited) {
                $ciProcess.Kill($true)
                if ($ciProcess.WaitForExit(10000)) { $script:CIStepSafeToCleanup = $true }
            }
        }
        catch [InvalidOperationException] { }
        catch { $ciCleanupError = $_ }
        try { $ciProcess.Dispose() }
        catch { if ($null -eq $ciCleanupError) { $ciCleanupError = $_ } }
        if ($null -ne $ciCleanupError) {
            if (-not $ciStepFailed) { $PSCmdlet.ThrowTerminatingError($ciCleanupError) }
            try { Write-Host '[CI CLEANUP ERROR] Process cleanup failed; the original CI step failure is preserved.' } catch { }
        }
    }
}

function Get-CIDockerPath {
    $ciDockerCommand = Get-Command docker -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($null -ne $ciDockerCommand) { return $ciDockerCommand.Source }
    if ($IsWindows) {
        foreach ($ciDockerCandidate in @(
            (Join-Path $env:ProgramFiles 'Docker/Docker/resources/bin/docker.exe'),
            (Join-Path $env:LOCALAPPDATA 'Programs/DockerDesktop/resources/bin/docker.exe')
        )) {
            if (Test-Path -LiteralPath $ciDockerCandidate -PathType Leaf) { return $ciDockerCandidate }
        }
    }
    throw 'Docker CLI is required for isolated local backend verification.'
}

function Invoke-CIDockerCapture {
    param([Parameter(Mandatory)][string] $DockerPath, [Parameter(Mandatory)][string[]] $Arguments)
    $ciDockerInfo = [Diagnostics.ProcessStartInfo]::new()
    $ciDockerInfo.FileName = $DockerPath
    $ciDockerInfo.UseShellExecute = $false
    $ciDockerInfo.CreateNoWindow = $true
    $ciDockerInfo.RedirectStandardOutput = $true
    $ciDockerInfo.RedirectStandardError = $true
    foreach ($ciDockerArgument in $Arguments) { $ciDockerInfo.ArgumentList.Add($ciDockerArgument) }
    $ciDockerProcess = [Diagnostics.Process]::new()
    $ciDockerProcess.StartInfo = $ciDockerInfo
    try {
        if (-not $ciDockerProcess.Start()) { throw 'Could not start owned-container cleanup check.' }
        $ciDockerOutput = $ciDockerProcess.StandardOutput.ReadToEndAsync()
        $ciDockerError = $ciDockerProcess.StandardError.ReadToEndAsync()
        if (-not $ciDockerProcess.WaitForExit(10000)) {
            $ciDockerProcess.Kill($true)
            [void]$ciDockerProcess.WaitForExit(10000)
            throw 'Owned-container cleanup command exceeded 10 seconds.'
        }
        $ciDockerReads = [Threading.Tasks.Task]::WhenAll([Threading.Tasks.Task[]]@($ciDockerOutput, $ciDockerError))
        if (-not $ciDockerReads.Wait(5000)) { throw 'Owned-container cleanup output did not close.' }
        # Docker diagnostics are deliberately not echoed: no container environment
        # or connection credentials are exposed by this helper.
        return @{ ExitCode = $ciDockerProcess.ExitCode; Output = $ciDockerOutput.GetAwaiter().GetResult().Trim() }
    }
    finally { $ciDockerProcess.Dispose() }
}

function Remove-CIOwnedPostgres {
    param(
        [Parameter(Mandatory)][string] $DockerPath,
        [Parameter(Mandatory)][ValidatePattern('^[a-f0-9]{32}$')][string] $RunId
    )
    if (-not $script:CIStepSafeToCleanup) {
        throw "Test process exit was not confirmed; database cleanup refused for shinemusic-test-$RunId."
    }
    $ciOwnedName = "shinemusic-test-$RunId"
    $ciListArguments = @('container', 'ls', '--all', '--no-trunc', '--filter', "name=^/$ciOwnedName$", '--format', '{{.ID}}')
    $ciListed = Invoke-CIDockerCapture -DockerPath $DockerPath -Arguments $ciListArguments
    if ($ciListed.ExitCode -ne 0) { throw "Could not verify owned test container state: $ciOwnedName" }
    if ([string]::IsNullOrWhiteSpace($ciListed.Output)) { return }
    if ($ciListed.Output -notmatch '^[a-f0-9]{64}$') { throw "Ambiguous test container identity; cleanup refused: $ciOwnedName" }
    $ciOwnedId = $ciListed.Output
    $ciIdentity = Invoke-CIDockerCapture -DockerPath $DockerPath -Arguments @(
        'container', 'inspect', '--format', '{{.Id}}|{{.Name}}|{{index .Config.Labels "shinemusic.test-owner"}}', $ciOwnedId
    )
    if ($ciIdentity.ExitCode -ne 0 -or $ciIdentity.Output -cne "$ciOwnedId|/$ciOwnedName|$RunId") {
        throw "Test container name, ID or ownership label did not match; cleanup refused: $ciOwnedName"
    }
    $ciRemoved = Invoke-CIDockerCapture -DockerPath $DockerPath -Arguments @('container', 'rm', '--force', $ciOwnedId)
    if ($ciRemoved.ExitCode -ne 0) { throw "Could not remove owned test container: $ciOwnedName" }
    $ciAfterCleanup = Invoke-CIDockerCapture -DockerPath $DockerPath -Arguments $ciListArguments
    if ($ciAfterCleanup.ExitCode -ne 0 -or -not [string]::IsNullOrWhiteSpace($ciAfterCleanup.Output)) {
        throw "Could not confirm owned test container removal: $ciOwnedName"
    }
    Write-Host "[CI CLEANUP] Removed this run's isolated PostgreSQL container: $ciOwnedName"
}

function Invoke-CIModule {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][ValidateSet('api', 'app', 'web', 'contracts', 'e2e', 'scale')][string] $Module,
        [ValidateSet('quick', 'preflight', 'full', 'scale')][string] $Profile = 'quick',
        [Parameter(Mandatory)][string] $Root,
        [string] $BackendFilter = 'Category!=Scale',
        [bool] $BackendNeedsDatabase = $true
    )

    $ciRoot = [IO.Path]::GetFullPath($Root)
    $ciApiRoot = Join-Path $ciRoot 'ShineMusicApi'
    $ciArtifacts = Get-CIArtifactsPath -Root $ciRoot
    $ciResults = Join-Path $ciArtifacts 'test-results'
    $ciBuildArtifacts = Join-Path $ciApiRoot 'obj/ci'
    $ciRunId = '{0}-{1}-{2}' -f $Module, (Get-Date -Format 'yyyyMMdd-HHmmss'), ([guid]::NewGuid().ToString('N').Substring(0, 8))
    $ciPwsh = (Get-Process -Id $PID).Path

    if ($Module -in @('api', 'scale')) {
        $ciFilter = if ($Module -eq 'scale') { 'Category=Scale' } else { $BackendFilter }
        $ciBuildTarget = 'ShineMusic.slnx'
        if ($null -eq (Get-Variable -Name CIBuiltRoots -Scope Script -ErrorAction SilentlyContinue)) { $script:CIBuiltRoots = @{} }
        if (-not $script:CIBuiltRoots.ContainsKey($ciRoot)) {
            Invoke-CIStep -Name "$Module restore" -FilePath dotnet -Arguments @('restore', $ciBuildTarget, "-p:ArtifactsPath=$ciBuildArtifacts") -WorkingDirectory $ciApiRoot
            # The solution includes the application graph both directly and via
            # the test graph's AdditionalProperties. Serialize compilation into
            # the shared isolated outputs rather than race two compiler servers.
            Invoke-CIStep -Name "$Module Release build and analyzers" -FilePath dotnet -Arguments @('build', $ciBuildTarget, '--configuration', 'Release', '--no-restore', '--nologo', '--artifacts-path', $ciBuildArtifacts, '-m:1', '-p:UseSharedCompilation=false', '--disable-build-servers') -WorkingDirectory $ciApiRoot
            $script:CIBuiltRoots[$ciRoot] = $true
        }
        else { Write-Host "[CI REUSE] Matching solution build from this invocation: $ciRoot" }
        $ciTestTarget = 'ShineMusic.Tests/ShineMusic.Tests.csproj'

        $ciTestSteps = [Collections.Generic.List[object]]::new()
        $ciBackendStep = @{ Name = "$Module backend tests"; TrxPath = (Join-Path $ciResults "$ciRunId.trx"); Cleanup = $null }
        if (($Module -eq 'scale' -or $BackendNeedsDatabase) -and [string]::IsNullOrWhiteSpace($env:SHINEMUSIC_TEST_POSTGRES_CONNECTION)) {
            # Reuse this invocation's build and keep cleanup inside the report wrapper.
            $ciContainerRunId = [guid]::NewGuid().ToString('N')
            $ciDockerPath = Get-CIDockerPath
            $script:CIStepSafeToCleanup = $true
            $ciBackendStep.Action = {
                Invoke-CIStep -Name "$Module isolated PostgreSQL tests ($ciFilter)" -FilePath $ciPwsh -Arguments @(
                    '-NoProfile', '-File', (Join-Path $ciRoot 'scripts/Test-Backend.ps1'),
                    '-TestFilter', $ciFilter, '-ResultsDirectory', $ciResults, '-TrxFileName', "$ciRunId.trx",
                    '-RunId', $ciContainerRunId, '-DockerPath', $ciDockerPath,
                    '-BuildArtifactsPath', $ciBuildArtifacts, '-SkipBuild'
                ) -WorkingDirectory $ciRoot -TimeoutSeconds 1800
            }
            $ciBackendStep.Cleanup = { Remove-CIOwnedPostgres -DockerPath $ciDockerPath -RunId $ciContainerRunId }
        }
        else {
            $ciBackendStep.Action = {
                Invoke-CIStep -Name "$Module PostgreSQL and functional tests ($ciFilter)" -FilePath dotnet -Arguments @(
                    'test', $ciTestTarget, '--configuration', 'Release', '--no-build', '--nologo', '--filter', $ciFilter,
                    '--artifacts-path', $ciBuildArtifacts,
                    '--logger', 'console;verbosity=normal', '--logger', "trx;LogFileName=$ciRunId.trx", '--results-directory', $ciResults,
                    '--blame-hang-timeout', '120s', '--blame-hang-dump-type', 'none'
                ) -WorkingDirectory $ciApiRoot -TimeoutSeconds 1800
            }
        }
        $ciTestSteps.Add($ciBackendStep)
        if ($Module -eq 'api') {
            # Keep tools outside the backend class filter, on both local and hosted runs.
            $ciTestSteps.Add(@{ Name = 'ToolTests'; TrxPath = (Join-Path $ciResults "$ciRunId-tools.trx"); Cleanup = $null; Action = {
                Invoke-CIStep -Name 'ToolTests' -FilePath dotnet -Arguments @(
                    'test', 'tools/ToolTests/ToolTests.csproj', '--configuration', 'Release', '--no-build', '--nologo',
                    '--artifacts-path', $ciBuildArtifacts,
                    '--logger', 'console;verbosity=normal', '--logger', "trx;LogFileName=$ciRunId-tools.trx", '--results-directory', $ciResults,
                    '--blame-hang-timeout', '120s', '--blame-hang-dump-type', 'none'
                ) -WorkingDirectory $ciApiRoot -TimeoutSeconds 600
            } })
        }
        Invoke-CITestSteps -Steps $ciTestSteps.ToArray()
        return
    }

    if ($Module -eq 'contracts') {
        Invoke-CIStep -Name 'CI plan selection and stale-plan regression' -FilePath $ciPwsh -Arguments @(
            '-NoProfile', '-File', (Join-Path $ciRoot 'scripts/Test-CIPlan.ps1')
        ) -WorkingDirectory $ciRoot -TimeoutSeconds 180
        foreach ($ciRegression in @('Test-CIContractImpact.ps1', 'Test-CITestGroups.ps1', 'Test-CITestResults.ps1')) {
            Invoke-CIStep -Name $ciRegression -FilePath $ciPwsh -Arguments @(
                '-NoProfile', '-File', (Join-Path $ciRoot "scripts/$ciRegression")
            ) -WorkingDirectory $ciRoot -TimeoutSeconds 180
        }
        Invoke-CIStep -Name 'App and Web contract drift (one shared check)' -FilePath dotnet -Arguments @(
            'run', '--project', 'ShineMusicApi/tools/ContractGenerator', '--', '--check'
        ) -WorkingDirectory $ciRoot
        return
    }

    $ciFrontendRoot = Join-Path $ciRoot $(if ($Module -eq 'web') { 'ShineMusicWeb' } else { 'ShineMusicApp' })
    Invoke-CIStep -Name "$Module locked dependencies" -FilePath yarn -Arguments @('install', '--frozen-lockfile') -WorkingDirectory $ciFrontendRoot
    if ($Module -eq 'e2e') {
        $ciBrowserArguments = @('playwright', 'install')
        if ($IsLinux) { $ciBrowserArguments += '--with-deps' }
        $ciBrowserArguments += 'chromium'
        Invoke-CIStep -Name 'Playwright Chromium dependencies' -FilePath yarn -Arguments $ciBrowserArguments -WorkingDirectory $ciFrontendRoot
        Invoke-CIStep -Name 'App H5 mobile and desktop browser regression' -FilePath yarn -Arguments @('test:e2e') -WorkingDirectory $ciFrontendRoot -TimeoutSeconds 1200
        return
    }
    Invoke-CIStep -Name "$Module generated runtime response contracts" -FilePath node -Arguments @(
        '--test', (Join-Path $ciRoot 'scripts/Test-ApiResponseContracts.mjs')
    ) -WorkingDirectory $ciFrontendRoot -TimeoutSeconds 180

    $ciScripts = if ($Module -eq 'app') {
        @('typecheck', 'test:session', 'test:requests', 'test:client-public-ip', 'test:client-local-ip', 'test:music-notification',
          'test:lyrics', 'test:import-lyrics', 'test:original-audio', 'test:netease-account', 'check:i18n', 'build:app')
    }
    else {
        @('typecheck', 'test:session', 'test:chunk-recovery', 'test:playlist-share', 'test:avatar', 'test:player',
          'test:source-playback', 'test:netease-account', 'test:public-ip', 'test:local-ip', 'test:original-audio', 'build:only')
    }
    if ($Module -eq 'app') {
        Invoke-CIStep -Name 'App avatar authorization and cleanup' -FilePath node -Arguments @('--test', 'scripts/test-avatar.mjs') -WorkingDirectory $ciFrontendRoot -TimeoutSeconds 180
    }
    foreach ($ciScript in $ciScripts) {
        $ciDeadline = if ($ciScript -like 'build:*') { 900 } else { 300 }
        Invoke-CIStep -Name "$Module $ciScript" -FilePath yarn -Arguments @($ciScript) -WorkingDirectory $ciFrontendRoot -TimeoutSeconds $ciDeadline
    }
}
