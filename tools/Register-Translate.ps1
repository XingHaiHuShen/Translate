# Run from the extracted build folder on Windows with Developer Mode enabled.
$ErrorActionPreference = 'Stop'
$manifest = Join-Path $PSScriptRoot 'AppxManifest.xml'
if (-not (Test-Path -LiteralPath $manifest)) { throw 'Extract the complete Translate build before running this script.' }
[xml]$package = Get-Content -LiteralPath $manifest -Raw
if ($package.Package.Identity.Name -ne 'XingHaiHuShen.Translate') { throw 'Unexpected package identity.' }
Add-AppxPackage -Register $manifest -ForceApplicationShutdown -ErrorAction Stop
Get-AppxPackage -Name XingHaiHuShen.Translate | Select-Object Name,Version,InstallLocation
