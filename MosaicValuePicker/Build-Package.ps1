param(
    [ValidateSet('Debug','Release')][string]$Configuration = 'Release',
    [ValidateSet('2019','2021')][string]$RevitVersion = '2019'
)
$ErrorActionPreference = 'Stop'
$projectDir = $PSScriptRoot
$dll = Join-Path $projectDir "bin\$Configuration\MosaicValuePicker.dll"
if ($RevitVersion -eq '2021') {
    $dll = Join-Path $projectDir "bin\2021\$Configuration\MosaicValuePicker.dll"
}
if (-not (Test-Path -LiteralPath $dll -PathType Leaf)) {
    throw "Build MosaicValuePicker for Revit $RevitVersion in $Configuration first."
}
$installScript = Join-Path $projectDir 'deploy\Install.ps1'
if (@([System.IO.File]::ReadAllBytes($installScript) | Where-Object { $_ -gt 127 }).Count -ne 0) {
    throw 'Install.ps1 must contain ASCII only for Windows PowerShell 5.1.'
}
$staging = Join-Path $projectDir "obj\package-$RevitVersion"
$dist = Join-Path $projectDir 'dist'
New-Item -ItemType Directory -Path $staging,$dist -Force | Out-Null
Copy-Item -LiteralPath $dll -Destination (Join-Path $staging 'MosaicValuePicker.dll') -Force
foreach ($name in @('Install.cmd','Install.ps1')) {
    Copy-Item -LiteralPath (Join-Path $projectDir "deploy\$name") -Destination (Join-Path $staging $name) -Force
}
$instructions = Get-Content -LiteralPath (Join-Path $projectDir 'deploy\README.txt') -Raw -Encoding UTF8
$instructions.Replace('2019', $RevitVersion) | Set-Content -LiteralPath (Join-Path $staging 'README.txt') -Encoding UTF8
Set-Content -LiteralPath (Join-Path $staging 'RevitVersion.txt') -Value $RevitVersion -Encoding Ascii
$archive = Join-Path $dist "MosaicValuePicker-Revit$RevitVersion.zip"
$paths = @('MosaicValuePicker.dll','Install.cmd','Install.ps1','README.txt','RevitVersion.txt') |
    ForEach-Object { Join-Path $staging $_ }
Compress-Archive -LiteralPath $paths -DestinationPath $archive -Force
Write-Host "Package: $archive"
