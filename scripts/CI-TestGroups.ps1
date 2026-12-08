#Requires -Version 7.0

function Test-CITestGroups {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string] $Root)

    $groupRoot = [IO.Path]::GetFullPath($Root)
    $manifest = Get-Content -LiteralPath (Join-Path $groupRoot 'scripts/ci-test-groups.json') -Raw | ConvertFrom-Json
    if ($manifest.version -ne 1 -or -not $manifest.groups.fast) { throw 'Unsupported or empty CI test-group manifest.' }
    $inventory = @{}
    $testRoot = Join-Path $groupRoot 'ShineMusicApi/ShineMusic.Tests'
    if (-not (Test-Path -LiteralPath $testRoot)) { throw 'CI test-group classification requires the backend test sources.' }
    foreach ($file in Get-ChildItem -LiteralPath $testRoot -Recurse -Filter '*.cs') {
        if ($file.FullName -match '[\\/](bin|obj)[\\/]') { continue }
        $source = Get-Content -LiteralPath $file.FullName -Raw
        # Include custom xUnit attributes such as FfmpegTheory. This deliberately
        # rejects unsupported layouts instead of silently dropping their tests.
        if ($source -notmatch '\[(?:global::)?(?:\w+\.)*\w*(?:Fact|Theory)(?:Attribute)?\b') { continue }
        $namespace = [regex]::Match($source, '(?m)^namespace\s+([\w.]+)').Groups[1].Value
        $classes = @([regex]::Matches($source, '(?m)^public\s+(?:(?:sealed|partial|abstract)\s+)*class\s+(\w+Tests)\b'))
        if (-not $namespace -or $classes.Count -ne 1) {
            throw "Unsupported test-class layout; extend CI discovery before using quick selection: $($file.Name)"
        }
        $className = $namespace + '.' + $classes[0].Groups[1].Value
        if ($inventory.ContainsKey($className)) { throw "Duplicate CI test-class declaration: $className" }
        $inventory[$className] = [IO.Path]::GetRelativePath($groupRoot, $file.FullName).Replace('\', '/')
    }
    $membership = @{}
    foreach ($group in $manifest.groups.PSObject.Properties) {
        foreach ($className in $group.Value) {
            if ($className -notmatch '^ShineMusic\.Tests\.[\w.]+$') { throw "Invalid CI test-class name: $className" }
            if (-not $inventory.ContainsKey($className)) { throw "Stale CI test-class entry: $className" }
            if ($membership.ContainsKey($className)) { throw "Test class has multiple base groups: $className" }
            $membership[$className] = $group.Name
        }
    }
    foreach ($mapping in $manifest.paths) {
        foreach ($groupName in $mapping.groups) {
            if ($groupName -notin $manifest.groups.PSObject.Properties.Name) { throw "Unknown mapped CI test group: $groupName" }
        }
        $null = [regex]::new($mapping.pattern)
    }
    return [pscustomobject]@{
        manifest = $manifest
        inventory = $inventory
        membership = $membership
        unclassified = @($inventory.Keys | Where-Object { -not $membership.ContainsKey($_) } | Sort-Object)
    }
}

function Get-CIBackendSelection {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string] $Root,
        [AllowEmptyCollection()][string[]] $ChangedFiles = @()
    )

    $classification = Test-CITestGroups -Root $Root
    $selectedGroups = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    [void]$selectedGroups.Add('fast')
    # Newly added tests cannot quietly disappear from a quick run. They remain
    # executable through the full filter until the inventory is reviewed.
    $useFull = $classification.unclassified.Count -gt 0
    foreach ($changedFile in $ChangedFiles) {
        $path = $changedFile.Replace('\', '/')
        if ($path -notmatch '^ShineMusicApi/' -or $path -match '\.md$') { continue }
        if ($path -match '^ShineMusicApi/ShineMusic.Tests/') {
            $classes = @($classification.inventory.Keys | Where-Object { $classification.inventory[$_] -ceq $path })
            if ($classes.Count -eq 0) {
                # Helpers, fixtures, project files and deleted tests may affect
                # multiple groups. A missing source never becomes a no-op.
                $useFull = $true
            }
            foreach ($className in $classes) {
                if ($classification.membership.ContainsKey($className)) {
                    [void]$selectedGroups.Add($classification.membership[$className])
                }
                else { $useFull = $true }
            }
            continue
        }
        $matched = $false
        foreach ($mapping in $classification.manifest.paths) {
            if ($path -cmatch $mapping.pattern) {
                $matched = $true
                foreach ($groupName in $mapping.groups) { [void]$selectedGroups.Add($groupName) }
            }
        }
        if (-not $matched) { $useFull = $true }
    }
    $groups = @($selectedGroups | Sort-Object)
    $filter = 'Category!=Scale'
    if (-not $useFull) {
        $classes = @($classification.membership.Keys | Where-Object { $classification.membership[$_] -in $groups } | Sort-Object)
        if ($classes.Count -eq 0) { throw 'Quick CI selected no test classes.' }
        # xUnit's FullyQualifiedName includes the method. The trailing dot is a
        # class boundary: FooTests must not also select FooTestsExtra.
        $classFilter = ($classes | ForEach-Object { 'FullyQualifiedName~' + $_ + '.' }) -join '|'
        $filter = "($classFilter)&Category!=Scale"
    }
    return [pscustomobject]@{
        filter = $filter
        groups = [string[]]$(if ($useFull) { @('full') } else { $groups })
        full = $useFull
        unclassified = @($classification.unclassified)
    }
}
