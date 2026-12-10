param(
    [Parameter(Mandatory = $true)][string]$DxfPath,
    [ValidateSet('2019','2021')][string]$RevitVersion = '2019',
    [switch]$ExpectHiddenPalette
)
$ErrorActionPreference = 'Stop'
$buildFolder = if ($RevitVersion -eq '2021') { 'bin\2021\Release' } else { 'bin\Release' }
$assemblyPath = Join-Path $PSScriptRoot "$buildFolder\MosaicValuePicker.dll"
$assembly = [System.Reflection.Assembly]::LoadFrom($assemblyPath)
$type = $assembly.GetType('MosaicValuePicker.MosaicIndex', $true)
$load = $type.GetMethod('Load')
$index = $load.Invoke($null, @($DxfPath))
$count = $type.GetField('Faces').GetValue($index).Count
$values = $type.GetProperty('ValueCount').GetValue($index, $null)
$matched = $type.GetProperty('MatchedValueCount').GetValue($index, $null)
$unmatched = $type.GetProperty('Unmatched').GetValue($index, $null)
$ambiguous = $type.GetProperty('Ambiguous').GetValue($index, $null)
if ($count -ne 7841 -or $values -ne 7841 -or $matched -ne 7841 -or $unmatched -ne 0 -or $ambiguous -ne 0) {
    throw "Unexpected counts: faces=$count values=$values matched=$matched unmatched=$unmatched ambiguous=$ambiguous"
}
$find = $type.GetMethod('Find')
$first = $find.Invoke($index, @([double]70.95, [double]-1.05))
$second = $find.Invoke($index, @([double]71.25, [double]-1.05))
$edge = $find.Invoke($index, @([double]71.1, [double]-1.05))
if ($first.Count -ne 1 -or $second.Count -ne 1 -or $edge.Count -ne 2) {
    throw "Unexpected hit counts: first=$($first.Count) second=$($second.Count) edge=$($edge.Count)"
}
$hitType = $first[0].GetType()
$faceField = $hitType.GetField('Face')
$faceType = $faceField.GetValue($first[0]).GetType()
$valueField = $faceType.GetField('Value')
$firstValue = $valueField.GetValue($faceField.GetValue($first[0]))
$secondValue = $valueField.GetValue($faceField.GetValue($second[0]))
if ($firstValue -ne '8.3' -or $secondValue -ne '8.2') {
    throw "Unexpected values: $firstValue, $secondValue"
}
Write-Output "C# DXF parser OK: $count pairs; 8.3 / 8.2; common edge has two hits."

$pointType = $assembly.GetType('MosaicValuePicker.DxfPoint', $true)
$analysisType = $assembly.GetType('MosaicValuePicker.MosaicLineAnalysis', $true)
$calculate = $analysisType.GetMethod('Calculate')

function Assert-LineResult {
    param([string]$Name, [double[]]$Coordinates, [int]$Count, $Mean, [int]$Missing = 0)
    $start = [Activator]::CreateInstance($pointType, @($Coordinates[0], $Coordinates[1]))
    $end = [Activator]::CreateInstance($pointType, @($Coordinates[2], $Coordinates[3]))
    $result = $calculate.Invoke($null, @($index, $start, $end))
    $actualCount = $analysisType.GetProperty('Count').GetValue($result, $null)
    $actualMean = $analysisType.GetProperty('Mean').GetValue($result, $null)
    $actualMissing = $analysisType.GetProperty('MissingCount').GetValue($result, $null)
    if ($actualCount -ne $Count -or $actualMean -ne $Mean -or $actualMissing -ne $Missing) {
        throw "Unexpected result for ${Name}: cells=$actualCount mean=$actualMean missing=$actualMissing"
    }
    Write-Output "${Name}: cells=$actualCount mean=$actualMean missing=$actualMissing"
}

Assert-LineResult 'Two adjacent cells' @(70.95,-1.05,71.25,-1.05) 2 8.25d
Assert-LineResult 'Reversed segment' @(71.25,-1.05,70.95,-1.05) 2 8.25d
Assert-LineResult 'Unequal crossing lengths' @(71.08,-1.05,71.37,-1.05) 2 8.25d
Assert-LineResult 'Segment starts outside' @(70.7,-1.05,71.25,-1.05) 2 8.25d
Assert-LineResult 'Segment stays inside one cell' @(70.87,-1.05,71.03,-1.05) 1 8.3d
Assert-LineResult 'Shared edge only' @(71.1,-1.1,71.1,-1.0) 0 $null
Assert-LineResult 'Ends at neighboring corner' @(70.95,-1.05,71.1,-0.9) 1 8.3d
Assert-LineResult 'Outside the mosaic' @(0,0,2,2) 0 $null
$secondFace = $faceField.GetValue($second[0])
try {
    $valueField.SetValue($secondFace, $null)
    Assert-LineResult 'Missing label' @(70.95,-1.05,71.25,-1.05) 1 8.3d 1
}
finally {
    $valueField.SetValue($secondFace, $secondValue)
}

$palette = $type.GetProperty('Palette').GetValue($index, $null)
$start = [Activator]::CreateInstance($pointType, @([double]70.95, [double]-1.05))
$end = [Activator]::CreateInstance($pointType, @([double]71.25, [double]-1.05))
$result = $calculate.Invoke($null, @($index, $start, $end))
$labelType = $assembly.GetType('MosaicValuePicker.MosaicLineLabel', $true)
$label = $labelType.GetMethod('FromAnalysis').Invoke($null, @($result, $palette))
$rgb = $labelType.GetField('Rgb').GetValue($label)
if ($ExpectHiddenPalette) {
    if ($null -ne $rgb) { throw 'An invisible palette must not produce a swatch.' }
    Write-Output 'Line label retains the average without a swatch when the DXF palette is hidden.'
} else {
    if ($rgb -ne 0x9f7fff) { throw "Expected the source DXF swatch for 8.25, got $rgb" }
    Write-Output ('Line label includes the source DXF swatch #{0:X6}.' -f $rgb)
}
