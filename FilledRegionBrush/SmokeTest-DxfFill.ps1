param(
    [ValidateSet('2019','2021')][string]$RevitVersion = '2021',
    [string]$DxfPath
)

$ErrorActionPreference = 'Stop'
$folder = if ($RevitVersion -eq '2021') { 'bin\2021\Release' } else { 'bin\Release' }
$dll = [Reflection.Assembly]::LoadFrom((Join-Path $PSScriptRoot "$folder\FilledRegionBrush.dll"))
$indexType = $dll.GetType('FilledRegionBrush.Mosaic.MosaicIndex', $true)
$pointType = $dll.GetType('FilledRegionBrush.Mosaic.DxfPoint', $true)
$gridType = $dll.GetType('FilledRegionBrush.Mosaic.MosaicFillGrid', $true)
$xField = $pointType.GetField('X')
$yField = $pointType.GetField('Y')
$pointMap = [Func[object,object]].GetGenericTypeDefinition().MakeGenericType(@($pointType, $pointType))
$feet = 1000.0 / 304.8
$step = 300.0 / 304.8

function New-Point([double]$x, [double]$y) {
    [Activator]::CreateInstance($pointType, @($x,$y))
}

function Open-Grid([string]$path, [bool]$rotate = $false) {
    $index = $indexType.GetMethod('LoadForFill').Invoke($null, @($path))
    $fieldX = $xField; $fieldY = $yField; $coordinateType = $pointType; $scale = $feet
    $transform = [System.Management.Automation.LanguagePrimitives]::ConvertTo({ param($point)
        $x = $fieldX.GetValue($point) * $scale
        $y = $fieldY.GetValue($point) * $scale
        $coordinates = if ($rotate) { @([double](100 - $y), [double](200 + $x)) } else { @([double]$x, [double]$y) }
        [Activator]::CreateInstance($coordinateType, $coordinates)
    }.GetNewClosure(), $pointMap)
    $grid = $gridType.GetMethod('TryCreate').Invoke($null, @($index, $transform))
    if ($null -eq $grid) { throw 'Could not build the 300 mm mosaic grid.' }
    return $grid
}

function Read-Selection($grid, $point, [bool]$vertical) {
    $gridType.GetMethod('Select').Invoke($grid, @($point, $vertical))
}

function Assert-Row($grid, [int]$row, [int]$clickColumn, [int]$first, [int]$count, [int]$band) {
    $result = Read-Selection $grid (New-Point (($clickColumn + 0.5) * $step) (($row + 0.5) * $step)) $true
    $cells = $result.GetType().GetField('Cells').GetValue($result)
    if ($cells.Count -ne $count) { throw "Row $row returned $($cells.Count) cells, expected $count." }
    if ($count -gt 0) {
        $clickedBand = $result.GetType().GetField('ClickedBand').GetValue($result)
        if ($clickedBand.GetType().GetField('Number').GetValue($clickedBand) -ne $band) {
            throw "Unexpected band in row $row."
        }
    }
    foreach ($address in $cells) {
        if ($address.Y -ne $row -or $address.X -lt $first -or $address.X -ge ($first + $count)) {
            throw "Unexpected position in row $row."
        }
    }
    return $result
}

