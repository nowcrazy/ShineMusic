# Requires Android SDK Command-Line Tools (apkanalyzer on PATH) and PowerShell 7.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Apk,
    [Parameter(Mandatory)][uri]$Origin,
    [string]$AppDist = (Join-Path $PSScriptRoot '../dist/build/app')
)
$ErrorActionPreference = 'Stop'
if (!$Origin.IsAbsoluteUri -or $Origin.Scheme -ne 'https' -or $Origin.IsLoopback -or
    $Origin.UserInfo -or $Origin.PathAndQuery -ne '/' -or $Origin.Fragment -or
    $Origin.Host.TrimEnd('.') -eq 'your-node.example.ts.net' -or $Origin.Host -match '(^|\.)(invalid|localhost)\.?$') {
    throw 'Specify the intended production HTTPS origin. Local addresses and CI placeholders are not release targets.'
}
$expected = $Origin.GetLeftPart([UriPartial]::Authority)
$manifest = Get-Content -LiteralPath (Join-Path $AppDist 'manifest.json') -Raw | ConvertFrom-Json
$android = $manifest.plus.distribute.google
if ($android.usesCleartextTraffic -isnot [bool] -or $android.usesCleartextTraffic -or !$android.packagename) {
    throw 'Expected a release build with usesCleartextTraffic=false.'
}
$service = Join-Path $AppDist 'app-service.js'
$scriptText = Get-Content -LiteralPath $service -Raw
if (!$scriptText.Contains('"' + $expected + '"') -and !$scriptText.Contains("'" + $expected + "'")) {
    throw 'The compiled app service does not contain the expected HTTPS origin.'
}

$file = (Get-Item -LiteralPath $Apk).FullName
$xmlText = & apkanalyzer manifest print $file
if ($LASTEXITCODE -ne 0) { throw 'apkanalyzer could not read the Android manifest.' }
[xml]$xml = $xmlText -join [Environment]::NewLine
$ns = 'http://schemas.android.com/apk/res/android'
$application = $xml.manifest.application
if ($xml.manifest.package -cne $android.packagename -or
    $application.GetAttribute('usesCleartextTraffic', $ns) -cne 'false' -or
    $application.GetAttribute('debuggable', $ns) -eq 'true') {
    throw 'APK package name, cleartext policy, or debug flag does not match the release configuration.'
}
if ($application.HasAttribute('networkSecurityConfig', $ns)) {
    throw 'The APK overrides the manifest network policy. Inspect the packaged network security configuration before release.'
}

# Ensure the service in the APK matches the verified CLI output, not a stale debug build.
$zip = [IO.Compression.ZipFile]::OpenRead($file)
try {
    $entry = $zip.GetEntry("assets/apps/$($manifest.id)/www/app-service.js")
    if (!$entry) { throw 'Cannot verify packaged app-service.js. Check the app ID and package format.' }
    $stream = $entry.Open()
    try { $actual = (Get-FileHash -InputStream $stream -Algorithm SHA256).Hash }
    finally { $stream.Dispose() }
    if ($actual -ne (Get-FileHash -LiteralPath $service -Algorithm SHA256).Hash) {
        throw 'The packaged app service differs from the verified CLI output.'
    }
} finally { $zip.Dispose() }
Write-Output 'Release APK package, network policy, and app service verified.'
