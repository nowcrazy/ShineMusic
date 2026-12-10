#Requires -Version 7.0

function Invoke-CIContractGit {
    param([string] $Root, [string[]] $Arguments)
    $impactStart = [Diagnostics.ProcessStartInfo]::new()
    $impactStart.FileName = 'git'
    $impactStart.WorkingDirectory = $Root
    $impactStart.UseShellExecute = $false
    $impactStart.RedirectStandardOutput = $true
    $impactStart.RedirectStandardError = $true
    $impactStart.StandardOutputEncoding = [Text.UTF8Encoding]::new($false)
    foreach ($impactArgument in $Arguments) { $impactStart.ArgumentList.Add($impactArgument) }
    $impactProcess = [Diagnostics.Process]::new()
    $impactProcess.StartInfo = $impactStart
    try {
        if (-not $impactProcess.Start()) { throw 'Cannot start contract comparison.' }
        $impactOutput = $impactProcess.StandardOutput.ReadToEndAsync()
        $impactError = $impactProcess.StandardError.ReadToEndAsync()
        if (-not $impactProcess.WaitForExit(10000)) {
            $impactProcess.Kill($true)
            $impactProcess.WaitForExit()
            throw 'Contract comparison exceeded 10 seconds.'
        }
        [Threading.Tasks.Task]::WhenAll([Threading.Tasks.Task[]]@($impactOutput, $impactError)).GetAwaiter().GetResult()
        return [pscustomobject]@{ exitCode = $impactProcess.ExitCode; output = $impactOutput.GetAwaiter().GetResult() }
    }
    finally { $impactProcess.Dispose() }
}

function Get-CIContractImpact {
    <#
    Planning never generates contracts or copies a checkout. The generated files
    are a comparison baseline only: when requiresCheck is true the existing
    ContractGenerator --check MUST succeed on this same source stamp before a
    skipped-consumer plan may pass. This catches forgotten generated updates.
    A successful API-only invocation is not a successful complete plan.
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string] $Root,
        [Parameter(Mandatory)][string] $BaseRef,
        [AllowEmptyCollection()][string[]] $ChangedFiles = @()
    )

    $impactFiles = @($ChangedFiles | ForEach-Object { $_.Replace('\', '/') })
    $impactShared = @($impactFiles | Where-Object {
        $_ -notmatch '\.md$|^docs/' -and (
            $_ -notmatch '^(ShineMusicApi|ShineMusicApp|ShineMusicWeb)/' -or
            $_ -match '(^|/)(Directory\.(Build|Packages)\.[^/]+|global\.json|NuGet\.Config)$|\.(csproj|slnx|props|targets)$'
        )
    })
    if ($impactShared.Count -gt 0) {
        return [pscustomobject]@{ consumers = $true; requiresCheck = $true; reason = 'Shared configuration or an unclassified source path requires conservative consumer coverage.' }
    }
    $impactGenerated = @(
        'ShineMusicApp/src/types/api.generated.ts', 'ShineMusicWeb/src/types/api.generated.ts',
        'ShineMusicApp/src/types/api.validation.generated.ts', 'ShineMusicWeb/src/types/api.validation.generated.ts'
    )
    $impactSources = @($impactFiles | Where-Object {
        $_ -match '^ShineMusicApi/(ShineMusic.Model/|ShineMusic.Api/Controllers/|ShineMusic.Service/TokenService\.cs$|tools/ContractGenerator/)'
    })
    $impactOutputsChanged = @($impactFiles | Where-Object { $_ -in $impactGenerated }).Count -gt 0
    if ($impactSources.Count -eq 0 -and -not $impactOutputsChanged) {
        return [pscustomobject]@{ consumers = $false; requiresCheck = $false; reason = 'No contract source or generated contract changes.' }
    }

    # These changes can alter consumer behavior without altering record shapes.
    if (@($impactSources | Where-Object {
        $_ -match '/TokenService\.cs$|/tools/ContractGenerator/|/Controllers/.*(Auth|Session|Token|Stream|Playback|OriginalAudio|UserUpload|Permission|Account|User)' -or
        ($_ -match '^ShineMusicApi/ShineMusic.Model/' -and $_ -notmatch '^ShineMusicApi/ShineMusic.Model/Contracts/')
    }).Count -gt 0) {
        return [pscustomobject]@{ consumers = $true; requiresCheck = $true; reason = 'Contract generator, shared model or consumer-sensitive authentication, playback or upload behavior changed.' }
    }

    try {
        $impactBase = Invoke-CIContractGit -Root $Root -Arguments @('merge-base', 'HEAD', $BaseRef)
        $impactCommit = $impactBase.output.Trim()
        if ($impactBase.exitCode -ne 0 -or $impactCommit -notmatch '^[a-fA-F0-9]{40,64}$') { throw 'Cannot resolve contract comparison base.' }
        $impactCurrentOutputs = [Collections.Generic.List[string]]::new()
        foreach ($impactFile in $impactGenerated) {
            $impactPath = Join-Path $Root $impactFile
            if (-not [IO.File]::Exists($impactPath)) { throw 'Generated contract output is missing.' }
            $impactPrevious = Invoke-CIContractGit -Root $Root -Arguments @('show', "${impactCommit}:$impactFile")
            if ($impactPrevious.exitCode -ne 0) { throw 'Generated contract baseline is missing.' }
            $impactCurrent = [IO.File]::ReadAllText($impactPath).Replace("`r`n", "`n").Replace("`r", "`n")
            $impactBaseline = $impactPrevious.output.Replace("`r`n", "`n").Replace("`r", "`n")
            if ($impactCurrent -cne $impactBaseline) {
                return [pscustomobject]@{ consumers = $true; requiresCheck = $true; reason = 'Generated contract output differs from the comparison base.' }
            }
            $impactCurrentOutputs.Add($impactCurrent)
        }
        if ($impactCurrentOutputs[0] -cne $impactCurrentOutputs[1]) { throw 'App and Web generated contracts disagree.' }
        if ($impactCurrentOutputs[2] -cne $impactCurrentOutputs[3]) { throw 'App and Web generated validators disagree.' }
        return [pscustomobject]@{
            consumers = $false; requiresCheck = $true
            reason = 'Generated contracts match the comparison base; consumer checks may be skipped only after ContractGenerator --check succeeds for this source stamp.'
        }
    }
    catch {
        return [pscustomobject]@{ consumers = $true; requiresCheck = $true; reason = 'Contract impact could not be established; conservatively select all consumers.' }
    }
}
