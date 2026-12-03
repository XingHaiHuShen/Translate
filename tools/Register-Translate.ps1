# Run from the extracted build folder on Windows with Developer Mode enabled.
$ErrorActionPreference = 'Stop'
$manifest = Join-Path $PSScriptRoot 'AppxManifest.xml'
if (-not (Test-Path -LiteralPath $manifest)) { throw 'Extract the complete Translate build before running this script.' }
[xml]$package = Get-Content -LiteralPath $manifest -Raw
$id = $package.Package.Identity
if ($id.Name -ne 'XingHaiHuShen.Translate' -or $id.Publisher -ne 'CN=XingHaiHuShen') { throw 'Unexpected package identity.' }
$current = Get-AppxPackage -Name $id.Name
$target = [IO.Path]::GetFullPath($PSScriptRoot)
if ($current -and $current.InstallLocation -ne $target) {
  $base = [version]$id.Version
  $old = [version]$current.Version
  # On a same-version loose registration Windows may report success yet keep
  # activating the old folder. Increment the local fourth component for that build.
  if ($base.ToString(3) -eq $old.ToString(3) -and $base -le $old) {
    if ($old.Revision -ge 65535) { throw 'The local revision limit was reached. Increment the package version.' }
    $id.SetAttribute('Version',($base.ToString(3) + '.' + ($old.Revision + 1)))
    $package.Save($manifest)
  }
}
Add-AppxPackage -Register $manifest -ForceApplicationShutdown -ErrorAction Stop
$active = Get-AppxPackage -Name $id.Name
if (-not $active -or $active.InstallLocation -ne $target -or $active.Status -ne 'Ok') {
  throw "Windows did not activate the expected Translate build at $target."
}
$active | Select-Object Name,Version,InstallLocation
