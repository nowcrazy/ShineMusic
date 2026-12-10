#Requires -Version 7.0
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$planTestRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
. (Join-Path $PSScriptRoot 'CI-Steps.ps1')
$planTestArtifacts = Join-Path ([IO.Path]::GetTempPath()) 'shinemusic-ci-plan-tests'
$planTestSandbox = Join-Path $planTestArtifacts ([guid]::NewGuid().ToString('N'))
$planTestEntry = Join-Path $planTestSandbox 'scripts/Invoke-CI.ps1'
$planTestOutput = Join-Path $planTestSandbox 'ci-plan.json'
$planTestCIArtifacts = Get-CIArtifactsPath -Root $planTestSandbox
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
    $existed = Test-Path -LiteralPath $absolute
    $previous = if ($existed) { [IO.File]::ReadAllBytes($absolute) } else { $null }
    try {
        [IO.File]::WriteAllText($absolute, "// isolated plan test`n")
        Assert-PlanModules -Name $Name -Plan (Get-TestPlan) -Expected $Expected
    }
    finally {
        if ($existed) { [IO.File]::WriteAllBytes($absolute, $previous) }
        else { [IO.File]::Delete($absolute) }
    }
}

try {
[void][IO.Directory]::CreateDirectory((Join-Path $planTestSandbox 'scripts'))
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Invoke-CI.ps1') -Destination $planTestEntry
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'CI-Steps.ps1') -Destination (Join-Path $planTestSandbox 'scripts/CI-Steps.ps1')
foreach ($helper in @('CI-TestGroups.ps1', 'CI-ContractImpact.ps1', 'CI-TestResults.ps1')) {
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot $helper) -Destination (Join-Path $planTestSandbox "scripts/$helper")
}
$fixtureTestDirectory = Join-Path $planTestSandbox 'ShineMusicApi/ShineMusic.Tests/Rules'
[void][IO.Directory]::CreateDirectory($fixtureTestDirectory)
[IO.File]::WriteAllText((Join-Path $fixtureTestDirectory 'ExampleTests.cs'), "namespace ShineMusic.Tests.Rules;`npublic class ExampleTests { [Fact] public void Example() {} }`n")
[IO.File]::WriteAllText((Join-Path $planTestSandbox 'scripts/ci-test-groups.json'), '{"version":1,"groups":{"fast":["ShineMusic.Tests.Rules.ExampleTests"]},"paths":[{"pattern":"^ShineMusicApi/ShineMusic.Service/SourceProviders/","groups":["fast"]}]}')
foreach ($consumer in @('ShineMusicApp', 'ShineMusicWeb')) {
    $fixtureContractDirectory = Join-Path $planTestSandbox "$consumer/src/types"
    [void][IO.Directory]::CreateDirectory($fixtureContractDirectory)
    [IO.File]::WriteAllText((Join-Path $fixtureContractDirectory 'api.generated.ts'), "export interface Example {}`n")
    [IO.File]::WriteAllText((Join-Path $fixtureContractDirectory 'api.validation.generated.ts'), "export const ExampleContract = {};`n")
}
[IO.File]::WriteAllText((Join-Path $planTestSandbox '.gitignore'), "ci-plan.json`n")
[IO.File]::WriteAllText((Join-Path $planTestSandbox 'README.md'), "# Isolated CI plan fixture`n")

