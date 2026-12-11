using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;

namespace FilledRegionBrush.Mosaic
{
    internal sealed class MosaicFillGrid
    {
        public const double CellSize = 300.0 / 304.8;
        public const int MaxBrushCells = 250000;
        private const double GridTolerance = 1.0 / 304.8;
        private static readonly Point[] Neighbors = { new Point(-1, 0), new Point(1, 0), new Point(0, -1), new Point(0, 1) };
        private readonly Dictionary<Point, Cell> cells;
        private readonly IReadOnlyList<MosaicPalette.Band> bands;
        public readonly DxfPoint Origin;

        private MosaicFillGrid(DxfPoint origin, Dictionary<Point, Cell> cells, IReadOnlyList<MosaicPalette.Band> bands)
        { Origin = origin; this.cells = cells; this.bands = bands; }

        public static MosaicFillGrid TryCreate(MosaicIndex mosaic, Func<DxfPoint, DxfPoint> project)
        {
            if (mosaic.Faces.Count == 0) return null;
            var projected = new List<ProjectedFace>(mosaic.Faces.Count);
            foreach (var face in mosaic.Faces)
            {
                if (face.Vertices.Count != 4) return null;
                var corners = face.Vertices.Select(project).ToArray();
                double x = corners.Min(p => p.X), y = corners.Min(p => p.Y);
                var mask = new HashSet<Point>();
                foreach (var corner in corners)
                {
                    int i = (int)Math.Round((corner.X - x) / CellSize), j = (int)Math.Round((corner.Y - y) / CellSize);
                    if (i < 0 || i > 1 || j < 0 || j > 1 ||
                        Math.Abs(corner.X - x - i * CellSize) > GridTolerance ||
                        Math.Abs(corner.Y - y - j * CellSize) > GridTolerance || !mask.Add(new Point(i, j))) return null;
                }
                projected.Add(new ProjectedFace(x, y, face));
            }
            var origin = new DxfPoint(projected.Min(p => p.X), projected.Min(p => p.Y));
            var cells = new Dictionary<Point, Cell>();
            foreach (var item in projected)
            {
                int x = (int)Math.Round((item.X - origin.X) / CellSize);
                int y = (int)Math.Round((item.Y - origin.Y) / CellSize);
                var address = new Point(x, y);
                if (Math.Abs(item.X - origin.X - x * CellSize) > GridTolerance ||
                    Math.Abs(item.Y - origin.Y - y * CellSize) > GridTolerance || cells.ContainsKey(address)) return null;
                decimal value;
                decimal? intensity = DxfText.TryParseDecimal(item.Face.Value, out value) ? (decimal?)value : null;
                // Exact limits can have either neighboring face color after DXF text rounding.
                var band = mosaic.Palette.Bands.FirstOrDefault(b => b.Rgb == item.Face.Rgb &&
                    (!intensity.HasValue || (intensity.Value >= b.From && intensity.Value <= b.To)));
                if (band == null && intensity.HasValue) band = mosaic.Palette.BandFor(intensity.Value);
                cells.Add(address, new Cell(intensity, band));
            }
            return new MosaicFillGrid(origin, cells, mosaic.Palette.Bands);
        }

        public FillSelection Select(DxfPoint point, bool vertical)
        {
            var result = new FillSelection();
            var address = new Point((int)Math.Floor((point.X - Origin.X) / CellSize),
                (int)Math.Floor((point.Y - Origin.Y) / CellSize));
            Cell clicked;
            if (!cells.TryGetValue(address, out clicked)) return result;
            result.Found = true;
            result.ClickedBand = clicked.Band;
            if (clicked.Band == null || clicked.Band.Number == 1) return result;
            return SelectComponent(address, clicked.Band, vertical);
        }

        public bool Intersects(double left, double right, double bottom, double top)
        {
            const double tolerance = 1e-8; // Ignore contact along a common edge.
            left = (left - Origin.X) / CellSize + tolerance;
            right = (right - Origin.X) / CellSize - tolerance;
            bottom = (bottom - Origin.Y) / CellSize + tolerance;
            top = (top - Origin.Y) / CellSize - tolerance;
            return left < right && bottom < top && cells.Keys.Any(p =>
                p.X < right && p.X + 1 > left && p.Y < top && p.Y + 1 > bottom);
        }

        public IEnumerable<FillSelection> SelectAll(bool vertical)
        {
            foreach (var band in bands.Reverse().Where(b => b.Number > 1))
            {
                var visited = new HashSet<Point>();
                foreach (var cell in cells)
                {
                    if (cell.Value.Band == null || cell.Value.Band.Number < band.Number || visited.Contains(cell.Key)) continue;
                    var selection = SelectComponent(cell.Key, band, vertical);
                    visited.UnionWith(selection.Component);
                    yield return selection;
                }
            }
        }

