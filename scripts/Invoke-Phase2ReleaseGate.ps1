param(
    [string]$Output = (Join-Path $PSScriptRoot ('../artifacts/release-gate-' + [DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss'))),
    [switch]$BuildInstaller,
    [switch]$RunLongLocalBenchmark
)
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$out = [IO.Path]::GetFullPath($Output)
if ((Test-Path -LiteralPath $out) -and (Get-ChildItem -LiteralPath $out -Force | Measure-Object).Count -gt 0) {
    throw "Use a new or empty release-gate output directory: $out"
}
New-Item -ItemType Directory -Force -Path $out | Out-Null
$localDotnet = Join-Path $env:LOCALAPPDATA 'NarravoDev/dotnet.exe'
$dotnet = if (Test-Path -LiteralPath $localDotnet) { $localDotnet } else { (Get-Command dotnet -ErrorAction Stop).Source }
Push-Location $repo
try {
    & $dotnet restore NarravoStudio.sln --locked-mode
    if ($LASTEXITCODE -ne 0) { throw "Locked restore failed ($LASTEXITCODE)." }
    & $dotnet build NarravoStudio.sln -c Release --no-restore
    if ($LASTEXITCODE -ne 0) { throw "Release build failed ($LASTEXITCODE)." }
    $testRoot = Join-Path $out 'test-results'
    New-Item -ItemType Directory -Force -Path $testRoot | Out-Null
    foreach ($testProject in Get-ChildItem -LiteralPath (Join-Path $repo 'tests') -Filter '*.csproj' -File -Recurse | Sort-Object FullName) {
        $projectName = [IO.Path]::GetFileNameWithoutExtension($testProject.Name)
        $projectResults = Join-Path $testRoot $projectName
        New-Item -ItemType Directory -Force -Path $projectResults | Out-Null
        & $dotnet test $testProject.FullName -c Release --no-build --logger "trx;LogFileName=$projectName.trx" --results-directory $projectResults
        if ($LASTEXITCODE -ne 0) { throw "Test suite $projectName failed ($LASTEXITCODE)." }
    }
    $smokeRoot = Join-Path $out 'desktop-smoke'
    & (Join-Path $PSScriptRoot 'Test-DesktopLaunch.ps1') -DotnetRoot (Split-Path $dotnet) -Data (Join-Path $smokeRoot 'data') -Workspace (Join-Path $smokeRoot 'workspace')
    if ($LASTEXITCODE -ne 0) { throw "Desktop launch smoke failed ($LASTEXITCODE)." }
    $portable = Join-Path $out 'portable'
    & (Join-Path $PSScriptRoot 'Publish-Portable.ps1') -Output $portable
    if ($LASTEXITCODE -ne 0) { throw "Portable publish failed ($LASTEXITCODE)." }
    & (Join-Path $PSScriptRoot 'Test-PortableLaunch.ps1') -PublishDirectory $portable
    if ($LASTEXITCODE -ne 0) { throw "Portable launch smoke failed ($LASTEXITCODE)." }
    if ($RunLongLocalBenchmark) {
        $settingsPath = Join-Path $env:LOCALAPPDATA 'NarravoStudio/settings.json'
        if (!(Test-Path -LiteralPath $settingsPath)) { throw 'Configure local FFmpeg and FFprobe paths in Settings before running the local benchmark.' }
        $settings = Get-Content -LiteralPath $settingsPath -Raw | ConvertFrom-Json
        if (!$settings.ffmpeg -or !$settings.ffprobe) { throw 'Configure both local FFmpeg and FFprobe paths before benchmarking.' }
        & (Join-Path $PSScriptRoot 'Measure-Performance.ps1') -Ffmpeg $settings.ffmpeg -Ffprobe $settings.ffprobe -Output (Join-Path $out 'performance') -Long
        if ($LASTEXITCODE -ne 0) { throw "Long local benchmark failed ($LASTEXITCODE)." }
    }
    if ($BuildInstaller) {
        $installerOutput = Join-Path $out 'installer'
        & (Join-Path $PSScriptRoot 'Build-Installer.ps1') -Portable $portable -Output $installerOutput
        if ($LASTEXITCODE -ne 0) { throw "Installer build failed ($LASTEXITCODE)." }
        & (Join-Path $PSScriptRoot 'Test-InstallerLifecycle.ps1') -Installer (Join-Path $installerOutput 'NarravoStudio-Setup-x64.exe')
        if ($LASTEXITCODE -ne 0) { throw "Installer lifecycle check failed ($LASTEXITCODE)." }
    }
    $hashes = Get-ChildItem -LiteralPath $out -File -Recurse | Where-Object Name -notin @('SHA256SUMS.txt','release-manifest.json') |
        ForEach-Object { [pscustomobject]@{ Path=[IO.Path]::GetRelativePath($out, $_.FullName); Sha256=(Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant() } }
    $manifest = [ordered]@{ SchemaVersion='1.0'; CreatedUtc=[DateTimeOffset]::UtcNow; NetworkAIRequests=0; TestFiles=@(Get-ChildItem -LiteralPath (Join-Path $out 'test-results') -Filter '*.trx' -File -Recurse | ForEach-Object { [IO.Path]::GetRelativePath($out, $_.FullName) }); Files=@($hashes); InstallerBuilt=[bool]$BuildInstaller; BenchmarkRequested=[bool]$RunLongLocalBenchmark }
    $manifest | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $out 'release-manifest.json') -Encoding utf8
    $lines = foreach ($item in $hashes) { "$($item.Sha256)  $($item.Path)" }
    $lines | Set-Content -LiteralPath (Join-Path $out 'SHA256SUMS.txt') -Encoding utf8
    Write-Output "Phase 2 local release gate completed: $out"
} finally { Pop-Location }
