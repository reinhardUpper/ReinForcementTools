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
        private const int AverageCellCount = 4;
        private const double GridTolerance = 1.0 / 304.8;
        private const double ProjectionTolerance = 1e-8; // In brush-cell units.
        private static readonly Point[] Neighbors = { new Point(-1, 0), new Point(1, 0), new Point(0, -1), new Point(0, 1) };
        private readonly Dictionary<Point, Cell> cells;
        private readonly IReadOnlyList<MosaicPalette.Band> bands;
        public readonly DxfPoint Origin;
        public readonly bool Resampled;

        private MosaicFillGrid(DxfPoint origin, Dictionary<Point, Cell> cells, IReadOnlyList<MosaicPalette.Band> bands, bool resampled = false)
        { Origin = origin; this.cells = cells; this.bands = bands; Resampled = resampled; }

        public static MosaicFillGrid TryCreate(MosaicIndex mosaic, Func<DxfPoint, DxfPoint> project)
        { return CreateWithBands(mosaic, project, mosaic.Palette.Bands, false); }

        public static MosaicFillGrid CreateWithBands(MosaicIndex mosaic, Func<DxfPoint, DxfPoint> project,
            IReadOnlyList<MosaicPalette.Band> bands, bool byIntensity)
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
                MosaicPalette.Band band = null;
                if (byIntensity)
                {
                    if (intensity.HasValue)
                        band = BandAt(bands, intensity.Value);
                }
                else
                {
                    band = bands.FirstOrDefault(b => b.Rgb == item.Face.Rgb &&
                        (!intensity.HasValue || (intensity.Value >= b.From && intensity.Value <= b.To)));
                    if (band == null && intensity.HasValue) band = mosaic.Palette.BandFor(intensity.Value);
                }
                cells.Add(address, new Cell(intensity, band));
            }
            return new MosaicFillGrid(origin, cells, bands);
        }

        public static MosaicFillGrid Resample(MosaicIndex mosaic, Func<DxfPoint, DxfPoint> project,
            IReadOnlyList<MosaicPalette.Band> bands)
        {
            if (mosaic.Faces.Count == 0 || bands.Count == 0) return null;
            var centers = new List<ProjectedFace>();
            var regular = new List<ProjectedFace>();
            foreach (var face in mosaic.Faces)
            {
                var corners = face.Vertices.Select(project).ToArray();
                var center = new ProjectedFace(corners.Average(p => p.X), corners.Average(p => p.Y), face);
                centers.Add(center);
                if (corners.Length == 4 && corners.All(p =>
                    Math.Abs(Math.Abs(p.X - center.X) - CellSize / 2) <= GridTolerance &&
                    Math.Abs(Math.Abs(p.Y - center.Y) - CellSize / 2) <= GridTolerance))
                    regular.Add(center);
            }
            if (regular.Count * 2 < centers.Count) return null;

            // Edge elements can be narrower or wider. Align to the prevalent 300 mm lattice.
            var origin = new DxfPoint(GridStart(regular.Select(p => p.X), centers.Min(p => p.X)),
                GridStart(regular.Select(p => p.Y), centers.Min(p => p.Y)));
            var cells = new Dictionary<Point, Cell>();
            foreach (var center in centers)
            {
                decimal value;
                if (!DxfText.TryParseDecimal(center.Face.Value, out value)) continue;
                var address = new Point((int)Math.Floor((center.X - origin.X) / CellSize),
                    (int)Math.Floor((center.Y - origin.Y) / CellSize));
                if (cells.ContainsKey(address))
                    throw new InvalidOperationException("Два КЭ с подписями попали в одну ячейку 300 мм. Проверьте сетку DXF.");
                cells.Add(address, new Cell(value, BandAt(bands, value)));
                if (cells.Count > MaxBrushCells) throw new InvalidOperationException("В сетке мозаики больше 250 000 клеток.");
            }
            return cells.Count == 0 ? null : new MosaicFillGrid(origin, cells, bands, true);
        }

        private static double GridStart(IEnumerable<double> centers, double minimum)
        {
            double reference = centers.First();
            var offsets = centers.Select(c => Math.IEEERemainder(c - reference, CellSize)).OrderBy(d => d).ToArray();
            double origin = reference + offsets[offsets.Length / 2] - CellSize / 2;
            return origin + Math.Floor((minimum - origin) / CellSize) * CellSize;
        }

        private static MosaicPalette.Band BandAt(IReadOnlyList<MosaicPalette.Band> bands, decimal value)
        {
            for (int i = bands.Count - 1; i > 0; i--)
                if (value >= bands[i].From) return bands[i];
            return bands[0];
        }

        public FillSelection Select(DxfPoint point, bool vertical)
        {
            Point address;
            MosaicPalette.Band band;
            if (!TryGetBand(point, out address, out band)) return new FillSelection();
            if (band == null || band.Number == 1) return new FillSelection { Found = true, ClickedBand = band };
            return SelectComponent(address, band, vertical);
        }

        public bool TryGetBand(DxfPoint point, out Point address, out MosaicPalette.Band band)
        {
            address = new Point((int)Math.Floor((point.X - Origin.X) / CellSize),
                (int)Math.Floor((point.Y - Origin.Y) / CellSize));
            Cell clicked;
            bool found = cells.TryGetValue(address, out clicked);
            band = found ? clicked.Band : null;
            return found;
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
            var result = new FillSelection { Found = true, ClickedBand = band, Seed = address, Vertical = vertical };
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

            foreach (var run in ReadRuns(component, vertical))
            {
                if (run.Last - run.First + 1 >= AverageCellCount) AddRun(result, run);
                else AverageRun(result, run);
            }
            return result;
        }

        private static IEnumerable<FillRun> ReadRuns(IEnumerable<Point> source, bool vertical)
        {
            foreach (var row in source.GroupBy(p => vertical ? p.Y : p.X))
            {
                var columns = row.Select(p => vertical ? p.X : p.Y).OrderBy(x => x).ToArray();
                int start = 0;
                for (int i = 1; i <= columns.Length; i++)
                {
                    if (i != columns.Length && columns[i] == columns[i - 1] + 1) continue;
                    yield return new FillRun(row.Key, columns[start], columns[i - 1]);
                    start = i;
                }
            }
        }

        private void AverageRun(FillSelection result, FillRun run)
        {
            int bestStart = 0;
            decimal? bestSum = null;
            double center = (run.First + run.Last + 1.0) / 2;
            for (int start = run.Last - AverageCellCount + 1; start <= run.First; start++)
            {
                decimal sum = 0;
                bool complete = true;
                for (int col = start; col < start + AverageCellCount; col++)
                {
                    Cell item;
                    if (!cells.TryGetValue(Address(run.Row, col, result.Vertical), out item) || !item.Intensity.HasValue)
                    { complete = false; break; }
                    sum += item.Intensity.Value;
                }
                if (!complete) continue;
                if (!bestSum.HasValue || sum > bestSum.Value ||
                    (sum == bestSum.Value && Math.Abs(start + AverageCellCount / 2.0 - center) <
                        Math.Abs(bestStart + AverageCellCount / 2.0 - center)))
                { bestSum = sum; bestStart = start; }
            }

            if (!bestSum.HasValue) { result.IncompleteRuns++; return; }
            if (bestSum.Value / AverageCellCount < result.ClickedBand.From) { result.BelowThresholdRuns++; return; }
            // Use the sampling window to position the hatch but keep the qualifying cells as its footprint.
            AddRun(result, new FillRun(run.Row, run.First, run.Last, bestStart + AverageCellCount / 2.0));
        }

        private static Point Address(int row, int column, bool vertical)
        { return vertical ? new Point(column, row) : new Point(row, column); }

        private static void AddRun(FillSelection result, FillRun run)
        {
            result.Runs.Add(run);
            for (int i = run.First; i <= run.Last; i++)
                result.Cells.Add(Address(run.Row, i, result.Vertical));
        }

        public static HashSet<Point> ToBrushCells(FillSelection selected, double stepX, double stepY)
        { return ProjectRuns(selected.Runs, selected.Vertical, stepX, stepY); }

        public static HashSet<Point> ProjectCells(IEnumerable<Point> source, double stepX, double stepY)
        {
            bool vertical = Math.Abs(stepY - CellSize) < ProjectionTolerance;
            return ProjectRuns(ReadRuns(source, vertical), vertical, stepX, stepY);
        }

        public static HashSet<Point> ProjectSimplifiedCells(FillSelection selected, HashSet<Point> contour, double stepX, double stepY)
        {
            var byRow = selected.Runs.ToLookup(run => run.Row);
            var runs = new List<FillRun>();
            foreach (var row in ReadRuns(contour, selected.Vertical).GroupBy(run => run.Row))
            {
                var originals = byRow[row.Key].ToArray();
                int i = 0;
                foreach (var run in row)
                {
                    while (i < originals.Length && originals[i].Last < run.First) i++;
                    bool matchesShortRun = i < originals.Length && originals[i].First <= run.Last &&
                        originals[i].PreferredCenter.HasValue && (i + 1 == originals.Length || originals[i + 1].First > run.Last);
                    if (!matchesShortRun)
                    {
                        runs.Add(run);
                        continue;
                    }
                    var original = originals[i];
                    if (run.First == original.First && run.Last == original.Last) runs.Add(original);
                    else runs.Add(new FillRun(run.Row, Math.Max(run.First, original.First), Math.Min(run.Last, original.Last),
                        (run.First + run.Last + 1.0) / 2));
                }
            }
            return ProjectRuns(runs, selected.Vertical, stepX, stepY);
        }

        private static HashSet<Point> ProjectRuns(IEnumerable<FillRun> runs, bool vertical, double stepX, double stepY)
        {
            var result = new HashSet<Point>();
            double crossStep = vertical ? stepX : stepY, alongStep = vertical ? stepY : stepX;
            foreach (var run in runs)
            {
                // Round the physical width once. Rounding both absolute ends can add a full bar pitch.
                int count = run.Last - run.First + 1;
                int width = CoverageEnd(run.PreferredCenter.HasValue ? Math.Max(count, AverageCellCount) : count, crossStep);
                double center = run.PreferredCenter ?? (run.First + run.Last + 1.0) / 2;
                int first = (int)Math.Floor(center * CellSize / crossStep - width / 2.0 + 0.5 + ProjectionTolerance);
                if (run.PreferredCenter.HasValue)
                {
                    int lower = CoverageEnd(run.Last + 1, crossStep) - width;
                    int upper = CoverageStart(run.First, crossStep);
                    if (lower <= upper) first = Math.Max(lower, Math.Min(upper, first));
                }
                int end = first + width;
                int bottom = CoverageStart(run.Row, alongStep), top = CoverageEnd(run.Row + 1, alongStep);
                for (int row = bottom; row < top; row++) for (int column = first; column < end; column++)
                {
                    result.Add(Address(row, column, vertical));
                    if (result.Count > MaxBrushCells) throw new InvalidOperationException("В области больше 250 000 клеток сетки кисти.");
                }
            }
            return result;
        }

        private static int CoverageStart(int sourceBoundary, double brushStep)
        { return (int)Math.Floor(sourceBoundary * CellSize / brushStep + ProjectionTolerance); }

        private static int CoverageEnd(int sourceBoundary, double brushStep)
        { return (int)Math.Ceiling(sourceBoundary * CellSize / brushStep - ProjectionTolerance); }

        internal struct FillRun
        {
            public readonly int Row, First, Last;
            public readonly double? PreferredCenter;

            public FillRun(int row, int first, int last, double? preferredCenter = null)
            { Row = row; First = first; Last = last; PreferredCenter = preferredCenter; }
        }

        internal sealed class FillSelection
        {
            public bool Found;
            public MosaicPalette.Band ClickedBand;
            public Point Seed;
            public bool Vertical;
            public int IncompleteRuns, BelowThresholdRuns;
            public readonly HashSet<Point> Component = new HashSet<Point>();
            public readonly HashSet<Point> Cells = new HashSet<Point>();
            public readonly List<FillRun> Runs = new List<FillRun>();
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