$path = Join-Path ([IO.Path]::GetTempPath()) ('brush-mosaic-' + [guid]::NewGuid().ToString('N') + '.dxf')
try {
    $lines = [Collections.Generic.List[string]]::new()
    function Record([string[]]$pairs) { $lines.AddRange($pairs) }
    function Number([double]$n) { $n.ToString('R', [Globalization.CultureInfo]::InvariantCulture) }
    Record @('0','SECTION','2','TABLES','0','LAYER','2','layer_result_palette','62','-7','70','0','0','ENDSEC','0','SECTION','2','ENTITIES')
    $colors = @(0x9f7fff, 0xffff00, 0x0000ff, 0xff0000)
    for ($i = 0; $i -lt $colors.Count; $i++) {
        $next = $i + 1
        Record @('0','SOLID','8','layer_result_palette','420',$colors[$i],'10',$i,'20','3','11',$next,'21','3','12',$i,'22','3.2','13',$next,'23','3.2')
    }
    $thresholds = @(0,10,20,30,40)
    for ($i = 0; $i -lt $thresholds.Count; $i++) {
        Record @('0','TEXT','8','layer_result_palette','1',$thresholds[$i],'10',$i,'20','2.9')
    }
    $data = @(
        @(0,0,9,19,9,9,0),
        @(39,9,19,18,9,9,0),
        @(8,12,13,14,9),
        @(0,11,31,13,15,14,18,9),
        @(0,0,10,0,0),
        @(11,12,13),
        @(0,11,17,13,15,14,18,9),
        @(0,0,9,19,9,9,0),
        @(5,15,25,35),
        @(5,35,35,35,35,5),
        @(0,0,9,15,15,15,8),
        @(0,0,8,15,16,9,0)
    )
    $rowNumbers = @(0,3,6,9,12,15,18,19,22,25,29,32)
    for ($row = 0; $row -lt $data.Count; $row++) {
        $y = 0.3 * $rowNumbers[$row]
        $upper = Number ($y + 0.3)
        for ($i = 0; $i -lt $data[$row].Count; $i++) {
            $x = $i * 0.3
            $left = Number $x; $right = Number ($x + 0.3); $low = Number $y
            $v = $data[$row][$i]
            $rgb = if ($v -lt 10) { $colors[0] } elseif ($v -lt 20) { $colors[1] } elseif ($v -lt 30) { $colors[2] } else { $colors[3] }
            Record @('0','3DFACE','8','layer_elements','420',$rgb,'10',$left,'20',$low,'11',$right,'21',$low,'12',$right,'22',$upper,'13',$left,'23',$upper)
            Record @('0','TEXT','8','layer_result_values','1',$v,'10',(Number ($x + 0.25)),'20',(Number ($y + 0.25)),'40','0.1')
        }
    }
    Record @('0','ENDSEC','0','EOF')
    [IO.File]::WriteAllLines($path,$lines)

    $grid = Open-Grid $path
    $intersects = $gridType.GetMethod('Intersects')
    if (-not $intersects.Invoke($grid, @([double](0.25 * $step), [double](0.75 * $step), [double]0, [double]$step)) -or
        $intersects.Invoke($grid, @([double]0, [double]$step, [double]$step, [double](2 * $step))) -or
        $intersects.Invoke($grid, @([double](-$step), [double]0, [double]0, [double]$step))) {
        throw 'The saved-region overlap test must detect mosaic cells and ignore gaps and shared edges.'
    }
    'Mosaic overlap: existing zone detection, empty rows and edge-only contact passed.'
    $single = Assert-Row $grid 0 3 3 1 2
    $null = Assert-Row $grid 3 2 2 2 2
    $null = Assert-Row $grid 6 1 1 3 2
    $three = Assert-Row $grid 29 3 3 3 2
    $two = Assert-Row $grid 32 3 3 2 2
    $null = Assert-Row $grid 9 1 1 6 2
    $null = Assert-Row $grid 0 0 0 0 0
    $null = Assert-Row $grid 12 2 0 0 0
    $null = Assert-Row $grid 15 0 0 0 0
    $null = Assert-Row $grid 22 0 0 0 0
    $yellow = Assert-Row $grid 22 1 1 3 2
    $blue = Assert-Row $grid 22 2 2 2 3
    $red = Assert-Row $grid 22 3 0 0 0
    $selectionType = $yellow.GetType()
    $yellowComponent = $selectionType.GetField('Component').GetValue($yellow)
    $blueComponent = $selectionType.GetField('Component').GetValue($blue)
    $seedField = $selectionType.GetField('Seed')
    if ($yellowComponent.Count -ne 3 -or $blueComponent.Count -ne 2 -or
        -not $yellowComponent.Contains($seedField.GetValue($blue)) -or
        -not $blueComponent.Contains($seedField.GetValue($red)) -or
        $selectionType.GetField('BelowThresholdRuns').GetValue($red) -ne 1) {
        throw 'The four-band row did not keep its nested components or rejected red threshold.'
    }
    $mixed = Read-Selection $grid (New-Point (3.5 * $step) (19.5 * $step)) $true
    $mixedCells = $mixed.GetType().GetField('Cells').GetValue($mixed)
    if (@($mixedCells | Where-Object { $_.Y -eq 18 }).Count -ne 6 -or
        @($mixedCells | Where-Object { $_.Y -eq 19 }).Count -ne 1) {
        throw 'A mixed-width connected zone did not process its rows independently.'
    }
    $brushStep = 250.0 / 304.8
    $toBrushCells = $gridType.GetMethod('ToBrushCells')
    $cellsField = $selectionType.GetField('Cells')
    foreach ($selection in @($single, $two, $three)) {
        $row = $seedField.GetValue($selection).Y
        $converted = $toBrushCells.Invoke($null, @($selection, $brushStep, $step))
        if ($converted.Count -ne 5 -or @($converted | Where-Object { $_.Y -ne $row }).Count -gt 0) {
            throw "Short row $row must project to exactly five 250 mm brush cells."
        }
        foreach ($cell in $cellsField.GetValue($selection)) {
            $first = [int][Math]::Floor($cell.X * 1.2 + 1e-8)
            $last = [int][Math]::Ceiling(($cell.X + 1) * 1.2 - 1e-8) - 1
            foreach ($x in $first..$last) {
                if (-not $converted.Contains([Drawing.Point]::new($x,$row))) {
                    throw "Projection left an original DXF cell partially uncovered in row $row."
                }
            }
        }
    }
    $originalGrid = $toBrushCells.Invoke($null, @($three, $step, $step))
    if ($originalGrid.Count -ne 4 -or -not $originalGrid.Contains([Drawing.Point]::new(2,29))) {
        throw 'A short run with equal grid pitches must use the winning four-cell sampling window.'
    }
    $mixedProjection = $toBrushCells.Invoke($null, @($mixed, $brushStep, $step))
    if (@($mixedProjection | Where-Object { $_.Y -eq 18 }).Count -ne 8 -or
        @($mixedProjection | Where-Object { $_.Y -eq 19 }).Count -ne 5) {
        throw 'Only the short row of a mixed-width zone should use the minimum width.'
    }

    $projectCells = $gridType.GetMethod('ProjectCells')
    $row = [Collections.Generic.HashSet[Drawing.Point]]::new()
    $column = [Collections.Generic.HashSet[Drawing.Point]]::new()
    foreach ($i in 0..3) {
        $null = $row.Add([Drawing.Point]::new($i,0))
        $null = $column.Add([Drawing.Point]::new(0,$i))
    }
    $widened = $projectCells.Invoke($null, @($row, $brushStep, $step))
    $lengthened = $projectCells.Invoke($null, @($column, $step, $brushStep))
    if ($widened.Count -ne 5 -or -not $widened.Contains([Drawing.Point]::new(4,0)) -or
        $lengthened.Count -ne 5 -or -not $lengthened.Contains([Drawing.Point]::new(0,4))) {
        throw '1200 mm must cover five 250 mm cells in either direction.'
    }

    # The first column can have any of five offsets relative to the 250 mm grid.
    foreach ($count in 4,6,7) {
        $width = [Math]::Ceiling($count * 300.0 / 250)
        foreach ($offset in -4..4) {
            $row.Clear()
            $column.Clear()
            foreach ($i in $offset..($offset + $count - 1)) {
                foreach ($j in 1..2) {
                    $null = $row.Add([Drawing.Point]::new($i,$j))
                    $null = $column.Add([Drawing.Point]::new($j,$i))
                }
            }
            $across = $projectCells.Invoke($null, @($row, $brushStep, $step))
            $along = $projectCells.Invoke($null, @($column, $step, $brushStep))
            if ($across.Count -ne 2 * $width -or $along.Count -ne $across.Count) {
                throw "Unexpected projection of $count source cells at column $offset."
            }
            foreach ($cell in $across) {
                if ($cell.Y -notin 1,2 -or -not $along.Contains([Drawing.Point]::new($cell.Y,$cell.X))) {
                    throw 'The projected rows changed height or diverged after transposition.'
                }
            }
        }
    }
    'Two rows, 4/6/7 elements, nine offsets and both anchorage directions passed.'

    $onBoundary = [Collections.Generic.HashSet[Drawing.Point]]::new()
    $null = $onBoundary.Add([Drawing.Point]::new(5,-1))
    $covered = $projectCells.Invoke($null, @($onBoundary, $brushStep, $step))
    if ($covered.Count -ne 2 -or -not $covered.Contains([Drawing.Point]::new(6,-1)) -or
        -not $covered.Contains([Drawing.Point]::new(7,-1))) { throw 'A shared grid edge must not add a cell.' }
    'DXF coverage: 1200 mm rounds to 1250 mm, both axes, partial edges and exact grid boundaries passed.'

    $rotated = Open-Grid $path $true
    $rotatedResult = Read-Selection $rotated (New-Point (100 - 0.5 * $step) (200 + 3.5 * $step)) $false
    $rotatedCells = $toBrushCells.Invoke($null, @($rotatedResult, $step, $brushStep))
    if ($rotatedCells.Count -ne 5 -or @($rotatedCells | Select-Object -ExpandProperty X -Unique).Count -ne 1) {
        throw 'Horizontal anchorage did not extend across the rotated row.'
    }
    'Synthetic mosaic: nested bands, threshold equality, no band promotion, widths 1, 2, 3 and 6, background, missing cell, rotation and 250 mm grid passed.'

    # A wider edge element must not shift the interior lattice or spread a peak to adjacent cells.
    $irregularIndex = $indexType.GetMethod('LoadForFill').Invoke($null, @([string]$path))
    $irregularMap = [System.Management.Automation.LanguagePrimitives]::ConvertTo({ param($p)
        $x = $xField.GetValue($p)
        if ($x -eq 0) { $x = -0.115 }
        New-Point ($x * $feet) ($yField.GetValue($p) * $feet)
    }, $pointMap)
    $palette = $indexType.GetProperty('Palette').GetValue($irregularIndex)
    $bands = $palette.GetType().GetProperty('Bands').GetValue($palette)
    $irregular = $gridType.GetMethod('Resample').Invoke($null, @($irregularIndex,$irregularMap,$bands))
    $null = Assert-Row $irregular 0 3 3 1 2
    $null = Assert-Row $irregular 22 3 0 0 0
    $null = Assert-Row $irregular 22 2 2 2 3
    'Irregular edge: single peak, rejected red band and four-cell mean passed.'

    $automatic = @($gridType.GetMethod('SelectAll').Invoke($grid, @($true)))
    $bandField = $selectionType.GetField('ClickedBand')
    $numberField = $bandField.FieldType.GetField('Number')
    $isolated = @($automatic | Where-Object { $seedField.GetValue($_).Y -eq 25 })
    $numbers = @($isolated | ForEach-Object { $numberField.GetValue($bandField.GetValue($_)) })
    if (($numbers -join ',') -ne '4,3,2' -or @($isolated | Where-Object { $cellsField.GetValue($_).Count -ne 4 }).Count -gt 0) {
        throw 'Automatic fill did not include the isolated red run in every working layer exactly once.'
    }
    $mixedBands = @($automatic | Where-Object { $seedField.GetValue($_).Y -eq 22 -and $cellsField.GetValue($_).Count -gt 0 } |
        ForEach-Object { $numberField.GetValue($bandField.GetValue($_)) })
    if (($mixedBands -join ',') -ne '3,2') { throw 'Automatic fill promoted the short row or skipped a passing layer.' }
    foreach ($selection in @($two, $three)) {
        $row = $seedField.GetValue($selection).Y
        $autoRows = @($automatic | Where-Object { $seedField.GetValue($_).Y -eq $row })
        if ($autoRows.Count -ne 1 -or -not $toBrushCells.Invoke($null, @($autoRows[0].PSObject.BaseObject, $brushStep, $step)).SetEquals(
            $toBrushCells.Invoke($null, @($selection, $brushStep, $step)))) {
            throw "Automatic and clicked short-row widths diverged for row $row."
        }
    }
    'Automatic fill: isolated highest-band component, cumulative layers and rejected short red run passed.'

    $simplify = $dll.GetType('FilledRegionBrush.Mosaic.OrthogonalContourSimplification', $true).GetMethod('Simplify')
    $rectangle = [Collections.Generic.HashSet[Drawing.Point]]::new()
    foreach ($x in 0..3) { foreach ($y in 0..2) { $null = $rectangle.Add([Drawing.Point]::new($x,$y)) } }
    $withTips = [Collections.Generic.HashSet[Drawing.Point]]::new($rectangle)
    $null = $withTips.Add([Drawing.Point]::new(1,3))
    $null = $withTips.Add([Drawing.Point]::new(4,0))
    $null = $withTips.Add([Drawing.Point]::new(12,12))
    $trimmed = $simplify.Invoke($null, @(,$withTips))
    if (-not $trimmed.SetEquals($rectangle) -or $withTips.Count -ne 15) { throw 'Isolated tips must be omitted without modifying the draft.' }
    $oneCellZone = [Collections.Generic.HashSet[Drawing.Point]]::new()
    $null = $oneCellZone.Add([Drawing.Point]::new(0,0))
    if (-not $oneCellZone.SetEquals($simplify.Invoke($null, @(,$oneCellZone)))) { throw 'A complete one-cell zone is not a protrusion.' }

    $plateau = [Collections.Generic.HashSet[Drawing.Point]]::new()
    foreach ($x in -4..-1) { foreach ($y in 0..2) { $null = $plateau.Add([Drawing.Point]::new($x,$y)) } }
    $null = $plateau.Add([Drawing.Point]::new(-2,3))
    $null = $plateau.Add([Drawing.Point]::new(-1,3))
    $leveled = $simplify.Invoke($null, @(,$plateau))
    if ($leveled.Count -ne 16 -or -not $leveled.Contains([Drawing.Point]::new(-4,3))) {
        throw 'Four consecutive columns must share the supported edge.'
    }
    $transposed = [Collections.Generic.HashSet[Drawing.Point]]::new()
    foreach ($p in $plateau) { $null = $transposed.Add([Drawing.Point]::new($p.Y,$p.X)) }
    $sideways = $simplify.Invoke($null, @(,$transposed))
    if ($sideways.Count -ne $leveled.Count -or @($leveled | Where-Object { -not $sideways.Contains([Drawing.Point]::new($_.Y,$_.X)) }).Count -gt 0) {
        throw 'Orthogonal simplification must behave the same when exchanging the two axes.'
    }
    $stepAndRun = [Collections.Generic.HashSet[Drawing.Point]]::new($rectangle)
    foreach ($x in 2..3) { foreach ($y in 3..6) { $null = $stepAndRun.Add([Drawing.Point]::new($x,$y)) } }
    foreach ($x in 10..14) { $null = $stepAndRun.Add([Drawing.Point]::new($x,0)) }
    $preserved = $simplify.Invoke($null, @(,$stepAndRun))
    if (-not $preserved.SetEquals($stepAndRun)) { throw 'A large step or a narrow connected run was erroneously changed.' }

    $leveledOnBrushGrid = $gridType.GetMethod('ProjectCells').Invoke($null, @($leveled, [double](250.0 / 304.8), $step))
    if ($leveledOnBrushGrid.Count -ne 20) {
        throw 'Four 300 mm source cells must be simplified before projecting to the 250 mm brush grid.'
    }
    $leveledShortRun = [Collections.Generic.HashSet[Drawing.Point]]::new($cellsField.GetValue($three))
    $null = $leveledShortRun.Add([Drawing.Point]::new(2,29))
    $leveledShortOnBrushGrid = $gridType.GetMethod('ProjectSimplifiedCells').Invoke($null, @($three, $leveledShortRun, $brushStep, $step))
    if ($leveledShortOnBrushGrid.Count -ne 5 -or -not $leveledShortOnBrushGrid.Contains([Drawing.Point]::new(7,29))) {
        throw 'Orthogonal simplification reintroduced excess width or clipped the original short row.'
    }
    $opening = [Collections.Generic.HashSet[Drawing.Point]]::new()
    foreach ($x in 0..7) { foreach ($y in 0..9) {
        if ($x -lt 2 -or $x -gt 5 -or $y -lt 3 -or $y -gt 6) { $null = $opening.Add([Drawing.Point]::new($x,$y)) }
    } }
    $simplifiedOpening = $simplify.Invoke($null, @(,$opening))
    if (-not $opening.SetEquals($simplifiedOpening)) { throw 'Simplification changed the rectangular interior opening.' }
    'Orthogonal contour: isolated tips removed, four-column edge, both axes, narrow runs, larger step, hole and 250 mm projection passed.'

    if ($DxfPath) {
        $grid = Open-Grid $DxfPath $true
        $index = $indexType.GetMethod('LoadForFill').Invoke($null, @($DxfPath))
        $first = $indexType.GetField('Faces').GetValue($index)[0]
        $center = $first.GetType().GetField('Center').GetValue($first)
        $x = 100 - $yField.GetValue($center) * $feet
        $y = 200 + $xField.GetValue($center) * $feet
        $selection = Read-Selection $grid (New-Point $x $y) $false
        if (-not $selection.GetType().GetField('Found').GetValue($selection)) { throw 'Real DXF cell not found.' }
        $zones = @($gridType.GetMethod('SelectAll').Invoke($grid, @($false)) | Where-Object { $cellsField.GetValue($_).Count -gt 0 })
        if ($zones.Count -eq 0) { throw 'Automatic fill found no working zones in the real DXF.' }
        foreach ($zone in $zones) {
            $required = $projectCells.Invoke($null, @($cellsField.GetValue($zone), $step, $brushStep))
            $painted = $toBrushCells.Invoke($null, @($zone.PSObject.BaseObject, $step, $brushStep))
            if (-not $required.IsSubsetOf($painted)) { throw 'Projection clipped qualifying cells of the real DXF.' }
        }
        "Real DXF: rotated coordinates, source palette and $($zones.Count) calculated zones with full 250 mm projection coverage passed."
    }
}
finally { if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path } }
