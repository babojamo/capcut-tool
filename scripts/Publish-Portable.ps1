param(
    [string]$Output = (Join-Path (Split-Path -Parent $PSScriptRoot) 'artifacts/portable')
)
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$outputPath = [IO.Path]::GetFullPath($Output)
if (Test-Path -LiteralPath $outputPath) {
    if ((Get-ChildItem -LiteralPath $outputPath -Force | Measure-Object).Count -ne 0) {
        throw "Output must be a new or empty directory: $outputPath"
    }
} else { $null = New-Item -ItemType Directory -Path $outputPath }
$localDotnet = Join-Path $env:LOCALAPPDATA 'NarravoDev/dotnet.exe'
$dotnet = if (Test-Path -LiteralPath $localDotnet) { $localDotnet } else { (Get-Command dotnet -ErrorAction Stop).Source }
$lockBackups = @{}
Get-ChildItem -LiteralPath $repo -Filter packages.lock.json -File -Recurse | ForEach-Object { $lockBackups[$_.FullName] = [IO.File]::ReadAllBytes($_.FullName) }
Push-Location $repo
try {
    & $dotnet publish src/NarravoStudio.Desktop/NarravoStudio.Desktop.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=false -p:PublishTrimmed=false -o $outputPath
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }
} finally {
    Pop-Location
    foreach ($path in $lockBackups.Keys) { [IO.File]::WriteAllBytes($path, $lockBackups[$path]) }
}

$lock = Get-Content (Join-Path $repo 'src/NarravoStudio.Desktop/packages.lock.json') -Raw | ConvertFrom-Json
$target = $lock.dependencies.'net9.0-windows7.0'
$runtimeTarget = $lock.dependencies.'net9.0-windows7.0/win-x64'
$packages = @{}
foreach ($property in $target.PSObject.Properties) { $packages[$property.Name] = $property.Value }
foreach ($property in $runtimeTarget.PSObject.Properties) { $packages[$property.Name] = $property.Value }
$components = foreach ($package in ($packages.GetEnumerator() | Sort-Object Key)) {
    $name = $package.Key
    $version = $package.Value.resolved
    if (!$version) { continue }
    $nuspec = Join-Path $env:USERPROFILE ".nuget/packages/$($name.ToLowerInvariant())/$version/$($name.ToLowerInvariant()).nuspec"
    $license = 'NOASSERTION'
    $licenseUrl = ''
    if (Test-Path -LiteralPath $nuspec) {
        [xml]$xml = Get-Content -LiteralPath $nuspec -Raw
        $metadata = $xml.package.metadata
        if ($metadata.license -and $metadata.license.type -eq 'expression') { $license = [string]$metadata.license }
        if ($metadata.licenseUrl) { $licenseUrl = [string]$metadata.licenseUrl }
    }
    [pscustomobject]@{ name=$name; version=$version; license=$license; licenseUrl=$licenseUrl }
}
$spdx = [ordered]@{
    spdxVersion='SPDX-2.3'; dataLicense='CC0-1.0'; SPDXID='SPDXRef-DOCUMENT'
    name='Narravo Studio Windows Portable'; documentNamespace=('https://narravo.local/spdx/' + [guid]::NewGuid())
    creationInfo=@{ creators=@('Tool: Narravo Publish-Portable.ps1'); created=(Get-Date).ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ') }
    packages=@($components | ForEach-Object { @{ name=$_.name; SPDXID=('SPDXRef-' + ($_.name -replace '[^A-Za-z0-9.-]','-')); versionInfo=$_.version; downloadLocation='NOASSERTION'; filesAnalyzed=$false; licenseConcluded='NOASSERTION'; licenseDeclared=$_.license; copyrightText='NOASSERTION'; externalRefs=@() } })
}
$spdx | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath (Join-Path $outputPath 'SBOM.spdx.json') -Encoding utf8
$notice = @('# Third-party components', '', 'Package versions and declared SPDX license expressions are listed in `SBOM.spdx.json`.', '', 'Where NuGet metadata does not declare an SPDX expression, the SBOM uses `NOASSERTION`; consult the package license before redistribution.', '', 'FFmpeg and the Whisper model are not bundled. Configure local tool paths in Narravo Settings.', '')
$notice | Set-Content -LiteralPath (Join-Path $outputPath 'THIRD_PARTY_NOTICES.md') -Encoding utf8
$manifest = Get-ChildItem -LiteralPath $outputPath -File -Recurse | Where-Object Name -ne 'SHA256SUMS.txt' | Sort-Object FullName | ForEach-Object {
    $hash = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    "$hash  $([IO.Path]::GetRelativePath($outputPath, $_.FullName))"
}
$manifest | Set-Content -LiteralPath (Join-Path $outputPath 'SHA256SUMS.txt') -Encoding utf8
"Portable publish ready: $outputPath"
"Included package records: $(@($components).Count)"
