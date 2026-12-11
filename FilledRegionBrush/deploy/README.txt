Кисть штриховки, Контекстный фильтр и Среднее по линии для Revit 2019

1. Extract the entire ZIP archive to one folder.
2. Close Revit and double-click Install.cmd.
3. Start Revit 2019 and open the "Инструменты армирования" tab.

The installer disables the old standalone MosaicValuePicker registration in the
same Revit version, keeping its manifest as a .disabled backup. The line average
command is included under "Армирование плиты".
   It contains "Кисть штриховки", "Контекстный фильтр" and "Среднее по линии".

For "Среднее по линии", choose the CAD underlay and its original DXF on a plan.
Two clicks define a line. The label shows the cell count, average and a swatch
from the source palette, if available. Esc closes the tool.

The installer needs no administrator rights. It copies the DLLs into your own
%APPDATA%\Autodesk\Revit\Addins\2019\FilledRegionBrush folder and creates
FilledRegionBrush.addin with the correct path for your computer.

To update the tool later, extract a newer ZIP and run Install.cmd again.

An existing MyInstrumentsForRevit installation is left untouched. Its original
Context Filter button remains available; this package adds a separate button
to the "Инструменты армирования" tab.
