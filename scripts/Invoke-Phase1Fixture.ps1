param(
    [Parameter(Mandatory)][string]$Ffmpeg,
    [Parameter(Mandatory)][string]$Ffprobe,
    [string]$Dotnet = 'dotnet',
    [string]$Output = (Join-Path $PSScriptRoot '../artifacts'),
    [switch]$ForceCpu,
    [switch]$Long
)
$ErrorActionPreference = 'Stop'
$Output = [IO.Path]::GetFullPath($Output)
$run = Join-Path $Output ([DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss-fff'))
$data = Join-Path $run 'data'
$workspace = Join-Path $run 'workspace'
New-Item -ItemType Directory -Force $data | Out-Null
@{ ffmpeg = (Resolve-Path $Ffmpeg).Path; ffprobe = (Resolve-Path $Ffprobe).Path; preferGpu = !$ForceCpu } |
    ConvertTo-Json | Set-Content -Encoding utf8 (Join-Path $data 'settings.json')
$fixturePath = Join-Path $run 'fixtures'
& (Join-Path $PSScriptRoot 'New-TestFixtures.ps1') -Output $fixturePath -Ffmpeg $Ffmpeg -Long:$Long
$cli = Join-Path $PSScriptRoot '../src/NarravoStudio.Cli/bin/Release/net9.0/NarravoStudio.Cli.dll'
& $Dotnet $cli doctor --data $data --workspace $workspace
if ($LASTEXITCODE) { throw "Doctor failed ($LASTEXITCODE)." }
& $Dotnet $cli generate --data $data --workspace $workspace --input (Join-Path $fixturePath 'Scene café – silent VFR.mp4') `
    --profile reel --duration 30 --fake-providers --legacy-mp4 --output (Join-Path $run 'reel30')
if ($LASTEXITCODE) { throw "Reel fixture failed ($LASTEXITCODE). Evidence directory: $run" }
& $Dotnet $cli generate --data $data --workspace $workspace --input (Join-Path $fixturePath 'Rotated.mov') `
    --profile recap --duration 6 --fake-providers --legacy-mp4 --output (Join-Path $run 'rotated6')
if ($LASTEXITCODE) { throw "Rotated fixture failed ($LASTEXITCODE). Evidence directory: $run" }
if ($Long) {
    & $Dotnet $cli generate --data $data --workspace $workspace --input (Join-Path $fixturePath 'Recap test pattern.mp4') `
        --profile recap --duration 300 --fake-providers --legacy-mp4 --output (Join-Path $run 'recap300')
    if ($LASTEXITCODE) { throw "Long recap fixture failed ($LASTEXITCODE). Evidence directory: $run" }
    $projects = & $Dotnet $cli projects --data $data --workspace $workspace | Out-String | ConvertFrom-Json
    $existing = $projects | Where-Object fileName -eq 'Recap test pattern.mp4'
    & $Dotnet $cli generate --data $data --workspace $workspace --project $existing.id --profile recap --duration 600 `
        --fake-providers --legacy-mp4 --output (Join-Path $run 'recap600')
    if ($LASTEXITCODE) { throw "10-minute fixture failed ($LASTEXITCODE). Evidence directory: $run" }
}
& $Dotnet $cli usage --data $data --workspace $workspace
if ($LASTEXITCODE) { throw "Reading usage failed ($LASTEXITCODE)." }
"Fixture outputs: $run"