Invoke-PlanTestGit @('init', '--quiet')
Invoke-PlanTestGit @('add', '--all')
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
    Test-ChangedPath -Name 'Generated App validation is checked' -RelativePath 'ShineMusicApp/src/types/api.validation.generated.ts' -Expected @('app', 'e2e', 'contracts')
    Test-ChangedPath -Name 'Generated Web validation is checked' -RelativePath 'ShineMusicWeb/src/types/api.validation.generated.ts' -Expected @('web', 'contracts')
    Test-ChangedPath -Name 'Unknown shared path fails open to complete coverage' -RelativePath 'shared.config.json' -Expected $planTestModules
    Assert-PlanModules -Name 'Invalid base selects complete coverage' -Plan (Get-TestPlan -BaseRef '__ci_plan_missing_reference__') -Expected $planTestModules
    Assert-PlanModules -Name 'Full means all functional modules without scale' -Plan (Get-TestPlan -Profile full) -Expected @('api', 'app', 'web', 'contracts', 'e2e')
    Assert-PlanModules -Name 'Scale is a separate selection' -Plan (Get-TestPlan -Profile scale) -Expected @('scale')

    $quickSource = Join-Path $planTestSandbox 'ShineMusicApi/ShineMusic.Service/SourceProviders/Example.cs'
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($quickSource))
    try {
        [IO.File]::WriteAllText($quickSource, '// source implementation')
        $quickPlan = Get-TestPlan -Profile quick
        Assert-PlanModules -Name 'Quick source implementation selects backend only' -Plan $quickPlan -Expected @('api')
        if ($quickPlan.backend.full -or $quickPlan.backend.filter -notlike '*FullyQualifiedName*ExampleTests.*') { throw 'Quick backend failed to use its explicit class selection.' }
    }
    finally { [IO.File]::Delete($quickSource) }
    $quickController = Join-Path $planTestSandbox 'ShineMusicApi/ShineMusic.Api/Controllers/Admin/ExampleController.cs'
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($quickController))
    try {
        [IO.File]::WriteAllText($quickController, '// controller implementation')
        $quickPlan = Get-TestPlan -Profile quick
        Assert-PlanModules -Name 'Unchanged controller contract requires drift check without consumers' -Plan $quickPlan -Expected @('api', 'contracts')
        if (-not $quickPlan.contractImpact.requiresCheck) { throw 'Consumer omission lost its mandatory drift check.' }
        if (-not $quickPlan.backend.full) { throw 'Unmapped backend implementation must retain full backend coverage.' }
        $generatedPath = Join-Path $planTestSandbox 'ShineMusicApp/src/types/api.generated.ts'
        [IO.File]::AppendAllText($generatedPath, '// changed shape')
        try { Assert-PlanModules -Name 'Actual contract difference upgrades all consumers' -Plan (Get-TestPlan -Profile quick) -Expected @('api', 'contracts', 'app', 'web', 'e2e') }
        finally { [IO.File]::WriteAllText($generatedPath, "export interface Example {}`n") }
    }
    finally { [IO.File]::Delete($quickController) }
    $unknownQuick = Join-Path $planTestSandbox 'shared.config.json'
    try {
        [IO.File]::WriteAllText($unknownQuick, '{}')
        $unknownPlan = Get-TestPlan -Profile quick
        Assert-PlanModules -Name 'Quick unknown shared path retains all modules' -Plan $unknownPlan -Expected $planTestModules
        if (-not $unknownPlan.backend.full) { throw 'Shared changes must retain full backend coverage.' }
    }
    finally { [IO.File]::Delete($unknownQuick) }
    $projectChange = Join-Path $planTestSandbox 'ShineMusicApi/ShineMusic.Tests/Example.csproj'
    try {
        [IO.File]::WriteAllText($projectChange, '<Project />')
        $projectPlan = Get-TestPlan -Profile quick
        Assert-PlanModules -Name 'Quick project changes include required contracts and consumers' -Plan $projectPlan -Expected $planTestModules
        if (-not $projectPlan.backend.full) { throw 'Project changes must retain full backend coverage.' }
    }
    finally { [IO.File]::Delete($projectChange) }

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
    [void][IO.Directory]::CreateDirectory($planTestCIArtifacts)
    $testLock = [IO.File]::Open((Join-Path $planTestCIArtifacts 'run.lock'), [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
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
    if (Test-Path -LiteralPath (Join-Path $planTestSandbox '.artifacts')) { throw 'CI recreated a repository .artifacts directory.' }
    $relativeOutputPath = [IO.Path]::GetRelativePath($planTestSandbox, $planTestCIArtifacts)
    if (-not [IO.Path]::IsPathRooted($relativeOutputPath) -and $relativeOutputPath -notlike '..*') { throw 'CI output must remain outside the source checkout.' }
    if (@(Get-ChildItem -LiteralPath $planTestCIArtifacts -Filter 'summary-*.json' -File).Count -eq 0) { throw 'CI did not save its result in the temporary output directory.' }
    $planTestPassed++
    Write-Host '[PLAN TEST PASS] CI results are stored outside the source checkout'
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
        if (Test-Path -LiteralPath $planTestCIArtifacts) {
            $outputLinks = @(Get-ChildItem -LiteralPath $planTestCIArtifacts -Recurse -Force -Attributes ReparsePoint)
            if ((Get-Item -LiteralPath $planTestCIArtifacts).Attributes -band [IO.FileAttributes]::ReparsePoint -or $outputLinks.Count) {
                throw 'Unexpected link in CI plan output; cleanup refused.'
            }
            Remove-Item -LiteralPath $planTestCIArtifacts -Recurse -Force
        }
        Write-Host 'Removed successful CI plan fixture.'
    }
    elseif (Test-Path -LiteralPath $planTestSandbox) {
        Write-Warning "Failed CI plan fixture retained for diagnosis: $planTestSandbox; CI output: $planTestCIArtifacts"
    }
}
