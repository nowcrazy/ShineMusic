#Requires -Version 5.1
<#
.SYNOPSIS
Starts the standard HBuilder base before HBuilderX connects its debugger.
.DESCRIPTION
Workaround for nativeResetWXBridge failures during a cold debugger launch.
Does not reinstall the base, clear app data, or change application resources.
#>
[CmdletBinding()]
param(
    [string] $AdbPath,
    [string] $Device
)

$ErrorActionPreference = 'Stop'
if (-not $AdbPath) {
    $command = Get-Command adb -CommandType Application -ErrorAction SilentlyContinue
    if ($command) { $AdbPath = $command.Source }
    else {
        $candidates = @('C:\Mumu\MuMuPlayer\nx_main\adb.exe', 'C:\HBuilderX\plugins\launcher-tools\tools\adbs\adb.exe')
        $AdbPath = $candidates | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
    }
}
if (-not $AdbPath -or -not (Test-Path -LiteralPath $AdbPath)) { throw 'ADB not found. Supply -AdbPath.' }
if (-not $Device) {
    $devices = @(& $AdbPath devices | Where-Object { $_ -match '^\S+\s+device$' } | ForEach-Object { ($_ -split '\s+')[0] })
    if ($devices.Count -ne 1) { throw 'Connect one device, or select it with -Device.' }
    $Device = $devices[0]
}
$adbArguments = @('-s', $Device)
$result = & $AdbPath @adbArguments shell am start -n io.dcloud.HBuilder/io.dcloud.PandoraEntry 2>&1
if ($LASTEXITCODE -ne 0 -or "$result" -match 'Error:') { throw "Unable to start the installed HBuilder base: $result" }

$deadline = [DateTime]::UtcNow.AddSeconds(30)
do {
    $appProcessId = ((& $AdbPath @adbArguments shell pidof io.dcloud.HBuilder) -join '').Trim()
    if ($appProcessId -match '^\d+$') {
        $maps = & $AdbPath @adbArguments shell run-as io.dcloud.HBuilder cat "/proc/$appProcessId/maps" 2>&1
        if ($LASTEXITCODE -eq 0 -and ($maps -match 'libweexcore\.so')) {
            Write-Host "HBuilder base ready on $Device (PID $appProcessId); libweexcore.so is loaded."
            Write-Host 'Keep the base open, then run the project from HBuilderX.'
            return
        }
    }
    Start-Sleep -Milliseconds 500
} while ([DateTime]::UtcNow -lt $deadline)
throw 'Could not confirm Weex initialization within 30 seconds. Inspect adb logcat; no app data was cleared.'
