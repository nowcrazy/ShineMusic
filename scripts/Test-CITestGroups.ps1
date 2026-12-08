#Requires -Version 7.0
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$groupTestRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
. (Join-Path $PSScriptRoot 'CI-TestGroups.ps1')
$groupTestArtifacts = Join-Path ([IO.Path]::GetTempPath()) 'shinemusic-ci-group-tests'
$groupTestFixture = Join-Path $groupTestArtifacts ([guid]::NewGuid().ToString('N'))
$groupTestPassed = 0
$groupTestSucceeded = $false

function Assert-GroupTest {
    param([string] $Name, [bool] $Condition)
    if (-not $Condition) { throw "CI test-group regression failed: $Name" }
    $script:groupTestPassed++
    Write-Host "[GROUP TEST PASS] $Name"
}

function Assert-GroupTestThrows {
    param([string] $Name, [scriptblock] $Action, [string] $ExpectedMessage)
    $caught = $false
    try { $null = & $Action }
    catch {
        if ($_.Exception.Message -notlike $ExpectedMessage) { throw }
        $caught = $true
    }
    Assert-GroupTest -Name $Name -Condition $caught
}

function Write-GroupTestSource {
    param([string] $ClassName, [string] $Attribute = 'Fact')
    $path = Join-Path $groupTestFixture "ShineMusicApi/ShineMusic.Tests/Rules/$ClassName.cs"
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($path))
    [IO.File]::WriteAllText($path, "namespace ShineMusic.Tests.Rules;`npublic sealed class $ClassName`n{`n    [$Attribute]`n    public void Check() { }`n}`n")
    return $path
}

function Write-GroupTestManifest {
    param([switch] $Stale, [switch] $Duplicate)
    $manifest = [ordered]@{
        version = 1
        groups = [ordered]@{
            fast = @('ShineMusic.Tests.Rules.FooTests')
            source = @('ShineMusic.Tests.Rules.FooTestsExtraTests')
            media = @('ShineMusic.Tests.Rules.OtherTests')
        }
        paths = @(@{pattern = '^ShineMusicApi/ShineMusic.Service/Source\.cs$'; groups = @('source')})
    }
    if ($Stale) { $manifest.groups.source += 'ShineMusic.Tests.Rules.GhostTests' }
    if ($Duplicate) { $manifest.groups.source += 'ShineMusic.Tests.Rules.FooTests' }
    $manifest | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $groupTestFixture 'scripts/ci-test-groups.json')
}

