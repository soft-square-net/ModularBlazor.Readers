# Starts the playground's containers, generating playground/.env with random passwords on the first run.
$ErrorActionPreference = 'Stop'
$envFile = Join-Path $PSScriptRoot '.env'

if (-not (Test-Path $envFile)) {
    function New-Secret { [guid]::NewGuid().ToString('n') + [guid]::NewGuid().ToString('n') }
    @(
        "READERS_PG_PASSWORD=$(New-Secret)"
        "READERS_CLOUD_BROKER_PASSWORD=$(New-Secret)"
        "READERS_ONPREM_BROKER_PASSWORD=$(New-Secret)"
        "READERS_SERVER_SECRET=$(New-Secret)"
    ) | Set-Content -Path $envFile -Encoding ascii
}

docker compose --project-directory $PSScriptRoot up -d
if ($LASTEXITCODE -ne 0) { throw 'docker compose failed.' }
docker compose --project-directory $PSScriptRoot wait bridge-setup
Write-Host 'Now run playground/run-api.ps1, then playground/publish.ps1.'
