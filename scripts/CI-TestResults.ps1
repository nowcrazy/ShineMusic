#Requires -Version 7.0
# Shared by local preflight and hosted CI. Never print TRX StdOut/StdErr.

function ConvertTo-CITestLogText {
    param([AllowNull()][string] $Value)
    if ($null -eq $Value) { return '' }
    $text = [regex]::Replace($Value, '\x1B\[[0-?]*[ -/]*[@-~]', '')
    $text = [regex]::Replace($text, '\x1B\][^\x07\x1B]*(?:\x07|\x1B\\)', '')
    $text = $text.Replace("`r`n", '\n').Replace("`r", '\n').Replace("`n", '\n').Replace("`t", '\t')
    # Keep every field on its prefixed log line; strip terminal and bidi controls.
    return [regex]::Replace($text, '[\p{Cc}\p{Cf}\p{Zl}\p{Zp}]', '')
}

function Read-CITestResults {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string] $Path)

    $fullPath = [IO.Path]::GetFullPath($Path)
    $safePath = ConvertTo-CITestLogText $fullPath
    if (-not [IO.File]::Exists($fullPath)) { throw "Test report is missing: $safePath" }
    $reader = $null
    $stream = $null
    try {
        $settings = [Xml.XmlReaderSettings]::new()
        $settings.DtdProcessing = [Xml.DtdProcessing]::Prohibit
        $settings.XmlResolver = $null
        $settings.MaxCharactersInDocument = 128MB
        $stream = [IO.File]::OpenRead($fullPath)
        $reader = [Xml.XmlReader]::Create($stream, $settings)
        $document = [Xml.XmlDocument]::new()
        $document.XmlResolver = $null
        $document.Load($reader)
    }
    catch {
        # Parser errors can contain report contents, including captured credentials.
        throw "Test report is unreadable or invalid or unsafe XML (contents suppressed): $safePath"
    }
    finally {
        if ($null -ne $reader) { try { $reader.Dispose() } catch { } }
        if ($null -ne $stream) { try { $stream.Dispose() } catch { } }
    }

    $summary = $document.SelectSingleNode('/*[local-name()="TestRun"]/*[local-name()="ResultSummary"]')
    $counterNodes = $document.SelectNodes('/*[local-name()="TestRun"]/*[local-name()="ResultSummary"]/*[local-name()="Counters"]')
    if ($counterNodes.Count -ne 1) { throw "Test report has missing or invalid TRX counters: $safePath" }
    $counts = @{}
    foreach ($name in @('total', 'executed', 'passed', 'failed', 'notExecuted')) {
        [long]$value = 0
        if (-not [long]::TryParse($counterNodes[0].GetAttribute($name), [Globalization.NumberStyles]::None, [Globalization.CultureInfo]::InvariantCulture, [ref]$value)) {
            throw "Test report has missing or invalid TRX counters: $safePath"
        }
        $counts[$name] = $value
    }
    if ($counts.executed -gt $counts.total -or $counts.passed -gt $counts.executed -or
        $counts.failed -gt ($counts.executed - $counts.passed) -or $counts.notExecuted -gt ($counts.total - $counts.executed)) {
        throw "Test report has inconsistent or invalid TRX counters: $safePath"
    }
    $failures = @(
        foreach ($result in $document.SelectNodes('/*[local-name()="TestRun"]/*[local-name()="Results"]//*[local-name()="UnitTestResult"]')) {
            if ($result.GetAttribute('outcome') -in @('Passed', 'NotExecuted')) { continue }
            $message = $result.SelectSingleNode('./*[local-name()="Output"]/*[local-name()="ErrorInfo"]/*[local-name()="Message"]')
            $stack = $result.SelectSingleNode('./*[local-name()="Output"]/*[local-name()="ErrorInfo"]/*[local-name()="StackTrace"]')
            [pscustomobject]@{
                Name = $result.GetAttribute('testName')
                Message = if ($null -eq $message) { '(no ErrorInfo assertion message)' } else { $message.InnerText }
                StackTrace = if ($null -eq $stack) { '' } else { $stack.InnerText }
            }
        }
    )
    return [pscustomobject]@{
        Path = $fullPath
        Total = $counts.total; Executed = $counts.executed; Passed = $counts.passed
        Failed = $counts.failed; NotExecuted = $counts.notExecuted
        Failures = $failures
        HasFailures = $counts.executed -ne $counts.passed -or $failures.Count -gt 0 -or $summary.GetAttribute('outcome') -notin @('Completed', 'Passed')
    }
}

