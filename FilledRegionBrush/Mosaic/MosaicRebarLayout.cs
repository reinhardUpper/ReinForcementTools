using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;

namespace FilledRegionBrush.Mosaic
{
    internal sealed class MosaicRebarLayout
    {
        internal sealed class Layer
        {
            public readonly int Number, Diameter;
            public readonly MosaicFillGrid.FillSelection Selection;
            public readonly HashSet<Point> Cells;

            public Layer(int number, int diameter, MosaicFillGrid.FillSelection selection, HashSet<Point> cells)
            { Number = number; Diameter = diameter; Selection = selection; Cells = cells; }
        }

        private sealed class CalculatedArea
        {
            public readonly MosaicFillGrid.FillSelection Selection;
            public readonly HashSet<Point> Cells;
            public readonly int[] Diameters;

            public CalculatedArea(MosaicFillGrid.FillSelection selection, HashSet<Point> cells, int[] diameters)
            { Selection = selection; Cells = cells; Diameters = diameters; }
        }

        public readonly List<Layer> Layers = new List<Layer>();
        public readonly HashSet<Point> AboveScale = new HashSet<Point>();

        public Layer LayerAt(Point seed, int number)
        { return Layers.FirstOrDefault(layer => layer.Number == number && layer.Selection.Component.Contains(seed)); }

        public static MosaicRebarLayout Calculate(MosaicFillGrid grid, MosaicRebarScale scale, bool vertical,
            double stepX, double stepY)
        {
            var result = new MosaicRebarLayout();
            var calculated = new List<CalculatedArea>();
            int projectedCount = 0;
            foreach (var selection in grid.SelectAll(vertical))
            {
                var diameters = scale.WorkingIntervals[selection.ClickedBand.Number - 1].Diameters;
                if (diameters.Length == 0)
                {
                    result.AboveScale.UnionWith(MosaicFillGrid.ProjectCells(selection.Cells, stepX, stepY));
                    continue;
                }
                var cells = MosaicFillGrid.ToBrushCells(selection, stepX, stepY);
                projectedCount += cells.Count;
                CheckLimit(projectedCount);
                calculated.Add(new CalculatedArea(selection, cells, diameters));
            }

            int layerCount = scale.WorkingIntervals.Max(item => item.Diameters.Length);
            int total = result.AboveScale.Count;
            for (int layer = 2; layer <= layerCount; layer++)
            {
                int index = layer - 1;
                int baseBand = scale.Bands.First(b => scale.WorkingIntervals[b.Number - 1].Diameters.Length >= layer).Number;
                var bases = calculated.Where(area => area.Selection.ClickedBand.Number == baseBand).ToList();
                var byCell = new Dictionary<Point, CalculatedArea>();
                var children = bases.ToDictionary(area => area, area => new List<CalculatedArea> { area });
                foreach (var area in bases)
                    foreach (var cell in area.Selection.Component)
                        byCell.Add(cell, area);
                foreach (var area in calculated)
                {
                    CalculatedArea parent;
                    if (area.Selection.ClickedBand.Number > baseBand && area.Cells.Count > 0 &&
                        byCell.TryGetValue(area.Selection.Seed, out parent))
                        children[parent].Add(area);
                }

                var layers = new List<Layer>();
                foreach (var area in bases)
                {
                    var cells = new HashSet<Point>();
                    foreach (var member in children[area]) cells.UnionWith(member.Cells);
                    if (cells.Count == 0) continue;
                    int diameter = children[area].Where(member => member.Cells.Count > 0).Max(member => member.Diameters[index]);
                    layers.Add(new Layer(layer, diameter, area.Selection, cells));
                }
                var claimed = new HashSet<Point>();
                foreach (var zone in layers.OrderByDescending(item => item.Diameter))
                {
                    // A row shared by two projected components belongs to the larger diameter.
                    zone.Cells.ExceptWith(claimed);
                    if (zone.Cells.Count == 0) continue;
                    claimed.UnionWith(zone.Cells);
                    total += zone.Cells.Count;
                    CheckLimit(total);
                    result.Layers.Add(zone);
                }
            }
            return result;
        }

        private static void CheckLimit(int count)
        {
            if (count > MosaicFillGrid.MaxBrushCells)
                throw new InvalidOperationException("Во всех слоях больше 250 000 клеток сетки кисти.");
        }
    }
}
