param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',
    [ValidateSet('2019', '2021')]
    [string]$RevitVersion = '2019'
)

$ErrorActionPreference = 'Stop'
$projectDir = $PSScriptRoot
$brushProject = Join-Path $projectDir 'FilledRegionBrush.csproj'
& dotnet build $brushProject -c $Configuration "-p:RevitVersion=$RevitVersion"
if ($LASTEXITCODE -ne 0) {
    throw "Не удалось собрать FilledRegionBrush для Revit $RevitVersion."
}
$brushBin = if ($RevitVersion -eq '2021') { 'bin\2021' } else { 'bin' }
$sourceDll = Join-Path $projectDir "$brushBin\$Configuration\FilledRegionBrush.dll"
$filterProject = Join-Path $projectDir 'ContextFilter\src\ContextFilter.Plugin\ContextFilter.Plugin.csproj'
& dotnet build $filterProject -c $Configuration "-p:RevitVersion=$RevitVersion"
if ($LASTEXITCODE -ne 0) {
    throw "Не удалось собрать ContextFilter для Revit $RevitVersion."
}
$filterOutput = Join-Path $projectDir "ContextFilter\artifacts\$RevitVersion\$Configuration"
$installerPath = Join-Path $projectDir 'deploy\Install-Brush.ps1'
$installerBytes = [System.IO.File]::ReadAllBytes($installerPath)
if (@($installerBytes | Where-Object { $_ -gt 127 }).Count -gt 0) {
    throw 'Install-Brush.ps1 must contain ASCII only for Windows PowerShell 5.1 compatibility.'
}
$filterDlls = @(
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
foreach ($file in $filterDlls) {
    if (-not (Test-Path -LiteralPath (Join-Path $filterOutput $file) -PathType Leaf)) {
        throw "Отсутствует зависимость ContextFilter: $file"
    }
}

$stagingDir = Join-Path $projectDir "obj\package-$RevitVersion"
$destinationDir = Join-Path $projectDir 'dist'
New-Item -ItemType Directory -Path $stagingDir, $destinationDir -Force | Out-Null

Copy-Item -LiteralPath $sourceDll -Destination (Join-Path $stagingDir 'FilledRegionBrush.dll') -Force
foreach ($file in $filterDlls) {
    Copy-Item -LiteralPath (Join-Path $filterOutput $file) -Destination (Join-Path $stagingDir $file) -Force
}
foreach ($file in @('Install.cmd', 'Install-Brush.ps1')) {
    Copy-Item -LiteralPath (Join-Path $projectDir "deploy\$file") -Destination (Join-Path $stagingDir $file) -Force
}
$instructions = Get-Content -LiteralPath (Join-Path $projectDir 'deploy\README.txt') -Raw -Encoding UTF8
$instructions.Replace('2019', $RevitVersion) | Set-Content -LiteralPath (Join-Path $stagingDir 'README.txt') -Encoding UTF8
Set-Content -LiteralPath (Join-Path $stagingDir 'RevitVersion.txt') -Value $RevitVersion -Encoding Ascii

$releaseDate = Get-Date -Format 'dd.MM'
$branch = git -C $projectDir rev-parse --abbrev-ref HEAD
if ($LASTEXITCODE -ne 0 -or !$branch) { throw 'Не удалось определить ветку сборки.' }
Add-Content -LiteralPath (Join-Path $stagingDir 'README.txt') -Value "Ветка: $branch. Revit $RevitVersion." -Encoding UTF8
$releaseDir = Join-Path $destinationDir "Revit$RevitVersion"
New-Item -ItemType Directory -Path $releaseDir -Force | Out-Null
$archive = Join-Path $releaseDir "КЖ1_$releaseDate.zip"
$packageFiles = @('FilledRegionBrush.dll') + $filterDlls + @('Install.cmd', 'Install-Brush.ps1', 'README.txt', 'RevitVersion.txt')
Compress-Archive -LiteralPath @($packageFiles | ForEach-Object { Join-Path $stagingDir $_ }) -DestinationPath $archive -Force
Write-Host "Готовый архив: $archive"
