#Requires -Version 5.1
[CmdletBinding()]
param(
    [ValidateRange(1, 65535)][int] $Port = 3001,
    [switch] $InstallDependencies
)

$ErrorActionPreference = 'Stop'
$repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$sourceDirectory = Join-Path $repoRoot 'services/netease-enhanced/upstream'
$appPath = Join-Path $sourceDirectory 'app.js'
if (-not (Test-Path -LiteralPath $appPath)) { throw "Missing api-enhanced source: $appPath" }
$node = (Get-Command node -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
$nodeVersion = & $node -p 'parseInt(process.versions.node)'
if ($LASTEXITCODE -ne 0 -or [int]$nodeVersion -lt 22) { throw 'api-enhanced requires Node.js 22 or newer.' }

function Test-EnhancedReady {
    try {
        $response = Invoke-WebRequest -Uri "http://127.0.0.1:$Port/" -UseBasicParsing -TimeoutSec 2
        return $response.StatusCode -eq 200 -and $response.Content -match 'NeteaseCloudMusicApi|api-enhanced'
    } catch { return $false }
}

if (Test-EnhancedReady) {
    return [pscustomobject]@{ Service = 'netease-enhanced'; Address = "http://127.0.0.1:$Port"; Reused = $true }
}
$listener = Get-NetTCPConnection -LocalPort $Port -State Listen -ErrorAction SilentlyContinue
if ($listener) { throw "Port $Port is occupied by another service; select a free port and update SourceDownload:NeteaseEnhanced:BaseUrl." }

if ($InstallDependencies) {
    $npx = (Get-Command npx -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
    Push-Location $sourceDirectory
    try {
        & $npx --yes pnpm@9.15.9 install --frozen-lockfile --prod --ignore-scripts
        if ($LASTEXITCODE -ne 0) { throw 'api-enhanced dependency installation failed.' }
    } finally { Pop-Location }
}
if (-not (Test-Path -LiteralPath (Join-Path $sourceDirectory 'node_modules/express'))) {
    throw 'Dependencies are missing. Run scripts/Start-NeteaseEnhanced.ps1 -InstallDependencies first.'
}

$logDirectory = Join-Path $repoRoot 'logs/local'
$null = New-Item -ItemType Directory -Path $logDirectory -Force
$stdoutPath = Join-Path $logDirectory 'netease-enhanced.out.log'
$stderrPath = Join-Path $logDirectory 'netease-enhanced.err.log'
$priorHost = $env:HOST
$priorPort = $env:PORT
$priorNodeEnvironment = $env:NODE_ENV
$priorGeneralUnblock = $env:ENABLE_GENERAL_UNBLOCK
try {
    $env:HOST = '127.0.0.1'
    $env:PORT = [string]$Port
    $env:NODE_ENV = 'production'
    $env:ENABLE_GENERAL_UNBLOCK = 'false'
    $sourceProcess = Start-Process -FilePath $node -ArgumentList @('app.js') -WorkingDirectory $sourceDirectory `
        -RedirectStandardOutput $stdoutPath -RedirectStandardError $stderrPath -WindowStyle Hidden -PassThru
} finally {
    $env:HOST = $priorHost
    $env:PORT = $priorPort
    $env:NODE_ENV = $priorNodeEnvironment
    $env:ENABLE_GENERAL_UNBLOCK = $priorGeneralUnblock
}

$clock = [Diagnostics.Stopwatch]::StartNew()
while ($clock.Elapsed.TotalSeconds -lt 60) {
    $sourceProcess.Refresh()
    if ($sourceProcess.HasExited) { throw "api-enhanced exited before becoming ready. Check $stderrPath" }
    if (Test-EnhancedReady) {
        return [pscustomobject]@{
            Service = 'netease-enhanced'; ProcessId = $sourceProcess.Id
            Address = "http://127.0.0.1:$Port"; Reused = $false
            Stdout = $stdoutPath; Stderr = $stderrPath
        }
    }
    Start-Sleep -Milliseconds 300
}
Stop-Process -Id $sourceProcess.Id -ErrorAction SilentlyContinue
throw "api-enhanced did not become ready within 60 seconds. Check $stderrPath"
