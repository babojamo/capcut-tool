param(
    [Parameter(Mandatory)][string]$DotnetRoot,
    [Parameter(Mandatory)][string]$Data,
    [Parameter(Mandatory)][string]$Workspace
)
$ErrorActionPreference = 'Stop'
$env:DOTNET_ROOT = [IO.Path]::GetFullPath($DotnetRoot)
$env:DOTNET_ROOT_X64 = $env:DOTNET_ROOT
$env:NARRAVO_DATA = [IO.Path]::GetFullPath($Data)
$env:NARRAVO_WORKSPACE = [IO.Path]::GetFullPath($Workspace)
$dll = (Resolve-Path (Join-Path $PSScriptRoot '../src/NarravoStudio.Desktop/bin/Release/net9.0-windows/NarravoStudio.Desktop.dll')).Path
$app = Start-Process -FilePath (Join-Path $env:DOTNET_ROOT 'dotnet.exe') -ArgumentList ('"' + $dll + '"') -PassThru -WindowStyle Hidden
try {
    $wait = [Diagnostics.Stopwatch]::StartNew()
    do {
        Start-Sleep -Milliseconds 200
        $app.Refresh()
        if ($app.HasExited) { throw "WPF exited before rendering the window ($($app.ExitCode))." }
    } until ($app.MainWindowHandle -ne 0 -or $wait.Elapsed.TotalSeconds -gt 25)
    if ($app.MainWindowHandle -eq 0) { throw 'WPF did not create a main window.' }
    if ($app.MainWindowTitle -ne 'Narravo Studio') { throw "Unexpected window title: $($app.MainWindowTitle)" }
    $wait.Restart()
    $db = Join-Path $env:NARRAVO_DATA 'studio.db'
    do {
        $file = Get-Item -LiteralPath $db -ErrorAction SilentlyContinue
        if ($file -and $file.Length -ge 4096 -and (Test-Path (Join-Path $env:NARRAVO_WORKSPACE '.worker'))) { break }
        Start-Sleep -Milliseconds 250
        $app.Refresh()
        if ($app.HasExited) { throw "WPF exited while opening the workspace ($($app.ExitCode))." }
    } until ($wait.Elapsed.TotalSeconds -gt 25)
    if (!$file -or $file.Length -lt 4096) { throw 'The native window did not initialize its local database.' }
    "WPF x64 main window created and initialized its local database and workspace."
}
finally {
    $app.Refresh()
    if (!$app.HasExited) {
        $null = $app.CloseMainWindow()
        if (!$app.WaitForExit(5000)) { Stop-Process -Id $app.Id }
    }
}



