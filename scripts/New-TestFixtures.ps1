param(
    [string]$Output = (Join-Path $PSScriptRoot '../artifacts/fixtures'),
    [string]$Ffmpeg = 'ffmpeg',
    [switch]$Long
)
$ErrorActionPreference = 'Stop'
New-Item -ItemType Directory -Force $Output | Out-Null
$fixture = Join-Path $Output 'Scene café – silent VFR.mp4'
& $Ffmpeg -hide_banner -loglevel error -y -f lavfi -i 'testsrc2=s=320x180:r=30:d=48' `
    -vf "select='not(mod(n,2))+not(mod(n,5))'" -fps_mode vfr -an -c:v libx264 -threads 3 -preset ultrafast $fixture
if ($LASTEXITCODE) { throw "Silent VFR fixture generation failed ($LASTEXITCODE)." }
$rotated = Join-Path $Output 'Rotated.mov'
& $Ffmpeg -hide_banner -loglevel error -y -display_rotation 90 -i $fixture -map 0:v:0 -c copy $rotated
if ($LASTEXITCODE) { throw "Rotated fixture generation failed ($LASTEXITCODE)." }
if ($Long) {
    $recap = Join-Path $Output 'Recap test pattern.mp4'
    & $Ffmpeg -hide_banner -loglevel error -y -f lavfi -i 'testsrc2=s=320x180:r=24:d=780' `
        -an -c:v libx264 -threads 3 -preset ultrafast $recap
    if ($LASTEXITCODE) { throw "Long fixture generation failed ($LASTEXITCODE)." }
}
Get-ChildItem -LiteralPath $Output -File

