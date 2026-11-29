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
$env:Storage__LibraryRoot = Join-Path (Get-Location) 'data/rebuild-20261116/library'
$env:Storage__QuarantineRoot = Join-Path (Get-Location) 'data/rebuild-20261116/quarantine'
$env:Features__ManualReview = 'true'
$env:Features__ServerTranscoding = 'true'
$env:SongRequestFulfillment__Checks__TitleArtistMatch__Mode = 'Enforced'
$env:Uploads__MaxFileSizeBytes = '262144000'
$env:Uploads__MaxBatchSizeBytes = '1073741824'
$env:Uploads__AllowedFormats__0 = 'mp3'
$env:Uploads__AllowedFormats__1 = 'flac'
$env:Uploads__AllowedFormats__2 = 'wav'
$env:ADMIN_EMAIL = 'codex-verification@example.test'
$env:ADMIN_USERNAME = 'codex-verification'
$env:ADMIN_NAME = 'Codex Verification'
$env:ADMIN_PASSWORD = 'CodexVerify_20261129!'
dotnet ShineMusicApi/ShineMusic.Api/bin/Debug/net10.0/ShineMusic.Api.dll --create-admin
