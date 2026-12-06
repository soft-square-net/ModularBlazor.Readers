# Runs Readers.Api on http://localhost:5610 (or -Port) against the playground's containers.
param(
    # Bind the on-prem broker's own exchange instead of consuming from behind the shovel.
    [switch]$Direct,
    # Run without OpenSearch: search answers 503 and the rest works.
    [switch]$NoSearch,
    # A second replica runs beside the first on another port (e.g. 5620).
    [int]$Port = 5610
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'env.ps1')

$env:ASPNETCORE_URLS = "http://127.0.0.1:$Port"
$env:ConnectionStrings__readers = "Host=127.0.0.1;Port=55610;Database=readers;Username=readers;Password=$($Playground.READERS_PG_PASSWORD)"
$env:ConnectionStrings__redis = '127.0.0.1:55611'
$env:ConnectionStrings__opensearch = if ($NoSearch) { '' } else { 'http://127.0.0.1:55616' }
if ($Direct) {
    $env:ConnectionStrings__rabbitmq = "amqp://onprem:$($Playground.READERS_ONPREM_BROKER_PASSWORD)@127.0.0.1:55614"
    $env:Readers__Ingest__Exchange = 'integration'
} else {
    $env:ConnectionStrings__rabbitmq = "amqp://readers:$($Playground.READERS_CLOUD_BROKER_PASSWORD)@127.0.0.1:55612"
    $env:Readers__Ingest__Exchange = 'readers'
}
$env:Readers__ServerSecret = $Playground.READERS_SERVER_SECRET
$env:Readers__Cors__AllowHttpOrigins = 'true'

dotnet run --project (Join-Path $PSScriptRoot '..\src\Readers.Api') --no-launch-profile
