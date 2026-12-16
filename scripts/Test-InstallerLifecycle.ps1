param([Parameter(Mandatory)][string]$Installer)
$ErrorActionPreference = 'Stop'
$setup = (Resolve-Path -LiteralPath $Installer).Path
$tag = [guid]::NewGuid().ToString('N')
$install = Join-Path $env:LOCALAPPDATA "NarravoInstallerTest-$tag"
$log = Join-Path $env:TEMP "NarravoInstallerTest-$tag.log"
$userData = Join-Path $env:LOCALAPPDATA 'NarravoStudio'
$dataExisted = Test-Path -LiteralPath $userData
try {
    $process = Start-Process -FilePath $setup -ArgumentList @('/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART',("/DIR=$install"),("/LOG=$log")) -PassThru -Wait
    if ($process.ExitCode -ne 0) { throw "Per-user installer failed with code $($process.ExitCode). See $log" }
    $uninstaller = Join-Path $install 'unins000.exe'
    if (!(Test-Path -LiteralPath (Join-Path $install 'NarravoStudio.Desktop.exe')) -or !(Test-Path -LiteralPath $uninstaller)) {
        throw 'Installer did not lay down the desktop application and uninstaller.'
    }
    $remove = Start-Process -FilePath $uninstaller -ArgumentList @('/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART') -PassThru -Wait
    if ($remove.ExitCode -ne 0) { throw "Uninstaller failed with code $($remove.ExitCode). See $log" }
    if (Test-Path -LiteralPath $install) { throw 'Uninstaller left files in the isolated application install directory.' }
    if (!(Test-Path -LiteralPath $userData)) { throw 'Uninstaller removed Narravo user data.' }
    if ($dataExisted) { 'Per-user install/uninstall passed; the pre-existing Narravo user-data directory remains.' }
    else { 'Per-user install/uninstall passed; the reserved user-data directory remains available for the next installation.' }
} finally {
    Remove-Item -LiteralPath $log -ErrorAction SilentlyContinue
}
