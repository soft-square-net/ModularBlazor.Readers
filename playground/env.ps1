# Reads playground/.env into $Playground (dot-sourced by the other scripts).
$envFile = Join-Path $PSScriptRoot '.env'
if (-not (Test-Path $envFile)) { throw 'Run playground/up.ps1 first.' }
$Playground = @{}
Get-Content $envFile | Where-Object { $_ -match '=' } | ForEach-Object {
    $name, $value = $_ -split '=', 2
    $Playground[$name] = $value
}
