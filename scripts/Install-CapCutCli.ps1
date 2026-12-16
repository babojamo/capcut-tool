param(
    [string]$Tools = (Join-Path $env:LOCALAPPDATA 'NarravoStudio/tools')
)

$ErrorActionPreference = 'Stop'
$release = 'capcut-cli-v0.39.1-win-x64'
$archiveHash = '6639fab547bdbb653d917acfb0b2c90514e72bd8f71db641e35a7e7e4ce6c810'
$toolsRoot = [IO.Path]::GetFullPath($Tools)
$destination = Join-Path $toolsRoot $release
if (Test-Path -LiteralPath $destination) {
    if ((Test-Path -LiteralPath (Join-Path $destination 'runtime/node.exe')) -and
        (Test-Path -LiteralPath (Join-Path $destination 'app/dist/index.js'))) {
        Write-Output $destination
        return
    }
    throw "The destination already exists and does not contain the portable distribution. Choose a different tools folder."
}

New-Item -ItemType Directory -Force -Path $toolsRoot | Out-Null
$stage = Join-Path $toolsRoot ("narravo-capcut-" + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $stage | Out-Null
try {
    $zip = Join-Path $stage "$release.zip"
    Invoke-WebRequest -Uri "https://github.com/renezander030/capcut-cli/releases/download/v0.39.1/$release.zip" -OutFile $zip
    if ((Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash -ne $archiveHash) {
        throw 'The capcut-cli release archive did not match its pinned SHA-256.'
    }
    Expand-Archive -LiteralPath $zip -DestinationPath $stage
    $unpacked = (Resolve-Path -LiteralPath (Join-Path $stage $release)).Path
    if ((Split-Path -Parent $unpacked) -ne $stage -or (Split-Path -Parent $destination) -ne $toolsRoot) {
        throw 'Unexpected extraction or installation path.'
    }
    Move-Item -LiteralPath $unpacked -Destination $destination
    Write-Output $destination
} finally {
    if ((Resolve-Path -LiteralPath $stage).Path -eq $stage -and (Split-Path -Parent $stage) -eq $toolsRoot) {
        Remove-Item -LiteralPath $stage -Recurse -Force
    }
}
