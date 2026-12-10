#Requires -Version 7.0
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'CI-ContractImpact.ps1')
$impactTestArtifacts = [IO.Path]::GetFullPath((Join-Path ([IO.Path]::GetTempPath()) 'shinemusic-ci-contract-tests'))
$impactTestRoot = Join-Path $impactTestArtifacts ([guid]::NewGuid().ToString('N'))
$impactTestSucceeded = $false
$impactTestCount = 0

function Invoke-ImpactTestGit {
    param([string[]] $Arguments)
    $impactGit = Invoke-CIContractGit -Root $impactTestRoot -Arguments $Arguments
    if ($impactGit.exitCode -ne 0) { throw "Contract impact fixture Git command failed: $($Arguments -join ' ')" }
    return $impactGit.output.Trim()
}
function Assert-Impact {
    param([string] $Name, [string[]] $Files, [bool] $Consumers, [bool] $RequiresCheck, [string] $Base = $impactTestBase)
    $impactActual = Get-CIContractImpact -Root $impactTestRoot -BaseRef $Base -ChangedFiles $Files
    if ($impactActual.consumers -ne $Consumers -or $impactActual.requiresCheck -ne $RequiresCheck) {
        throw "$Name failed: $($impactActual | ConvertTo-Json -Compress)"
    }
    $script:impactTestCount++
    Write-Host "[CONTRACT IMPACT PASS] $Name"
}

try {
    [void][IO.Directory]::CreateDirectory($impactTestRoot)
    $impactTestOutputs = @(
        'ShineMusicApp/src/types/api.generated.ts', 'ShineMusicWeb/src/types/api.generated.ts',
        'ShineMusicApp/src/types/api.validation.generated.ts', 'ShineMusicWeb/src/types/api.validation.generated.ts'
    )
    foreach ($impactTestOutput in $impactTestOutputs) {
        $impactTestPath = Join-Path $impactTestRoot $impactTestOutput
        [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($impactTestPath))
        [IO.File]::WriteAllText($impactTestPath, "export interface ApiExample {}`n")
    }
    $null = Invoke-ImpactTestGit @('init', '--quiet')
    $null = Invoke-ImpactTestGit @('add', '--all')
    $null = Invoke-ImpactTestGit @('-c', 'user.name=CI Contract Test', '-c', 'user.email=ci-contract-test@example.invalid', '-c', 'commit.gpgsign=false', 'commit', '--quiet', '--no-verify', '-m', 'Contract baseline')
    $impactTestBase = Invoke-ImpactTestGit @('rev-parse', 'HEAD')
    $impactController = 'ShineMusicApi/ShineMusic.Api/Controllers/Admin/ExampleController.cs'
    Assert-Impact -Name 'Unrelated source requires no contract work' -Files @('ShineMusicApi/ShineMusic.Service/Example.cs') -Consumers $false -RequiresCheck $false
    Assert-Impact -Name 'Unchanged outputs require drift validation before skipping consumers' -Files @($impactController) -Consumers $false -RequiresCheck $true
    Assert-Impact -Name 'Invalid baseline selects consumers' -Files @($impactController) -Consumers $true -RequiresCheck $true -Base '__missing_contract_base__'
    Assert-Impact -Name 'Authentication behavior selects consumers without shape changes' -Files @('ShineMusicApi/ShineMusic.Api/Controllers/App/AuthController.cs') -Consumers $true -RequiresCheck $true
    Assert-Impact -Name 'Generator changes select consumers' -Files @('ShineMusicApi/tools/ContractGenerator/ContractGenerator.cs') -Consumers $true -RequiresCheck $true
    Assert-Impact -Name 'Shared unknown configuration keeps conservative coverage' -Files @('shared.config.json', $impactController) -Consumers $true -RequiresCheck $true
    Assert-Impact -Name 'Shared project changes keep conservative coverage' -Files @('ShineMusicApi/ShineMusic.Tests/ShineMusic.Tests.csproj') -Consumers $true -RequiresCheck $true
    Assert-Impact -Name 'Shared non-contract model selects consumers' -Files @('ShineMusicApi/ShineMusic.Model/Entities/Track.cs') -Consumers $true -RequiresCheck $true
    $impactNewController = Join-Path $impactTestRoot $impactController
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($impactNewController))
    [IO.File]::WriteAllText($impactNewController, '// untracked contract source')
    Assert-Impact -Name 'Untracked contract source cannot bypass drift validation' -Files @($impactController) -Consumers $false -RequiresCheck $true
    $impactValidationPath = Join-Path $impactTestRoot $impactTestOutputs[2]
    $impactOriginalValidation = [IO.File]::ReadAllText($impactValidationPath)
    [IO.File]::WriteAllText($impactValidationPath, "export const ApiExampleContract = {};`n")
    Assert-Impact -Name 'Runtime validation change selects consumers' -Files @($impactTestOutputs[2]) -Consumers $true -RequiresCheck $true
    [IO.File]::WriteAllText($impactValidationPath, $impactOriginalValidation)
    [IO.File]::WriteAllText((Join-Path $impactTestRoot $impactTestOutputs[0]), "export interface ApiChanged {}`n")
    Assert-Impact -Name 'Uncommitted output change selects consumers' -Files @($impactController) -Consumers $true -RequiresCheck $true
    $null = Invoke-ImpactTestGit @('add', '--all')
    $null = Invoke-ImpactTestGit @('-c', 'user.name=CI Contract Test', '-c', 'user.email=ci-contract-test@example.invalid', '-c', 'commit.gpgsign=false', 'commit', '--quiet', '--no-verify', '-m', 'Changed contract')
    Assert-Impact -Name 'Committed output change selects consumers relative to original base' -Files @($impactTestOutputs[0]) -Consumers $true -RequiresCheck $true
    [IO.File]::Delete((Join-Path $impactTestRoot $impactTestOutputs[1]))
    Assert-Impact -Name 'Missing generated output selects consumers' -Files @($impactController) -Consumers $true -RequiresCheck $true
    $impactTestSucceeded = $true
    Write-Host "Contract impact regression: $impactTestCount checks passed. No build, database or browser tests were started."
}
finally {
    if ($impactTestSucceeded) {
        $impactResolved = [IO.Path]::GetFullPath($impactTestRoot)
        if ([IO.Path]::GetDirectoryName($impactResolved) -ne $impactTestArtifacts -or [IO.Path]::GetFileName($impactResolved) -notmatch '^[a-f0-9]{32}$') { throw 'Unexpected contract fixture cleanup path.' }
        if ((Get-Item -LiteralPath $impactResolved).Attributes -band [IO.FileAttributes]::ReparsePoint -or @(Get-ChildItem -LiteralPath $impactResolved -Recurse -Force -Attributes ReparsePoint).Count) { throw 'Contract fixture cleanup refuses links.' }
        Remove-Item -LiteralPath $impactResolved -Recurse -Force
    }
    else { Write-Host "Contract impact fixture retained: $impactTestRoot" }
}
