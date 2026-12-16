param(
    [string]$Portable = (Join-Path (Split-Path -Parent $PSScriptRoot) 'artifacts/phase2-portable-final'),
    [string]$Output = (Join-Path (Split-Path -Parent $PSScriptRoot) 'artifacts/installer')
)
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$portablePath = (Resolve-Path -LiteralPath $Portable).Path
if (!(Test-Path -LiteralPath (Join-Path $portablePath 'NarravoStudio.Desktop.exe'))) {
    throw "Portable x64 app was not found in $portablePath. Run Publish-Portable.ps1 first."
}
$compiler = @(
    (Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6/ISCC.exe'),
    (Join-Path $env:ProgramFiles 'Inno Setup 6/ISCC.exe')
) | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
if (!$compiler) { throw 'Install Inno Setup 6 for the current Windows user, then rerun this script. The installer build does not install tools system-wide.' }
$outputPath = [IO.Path]::GetFullPath($Output)
New-Item -ItemType Directory -Force -Path $outputPath | Out-Null
$iss = Join-Path $repo 'packaging/NarravoStudio.iss'
& $compiler "/DPortableDir=$portablePath" "/DInstallerOutput=$outputPath" $iss
if ($LASTEXITCODE -ne 0) { throw "Inno Setup compiler failed with exit code $LASTEXITCODE" }
$setup = Join-Path $outputPath 'NarravoStudio-Setup-x64.exe'
if (!(Test-Path -LiteralPath $setup)) { throw 'Inno Setup exited successfully without producing its expected installer.' }
Get-FileHash -LiteralPath $setup -Algorithm SHA256 | Select-Object Algorithm, Hash, Path
Write-Output 'Installer produced unsigned; signing requires an owner-authorized certificate.'
