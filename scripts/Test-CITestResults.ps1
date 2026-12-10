#Requires -Version 7.0
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'CI-Steps.ps1')
$resultTestPwsh = (Get-Process -Id $PID).Path
$resultTestTemporaryRoot = if ([string]::IsNullOrWhiteSpace($env:PI_SCRATCH_DIR)) { [IO.Path]::GetTempPath() } else { $env:PI_SCRATCH_DIR }
$resultTestTemporaryRoot = [IO.Path]::GetFullPath($resultTestTemporaryRoot)
$resultTestFixture = Join-Path $resultTestTemporaryRoot ('shinemusic-ci-results-' + [guid]::NewGuid().ToString('N'))
$resultTestCount = 0
$resultTestError = $null
$resultTestSecret = 'FIXTURE_STDOUT_PASSWORD_MUST_NOT_BE_PRINTED'
$resultTestConnection = $env:SHINEMUSIC_TEST_POSTGRES_CONNECTION

function Assert-ResultTest {
    param([string] $Name, [bool] $Condition)
    if (-not $Condition) { throw "CI test-results regression failed: $Name" }
    $script:resultTestCount++
    Write-Host "[RESULT TEST PASS] $Name"
}

function Write-ResultTestTrx {
    param([string] $Path, [int] $Passed = 2, [int] $Failed = 0, [int] $NotExecuted = 1)
    $rows = [Collections.Generic.List[string]]::new()
    for ($i = 1; $i -le $Passed; $i++) { $rows.Add(('<UnitTestResult testName="Fixture.Passing{0}" outcome="Passed" />' -f $i)) }
    for ($i = 1; $i -le $Failed; $i++) {
        $name = [Security.SecurityElement]::Escape("Fixture.Failing$i(value: <unsafe>&'case')")
        $message = [Security.SecurityElement]::Escape("Expected: True; Actual: False ($i)`n::error::fixture-injection")
        $rows.Add(@"
<UnitTestResult testName="$name" outcome="Failed"><Output><ErrorInfo><Message>$message</Message><StackTrace>at Fixture.Check() in Tests.cs:line 42</StackTrace></ErrorInfo><StdOut>$resultTestSecret</StdOut><StdErr>$resultTestSecret</StdErr></Output></UnitTestResult>
"@)
    }
    for ($i = 1; $i -le $NotExecuted; $i++) { $rows.Add(('<UnitTestResult testName="Fixture.Skipped{0}" outcome="NotExecuted" />' -f $i)) }
    $executed = $Passed + $Failed
    $total = $executed + $NotExecuted
    $outcome = if ($Failed -gt 0) { 'Failed' } else { 'Completed' }
    [IO.File]::WriteAllText($Path, @"
<?xml version="1.0" encoding="utf-8"?>
<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010"><Results>$($rows -join "`n")</Results><ResultSummary outcome="$outcome"><Counters total="$total" executed="$executed" passed="$Passed" failed="$Failed" notExecuted="$NotExecuted" /><Output><StdOut>$resultTestSecret</StdOut></Output></ResultSummary></TestRun>
"@)
}

function Invoke-ResultTestCase {
    param([object[]] $Steps)
    $capture = @{ Error = $null; Text = '' }
    $records = @(& {
        try { Invoke-CITestSteps -Steps $Steps }
        catch { $capture.Error = $_ }
    } 6>&1)
    $capture.Text = ($records | ForEach-Object { [string]$_ }) -join "`n"
    return [pscustomobject]$capture
}

try {
    [void][IO.Directory]::CreateDirectory($resultTestFixture)
    $passedPath = Join-Path $resultTestFixture 'passed[literal].trx'
    $failedPath = Join-Path $resultTestFixture 'failed.trx'
    $zeroPath = Join-Path $resultTestFixture 'zero.trx'
    $brokenPath = Join-Path $resultTestFixture 'broken.trx'
    $missingPath = Join-Path $resultTestFixture 'this-run-only-missing.trx'
    Write-ResultTestTrx -Path $passedPath
    Write-ResultTestTrx -Path $failedPath -Passed 1 -Failed 2
    Write-ResultTestTrx -Path $zeroPath -Passed 0 -NotExecuted 2
    [IO.File]::WriteAllText($brokenPath, "<TestRun><Output>$resultTestSecret")

    $report = Read-CITestResults -Path $passedPath
    Assert-ResultTest 'Literal path and namespaced TRX counters' ($report.Total -eq 3 -and $report.Executed -eq 2 -and $report.Passed -eq 2 -and $report.Failed -eq 0 -and $report.NotExecuted -eq 1)
    $report = Read-CITestResults -Path $failedPath
    Assert-ResultTest 'All failure names and assertion details are decoded' ($report.Failures.Count -eq 2 -and $report.Failures[0].Name -ceq "Fixture.Failing1(value: <unsafe>&'case')" -and $report.Failures[1].Message.Contains('Expected: True; Actual: False (2)') -and $report.Failures[0].StackTrace.Contains('Tests.cs:line 42'))

    $resultCase = @{ Original = $null; Cleaned = $false }
    $capture = Invoke-ResultTestCase -Steps @(@{
        Name = 'successful process'; TrxPath = $passedPath
        Action = { Invoke-CIStep -Name 'fixture exit zero' -FilePath $resultTestPwsh -Arguments @('-NoProfile', '-NonInteractive', '-Command', 'exit 0') -WorkingDirectory $resultTestFixture -TimeoutSeconds 15 }
        Cleanup = { $resultCase.Cleaned = $true; Write-Host '[FIXTURE CLEANUP]' }
    })
    Assert-ResultTest 'Successful real process reports counts after cleanup' ($null -eq $capture.Error -and $resultCase.Cleaned -and $capture.Text.Contains('total=3 executed=2 passed=2 failed=0 notExecuted=1') -and $capture.Text.IndexOf('[CI TEST SUMMARY]') -gt $capture.Text.IndexOf('[FIXTURE CLEANUP]') -and $capture.Text.Contains($passedPath))

    $resultCase = @{ Original = $null; Cleaned = $false }
    $capture = Invoke-ResultTestCase -Steps @(@{
        Name = 'failed process'; TrxPath = $failedPath
        Action = {
            try { Invoke-CIStep -Name 'fixture exit 23' -FilePath $resultTestPwsh -Arguments @('-NoProfile', '-NonInteractive', '-Command', 'exit 23') -WorkingDirectory $resultTestFixture -TimeoutSeconds 15 }
            catch { $resultCase.Original = $_; throw }
        }
        Cleanup = { $resultCase.Cleaned = $true; throw 'secondary cleanup failure' }
    })
    Assert-ResultTest 'Real nonzero exit and original exception survive cleanup failure' ($null -ne $capture.Error -and [object]::ReferenceEquals($capture.Error.Exception, $resultCase.Original.Exception) -and $capture.Error.Exception.Message.Contains('exit code 23') -and $resultCase.Cleaned)
    Assert-ResultTest 'Failed process prints all counts, names, assertions, stack and exact path' ($capture.Text.Contains('total=4 executed=3 passed=1 failed=2 notExecuted=1') -and $capture.Text.Contains('Fixture.Failing1') -and $capture.Text.Contains('Fixture.Failing2') -and $capture.Text.Contains('Expected: True; Actual: False (2)') -and $capture.Text.Contains('Tests.cs:line 42') -and $capture.Text.Contains($failedPath) -and $capture.Text.Contains('[CI TEST CLEANUP ERROR]'))
    Assert-ResultTest 'Raw output and injected workflow commands are never printed' (-not $capture.Text.Contains($resultTestSecret) -and $capture.Text -notmatch '(?m)^::' -and $capture.Text.Contains('\n::error::fixture-injection'))

    foreach ($fixture in @(
        @{ Name = 'missing'; Path = $missingPath; Message = 'missing'; Counts = 'counts unavailable' },
        @{ Name = 'malformed'; Path = $brokenPath; Message = 'invalid or unsafe XML'; Counts = 'counts unavailable' },
        @{ Name = 'zero executed'; Path = $zeroPath; Message = 'executed no tests'; Counts = 'total=2 executed=0 passed=0 failed=0 notExecuted=2' }
    )) {
        foreach ($resultExitCode in @(0, 23)) {
            $resultCase = @{ Original = $null; Cleaned = $false }
            $capture = Invoke-ResultTestCase -Steps @(@{
                Name = $fixture.Name; TrxPath = $fixture.Path
                Action = {
                    try { Invoke-CIStep -Name 'fixture report guard' -FilePath $resultTestPwsh -Arguments @('-NoProfile', '-NonInteractive', '-Command', "exit $resultExitCode") -WorkingDirectory $resultTestFixture -TimeoutSeconds 15 }
                    catch { $resultCase.Original = $_; throw }
                }
                Cleanup = { $resultCase.Cleaned = $true }
            })
            Assert-ResultTest "$($fixture.Name), exit ${resultExitCode}: report status and exact path reach the tail" ($null -ne $capture.Error -and $resultCase.Cleaned -and $capture.Text.Contains($fixture.Counts) -and $capture.Text.Contains($fixture.Path) -and -not $capture.Text.Contains($resultTestSecret))
            if ($resultExitCode -eq 0) {
                Assert-ResultTest "$($fixture.Name): a successful process cannot bypass report validation" ($capture.Error.Exception.Message.Contains($fixture.Message))
            }
            else {
                Assert-ResultTest "$($fixture.Name): the original nonzero process exception survives reporting" ([object]::ReferenceEquals($capture.Error.Exception, $resultCase.Original.Exception) -and $capture.Error.Exception.Message.Contains('exit code 23'))
            }
        }
    }

    $capture = Invoke-ResultTestCase -Steps @(@{ Name = 'failed TRX with exit zero'; TrxPath = $failedPath; Action = { }; Cleanup = $null })
    Assert-ResultTest 'Failed TRX cannot be accepted even when the process exits zero' ($null -ne $capture.Error -and $capture.Error.Exception.Message.Contains('contains failed or incomplete tests') -and $capture.Text.Contains('Fixture.Failing2'))

    $resultCase = @{ Original = $null }
    $capture = Invoke-ResultTestCase -Steps @(@{
        Name = 'cleanup only'; TrxPath = $passedPath; Action = { }
        Cleanup = { try { throw 'original cleanup failure' } catch { $resultCase.Original = $_; throw } }
    })
    Assert-ResultTest 'Cleanup failure remains fatal after successful tests and still prints counts' ($null -ne $capture.Error -and [object]::ReferenceEquals($capture.Error.Exception, $resultCase.Original.Exception) -and $capture.Text.Contains('executed=2'))

    $externalPath = Join-Path $resultTestFixture 'external.txt'
    $unsafePath = Join-Path $resultTestFixture 'unsafe.trx'
    [IO.File]::WriteAllText($externalPath, $resultTestSecret)
    $externalUri = [Security.SecurityElement]::Escape(([uri]$externalPath).AbsoluteUri)
    [IO.File]::WriteAllText($unsafePath, "<!DOCTYPE TestRun [<!ENTITY leak SYSTEM '$externalUri'>]><TestRun><ResultSummary>&leak;</ResultSummary></TestRun>")
    $capture = Invoke-ResultTestCase -Steps @(@{ Name = 'unsafe XML'; TrxPath = $unsafePath; Action = { }; Cleanup = $null })
    Assert-ResultTest 'DTD and external entities are rejected without echoing XML contents' ($null -ne $capture.Error -and $capture.Error.Exception.Message.Contains('invalid or unsafe XML') -and -not $capture.Text.Contains($resultTestSecret))
    $invalidCountersPath = Join-Path $resultTestFixture 'invalid-counters.trx'
    [IO.File]::WriteAllText($invalidCountersPath, '<TestRun><ResultSummary><Counters total="1" executed="not-a-number" passed="1" failed="0" notExecuted="0" /></ResultSummary></TestRun>')
    $capture = Invoke-ResultTestCase -Steps @(@{ Name = 'invalid counters'; TrxPath = $invalidCountersPath; Action = { }; Cleanup = $null })
    Assert-ResultTest 'Invalid counter values are rejected' ($null -ne $capture.Error -and $capture.Error.Exception.Message.Contains('invalid TRX counters'))
    $safeText = ConvertTo-CITestLogText -Value ("before$([char]27)[31mred$([char]27)[0m`n::error::after$([char]0x202e)")
    Assert-ResultTest 'Log text strips terminal controls and keeps embedded newlines on one line' ($safeText -ceq 'beforered\n::error::after')

    # Exercise the actual api/scale orchestration without dotnet, Docker or a build.
    # Every generated report stays below this test's scratch fixture.
    function Get-CIArtifactsPath { param([string] $Root) return (Join-Path $resultTestFixture 'artifacts') }
    function Get-CIDockerPath { return 'fixture-docker' }
    function Remove-CIOwnedPostgres {
        param([string] $DockerPath, [string] $RunId)
        $moduleCase.Cleaned = $true
        Write-Host '[FIXTURE POSTGRES CLEANUP]'
        if ($moduleCase.CleanupFails) { throw 'secondary Docker cleanup failure' }
    }
    function Invoke-CIStep {
        param([string] $Name, [string] $FilePath, [string[]] $Arguments, [string] $WorkingDirectory, [int] $TimeoutSeconds)
        Write-Host "[FIXTURE STEP] $Name"
        $logger = @($Arguments | Where-Object { $_ -like 'trx;LogFileName=*' })
        $trxIndex = [Array]::IndexOf($Arguments, '-TrxFileName')
        if ($logger.Count -eq 0 -and $trxIndex -lt 0) { return }
        $isTools = $Name -eq 'ToolTests'
        if ($isTools) { $moduleCase.ToolsSeen = $true }
        $reportName = if ($trxIndex -ge 0) { $Arguments[$trxIndex + 1] } else { $logger[0].Substring('trx;LogFileName='.Length) }
        $directoryOption = if ($trxIndex -ge 0) { '-ResultsDirectory' } else { '--results-directory' }
        $reportDirectory = $Arguments[[Array]::IndexOf($Arguments, $directoryOption) + 1]
        [void][IO.Directory]::CreateDirectory($reportDirectory)
        $reportPath = Join-Path $reportDirectory $reportName
        $moduleCase.Paths.Add($reportPath)
        $fails = if ($isTools) { $moduleCase.ToolsFail } else { $moduleCase.BackendFails }
        if (-not ($moduleCase.MissingReport -and $isTools)) { Write-ResultTestTrx -Path $reportPath -Passed 1 -Failed ([int]$fails) -NotExecuted 0 }
        if ($fails) {
            try { throw "original module process failure: $Name" }
            catch { $moduleCase.Original = $_; throw }
        }
    }

    $moduleRoot = Join-Path $resultTestFixture 'checkout'
    [void][IO.Directory]::CreateDirectory((Join-Path $moduleRoot 'ShineMusicApi'))
    foreach ($scenario in @(
        @{ Name = 'direct backend failure'; Module = 'api'; Isolated = $false; BackendFails = $true; ToolsFail = $false; CleanupFails = $false; MissingReport = $false },
        @{ Name = 'isolated backend and cleanup failure'; Module = 'api'; Isolated = $true; BackendFails = $true; ToolsFail = $false; CleanupFails = $true; MissingReport = $false },
        @{ Name = 'ToolTests failure'; Module = 'api'; Isolated = $false; BackendFails = $false; ToolsFail = $true; CleanupFails = $false; MissingReport = $false },
        @{ Name = 'both suites succeed'; Module = 'api'; Isolated = $false; BackendFails = $false; ToolsFail = $false; CleanupFails = $false; MissingReport = $false },
        @{ Name = 'ToolTests missing report'; Module = 'api'; Isolated = $false; BackendFails = $false; ToolsFail = $false; CleanupFails = $false; MissingReport = $true },
        @{ Name = 'scale failure'; Module = 'scale'; Isolated = $true; BackendFails = $true; ToolsFail = $false; CleanupFails = $false; MissingReport = $false }
    )) {
        $moduleCase = @{} + $scenario
        $moduleCase.Original = $null
        $moduleCase.ToolsSeen = $false
        $moduleCase.Cleaned = $false
        $moduleCase.Paths = [Collections.Generic.List[string]]::new()
        $env:SHINEMUSIC_TEST_POSTGRES_CONNECTION = if ($scenario.Isolated) { $null } else { 'fixture-connection-not-for-output' }
        $script:CIBuiltRoots = @{}
        $captureState = @{ Error = $null }
        $records = @(& {
            try { Invoke-CIModule -Module $scenario.Module -Root $moduleRoot -BackendNeedsDatabase $true }
            catch { $captureState.Error = $_ }
        } 6>&1)
        $text = ($records | ForEach-Object { [string]$_ }) -join "`n"
        $shouldRunTools = $scenario.Module -eq 'api' -and -not $scenario.BackendFails
        Assert-ResultTest "$($scenario.Name): suite selection is unchanged" ($moduleCase.ToolsSeen -eq $shouldRunTools -and $moduleCase.Cleaned -eq $scenario.Isolated)
        if ($scenario.BackendFails -or $scenario.ToolsFail) {
            Assert-ResultTest "$($scenario.Name): original module exception is retained" ($null -ne $captureState.Error -and [object]::ReferenceEquals($captureState.Error.Exception, $moduleCase.Original.Exception) -and $text.Contains('Fixture.Failing1'))
        }
        elseif ($scenario.MissingReport) {
            Assert-ResultTest "$($scenario.Name): missing current-run report cannot reuse stale neighbors" ($null -ne $captureState.Error -and $captureState.Error.Exception.Message.Contains('missing') -and $text.Contains('counts unavailable'))
        }
        else { Assert-ResultTest "$($scenario.Name): valid reports succeed" ($null -eq $captureState.Error) }
        foreach ($path in $moduleCase.Paths) { Assert-ResultTest "$($scenario.Name): exact report path is printed" ($text.Contains($path)) }
        if ($moduleCase.ToolsSeen) {
            Assert-ResultTest "$($scenario.Name): both summaries follow ToolTests output" ($text.IndexOf('[CI TEST SUMMARY]') -gt $text.IndexOf('[FIXTURE STEP] ToolTests') -and ([regex]::Matches($text, '\[CI TEST SUMMARY\]')).Count -eq 2 -and $moduleCase.Paths[0] -cne $moduleCase.Paths[1])
        }
    }

    Write-Host "CI test-results regression: $resultTestCount checks passed. Only synthetic TRX, mocked module commands and short PowerShell child processes were used."
}
catch {
    $resultTestError = $_
    throw
}
finally {
    $env:SHINEMUSIC_TEST_POSTGRES_CONNECTION = $resultTestConnection
    try {
        if (Test-Path -LiteralPath $resultTestFixture) {
            $fixturePath = [IO.Path]::GetFullPath($resultTestFixture)
            if ([IO.Path]::GetDirectoryName($fixturePath) -ne [IO.Path]::TrimEndingDirectorySeparator($resultTestTemporaryRoot) -or [IO.Path]::GetFileName($fixturePath) -notmatch '^shinemusic-ci-results-[a-f0-9]{32}$') { throw 'Unexpected test-results fixture cleanup path.' }
            if ((Get-Item -LiteralPath $fixturePath).Attributes -band [IO.FileAttributes]::ReparsePoint -or @(Get-ChildItem -LiteralPath $fixturePath -Recurse -Force -Attributes ReparsePoint).Count) { throw 'Test-results fixture cleanup refuses links.' }
            Remove-Item -LiteralPath $fixturePath -Recurse -Force
        }
    }
    catch {
        if ($null -eq $resultTestError) { throw }
        Write-Warning 'Test-results fixture cleanup failed; the original regression failure is preserved.' -WarningAction Continue
    }
}
