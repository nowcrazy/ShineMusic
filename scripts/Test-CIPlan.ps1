#Requires -Version 7.0
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$planTestRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$planTestArtifacts = Join-Path $planTestRoot '.artifacts/ci/plan-tests'
$planTestSandbox = Join-Path $planTestArtifacts ([guid]::NewGuid().ToString('N'))
$planTestEntry = Join-Path $planTestSandbox 'scripts/Invoke-CI.ps1'
$planTestOutput = Join-Path $planTestSandbox '.artifacts/ci/plan.json'
$planTestModules = @('api', 'app', 'web', 'contracts', 'e2e', 'scale')
$planTestPassed = 0
$planTestSucceeded = $false

function Invoke-PlanTestGit {
    param([string[]] $Arguments)
    & git -C $planTestSandbox @Arguments
    if ($LASTEXITCODE -ne 0) { throw "Temporary repository Git command failed: $($Arguments -join ' ')" }
}

function Get-TestPlan {
    param([string] $Profile = 'preflight', [string] $BaseRef = 'HEAD')
    & $planTestEntry -Profile $Profile -BaseRef $BaseRef -PlanOnly -OutputPath $planTestOutput
    return Get-Content -LiteralPath $planTestOutput -Raw | ConvertFrom-Json
}

function Assert-PlanModules {
    param([string] $Name, [object] $Plan, [string[]] $Expected = @())
    $actual = @($planTestModules | Where-Object { $Plan.modules.$_ } | Sort-Object)
    $wanted = @($Expected | Sort-Object)
    if (($actual -join ',') -ne ($wanted -join ',')) {
        throw "$Name selected [$($actual -join ',')]; expected [$($wanted -join ',')]."
    }
    $script:planTestPassed++
    Write-Host "[PLAN TEST PASS] $Name"
}

function Test-ChangedPath {
    param([string] $Name, [string] $RelativePath, [string[]] $Expected)
    $absolute = Join-Path $planTestSandbox $RelativePath
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($absolute))
    if (Test-Path -LiteralPath $absolute) { throw "Test fixture already exists: $RelativePath" }
    try {
        [IO.File]::WriteAllText($absolute, "// isolated plan test`n")
        Assert-PlanModules -Name $Name -Plan (Get-TestPlan) -Expected $Expected
    }
    finally { [IO.File]::Delete($absolute) }
}

try {
[void][IO.Directory]::CreateDirectory((Join-Path $planTestSandbox 'scripts'))
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Invoke-CI.ps1') -Destination $planTestEntry
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'CI-Steps.ps1') -Destination (Join-Path $planTestSandbox 'scripts/CI-Steps.ps1')
[IO.File]::WriteAllText((Join-Path $planTestSandbox '.gitignore'), ".artifacts/`n")
[IO.File]::WriteAllText((Join-Path $planTestSandbox 'README.md'), "# Isolated CI plan fixture`n")

Invoke-PlanTestGit @('init', '--quiet')
Invoke-PlanTestGit @('add', '--', '.gitignore', 'README.md', 'scripts/Invoke-CI.ps1', 'scripts/CI-Steps.ps1')
Invoke-PlanTestGit @('-c', 'user.name=CI Plan Test', '-c', 'user.email=ci-plan-test@example.invalid', '-c', 'commit.gpgsign=false', 'commit', '--quiet', '--no-verify', '-m', 'Initialize isolated CI plan fixture')

