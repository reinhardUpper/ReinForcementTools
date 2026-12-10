Mosaic Value Picker - experimental add-in for Revit 2019

1. Extract the whole ZIP and close Revit.
2. Run Install.cmd. Administrator rights are not required.
3. Link or import the original DXF on a floor plan.
4. Start "Значение мозаики" on the "Рисование штриховки" tab.
5. Select the CAD instance, choose its original DXF file, then click cells.
   Esc ends the command. A shared cell edge reports both possible values.

For a line average, start "Среднее по линии" on the same panel, select the CAD
instance and source DXF, then click to start. The line follows the cursor until
the second click. The label shows the cell count and their arithmetic mean.
The next click starts a new line. Esc removes the overlay and exits.

The add-in uses its own manifest and does not change existing add-ins.
The Revit coordinate conversion still needs confirmation in a real model.