function Write-CITestResults {
    param([string] $Name, [object] $Report)
    $safeName = ConvertTo-CITestLogText $Name
    Write-Host ('[CI TEST SUMMARY] {0}: total={1} executed={2} passed={3} failed={4} notExecuted={5}' -f $safeName, $Report.Total, $Report.Executed, $Report.Passed, $Report.Failed, $Report.NotExecuted)
    Write-Host ('[CI TEST REPORT] ' + (ConvertTo-CITestLogText $Report.Path))
    foreach ($failure in $Report.Failures) {
        Write-Host ('[CI TEST FAILED] ' + (ConvertTo-CITestLogText $failure.Name))
        Write-Host ('[CI TEST ASSERTION] ' + (ConvertTo-CITestLogText $failure.Message))
        if ($failure.StackTrace) { Write-Host ('[CI TEST STACK] ' + (ConvertTo-CITestLogText $failure.StackTrace)) }
    }
}

function Invoke-CITestSteps {
    [CmdletBinding()]
    param([Parameter(Mandatory)][object[]] $Steps)

    $reports = [Collections.Generic.List[object]]::new()
    $runFailed = $false
    try {
        foreach ($step in $Steps) {
            $item = @{ Name = $step.Name; Path = $step.TrxPath; Report = $null; Error = $null; CleanupFailed = $false }
            $reports.Add($item)
            $processError = $null
            $cleanupError = $null
            try { & $step.Action }
            catch { $processError = $_; throw }
            finally {
                try { if ($null -ne $step.Cleanup) { & $step.Cleanup } }
                catch { $cleanupError = $_; $item.CleanupFailed = $true }
                try {
                    # Only this invocation's exact, uniquely named file is read.
                    $item.Report = Read-CITestResults -Path $step.TrxPath
                    if ($item.Report.Executed -le 0) { throw 'Test report executed no tests; refusing a false successful selection.' }
                    if ($item.Report.HasFailures) { throw 'Test report contains failed or incomplete tests; refusing a false successful result.' }
                }
                catch { $item.Error = $_ }
                # A report or cleanup error must never replace a process exception.
                if ($null -eq $processError) {
                    if ($null -ne $item.Error) { $PSCmdlet.ThrowTerminatingError($item.Error) }
                    if ($null -ne $cleanupError) { $PSCmdlet.ThrowTerminatingError($cleanupError) }
                }
            }
        }
    }
    catch { $runFailed = $true; throw }
    finally {
        $outputError = $null
        foreach ($item in $reports) {
            try {
                $safeName = ConvertTo-CITestLogText $item.Name
                if ($item.CleanupFailed) { Write-Host "[CI TEST CLEANUP ERROR] ${safeName}: cleanup failed; the primary failure is preserved (cleanup details suppressed)." }
                if ($null -ne $item.Report) { Write-CITestResults -Name $item.Name -Report $item.Report }
                else {
                    Write-Host "[CI TEST SUMMARY] ${safeName}: counts unavailable"
                    Write-Host ('[CI TEST REPORT] ' + (ConvertTo-CITestLogText $item.Path))
                }
                if ($null -ne $item.Error) { Write-Host ('[CI TEST REPORT ERROR] ' + (ConvertTo-CITestLogText $item.Error.Exception.Message)) }
            }
            catch { if ($null -eq $outputError) { $outputError = $_ } }
        }
        if (-not $runFailed -and $null -ne $outputError) { $PSCmdlet.ThrowTerminatingError($outputError) }
    }
}
