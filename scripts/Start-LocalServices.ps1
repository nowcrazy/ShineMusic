#Requires -Version 5.1
[CmdletBinding()]
param(
    [ValidateSet('api', 'web', 'web-test', 'netease-enhanced')]
    [string[]] $Service = @('api', 'web')
)

$ErrorActionPreference = 'Stop'
$repoRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$logDirectory = Join-Path $repoRoot 'logs/local'
$null = New-Item -ItemType Directory -Path $logDirectory -Force
$apiPort = 5180
$webPort = 5174
$hostsPath = Join-Path $repoRoot 'config/hosts.json'
if (Test-Path -LiteralPath $hostsPath) {
    $localHosts = Get-Content -LiteralPath $hostsPath -Raw | ConvertFrom-Json
    if ($localHosts.local.apiPort) { $apiPort = [int]$localHosts.local.apiPort }
    if ($localHosts.local.webPort) { $webPort = [int]$localHosts.local.webPort }
}
$localApi = "http://127.0.0.1:$apiPort"

function Test-LocalServiceReady {
    param([string] $Name, [string] $Address)
    try {
        $probeAddress = if ($Name -eq 'api') { "$Address/health" } else { $Address }
        $response = Invoke-WebRequest -Uri $probeAddress -UseBasicParsing -TimeoutSec 2
        if ($response.StatusCode -ne 200) { return $false }
        if ($Name -eq 'api') {
            $health = $response.Content | ConvertFrom-Json
            return $null -eq $health.error -and $health.data.status -eq 'ok'
        }
        return $response.Content -match 'ShineMusic|/src/main.ts|/@vite/client'
    } catch { return $false }
}

if ($Service -contains 'api' -or $Service -contains 'netease-enhanced') {
    & (Join-Path $PSScriptRoot 'Start-NeteaseEnhanced.ps1') -InstallDependencies | Format-Table -AutoSize
}

$started = foreach ($name in ($Service | Where-Object { $_ -ne 'netease-enhanced' } | Select-Object -Unique)) {
    $port = if ($name -eq 'api') { $apiPort } elseif ($name -eq 'web-test') { 5175 } else { $webPort }
    $address = "http://127.0.0.1:$port"
    if (Test-LocalServiceReady -Name $name -Address $address) {
        [pscustomobject]@{ Service = $name; ProcessId = $null; Address = $address; Reused = $true }
        continue
    }
    if (Get-NetTCPConnection -LocalPort $port -State Listen -ErrorAction SilentlyContinue) {
        throw "Port $port is occupied by another service. Stop that service before starting $name."
    }
    switch ($name) {
        'api' {
            $command = Get-Command dotnet -CommandType Application -ErrorAction Stop | Select-Object -First 1
            $arguments = @('run', '--project', 'ShineMusicApi/ShineMusic.Api')
            $workingDirectory = $repoRoot
            $logPrefix = 'api-local'
        }
        default {
            $command = Get-Command npm -CommandType Application -ErrorAction Stop | Select-Object -First 1
            $arguments = @('run', 'dev', '--', '--host', '127.0.0.1', '--port', "$port", '--strictPort')
            $workingDirectory = Join-Path $repoRoot 'ShineMusicWeb'
            $logPrefix = if ($name -eq 'web-test') { 'web-test-local' } else { 'web-local' }
        }
    }
    $filePath = $command.Source
    # Windows .cmd launchers need a shell when redirecting output. Encode literals, never interpolate shell input.
    if ([IO.Path]::GetExtension($filePath) -in @('.cmd', '.bat')) {
        $commandLiterals = @($filePath) + $arguments | ForEach-Object { "'" + $_.Replace("'", "''") + "'" }
        $wrapper = '& ' + ($commandLiterals -join ' ') + '; exit $LASTEXITCODE'
        $filePath = (Get-Process -Id $PID).Path
        $arguments = @('-NoProfile', '-NonInteractive', '-EncodedCommand', [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($wrapper)))
    }
    $stdoutPath = Join-Path $logDirectory "$logPrefix.out.log"
    $stderrPath = Join-Path $logDirectory "$logPrefix.err.log"
    $previousApiTarget = $env:SM_DEV_API_TARGET
    try {
        if ($name -ne 'api' -and [string]::IsNullOrWhiteSpace($env:SM_DEV_API_TARGET)) {
            $env:SM_DEV_API_TARGET = $localApi
        }
        $process = Start-Process -FilePath $filePath -ArgumentList $arguments -WorkingDirectory $workingDirectory `
            -RedirectStandardOutput $stdoutPath -RedirectStandardError $stderrPath -WindowStyle Hidden -PassThru
    } finally { $env:SM_DEV_API_TARGET = $previousApiTarget }
    $ready = $false
    $clock = [Diagnostics.Stopwatch]::StartNew()
    while ($clock.Elapsed.TotalSeconds -lt 120) {
        $process.Refresh()
        if ($process.HasExited) { throw "$name exited before becoming ready. Check $stderrPath and $stdoutPath" }
        if (Test-LocalServiceReady -Name $name -Address $address) { $ready = $true; break }
        Start-Sleep -Milliseconds 300
    }
    if (-not $ready) {
        # Only terminate the process tree created by this startup attempt.
        & (Join-Path $env:SystemRoot 'System32/taskkill.exe') /PID $process.Id /T /F *> $null
        throw "$name did not become ready within 120 seconds. Check $stderrPath and $stdoutPath"
    }
    [pscustomobject]@{
        Service = $name; ProcessId = $process.Id; Address = $address; Reused = $false
        Stdout = $stdoutPath; Stderr = $stderrPath
    }
}

$started | Format-Table -AutoSize
