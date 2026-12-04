param(
    [string]$Revision = 'HEAD',
    [string]$PackageCache = (Join-Path ([Environment]::GetFolderPath('UserProfile')) '.nuget/packages'),
    [string]$StartSignalFile,
    [string]$Results = (Join-Path ([IO.Path]::GetTempPath()) ("marketing-worker-" + [Guid]::NewGuid().ToString("N") + ".jsonl"))
)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$cache = (Resolve-Path -LiteralPath $PackageCache).Path
$resultsPath = [IO.Path]::GetFullPath($Results)
$snapshot = git -C $root rev-parse --verify "$Revision^{commit}"
if ($LASTEXITCODE -ne 0 -or $snapshot -notmatch '^[a-f0-9]{40,64}$') { throw 'Select a committed Git revision.' }
if (Test-Path -LiteralPath $resultsPath) { throw 'Choose a new results filename.' }
$null = New-Item -ItemType File -Path $resultsPath
$token = [Guid]::NewGuid().ToString('N').Substring(0,12)
$network = "nabra-mkt-drill-net-$token"
$postgres = "nabra-mkt-drill-pg-$token"
$redis = "nabra-mkt-drill-redis-$token"
$runner = "nabra-mkt-drill-app-$token"
$password = [Guid]::NewGuid().ToString('N')
$archive = Join-Path ([IO.Path]::GetTempPath()) "nabra-backend-$token.tar"
$containers = @()
$madeNetwork = $false

function Invoke-Docker([string[]]$Arguments) {
    $result = & docker @Arguments
    if ($LASTEXITCODE -ne 0) { throw "Docker did not complete $($Arguments[0])." }
    return $result
}

# All dependencies come from the read-only local NuGet cache. The test application, both stores
# and the local provider double communicate over an internal bridge with no published ports.
$program = @'
set -eu
mkdir -p /src /tmp/feed
tar -xf /snapshot.tar -C /src
cd /src/backend
for version_dir in /host-packages/*/*; do
    package_dir=${version_dir%/*}
    filename="${package_dir##*/}.${version_dir##*/}.nupkg"
    if [ -f "$version_dir/$filename" ]; then ln -s "$version_dir/$filename" "/tmp/feed/$filename"; fi
done
dotnet restore tests/OmniAI.Api.IntegrationTests --source /tmp/feed -p:NuGetAudit=false
dotnet build tests/OmniAI.Api.IntegrationTests --no-restore -c Release
'@
$program = $program.Replace([string][char]13, '')

try {
    git -C $root archive --format=tar "--output=$archive" $snapshot -- backend
    if ($LASTEXITCODE -ne 0) { throw 'Could not archive the selected source revision.' }
    Invoke-Docker @('network','create','--internal',$network) | Out-Null
    $madeNetwork = $true
    $containers += (Invoke-Docker @('run','--rm','-d','--name',$postgres,'--network',$network,'--network-alias','pg',
        '-e',"POSTGRES_PASSWORD=$password",'pgvector/pgvector:pg17','-c','track_commit_timestamp=on'))
    $containers += (Invoke-Docker @('run','--rm','-d','--name',$redis,'--network',$network,'--network-alias','redis','redis:7-alpine'))
    $containers += (Invoke-Docker @('create','--name',$runner,'--network',$network,
        '--mount',"type=bind,src=$cache,dst=/host-packages,readonly",
        '--mount',"type=bind,src=$archive,dst=/snapshot.tar,readonly",
        '--mount',"type=bind,src=$resultsPath,dst=/measurements.jsonl",
        '-e','OMNIAI_MARKETING_DRILL=1','-e','OMNIAI_MARKETING_MODE=worker','-e','OMNIAI_MARKETING_RESULTS=/measurements.jsonl',
        '-e',"OMNIAI_TEST_POSTGRES=Host=pg;Database=postgres;Username=postgres;Password=$password",
        '-e','OMNIAI_TEST_REDIS=redis:6379','-e','DOTNET_CLI_TELEMETRY_OPTOUT=1','-e','DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1',
        'mcr.microsoft.com/dotnet/sdk:10.0.404','sleep','infinity'))
    Write-Output "Revision $snapshot. Live measurements: $resultsPath"
    Invoke-Docker @('start',$runner) | Out-Null
    docker exec $runner bash -ec $program
    if ($LASTEXITCODE -ne 0) { throw 'The offline Linux build failed.' }
    Write-Output "Native build complete for $snapshot"
    if ($StartSignalFile) {
        $timeout = [DateTime]::UtcNow.AddMinutes(20)
        while (-not (Test-Path -LiteralPath $StartSignalFile)) {
            if ([DateTime]::UtcNow -gt $timeout) { throw 'The reserved measurement window expired.' }
            Start-Sleep -Seconds 2
        }
    }
    docker exec --workdir /src/backend $runner dotnet test tests/OmniAI.Api.IntegrationTests --no-build --no-restore -c Release --filter FullyQualifiedName~General_campaign_drains_each_audience_while_another_workspace_and_support_are_served
    if ($LASTEXITCODE -ne 0) { throw "The hosted marketing worker test failed. Measurements: $resultsPath" }
} finally {
    foreach ($id in $containers) { docker rm -f $id | Out-Null }
    if ($madeNetwork) { docker network rm $network | Out-Null }
    if (Test-Path -LiteralPath $archive) { Remove-Item -LiteralPath $archive }
}