        private FillSelection SelectComponent(Point address, MosaicPalette.Band band, bool vertical)
        {
            var result = new FillSelection { Found = true, ClickedBand = band, Seed = address };
            var component = result.Component;
            component.Add(address);
            var queue = new Queue<Point>();
            queue.Enqueue(address);
            while (queue.Count > 0)
            {
                var current = queue.Dequeue();
                foreach (var delta in Neighbors)
                {
                    var next = new Point(current.X + delta.X, current.Y + delta.Y);
                    Cell neighbor;
                    if (cells.TryGetValue(next, out neighbor) && neighbor.Band != null &&
                        neighbor.Band.Number >= band.Number && component.Add(next)) queue.Enqueue(next);
                }
            }

            foreach (var row in component.GroupBy(p => vertical ? p.Y : p.X))
            {
                var columns = row.Select(p => vertical ? p.X : p.Y).OrderBy(x => x).ToArray();
                int start = 0;
                for (int i = 1; i <= columns.Length; i++)
                {
                    if (i != columns.Length && columns[i] == columns[i - 1] + 1) continue;
                    int first = columns[start], last = columns[i - 1];
                    if (i - start >= 4) AddRun(result, row.Key, first, last, vertical);
                    else AverageRun(result, row.Key, first, last, vertical);
                    start = i;
                }
            }
            return result;
        }

        private void AverageRun(FillSelection result, int row, int first, int last, bool vertical)
        {
            int bestStart = 0;
            decimal? bestSum = null;
            for (int start = last - 3; start <= first; start++)
            {
                decimal sum = 0;
                bool complete = true;
                for (int col = start; col < start + 4; col++)
                {
                    Cell item;
                    if (!cells.TryGetValue(Address(row, col, vertical), out item) || !item.Intensity.HasValue)
                    { complete = false; break; }
                    sum += item.Intensity.Value;
                }
                if (!complete) continue;
                double imbalance = Math.Abs(2.0 * start + 3 - first - last);
                if (!bestSum.HasValue || sum > bestSum.Value ||
                    (sum == bestSum.Value && imbalance < Math.Abs(2.0 * bestStart + 3 - first - last)))
                { bestSum = sum; bestStart = start; }
            }

            if (!bestSum.HasValue) { result.IncompleteRuns++; return; }
            if (bestSum.Value / 4 < result.ClickedBand.From) { result.BelowThresholdRuns++; return; }
            AddRun(result, row, bestStart, bestStart + 3, vertical);
        }

        private static Point Address(int row, int column, bool vertical)
        { return vertical ? new Point(column, row) : new Point(row, column); }

        private static void AddRun(FillSelection result, int row, int first, int last, bool vertical)
        {
            for (int i = first; i <= last; i++)
                result.Cells.Add(Address(row, i, vertical));
        }

        public static HashSet<Point> ToBrushCells(FillSelection selected, double stepX, double stepY)
        { return ProjectCells(selected.Cells, stepX, stepY); }

        public static HashSet<Point> ProjectCells(IEnumerable<Point> source, double stepX, double stepY)
        {
            var result = new HashSet<Point>();
            foreach (var item in source)
            {
                int left = CenterLimit(item.X, stepX), right = CenterLimit(item.X + 1, stepX);
                int bottom = CenterLimit(item.Y, stepY), top = CenterLimit(item.Y + 1, stepY);
                for (int x = left; x < right; x++) for (int y = bottom; y < top; y++)
                {
                    result.Add(new Point(x, y));
                    if (result.Count > MaxBrushCells) throw new InvalidOperationException("В области больше 250 000 клеток сетки кисти.");
                }
            }
            return result;
        }

        private static int CenterLimit(int sourceBoundary, double brushStep)
        { return (int)Math.Ceiling(sourceBoundary * CellSize / brushStep - 0.5 - 1e-8); }

        internal sealed class FillSelection
        {
            public bool Found;
            public MosaicPalette.Band ClickedBand;
            public Point Seed;
            public int IncompleteRuns, BelowThresholdRuns;
            public readonly HashSet<Point> Component = new HashSet<Point>();
            public readonly HashSet<Point> Cells = new HashSet<Point>();
        }

        private sealed class ProjectedFace
        {
            public readonly double X, Y;
            public readonly Face Face;
            public ProjectedFace(double x, double y, Face face) { X = x; Y = y; Face = face; }
        }

        private sealed class Cell
        {
            public readonly decimal? Intensity;
            public readonly MosaicPalette.Band Band;
            public Cell(decimal? intensity, MosaicPalette.Band band) { Intensity = intensity; Band = band; }
        }
    }
}
