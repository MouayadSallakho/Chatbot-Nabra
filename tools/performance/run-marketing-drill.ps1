param(
    [ValidateSet('worker','manual','recovery')][string]$Mode = 'worker',
    [ValidateRange(1,1000)][int]$Batch = 100,
    [ValidateRange(0,15000)][int]$PauseMilliseconds = 250,
    [string]$Results = (Join-Path ([IO.Path]::GetTempPath()) ("marketing-drill-" + [Guid]::NewGuid().ToString("N") + ".jsonl"))
)
$ErrorActionPreference = 'Stop'
$backendPath = (Resolve-Path (Join-Path $PSScriptRoot '../../backend')).Path
$suffix = [Guid]::NewGuid().ToString('N').Substring(0,12)
$postgres = "nabra-mkt-drill-pg-$suffix"
$redis = "nabra-mkt-drill-redis-$suffix"
$password = [Guid]::NewGuid().ToString('N')
$containers = @()
$saved = @{}
$settings = 'OMNIAI_MARKETING_DRILL','OMNIAI_MARKETING_MODE','OMNIAI_MARKETING_BATCH','OMNIAI_MARKETING_PACE_MS','OMNIAI_MARKETING_RESULTS','OMNIAI_MARKETING_PG_CONTAINER','OMNIAI_TEST_POSTGRES','OMNIAI_TEST_REDIS'
foreach ($key in $settings) { $saved[$key] = [Environment]::GetEnvironmentVariable($key) }

function Invoke-Docker([string[]]$Arguments) {
    $result = & docker @Arguments
    if ($LASTEXITCODE -ne 0) { throw "Docker did not complete $($Arguments[0])." }
    return $result
}

try {
    $containers += (Invoke-Docker @('run','--rm','-d','--name',$postgres,'-p','127.0.0.1::5432','-e',"POSTGRES_PASSWORD=$password",'pgvector/pgvector:pg17'))
    $containers += (Invoke-Docker @('run','--rm','-d','--name',$redis,'-p','127.0.0.1::6379','redis:7-alpine'))
    $ready = $false
    for ($n = 0; $n -lt 60; $n++) {
        docker exec $postgres pg_isready -U postgres *> $null
        if ($LASTEXITCODE -eq 0) { $ready = $true; break }
        Start-Sleep -Seconds 1
    }
    if (-not $ready) { throw 'The disposable PostgreSQL instance did not start.' }
    $pgPort = (Invoke-Docker @('port',$postgres,'5432/tcp')).Split(':')[-1]
    $redisPort = (Invoke-Docker @('port',$redis,'6379/tcp')).Split(':')[-1]
    $env:OMNIAI_TEST_POSTGRES = "Host=127.0.0.1;Port=$pgPort;Database=postgres;Username=postgres;Password=$password"
    $env:OMNIAI_TEST_REDIS = "127.0.0.1:$redisPort"
    $env:OMNIAI_MARKETING_DRILL = '1'
    $env:OMNIAI_MARKETING_MODE = $Mode
    $env:OMNIAI_MARKETING_BATCH = [string]$Batch
    $env:OMNIAI_MARKETING_PACE_MS = [string]$PauseMilliseconds
    $env:OMNIAI_MARKETING_RESULTS = [IO.Path]::GetFullPath($Results)
    $env:OMNIAI_MARKETING_PG_CONTAINER = $postgres
    Push-Location $backendPath
    try {
        $filter = if ($Mode -eq 'recovery') {
            'FullyQualifiedName~MarketingCapacityDrillTests.Isolated_recovery_checks_post_snapshot_withdrawal_and_receipts_before_resuming'
        } else { 'FullyQualifiedName~MarketingCapacityDrillTests' }
        dotnet test tests/OmniAI.Api.IntegrationTests -c MarketingDrill --filter $filter
        if ($LASTEXITCODE -ne 0) { throw "Marketing drill failed. Measurements: $env:OMNIAI_MARKETING_RESULTS" }
    } finally { Pop-Location }
    Write-Output "Measurements: $env:OMNIAI_MARKETING_RESULTS"
} finally {
    foreach ($id in $containers) { docker rm -f $id | Out-Null }
    foreach ($key in $settings) { [Environment]::SetEnvironmentVariable($key,$saved[$key]) }
}
