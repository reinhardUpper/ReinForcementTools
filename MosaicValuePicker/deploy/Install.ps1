param([string]$InstallRoot)
$ErrorActionPreference = 'Stop'
$addinId = '5E5A258A-15A8-4146-BE18-3CE0424F383D'
$revitVersion = (Get-Content -LiteralPath (Join-Path $PSScriptRoot 'RevitVersion.txt') -Raw).Trim()
if ($revitVersion -notin @('2019','2021')) {
    throw "Unsupported Revit version: $revitVersion"
}

if ([string]::IsNullOrWhiteSpace($InstallRoot)) {
    $InstallRoot = Join-Path ([Environment]::GetFolderPath('ApplicationData')) "Autodesk\Revit\Addins\$revitVersion"
    if (Get-Process -Name Revit -ErrorAction SilentlyContinue) {
        throw 'Close Revit before installing, then run Install.cmd again.'
    }
}

$sourceDll = Join-Path $PSScriptRoot 'MosaicValuePicker.dll'
if (-not (Test-Path -LiteralPath $sourceDll -PathType Leaf)) {
    throw 'MosaicValuePicker.dll is missing. Extract the entire ZIP archive.'
}
$installDir = Join-Path $InstallRoot 'MosaicValuePicker'
$targetDll = Join-Path $installDir 'MosaicValuePicker.dll'
$manifestPath = Join-Path $InstallRoot 'MosaicValuePicker.addin'

if (Test-Path -LiteralPath $manifestPath -PathType Leaf) {
    [xml]$existing = Get-Content -LiteralPath $manifestPath -Raw
    $ids = @($existing.RevitAddIns.AddIn | ForEach-Object { $_.AddInId })
    if ($addinId -notin $ids) {
        throw "The existing file $manifestPath belongs to another add-in. Installation stopped."
    }
}

New-Item -ItemType Directory -Path $installDir -Force | Out-Null
Copy-Item -LiteralPath $sourceDll -Destination $targetDll -Force
$assemblyPath = [System.Security.SecurityElement]::Escape($targetDll)
$manifest = @"
<?xml version="1.0" encoding="utf-8"?>
<RevitAddIns>
  <AddIn Type="Application">
    <Name>Mosaic Value Picker</Name>
    <Assembly>$assemblyPath</Assembly>
    <AddInId>$addinId</AddInId>
    <FullClassName>MosaicValuePicker.App</FullClassName>
    <VendorId>PG</VendorId>
    <VendorDescription>DXF mosaic value lookup</VendorDescription>
  </AddIn>
</RevitAddIns>
"@
[xml]$parsed = $manifest
[System.IO.File]::WriteAllText($manifestPath, $parsed.OuterXml, (New-Object System.Text.UTF8Encoding($false)))
Write-Host "Installed: $targetDll"
Write-Host "Manifest: $manifestPath"
Write-Host "Start Revit $revitVersion now."