try {
    # Validate the real inventory as well as the isolated selection behavior.
    # Unclassified newly added tests remain safe through full fallback; report
    # them explicitly rather than treating quick coverage as complete.
    $actual = Test-CITestGroups -Root $groupTestRoot
    Assert-GroupTest -Name 'Repository manifest references existing, uniquely classified test classes' -Condition ($actual.inventory.Count -gt 0)
    if ($actual.unclassified.Count -gt 0) {
        Write-Warning ('Unclassified repository tests force full backend coverage: ' + ($actual.unclassified -join ', '))
        $actualSelection = Get-CIBackendSelection -Root $groupTestRoot
        Assert-GroupTest -Name 'Unclassified repository tests cannot receive a quick-only result' -Condition $actualSelection.full
    }

    [void][IO.Directory]::CreateDirectory((Join-Path $groupTestFixture 'scripts'))
    $null = Write-GroupTestSource -ClassName 'FooTests' -Attribute 'CustomFact'
    $null = Write-GroupTestSource -ClassName 'FooTestsExtraTests' -Attribute 'FfmpegTheory'
    $null = Write-GroupTestSource -ClassName 'OtherTests' -Attribute 'Theory'
    Write-GroupTestManifest

    $inventory = Test-CITestGroups -Root $groupTestFixture
    Assert-GroupTest -Name 'Custom Fact and Theory attributes are inventoried' -Condition ($inventory.inventory.Count -eq 3 -and $inventory.unclassified.Count -eq 0)

    $selection = Get-CIBackendSelection -Root $groupTestFixture
    Assert-GroupTest -Name 'No changed backend path selects only the explicit fast group' -Condition (-not $selection.full -and ($selection.groups -join ',') -eq 'fast')
    Assert-GroupTest -Name 'Quick filter keeps non-scale boundary and method separator' -Condition ($selection.filter -ceq '(FullyQualifiedName~ShineMusic.Tests.Rules.FooTests.)&Category!=Scale')
    Assert-GroupTest -Name 'Class-name prefix does not select FooTestsExtraTests' -Condition (-not $selection.filter.Contains('FooTestsExtraTests') -and $selection.filter.Contains('FooTests.'))

    $selection = Get-CIBackendSelection -Root $groupTestFixture -ChangedFiles @('ShineMusicApi/ShineMusic.Service/Source.cs')
    Assert-GroupTest -Name 'Mapped source adds its domain and retains fast checks' -Condition (-not $selection.full -and ($selection.groups -join ',') -eq 'fast,source' -and $selection.filter.Contains('FooTestsExtraTests.') -and -not $selection.filter.Contains('OtherTests.'))

    $selection = Get-CIBackendSelection -Root $groupTestFixture -ChangedFiles @('ShineMusicApi\ShineMusic.Tests\Rules\OtherTests.cs')
    Assert-GroupTest -Name 'Changed test executes its domain even with Windows separators' -Condition (-not $selection.full -and ($selection.groups -join ',') -eq 'fast,media' -and $selection.filter.Contains('OtherTests.'))

    foreach ($path in @(
        'ShineMusicApi/ShineMusic.Service/Unmapped.cs',
        'ShineMusicApi/ShineMusic.Tests/Rules/DeletedTests.cs',
        'ShineMusicApi/ShineMusic.Tests/Infrastructure/SharedHelper.cs',
        'ShineMusicApi/ShineMusic.Tests/Fixtures/sample.json',
        'ShineMusicApi/ShineMusic.Tests/ShineMusic.Tests.csproj'
    )) {
        $selection = Get-CIBackendSelection -Root $groupTestFixture -ChangedFiles @($path)
        Assert-GroupTest -Name "Unmapped or shared path retains full non-scale coverage: $path" -Condition ($selection.full -and $selection.filter -ceq 'Category!=Scale' -and ($selection.groups -join ',') -eq 'full')
    }

    $selection = Get-CIBackendSelection -Root $groupTestFixture -ChangedFiles @('ShineMusicApp/src/example.ts', 'ShineMusicApi/README.md')
    Assert-GroupTest -Name 'Frontend and backend documentation do not expand backend groups' -Condition (-not $selection.full -and ($selection.groups -join ',') -eq 'fast')

    $newTest = Write-GroupTestSource -ClassName 'NewTests'
    try {
        $selection = Get-CIBackendSelection -Root $groupTestFixture -ChangedFiles @('ShineMusicApi/ShineMusic.Service/Source.cs')
        Assert-GroupTest -Name 'New unclassified tests are reported and force full coverage' -Condition ($selection.full -and $selection.filter -ceq 'Category!=Scale' -and ($selection.unclassified -join ',') -eq 'ShineMusic.Tests.Rules.NewTests')
    }
    finally { [IO.File]::Delete($newTest) }
    $qualifiedTest = Write-GroupTestSource -ClassName 'QualifiedTests' -Attribute 'global::Xunit.Fact'
    try {
        $selection = Get-CIBackendSelection -Root $groupTestFixture
        Assert-GroupTest -Name 'Qualified xUnit attributes cannot escape inventory' -Condition ($selection.full -and 'ShineMusic.Tests.Rules.QualifiedTests' -in $selection.unclassified)
    }
    finally { [IO.File]::Delete($qualifiedTest) }

    Write-GroupTestManifest -Stale
    Assert-GroupTestThrows -Name 'Removed or renamed manifest test classes are rejected' -Action { Test-CITestGroups -Root $groupTestFixture } -ExpectedMessage 'Stale CI test-class entry:*GhostTests'
    Write-GroupTestManifest -Duplicate
    Assert-GroupTestThrows -Name 'Duplicate base-group membership is rejected' -Action { Test-CITestGroups -Root $groupTestFixture } -ExpectedMessage 'Test class has multiple base groups:*FooTests'
    Write-GroupTestManifest

    $unsupportedTest = Join-Path $groupTestFixture 'ShineMusicApi/ShineMusic.Tests/Rules/Unsupported.cs'
    [IO.File]::WriteAllText($unsupportedTest, "namespace ShineMusic.Tests.Rules;`npublic sealed class UnconventionalName`n{`n[Fact] public void Check() { }`n}`n")
    try {
        Assert-GroupTestThrows -Name 'Unsupported test layout is rejected instead of silently skipped' -Action { Test-CITestGroups -Root $groupTestFixture } -ExpectedMessage 'Unsupported test-class layout;*Unsupported.cs'
    }
    finally { [IO.File]::Delete($unsupportedTest) }

    $groupTestSucceeded = $true
    Write-Host "CI test-group regression: $groupTestPassed checks passed. No build, database, media or application tests were started."
}
finally {
    if ($groupTestSucceeded -and (Test-Path -LiteralPath $groupTestFixture)) {
        $fixturePath = [IO.Path]::GetFullPath($groupTestFixture)
        if ([IO.Path]::GetDirectoryName($fixturePath) -ne [IO.Path]::GetFullPath($groupTestArtifacts) -or
            [IO.Path]::GetFileName($fixturePath) -notmatch '^[a-f0-9]{32}$') {
            throw 'Unexpected CI test-group fixture path; cleanup refused.'
        }
        $fixtureLinks = @(Get-ChildItem -LiteralPath $fixturePath -Recurse -Force -Attributes ReparsePoint)
        if ((Get-Item -LiteralPath $fixturePath).Attributes -band [IO.FileAttributes]::ReparsePoint -or $fixtureLinks.Count) {
            throw 'Unexpected link in CI test-group fixture; cleanup refused.'
        }
        Remove-Item -LiteralPath $fixturePath -Recurse -Force
        Write-Host 'Removed successful CI test-group fixture.'
    }
    elseif (Test-Path -LiteralPath $groupTestFixture) {
        Write-Warning "Failed CI test-group fixture retained for diagnosis: $groupTestFixture"
    }
}
