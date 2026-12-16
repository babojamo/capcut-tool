param(
    [Parameter(Mandatory)][string]$Ffmpeg,
    [Parameter(Mandatory)][string]$Ffprobe,
    [string]$Output = (Join-Path $PSScriptRoot '../artifacts/performance'),
    [switch]$Long,
    [switch]$ForceCpu
)
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$outputPath = [IO.Path]::GetFullPath($Output)
New-Item -ItemType Directory -Force -Path $outputPath | Out-Null
$dotnetLocal = Join-Path $env:LOCALAPPDATA 'NarravoDev/dotnet.exe'
$dotnet = if (Test-Path -LiteralPath $dotnetLocal) { $dotnetLocal } else { (Get-Command dotnet -ErrorAction Stop).Source }
$cpu = Get-CimInstance Win32_Processor | Select-Object -First 1 Name, NumberOfCores, NumberOfLogicalProcessors
$memory = Get-CimInstance Win32_ComputerSystem
$os = Get-CimInstance Win32_OperatingSystem
$gpus = @(Get-CimInstance Win32_VideoController | Select-Object Name, DriverVersion, AdapterRAM)
$driveLetter = [IO.Path]::GetPathRoot($outputPath).TrimEnd('\').TrimEnd(':')
$diskFreeBefore = (Get-Volume -DriveLetter $driveLetter).SizeRemaining
$memoryFreeBefore = [double]$os.FreePhysicalMemory * 1KB
$started = [DateTimeOffset]::UtcNow
$clock = [Diagnostics.Stopwatch]::StartNew()
$args = @{ Ffmpeg=$Ffmpeg; Ffprobe=$Ffprobe; Dotnet=$dotnet; Output=$outputPath }
if ($Long) { $args.Long = $true }
if ($ForceCpu) { $args.ForceCpu = $true }
& (Join-Path $PSScriptRoot 'Invoke-Phase1Fixture.ps1') @args
if ($LASTEXITCODE -ne 0) { throw "The synthetic local benchmark pipeline failed with exit code $LASTEXITCODE." }
$clock.Stop()
$latest = Get-ChildItem -LiteralPath $outputPath -Directory | Sort-Object Name -Descending | Select-Object -First 1
$renders = foreach ($path in Get-ChildItem -LiteralPath $latest.FullName -Filter generation-report.json -File -Recurse) {
    $relative = [IO.Path]::GetRelativePath($latest.FullName, (Split-Path -Parent $path.FullName))
    if ($relative.StartsWith('workspace\', [StringComparison]::OrdinalIgnoreCase)) { continue }
    $report = Get-Content -LiteralPath $path.FullName -Raw | ConvertFrom-Json
    $video = Join-Path (Split-Path -Parent $path.FullName) 'result.mp4'
    [pscustomobject]@{ Output=$relative; Timings=$report.timings; CacheHits=$report.cacheHits; Encoder=$report.report.Encoder;
        OutputBytes=if(Test-Path -LiteralPath $video){(Get-Item -LiteralPath $video).Length}else{$null}; Passed=$report.report.Passed }
}
$memoryFreeAfter = [double](Get-CimInstance Win32_OperatingSystem).FreePhysicalMemory * 1KB
$diskFreeAfter = (Get-Volume -DriveLetter $driveLetter).SizeRemaining
$result = [ordered]@{
    SchemaVersion='1.0'; StartedUtc=$started; ElapsedSeconds=[Math]::Round($clock.Elapsed.TotalSeconds, 2)
    Hardware=[ordered]@{ OS=$os.Caption; CPU=$cpu; TotalMemoryGiB=[Math]::Round($memory.TotalPhysicalMemory / 1GB, 2);
        FreeMemoryGiBBefore=[Math]::Round($memoryFreeBefore / 1GB, 2); FreeMemoryGiBAfter=[Math]::Round($memoryFreeAfter / 1GB, 2);
        GPUs=$gpus; DiskDrive=$driveLetter; FreeDiskGiBBefore=[Math]::Round($diskFreeBefore / 1GB, 2); FreeDiskGiBAfter=[Math]::Round($diskFreeAfter / 1GB, 2) }
    EncoderPolicy=if ($ForceCpu) { 'CPU-only' } else { 'configured GPU preference with CPU fallback' }
    LongFixture=[bool]$Long; ProviderRequests=0; EstimatedApiCostUsd=0; Renders=@($renders)
    EvidenceDirectory=$latest.FullName
}
$reportPath = Join-Path $latest.FullName 'performance-report.json'
$result | ConvertTo-Json -Depth 16 | Set-Content -LiteralPath $reportPath -Encoding utf8
Get-FileHash -LiteralPath $reportPath -Algorithm SHA256 | Select-Object Algorithm, Hash, Path
Write-Output "Synthetic local performance report: $reportPath"
