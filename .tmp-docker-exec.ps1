param(
    [string] $ContainerId = 'f8f812a6e8e4ab31f4373bdcd6a7f004818f345b7d541b3e0a0df5ea1f3c9e68'
)

function Invoke-DockerHttp([string] $Method, [string] $Path, [object] $Payload) {
    $pipe = [System.IO.Pipes.NamedPipeClientStream]::new('.', 'docker_engine', [System.IO.Pipes.PipeDirection]::InOut, [System.IO.Pipes.PipeOptions]::None)
    $pipe.Connect(5000)
    try {
        $json = if ($null -eq $Payload) { '' } else { $Payload | ConvertTo-Json -Compress -Depth 10 }
        $bodyBytes = [Text.Encoding]::UTF8.GetBytes($json)
        $headers = "$Method $Path HTTP/1.1`r`nHost: localhost`r`nConnection: close`r`n"
        if ($bodyBytes.Length -gt 0) { $headers += "Content-Type: application/json`r`nContent-Length: $($bodyBytes.Length)`r`n" }
        $requestBytes = [Text.Encoding]::ASCII.GetBytes($headers + "`r`n")
        $pipe.Write($requestBytes, 0, $requestBytes.Length)
        if ($bodyBytes.Length -gt 0) { $pipe.Write($bodyBytes, 0, $bodyBytes.Length) }
        $pipe.Flush()
        $buffer = New-Object byte[] 16384
        $stream = New-Object IO.MemoryStream
        while (($read = $pipe.Read($buffer, 0, $buffer.Length)) -gt 0) { $stream.Write($buffer, 0, $read) }
        $raw = [Text.Encoding]::UTF8.GetString($stream.ToArray())
        $separator = $raw.IndexOf("`r`n`r`n")
        if ($separator -lt 0) { return $raw }
        $header = $raw.Substring(0, $separator)
        $responseBody = $raw.Substring($separator + 4)
        if ($header -match 'Transfer-Encoding: chunked') {
            $decoded = [Text.StringBuilder]::new()
            $position = 0
            while ($position -lt $responseBody.Length) {
                $lineEnd = $responseBody.IndexOf("`r`n", $position)
                if ($lineEnd -lt 0) { break }
                $length = [Convert]::ToInt32($responseBody.Substring($position, $lineEnd - $position), 16)
                if ($length -eq 0) { break }
                $chunkStart = $lineEnd + 2
                [void]$decoded.Append($responseBody.Substring($chunkStart, $length))
                $position = $chunkStart + $length + 2
            }
            return $decoded.ToString()
        }
        return $responseBody
    }
    finally { $pipe.Dispose() }
}

$exec = Invoke-DockerHttp 'POST' "/containers/$ContainerId/exec" @{
    AttachStdout = $true
    AttachStderr = $true
    Tty = $false
    Cmd = @('sh', '-c', 'PGPASSWORD="$POSTGRES_PASSWORD" psql -h 127.0.0.1 -U shinemusic -d shinemusic -c "ALTER TABLE users ALTER COLUMN lockout_end DROP NOT NULL"')
}
$execId = ($exec | ConvertFrom-Json).Id
if ([string]::IsNullOrWhiteSpace($execId)) { throw "Docker exec creation failed: $exec" }
$start = Invoke-DockerHttp 'POST' "/exec/$execId/start" @{ Detach = $false; Tty = $false }
$inspect = Invoke-DockerHttp 'GET' "/exec/$execId/json" $null | ConvertFrom-Json
Write-Output "Docker exec exit code: $($inspect.ExitCode)"
if ($inspect.ExitCode -ne 0) { Write-Output "Docker exec response: $start" }
