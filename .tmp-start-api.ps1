$secrets = @{}
foreach ($line in [System.IO.File]::ReadAllLines((Join-Path (Get-Location) '.env'))) {
    if ([string]::IsNullOrWhiteSpace($line) -or $line.TrimStart().StartsWith('#')) { continue }
    $separator = $line.IndexOf('=')
    if ($separator -lt 1) { continue }
    $name = $line.Substring(0, $separator).Trim()
    if ($name -in @('POSTGRES_PASSWORD', 'REDIS_PASSWORD', 'RABBITMQ_DEFAULT_PASS')) {
        $secrets[$name] = $line.Substring($separator + 1).Trim()
    }
}
$env:Database__ConnectionString = "Host=127.0.0.1;Port=5432;Database=shinemusic;Username=shinemusic;Password=$($secrets['POSTGRES_PASSWORD'])"
$env:Redis__ConnectionString = "127.0.0.1:6379,password=$($secrets['REDIS_PASSWORD'])"
$env:RabbitMQ__HostName = '127.0.0.1'
$env:RabbitMQ__Password = $secrets['RABBITMQ_DEFAULT_PASS']
$env:Auth__SigningKey = 'ShineMusicDevLocalSigningKey_0123456789ABCDEF'
$env:ASPNETCORE_ENVIRONMENT = 'Development'
$env:ASPNETCORE_URLS = 'http://127.0.0.1:5180'
$env:Storage__LibraryRoot = Join-Path (Get-Location) 'data/rebuild-20261116/library'
$env:Storage__QuarantineRoot = Join-Path (Get-Location) 'data/rebuild-20261116/quarantine'
$env:Features__ManualReview = 'true'
$env:Features__ServerTranscoding = 'true'
$env:SongRequestFulfillment__Checks__TitleArtistMatch__Mode = 'Enforced'
$env:SongRequestFulfillment__Checks__DuplicateInLibrary__Mode = 'Enforced'
$env:SongRequestFulfillment__Checks__CopyrightCheck__Mode = 'Warning'
$env:SongRequestFulfillment__Checks__MetadataAutoMatch__Mode = 'Warning'
$env:SongRequestFulfillment__Checks__AudioFormat__Mode = 'Enforced'
$env:SongRequestFulfillment__Checks__LyricsPresent__Mode = 'Disabled'
$env:Uploads__MaxFileSizeBytes = '262144000'
$env:Uploads__MaxBatchSizeBytes = '1073741824'
$env:Uploads__MaxFilesPerBatch = '10'
$env:Uploads__AllowedFormats__0 = 'mp3'
$env:Uploads__AllowedFormats__1 = 'flac'
$env:Uploads__AllowedFormats__2 = 'wav'
$env:Uploads__AllowedFormats__3 = 'aac'
$env:Uploads__AllowedFormats__4 = 'm4a'
$env:Uploads__AllowedFormats__5 = 'm4b'
$env:Uploads__AllowedFormats__6 = 'ogg'
$env:Uploads__AllowedFormats__7 = 'oga'
$env:Uploads__AllowedFormats__8 = 'wma'
$env:Uploads__AllowedFormats__9 = 'aiff'
$env:Uploads__AllowedFormats__10 = 'aif'
$env:Uploads__AllowedFormats__11 = 'ape'
$env:Uploads__AllowedFormats__12 = 'mpc'
$env:Uploads__AllowedFormats__13 = 'mpp'
$env:Uploads__AllowedFormats__14 = 'wv'
$env:Uploads__AllowedFormats__15 = 'dsf'
$process = Start-Process -FilePath 'dotnet' -ArgumentList 'ShineMusicApi/ShineMusic.Api/bin/Debug/net10.0/ShineMusic.Api.dll' -WorkingDirectory (Get-Location) -RedirectStandardOutput 'api-local.out.log' -RedirectStandardError 'api-local.err.log' -PassThru
Write-Output "API_PID=$($process.Id)"
