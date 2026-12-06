# A reader of the demo site: connects to the hub and prints what arrives. Follows: breaking, section:u-12, topic:40,
# author:a-9 (publish the demo first, so that there is something to follow).
param(
    [string]$Api = 'http://127.0.0.1:5610',
    [string[]]$Follow = @('breaking', 'section:u-12')
)
$ErrorActionPreference = 'Stop'

dotnet run --project (Join-Path $PSScriptRoot 'Readers.SamplePublisher') -- listen $Api @Follow
