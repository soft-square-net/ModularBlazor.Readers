# Publishes sample events to the "on-prem" broker. Steps: demo (default), update, rename, unpublish, new, breaking.
param([ValidateSet('demo', 'update', 'rename', 'unpublish', 'new', 'breaking')][string]$Step = 'demo')
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'env.ps1')

$env:READERS_ONPREM_BROKER = "amqp://onprem:$($Playground.READERS_ONPREM_BROKER_PASSWORD)@127.0.0.1:55614"
dotnet run --project (Join-Path $PSScriptRoot 'Readers.SamplePublisher') -- $Step
