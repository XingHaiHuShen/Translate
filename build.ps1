[CmdletBinding()]
param(
  [ValidateSet('Release','Debug')][string]$Configuration = 'Release',
  [ValidateSet('win-x64','win-arm64')][string]$Runtime = 'win-x64',
  [switch]$Register,
  [switch]$Simulated,
  [switch]$SelfContained
)
$ErrorActionPreference='Stop'
if($Simulated -and $Configuration -ne 'Debug') { throw 'Use -Configuration Debug for a simulated build.' }
if($Runtime -eq 'win-arm64' -and $Register -and $env:PROCESSOR_ARCHITECTURE -ne 'ARM64') { throw 'Register only on the target architecture.' }
$flavor = if($Simulated){'simulated'}else{'live'}
$label = "$Runtime-$Configuration-$flavor"
$root = Join-Path $PSScriptRoot 'src'
$project = Join-Path $root 'Translate.Extension\Translate.Extension.csproj'
$licenseFiles = @('LICENSE', 'THIRD-PARTY-NOTICES.md')
if($Register) {
  # Windows may lock the DLLs of a registered extension. Publish updated sources
  # in a separate directory and only then replace the registration.
  $files = @(Get-ChildItem $root -File -Recurse | Where-Object { $_.FullName -notmatch '[\\/](bin|obj)[\\/]' } | Sort-Object FullName)
  $hashes = ($files | ForEach-Object { $_.FullName.Substring($root.Length) + (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash }) -join '|'
  $hashes += (Get-FileHash -LiteralPath $PSCommandPath).Hash + (Get-FileHash -LiteralPath (Join-Path $PSScriptRoot 'tools\Register-Translate.ps1')).Hash
  foreach ($name in $licenseFiles) { $hashes += (Get-FileHash -LiteralPath (Join-Path $PSScriptRoot $name)).Hash }
  $sha=[System.Security.Cryptography.SHA256]::Create()
  try { $tag=([BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($hashes + $SelfContained.IsPresent))).Replace('-','')).Substring(0,12) } finally { $sha.Dispose() }
  $out = Join-Path $PSScriptRoot "artifacts\registered\$label-$tag"
} else {
  $out = Join-Path $PSScriptRoot "artifacts\$label"
}
$manifest=Join-Path $out 'AppxManifest.xml'
$flag = if($Simulated){'true'}else{'false'}
$standalone = if($SelfContained){'true'}else{'false'}
$current = if($Register){ Get-AppxPackage -Name XingHaiHuShen.Translate }
if ($Register -and $current -and $current.InstallLocation -eq $out -and (Test-Path -LiteralPath $manifest)) {
  Write-Host "This build is already registered at $out"
  return
}
dotnet publish $project -c $Configuration -r $Runtime --self-contained $standalone "-p:TranslateSimulated=$flag" -o $out
if($LASTEXITCODE -ne 0){ throw 'dotnet publish failed.' }
foreach ($name in $licenseFiles) {
  $original = (Get-FileHash -LiteralPath (Join-Path $PSScriptRoot $name)).Hash
  $published = (Get-FileHash -LiteralPath (Join-Path $out $name)).Hash
  if ($original -ne $published) { throw "Published $name differs from the repository." }
}
foreach ($notice in 'ATTRIBUTION.md','CC-BY-SA-4.0.txt','Princeton-WordNet-LICENSE.txt','Chinese-Open-Wordnet-LICENSE.txt') {
  $original = (Get-FileHash -LiteralPath (Join-Path $root "Translate.Core/Data/$notice")).Hash
  $published = (Get-FileHash -LiteralPath (Join-Path $out "dictionary/$notice")).Hash
  if ($original -ne $published) { throw "Published dictionary notice differs: $notice." }
}
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'tools\Register-Translate.ps1') -Destination $out
if($Register){
  & (Join-Path $out 'Register-Translate.ps1')
}
Write-Host ("Build directory: " + $out)
