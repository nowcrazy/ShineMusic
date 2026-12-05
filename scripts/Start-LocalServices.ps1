#Requires -Version 5.1
[CmdletBinding()]
param(
    [ValidateSet('api', 'web', 'web-test')]
    [string[]] $Service = @('api', 'web')
)

$ErrorActionPreference = 'Stop'
$repoRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$logDirectory = Join-Path $repoRoot 'logs/local'
$null = New-Item -ItemType Directory -Path $logDirectory -Force

$started = foreach ($name in $Service) {
    switch ($name) {
        'api' {
            $command = Get-Command dotnet -CommandType Application -ErrorAction Stop
            $filePath = $command.Source
            $arguments = @('run', '--project', 'ShineMusicApi/ShineMusic.Api')
            $workingDirectory = $repoRoot
            $logPrefix = 'api-local'
        }
        'web' {
            $command = Get-Command npm -CommandType Application -ErrorAction Stop
            $filePath = $command.Source
            $arguments = @('run', 'dev')
            $workingDirectory = Join-Path $repoRoot 'ShineMusicWeb'
            $logPrefix = 'web-local'
        }
        'web-test' {
            $command = Get-Command npm -CommandType Application -ErrorAction Stop
            $filePath = $command.Source
            $arguments = @('run', 'dev', '--', '--host', '127.0.0.1', '--port', '5175', '--strictPort')
            $workingDirectory = Join-Path $repoRoot 'ShineMusicWeb'
            $logPrefix = 'web-test-local'
        }
    }

    $stdoutPath = Join-Path $logDirectory "$logPrefix.out.log"
    $stderrPath = Join-Path $logDirectory "$logPrefix.err.log"
    $process = Start-Process `
        -FilePath $filePath `
        -ArgumentList $arguments `
        -WorkingDirectory $workingDirectory `
        -RedirectStandardOutput $stdoutPath `
        -RedirectStandardError $stderrPath `
        -WindowStyle Hidden `
        -PassThru

    [pscustomobject]@{
        Service = $name
        ProcessId = $process.Id
        Stdout = $stdoutPath
        Stderr = $stderrPath
    }
}

$started | Format-Table -AutoSize