Push-Location $planTestSandbox
try {
    Assert-PlanModules -Name 'Clean checkout selects no runtime modules' -Plan (Get-TestPlan)
    Test-ChangedPath -Name 'Documentation-only change' -RelativePath 'docs/checks.md' -Expected @()
    Test-ChangedPath -Name 'App selects App and browser coverage' -RelativePath 'ShineMusicApp/src/example.ts' -Expected @('app', 'e2e')
    Test-ChangedPath -Name 'Web-only change' -RelativePath 'ShineMusicWeb/src/example.ts' -Expected @('web')
    Test-ChangedPath -Name 'Shared model selects consumers and scale' -RelativePath 'ShineMusicApi/ShineMusic.Model/Example.cs' -Expected $planTestModules
    Test-ChangedPath -Name 'Controller contracts select drift and consumer checks' -RelativePath 'ShineMusicApi/ShineMusic.Api/Controllers/App/ExampleController.cs' -Expected @('api', 'contracts', 'app', 'web', 'e2e')
    Test-ChangedPath -Name 'Token service contracts select drift and consumer checks' -RelativePath 'ShineMusicApi/ShineMusic.Service/TokenService.cs' -Expected @('api', 'contracts', 'app', 'web', 'e2e')
    Test-ChangedPath -Name 'Generated App contracts are checked' -RelativePath 'ShineMusicApp/src/types/api.generated.ts' -Expected @('app', 'e2e', 'contracts')
    Test-ChangedPath -Name 'Generated Web contracts are checked' -RelativePath 'ShineMusicWeb/src/types/api.generated.ts' -Expected @('web', 'contracts')
    Test-ChangedPath -Name 'Unknown shared path fails open to complete coverage' -RelativePath 'shared.config.json' -Expected $planTestModules
    Assert-PlanModules -Name 'Invalid base selects complete coverage' -Plan (Get-TestPlan -BaseRef '__ci_plan_missing_reference__') -Expected $planTestModules
    Assert-PlanModules -Name 'Full means all functional modules without scale' -Plan (Get-TestPlan -Profile full) -Expected @('api', 'app', 'web', 'contracts', 'e2e')
    Assert-PlanModules -Name 'Scale is a separate selection' -Plan (Get-TestPlan -Profile scale) -Expected @('scale')

    # Generate a clean, empty plan: even a broken stale-plan guard cannot start
    # external build/test tools in this scenario because no modules are selected.
    $null = Get-TestPlan
    $staleChange = Join-Path $planTestSandbox 'ShineMusicWeb/src/stale.ts'
    try {
        [IO.File]::WriteAllText($staleChange, '// changed after planning')
        $staleRejected = $false
        try { & $planTestEntry -PlanPath $planTestOutput }
        catch {
            if ($_.Exception.Message -notlike '*saved CI plan is stale*') { throw }
            $staleRejected = $true
        }
        if (-not $staleRejected) { throw 'A plan generated before source changes was accepted.' }
        $planTestPassed++
        Write-Host '[PLAN TEST PASS] Source changes invalidate saved plans'
    }
    finally { [IO.File]::Delete($staleChange) }

    $null = Get-TestPlan
    $testLock = [IO.File]::Open((Join-Path $planTestSandbox '.artifacts/ci/run.lock'), [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
    try {
        $lockRejected = $false
        try { & $planTestEntry -PlanPath $planTestOutput }
        catch {
            if ($_.Exception.Message -notlike '*Another unified CI run owns this checkout*') { throw }
            $lockRejected = $true
        }
        if (-not $lockRejected) { throw 'A second invocation accepted an already-owned checkout.' }
        $planTestPassed++
        Write-Host '[PLAN TEST PASS] Concurrent checkout lock is enforced'
    }
    finally { $testLock.Dispose() }

    # An unchanged empty plan may execute, but it must not launch any module.
    & $planTestEntry -PlanPath $planTestOutput
    $planTestPassed++
    Write-Host '[PLAN TEST PASS] Unchanged empty plan executes without runtime checks'
    Write-Host "CI plan regression: $planTestPassed checks passed. No build, database, browser or application tests were started."
    $planTestSucceeded = $true
}
finally { Pop-Location }
}
finally {
    if ($planTestSucceeded) {
        # Delete only this invocation's fixture; never follow a directory link.
        $fixturePath = [IO.Path]::GetFullPath($planTestSandbox)
        if ([IO.Path]::GetDirectoryName($fixturePath) -ne [IO.Path]::GetFullPath($planTestArtifacts) -or
            [IO.Path]::GetFileName($fixturePath) -notmatch '^[a-f0-9]{32}$') {
            throw 'Unexpected CI plan fixture path; cleanup refused.'
        }
        $fixtureLinks = @(Get-ChildItem -LiteralPath $fixturePath -Recurse -Force -Attributes ReparsePoint)
        if ((Get-Item -LiteralPath $fixturePath).Attributes -band [IO.FileAttributes]::ReparsePoint -or $fixtureLinks.Count) {
            throw 'Unexpected link in CI plan fixture; cleanup refused.'
        }
        Remove-Item -LiteralPath $fixturePath -Recurse -Force
        Write-Host 'Removed successful CI plan fixture.'
    }
    elseif (Test-Path -LiteralPath $planTestSandbox) {
        Write-Warning "Failed CI plan fixture retained for diagnosis: $planTestSandbox"
    }
}
