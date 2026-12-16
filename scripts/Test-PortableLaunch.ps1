param([Parameter(Mandatory)][string]$PublishDirectory)
$ErrorActionPreference = 'Stop'
$publish = (Resolve-Path -LiteralPath $PublishDirectory).Path
$exe = Join-Path $publish 'NarravoStudio.Desktop.exe'
if (!(Test-Path -LiteralPath $exe)) { throw "Portable executable not found: $exe" }
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$root = Join-Path $repo ('artifacts/portable-smoke-' + [guid]::NewGuid().ToString('N'))
$data = Join-Path $root 'data'
$workspace = Join-Path $root 'workspace'
$null = New-Item -ItemType Directory -Path $data,$workspace -Force
$env:NARRAVO_DATA = $data
$env:NARRAVO_WORKSPACE = $workspace
$app = Start-Process -FilePath $exe -PassThru -WindowStyle Hidden
try {
    $wait = [Diagnostics.Stopwatch]::StartNew()
    do {
        Start-Sleep -Milliseconds 200
        $app.Refresh()
        if ($app.HasExited) { throw "Portable WPF exited before showing a window ($($app.ExitCode))." }
    } until ($app.MainWindowHandle -ne 0 -or $wait.Elapsed.TotalSeconds -gt 30)
    if ($app.MainWindowHandle -eq 0 -or $app.MainWindowTitle -ne 'Narravo Studio') { throw 'Portable WPF did not show the expected main window.' }
    $wait.Restart()
    $db = Join-Path $data 'studio.db'
    do {
        Start-Sleep -Milliseconds 200
        $file = Get-Item -LiteralPath $db -ErrorAction SilentlyContinue
        if ($file -and $file.Length -ge 4096) { break }
        $app.Refresh()
        if ($app.HasExited) { throw "Portable WPF exited during local database initialization ($($app.ExitCode))." }
    } until ($wait.Elapsed.TotalSeconds -gt 25)
    if (!$file -or $file.Length -lt 4096) { throw 'Portable WPF did not initialize its local database.' }
    'Self-contained WPF launch and isolated SQLite initialization passed.'
} finally {
    $app.Refresh()
    if (!$app.HasExited) {
        $null = $app.CloseMainWindow()
        if (!$app.WaitForExit(5000)) { Stop-Process -Id $app.Id }
    }
    Remove-Item Env:NARRAVO_DATA -ErrorAction SilentlyContinue
    Remove-Item Env:NARRAVO_WORKSPACE -ErrorAction SilentlyContinue
}
