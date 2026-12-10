param(
    [string]$InstallRoot
)

$ErrorActionPreference = 'Stop'
$addinId = '66F91151-86A7-4EA7-8537-8724A6EA580D'
$filterAddinId = '90C30BBC-E53B-4D76-B461-9DDC5B0FA4BF'
$revitVersion = (Get-Content -LiteralPath (Join-Path $PSScriptRoot 'RevitVersion.txt') -Raw).Trim()
if ($revitVersion -notin @('2019', '2021')) {
    throw "Unsupported Revit version: $revitVersion"
}
$packageDlls = @(
    'FilledRegionBrush.dll',
    'BrushContextFilter.Plugin.dll',
    'BrushContextFilter.Core.dll',
    'BrushContextFilter.UI.dll',
    'CommunityToolkit.Mvvm.dll',
    'Microsoft.Extensions.DependencyInjection.dll',
    'Microsoft.Extensions.DependencyInjection.Abstractions.dll',
    'Microsoft.Bcl.AsyncInterfaces.dll',
    'System.Buffers.dll',
    'System.ComponentModel.Annotations.dll',
    'System.Memory.dll',
    'System.Numerics.Vectors.dll',
    'System.Runtime.CompilerServices.Unsafe.dll',
    'System.Threading.Tasks.Extensions.dll'
)
if ([string]::IsNullOrWhiteSpace($InstallRoot)) {
    $InstallRoot = Join-Path ([Environment]::GetFolderPath('ApplicationData')) "Autodesk\Revit\Addins\$revitVersion"
    if (Get-Process -Name Revit -ErrorAction SilentlyContinue) {
        throw 'Close Revit before installing, then run Install.cmd again.'
    }
}

foreach ($file in $packageDlls) {
    if (-not (Test-Path -LiteralPath (Join-Path $PSScriptRoot $file) -PathType Leaf)) {
        throw "$file is missing. Extract the entire ZIP archive."
    }
}

$installDir = Join-Path $InstallRoot 'FilledRegionBrush'
$targetDll = Join-Path $installDir 'FilledRegionBrush.dll'
$filterDll = Join-Path $installDir 'BrushContextFilter.Plugin.dll'
$manifestPath = Join-Path $InstallRoot 'FilledRegionBrush.addin'

if (Test-Path -LiteralPath $manifestPath -PathType Leaf) {
    [xml]$existing = Get-Content -LiteralPath $manifestPath -Raw
    $existingIds = @($existing.RevitAddIns.AddIn | ForEach-Object { $_.AddInId })
    if ($addinId -notin $existingIds) {
        throw "The existing file $manifestPath belongs to another add-in. Installation stopped."
    }
}

New-Item -ItemType Directory -Path $installDir -Force | Out-Null
foreach ($file in $packageDlls) {
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot $file) -Destination (Join-Path $installDir $file) -Force
}

$assemblyPath = [System.Security.SecurityElement]::Escape($targetDll)
$filterAssemblyPath = [System.Security.SecurityElement]::Escape($filterDll)
$manifest = @"
<?xml version="1.0" encoding="utf-8"?>
<RevitAddIns>
  <AddIn Type="Application">
    <Name>FilledRegionBrush</Name>
    <Assembly>$assemblyPath</Assembly>
    <AddInId>$addinId</AddInId>
    <FullClassName>FilledRegionBrush.BrushApplication</FullClassName>
    <VendorId>PG</VendorId>
    <VendorDescription>Filled region drawing and DXF mosaic line averaging</VendorDescription>
  </AddIn>
  <AddIn Type="Application">
    <Name>Context Filter</Name>
    <Assembly>$filterAssemblyPath</Assembly>
    <AddInId>$filterAddinId</AddInId>
    <FullClassName>ContextFilter.Plugin.App</FullClassName>
    <VendorId>CTXF</VendorId>
    <VendorDescription>Context Filter for Revit</VendorDescription>
  </AddIn>
</RevitAddIns>
"@
[xml]$parsed = $manifest
[System.IO.File]::WriteAllText($manifestPath, $parsed.OuterXml, (New-Object System.Text.UTF8Encoding($false)))

Write-Host "Installed: $targetDll"
Write-Host "Installed: $filterDll"
Write-Host "Manifest: $manifestPath"
Write-Host "Start Revit $revitVersion now."
