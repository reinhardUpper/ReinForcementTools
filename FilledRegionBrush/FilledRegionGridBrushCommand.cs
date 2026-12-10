// Revit 2019 / .NET Framework 4.7.2. One source file; no XAML or Designer.
// References: RevitAPI, RevitAPIUI, System.Windows.Forms, System.Drawing, System.Core.
// Set Copy Local = false for the Revit assemblies. Run with AddIn Manager (Manual).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Globalization;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.ExtensibleStorage;
using Autodesk.Revit.UI;
using F = System.Windows.Forms;
using D = System.Drawing;
using P = System.Drawing.Point;

namespace FilledRegionBrush
{

[Transaction(TransactionMode.Manual)]
public class FilledRegionGridBrushCommand : IExternalCommand
{
    internal const double Step = 300.0 / 304.8; // Along the anchorage axis only.
    static double BackgroundSpacingMm = 250;
    static double TransverseStep { get { return BackgroundSpacingMm / 304.8; } }
    static long TransverseTicks { get { return (long)Math.Round(BackgroundSpacingMm * 1000); } }
    static double CellX(bool vertical) { return vertical ? TransverseStep : Step; }
    static double CellY(bool vertical) { return vertical ? Step : TransverseStep; }
    static string GridSize(bool vertical)
    {
        return string.Format(CultureInfo.InvariantCulture, "{0:0.#} x {1:0.#} мм", CellX(vertical) * 304.8, CellY(vertical) * 304.8);
    }
    internal static readonly string[] PresetLineNames = { "00_2 слой", "00_3 слой", "00_4 слой" };
    const string PresetLinePattern = "01 Штриховая (4 мм)";
    const long CellTicks = 300000; // 0.001 mm; anchorage is not rounded to 300 mm.
    const long TickTolerance = 100; // 0.1 mm geometric tolerance.
    static readonly Guid AnchorSchemaId = new Guid("fcba13bd-8bfb-468f-aae3-a13779a777f2");

    // Per-user defaults shared by projects and retained after Revit restarts.
    sealed class BrushSettings
    {
        public double AnchorLengthMm = 600;
        public double SpacingMm = 250;
        static string FilePath
        {
            get
            {
                return System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "FilledRegionGridBrush", "settings.txt");
            }
        }
        static bool ReadNumber(string text, double minimum, double maximum, out double value)
        {
            return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value)
                && !double.IsNaN(value) && !double.IsInfinity(value) && value >= minimum && value <= maximum;
        }
        public static BrushSettings Load()
        {
            BrushSettings result = new BrushSettings();
            try
            {
                if (!System.IO.File.Exists(FilePath)) return result;
                string[] parts = System.IO.File.ReadAllText(FilePath).Trim().Split('|');
                if (parts.Length != 3 || parts[0] != "1") return result;
                double value;
                if (ReadNumber(parts[1], 0, 100000, out value)) result.AnchorLengthMm = value;
                if (ReadNumber(parts[2], 1, 10000, out value)) result.SpacingMm = value;
            }
            catch (Exception ex) { Debug.WriteLine("GridBrush: настройки не прочитаны: " + ex.Message); }
            return result;
        }
        public static void Save(double anchorLengthMm, double spacingMm)
        {
            string temporary = null;
            try
            {
                string path = FilePath;
                System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path));
                temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                System.IO.File.WriteAllText(temporary, "1|" + anchorLengthMm.ToString("R", CultureInfo.InvariantCulture)
                    + "|" + spacingMm.ToString("R", CultureInfo.InvariantCulture));
                if (System.IO.File.Exists(path)) System.IO.File.Replace(temporary, path, null);
                else System.IO.File.Move(temporary, path);
            }
            catch (Exception ex)
            {
                Debug.WriteLine("GridBrush: настройки не сохранены: " + ex.Message);
                TaskDialog.Show("Кисть 300", "Штриховка сохранена, но запомнить анкеровку и шаг не удалось.\n" + ex.Message);
            }
            finally
            {
                try { if (temporary != null && System.IO.File.Exists(temporary)) System.IO.File.Delete(temporary); }
                catch (Exception ex) { Debug.WriteLine("GridBrush: временный файл настроек: " + ex.Message); }
            }
        }
    }

    sealed class AxisRun
    {
        public int Row;
        public long A, B;
        public AxisRun(int row, long a, long b) { Row = row; A = a; B = b; }
    }

    sealed class Zone
    {
        public XYZ Origin;
        public HashSet<P> Cells = new HashSet<P>();
        public HashSet<P> Partial = new HashSet<P>();
        public HashSet<P> Problems = new HashSet<P>();
        public List<UV[]> Closures = new List<UV[]>();
        public List<List<XYZ>> OriginalContours = new List<List<XYZ>>();
        public bool UserEdited;
        public bool Repair, Prepared;
        public string Message;
        public Zone Clone()
        {
            return new Zone
            {
                Origin = Origin,
                Cells = new HashSet<P>(Cells),
                Partial = new HashSet<P>(Partial),
                Problems = new HashSet<P>(Problems),
                Closures = Closures.Select(p => new[] { p[0], p[1] }).ToList(),
                OriginalContours = OriginalContours.Select(p => p.ToList()).ToList(),
                UserEdited = UserEdited,
                Repair = Repair,
                Prepared = Prepared,
                Message = Message
            };
        }
    }
    sealed class GridRect
    {
        public long L, R, B, T;
        public GridRect(long l, long r, long b, long t) { L = l; R = r; B = b; T = t; }
    }
    static long Tick(double feet) { return (long)Math.Round(feet * 304800.0); }
    static List<GridRect> ZoneRects(IEnumerable<Zone> zones, XYZ reference, XYZ right, XYZ up, bool vertical, double length)
    {
        List<GridRect> result = new List<GridRect>();
        foreach (Zone z in zones)
        {
            long x = Tick((z.Origin - reference).DotProduct(right)), y = Tick((z.Origin - reference).DotProduct(up));
            foreach (AxisRun r in Expand(z.Cells, length, vertical))
                result.Add(vertical ? new GridRect(x + r.Row * TransverseTicks, x + (r.Row + 1L) * TransverseTicks, y + r.A, y + r.B)
                    : new GridRect(x + r.A, x + r.B, y + r.Row * TransverseTicks, y + (r.Row + 1L) * TransverseTicks));
        }
        return result;
    }
    static HashSet<P> RectCells(List<GridRect> rects, List<long> xs, List<long> ys)
    {
        Dictionary<long, int> xi = xs.Select((v, i) => new { v, i }).ToDictionary(p => p.v, p => p.i);
        Dictionary<long, int> yi = ys.Select((v, i) => new { v, i }).ToDictionary(p => p.v, p => p.i);
        HashSet<P> cells = new HashSet<P>();
        foreach (GridRect r in rects)
            for (int x = xi[r.L]; x < xi[r.R]; x++)
                for (int y = yi[r.B]; y < yi[r.T]; y++) cells.Add(new P(x, y));
        return cells;
    }
    static List<List<UV>> RectBoundaries(List<GridRect> rects)
    {
        if (rects.Count == 0) throw new InvalidOperationException("Нарисуйте область.");
        List<long> xs = rects.SelectMany(r => new[] { r.L, r.R }).Distinct().OrderBy(x => x).ToList();
        List<long> ys = rects.SelectMany(r => new[] { r.B, r.T }).Distinct().OrderBy(y => y).ToList();
        return Boundaries(RectCells(rects, xs, ys)).Select(loop => loop.Select(p => new UV(xs[p.X] / 304800.0, ys[p.Y] / 304800.0)).ToList()).ToList();
    }
    static bool SameRects(List<GridRect> a, List<GridRect> b)
    {
        if (a.Count == 0 || b.Count == 0) return a.Count == b.Count;
        List<long> xs = a.Concat(b).SelectMany(r => new[] { r.L, r.R }).Distinct().OrderBy(x => x).ToList();
        List<long> ys = a.Concat(b).SelectMany(r => new[] { r.B, r.T }).Distinct().OrderBy(y => y).ToList();
        return RectCells(a, xs, ys).SetEquals(RectCells(b, xs, ys));
    }
    static List<GridRect> SourceRects(IList<CurveLoop> loops, XYZ reference, XYZ right, XYZ up)
    {
        List<List<UV>> polygons = new List<List<UV>>();
        foreach (CurveLoop loop in loops)
        {
            List<UV> points = new List<UV>();
            foreach (Curve c in loop)
            {
                if (!(c is Line)) throw new InvalidOperationException("Клетки пока поддерживают только прямолинейные контуры.");
                XYZ d = c.GetEndPoint(0) - reference, edge = c.GetEndPoint(1) - c.GetEndPoint(0);
                if (Math.Abs(edge.DotProduct(right)) > 0.1 / 304.8 && Math.Abs(edge.DotProduct(up)) > 0.1 / 304.8)
                    throw new InvalidOperationException("Есть стороны, наклонные относительно сетки вида.");
                points.Add(new UV(Tick(d.DotProduct(right)), Tick(d.DotProduct(up))));
            }
            polygons.Add(points);
        }
        List<long> ys = polygons.SelectMany(p => p).Select(p => (long)p.V).Distinct().OrderBy(y => y).ToList();
        List<GridRect> result = new List<GridRect>();
        for (int k = 0; k < ys.Count - 1; k++)
        {
            double middle = (ys[k] + ys[k + 1]) * 0.5;
            List<long> crosses = new List<long>();
            foreach (List<UV> p in polygons)
                for (int i = 0; i < p.Count; i++)
                {
                    UV a = p[i], b = p[(i + 1) % p.Count];
                    if ((a.V > middle) != (b.V > middle))
                        crosses.Add((long)Math.Round(a.U + (middle - a.V) * (b.U - a.U) / (b.V - a.V)));
                }
            crosses.Sort();
            if (crosses.Count % 2 != 0) throw new InvalidOperationException("Разомкнутый контур.");
            for (int i = 0; i < crosses.Count; i += 2)
                if (crosses[i] < crosses[i + 1]) result.Add(new GridRect(crosses[i], crosses[i + 1], ys[k], ys[k + 1]));
        }
        return result;
    }
    static bool Inside(UV point, List<UV> polygon)
    {
        bool inside = false;
        for (int i = 0, j = polygon.Count - 1; i < polygon.Count; j = i++)
        {
            UV a = polygon[i], b = polygon[j];
            if ((a.V > point.V) != (b.V > point.V) && point.U < (b.U - a.U) * (point.V - a.V) / (b.V - a.V) + a.U) inside = !inside;
        }
        return inside;
    }
    // Each filled island is grouped with its own holes. Nested filled islands remain separate.
    static List<List<CurveLoop>> SplitSourceZones(FilledRegion region, XYZ right, XYZ up)
    {
        List<CurveLoop> loops = region.GetBoundaries().ToList();
        List<List<UV>> polygons = loops.Select(loop => loop.Select(c => c.GetEndPoint(0))
            .Select(p => new UV(p.DotProduct(right), p.DotProduct(up))).ToList()).ToList();
        int[] depth = polygons.Select((p, i) => polygons.Where((q, j) => i != j && Inside(p[0], q)).Count()).ToArray();
        List<List<CurveLoop>> zones = new List<List<CurveLoop>>();
        for (int i = 0; i < loops.Count; i++)
            if (depth[i] % 2 == 0)
            {
                List<CurveLoop> zone = new List<CurveLoop> { loops[i] };
                for (int j = 0; j < loops.Count; j++)
                    if (depth[j] == depth[i] + 1 && Inside(polygons[j][0], polygons[i])) zone.Add(loops[j]);
                zones.Add(zone);
            }
        return zones;
    }

    static bool ChooseDirection(out bool vertical, ref double spacingMm)
    {
        bool chosenVertical = false;
        using (F.Form form = new F.Form
        {
            Text = "Анкеровка и фоновое армирование",
            ClientSize = new D.Size(450, 200),
            StartPosition = F.FormStartPosition.CenterScreen,
            FormBorderStyle = F.FormBorderStyle.FixedDialog,
            MaximizeBox = false,
            MinimizeBox = false,
            ShowInTaskbar = false
        })
        {
            form.Controls.Add(new F.Label { Text = "Шаг фонового армирования:", Bounds = new D.Rectangle(14, 16, 235, 28) });
            F.NumericUpDown spacing = new F.NumericUpDown
            {
                Minimum = 1,
                Maximum = 10000,
                DecimalPlaces = 1,
                Increment = 25,
                Value = (decimal)spacingMm,
                Bounds = new D.Rectangle(258, 14, 110, 28)
            };
            form.Controls.Add(spacing);
            form.Controls.Add(new F.Label { Text = "мм", Bounds = new D.Rectangle(376, 18, 40, 24) });
            form.Controls.Add(new F.Label { Text = "Размер вдоль анкеровки — 300 мм. Поперёк — выбранный шаг.", Bounds = new D.Rectangle(14, 53, 422, 38) });
            F.Button horizontal = new F.Button { Text = "↔ По горизонтали", Bounds = new D.Rectangle(14, 105, 202, 48) };
            F.Button verticalButton = new F.Button { Text = "↕ По вертикали", Bounds = new D.Rectangle(234, 105, 202, 48) };
            horizontal.Click += (s, e) => { chosenVertical = false; form.DialogResult = F.DialogResult.OK; };
            verticalButton.Click += (s, e) => { chosenVertical = true; form.DialogResult = F.DialogResult.OK; };
            form.Controls.Add(horizontal); form.Controls.Add(verticalButton);
            bool accepted = form.ShowDialog(new Owner()) == F.DialogResult.OK;
            vertical = chosenVertical;
            if (accepted) spacingMm = (double)spacing.Value;
            return accepted;
        }
    }

    static bool TrySavedDirection(FilledRegion source, out bool vertical)
    {
        vertical = false;
        if (source == null) return false;
        Schema schema = Schema.Lookup(AnchorSchemaId);
        if (schema == null) return false;
        Entity entity = source.GetEntity(schema);
        if (!entity.IsValid()) return false;
        try
        {
            string[] data = entity.Get<string>(schema.GetField("Data")).Split('|');
            if ((data.Length == 8 && (data[0] == "1" || data[0] == "3")) || (data.Length == 7 && data[0] == "2"))
            { vertical = data[2] == "1"; return data[2] == "0" || data[2] == "1"; }
        }
        catch (Exception ex) { Debug.WriteLine(ex.Message); }
        return false;
    }
    static double DefaultSpacing(FilledRegion source, double fallback)
    {
        if (source == null) return fallback;
        Schema schema = Schema.Lookup(AnchorSchemaId);
        if (schema == null) return fallback;
        Entity entity = source.GetEntity(schema);
        if (!entity.IsValid()) return fallback;
        try
        {
            string[] data = entity.Get<string>(schema.GetField("Data")).Split('|');
            if (data.Length == 8 && data[0] == "3")
            {
                double pitch;
                if (double.TryParse(data[4], NumberStyles.Float, CultureInfo.InvariantCulture, out pitch)
                    && pitch >= 1 && pitch <= 10000 && !double.IsNaN(pitch)) return pitch;
            }
            if (data.Length > 0 && (data[0] == "1" || data[0] == "2")) return 300;
        }
        catch (Exception ex) { Debug.WriteLine("GridBrush: шаг не прочитан: " + ex.Message); }
        return fallback;
    }

    // Make an editable proposal when an old total contour has no exact inverse.
    // It is always a core, so brush/eraser and shadows behave exactly as in a ready zone.
    static void ProposeCore(Zone zone, XYZ right, XYZ up, bool vertical, double lengthMm)
    {
        List<AxisRun> raw = Expand(zone.Cells, 0, vertical);
        if (raw.Count == 0) return;
        long length = (long)Math.Round(lengthMm * 1000), offset = raw.Min(r => r.A) + length;
        HashSet<P> core = new HashSet<P>();
        foreach (AxisRun run in raw)
        {
            long a = run.A + length - offset, b = run.B - length - offset;
            long first, last;
            if (b - a >= CellTicks)
            {
                first = (long)Math.Floor((double)a / CellTicks); last = (long)Math.Ceiling((double)b / CellTicks);
            }
            else
            {
                first = (long)Math.Round((a + b) * 0.5 / CellTicks - 0.5, MidpointRounding.AwayFromZero); last = first + 1;
            }
            for (long i = first; i < last; i++) core.Add(vertical ? new P(run.Row, checked((int)i)) : new P(checked((int)i), run.Row));
        }
        zone.Origin = zone.Origin + (vertical ? up : right).Multiply(offset / 304800.0);
        zone.Cells = core; zone.Partial.Clear(); zone.Problems.Clear();
        foreach (AxisRun r in Expand(core, 0, vertical))
        {
            int first = checked((int)(r.A / CellTicks)), last = checked((int)(r.B / CellTicks) - 1);
            zone.Problems.Add(vertical ? new P(r.Row, first) : new P(first, r.Row));
            zone.Problems.Add(vertical ? new P(r.Row, last) : new P(last, r.Row));
        }
    }

    static List<AxisRun> MergeRuns(IEnumerable<AxisRun> source)
    {
        List<AxisRun> result = new List<AxisRun>();
        foreach (var group in source.GroupBy(r => r.Row).OrderBy(g => g.Key))
        {
            AxisRun current = null;
            foreach (AxisRun r in group.OrderBy(r => r.A).ThenBy(r => r.B))
            {
                if (current == null || r.A > current.B)
                {
                    current = new AxisRun(r.Row, r.A, r.B); result.Add(current);
                }
                else current.B = Math.Max(current.B, r.B);
            }
        }
        return result;
    }

    static List<AxisRun> Expand(HashSet<P> core, double lengthMm, bool vertical)
    {
        long length = (long)Math.Round(lengthMm * 1000);
        return MergeRuns(core.Select(p => new AxisRun(vertical ? p.X : p.Y,
            (vertical ? p.Y : p.X) * CellTicks - length,
            ((vertical ? p.Y : p.X) + 1L) * CellTicks + length)));
    }

    static bool SameRuns(List<AxisRun> a, List<AxisRun> b)
    {
        if (a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
            if (a[i].Row != b[i].Row || Math.Abs(a[i].A - b[i].A) > TickTolerance
                || Math.Abs(a[i].B - b[i].B) > TickTolerance) return false;
        return true;
    }

    // Coordinate compression preserves non-300 mm shadow edges exactly.
    static List<List<UV>> AnchoredBoundaries(List<AxisRun> runs, bool vertical)
    {
        if (runs.Count == 0) throw new InvalidOperationException("Нарисуйте основные клетки.");
        List<long> axis = runs.SelectMany(r => new[] { r.A, r.B }).Distinct().OrderBy(v => v).ToList();
        List<int> rows = runs.SelectMany(r => new[] { r.Row, r.Row + 1 }).Distinct().OrderBy(v => v).ToList();
        Dictionary<long, int> ai = axis.Select((v, i) => new { v, i }).ToDictionary(t => t.v, t => t.i);
        Dictionary<int, int> ri = rows.Select((v, i) => new { v, i }).ToDictionary(t => t.v, t => t.i);
        HashSet<P> compressed = new HashSet<P>();
        foreach (AxisRun r in runs)
            for (int i = ai[r.A]; i < ai[r.B]; i++)
                compressed.Add(vertical ? new P(ri[r.Row], i) : new P(i, ri[r.Row]));
        return Boundaries(compressed).Select(loop => loop.Select(p => vertical
            ? new UV(rows[p.X] * TransverseStep, axis[p.Y] / 304800.0)
            : new UV(axis[p.X] / 304800.0, rows[p.Y] * TransverseStep)).ToList()).ToList();
    }

    static List<AxisRun> ReadRuns(FilledRegion region, XYZ origin, XYZ right, XYZ up, bool vertical)
    {
        return ReadRuns(region.GetBoundaries(), origin, right, up, vertical);
    }
    static List<AxisRun> ReadRuns(IList<CurveLoop> loops, XYZ origin, XYZ right, XYZ up, bool vertical)
    {
        const double tolerance = 0.1 / 304.8;
        List<List<UV>> polygons = new List<List<UV>>();
        foreach (CurveLoop loop in loops)
        {
            List<UV> points = new List<UV>();
            foreach (Curve c in loop)
            {
                if (!(c is Line)) throw new InvalidOperationException("В границе есть дуги или кривые.");
                XYZ edge = c.GetEndPoint(1) - c.GetEndPoint(0);
                if (Math.Abs(edge.DotProduct(right)) > tolerance && Math.Abs(edge.DotProduct(up)) > tolerance)
                    throw new InvalidOperationException("Есть стороны, наклонные относительно сетки вида.");
                XYZ d = c.GetEndPoint(0) - origin;
                double a = d.DotProduct(vertical ? up : right) * 304800.0;
                double row = d.DotProduct(vertical ? right : up) / TransverseStep;
                if (Math.Abs(row - Math.Round(row)) * BackgroundSpacingMm > 0.1)
                    throw new InvalidOperationException("Поперечные границы не укладываются в шаг фонового армирования "
                        + BackgroundSpacingMm.ToString("0.#") + " мм.");
                points.Add(new UV(a, Math.Round(row)));
            }
            if (points.Count < 4) throw new InvalidOperationException("Недостаточно сторон контура.");
            polygons.Add(points);
        }
        if (polygons.Count == 0) throw new InvalidOperationException("Нет границ штриховки.");
        int bottom = (int)polygons.SelectMany(p => p).Min(p => p.V);
        int top = (int)polygons.SelectMany(p => p).Max(p => p.V);
        List<AxisRun> runs = new List<AxisRun>();
        for (int row = bottom; row < top; row++)
        {
            double middle = row + 0.5;
            List<long> crossings = new List<long>();
            foreach (List<UV> polygon in polygons)
                for (int i = 0; i < polygon.Count; i++)
                {
                    UV a = polygon[i], b = polygon[(i + 1) % polygon.Count];
                    if ((a.V > middle) != (b.V > middle))
                        crossings.Add((long)Math.Round(a.U + (middle - a.V) * (b.U - a.U) / (b.V - a.V)));
                }
            crossings.Sort();
            if (crossings.Count % 2 != 0) throw new InvalidOperationException("Не удалось замкнуть контур.");
            for (int i = 0; i < crossings.Count; i += 2)
                if (crossings[i + 1] > crossings[i]) runs.Add(new AxisRun(row, crossings[i], crossings[i + 1]));
        }
        return MergeRuns(runs);
    }

    static HashSet<P> InferCore(FilledRegion region, XYZ right, XYZ up, double lengthMm,
                                bool vertical, out XYZ origin)
    {
        return InferCore(region.GetBoundaries(), right, up, lengthMm, vertical, out origin);
    }
    static HashSet<P> InferCore(IList<CurveLoop> loops, XYZ right, XYZ up, double lengthMm,
                                bool vertical, out XYZ origin)
    {
        List<XYZ> vertices = loops.SelectMany(loop => loop).Select(c => c.GetEndPoint(0)).ToList();
        if (vertices.Count == 0) throw new InvalidOperationException("Нет границ штриховки.");
        XYZ basis = vertices[0];
        double minU = vertices.Min(p => (p - basis).DotProduct(right));
        double minV = vertices.Min(p => (p - basis).DotProduct(up));
        double lengthFeet = lengthMm / 304.8;
        origin = basis + right.Multiply(minU + (vertical ? 0 : lengthFeet))
                       + up.Multiply(minV + (vertical ? lengthFeet : 0));
        List<AxisRun> total = ReadRuns(loops, origin, right, up, vertical);
        HashSet<P> core = CoreFromRuns(total, lengthMm, vertical);
        AnchoredBoundaries(total, vertical);
        return core;
    }

    static HashSet<P> CoreFromRuns(List<AxisRun> total, double lengthMm, bool vertical)
    {
        long length = (long)Math.Round(lengthMm * 1000);
        HashSet<P> core = new HashSet<P>();
        foreach (AxisRun run in total)
        {
            long a = run.A + length, b = run.B - length;
            long ia = (long)Math.Round((double)a / CellTicks), ib = (long)Math.Round((double)b / CellTicks);
            if (b - a < CellTicks - TickTolerance || Math.Abs(a - ia * CellTicks) > TickTolerance
                || Math.Abs(b - ib * CellTicks) > TickTolerance)
                throw new InvalidOperationException("Штриховка не разделяется на ячейки " + GridSize(vertical) + " и анкеровку по "
                    + lengthMm.ToString("0.###", CultureInfo.InvariantCulture) + " мм с каждой стороны.\n"
                    + "Проверьте длину анкеровки. Для одного ряда требуется не менее 300 + 2 × длина анкеровки.");
            for (long i = ia; i < ib; i++) core.Add(vertical ? new P(run.Row, checked((int)i)) : new P(checked((int)i), run.Row));
        }
        if (core.Count == 0 || !SameRuns(total, Expand(core, lengthMm, vertical)))
            throw new InvalidOperationException("Основная область с анкеровкой не восстанавливает исходную форму точно.");
        return core; // The maximal core is used when old overlapping shadows erased the original split.
    }

    // Repair import covers the exact old shape with cells and marks partially covered cells.
    // Such coverage is a preview only; it cannot be saved until explicitly accepted or edited.
    static HashSet<P> ReadRepairCells(FilledRegion region, XYZ right, XYZ up,
                                      bool vertical, out XYZ origin, out HashSet<P> partialGrid)
    {
        return ReadRepairCells(region.GetBoundaries(), right, up, vertical, out origin, out partialGrid);
    }
    static HashSet<P> ReadRepairCells(IList<CurveLoop> loops, XYZ right, XYZ up,
                                      bool vertical, out XYZ origin, out HashSet<P> partialGrid)
    {
        List<List<XYZ>> world = new List<List<XYZ>>();
        foreach (CurveLoop loop in loops)
        {
            List<XYZ> polygon = new List<XYZ>();
            foreach (Curve curve in loop)
            {
                if (!(curve is Line)) throw new InvalidOperationException("Режим клеток пока не поддерживает дуги и кривые.");
                XYZ edge = curve.GetEndPoint(1) - curve.GetEndPoint(0);
                if (Math.Abs(edge.DotProduct(right)) > 0.1 / 304.8 && Math.Abs(edge.DotProduct(up)) > 0.1 / 304.8)
                    throw new InvalidOperationException("Режим клеток пока не поддерживает наклонные стороны относительно вида.");
                polygon.Add(curve.GetEndPoint(0));
            }
            world.Add(polygon);
        }
        if (!world.Any(p => p.Count >= 4)) throw new InvalidOperationException("Нет замкнутых границ.");
        XYZ basis = world[0][0];
        double minU = world.SelectMany(p => p).Min(p => (p - basis).DotProduct(right));
        double minV = world.SelectMany(p => p).Min(p => (p - basis).DotProduct(up));
        origin = basis + right.Multiply(minU) + up.Multiply(minV);
        XYZ gridOrigin = origin;
        List<List<UV>> polygons = world.Select(loop => loop.Select(p => new UV(
            (p - gridOrigin).DotProduct(right) / CellX(vertical), (p - gridOrigin).DotProduct(up) / CellY(vertical))).ToList()).ToList();
        Dictionary<P, double> coverage = new Dictionary<P, double>();
        int bottom = (int)Math.Floor(polygons.SelectMany(p => p).Min(p => p.V) + 1e-8);
        int top = (int)Math.Ceiling(polygons.SelectMany(p => p).Max(p => p.V) - 1e-8);
        for (int row = bottom; row < top; row++)
        {
            List<double> cuts = polygons.SelectMany(p => p).Select(p => p.V)
                .Where(v => v > row + 1e-8 && v < row + 1 - 1e-8)
                .Concat(new[] { (double)row, row + 1.0 }).Distinct().OrderBy(v => v).ToList();
            for (int k = 0; k < cuts.Count - 1; k++)
            {
                double middle = (cuts[k] + cuts[k + 1]) * 0.5;
                List<double> crossings = new List<double>();
                foreach (List<UV> polygon in polygons)
                    for (int i = 0; i < polygon.Count; i++)
                    {
                        UV a = polygon[i], b = polygon[(i + 1) % polygon.Count];
                        if ((a.V > middle) != (b.V > middle))
                            crossings.Add(a.U + (middle - a.V) * (b.U - a.U) / (b.V - a.V));
                    }
                crossings.Sort();
                if (crossings.Count % 2 != 0) throw new InvalidOperationException("Граница не замкнута.");
                for (int i = 0; i < crossings.Count; i += 2)
                    for (int x = (int)Math.Floor(crossings[i] + 1e-8); x < (int)Math.Ceiling(crossings[i + 1] - 1e-8); x++)
                    {
                        double area = (Math.Min(x + 1, crossings[i + 1]) - Math.Max(x, crossings[i])) * (cuts[k + 1] - cuts[k]);
                        if (area <= 1e-10) continue;
                        P cell = new P(x, row); double old;
                        coverage.TryGetValue(cell, out old); coverage[cell] = old + area;
                    }
            }
        }
        partialGrid = new HashSet<P>(coverage.Where(p => p.Value < 1 - 1e-6).Select(p => p.Key));
        return new HashSet<P>(coverage.Keys);
    }

    static bool SourceMatches(FilledRegion source, XYZ origin, XYZ right, XYZ up, bool vertical, List<AxisRun> runs)
    {
        try { return SameRuns(ReadRuns(source, origin, right, up, vertical), runs); }
        catch (InvalidOperationException) { return false; }
    }

    static string VectorText(XYZ p)
    {
        return string.Join(",", new[] { p.X, p.Y, p.Z }.Select(v => v.ToString("R", CultureInfo.InvariantCulture)));
    }
    static XYZ ParseVector(string text)
    {
        double[] v = text.Split(',').Select(s => double.Parse(s, CultureInfo.InvariantCulture)).ToArray();
        if (v.Length != 3) throw new FormatException("Неверная сохранённая точка.");
        return new XYZ(v[0], v[1], v[2]);
    }
    static void SaveAnchorData(FilledRegion region, HashSet<P> core, XYZ origin, XYZ right, XYZ up,
                               bool vertical, bool enabled, double lengthMm)
    {
        Schema schema = Schema.Lookup(AnchorSchemaId);
        if (schema == null)
        {
            SchemaBuilder builder = new SchemaBuilder(AnchorSchemaId);
            builder.SetSchemaName("FilledRegionGridBrushAnchorageV1");
            builder.SetReadAccessLevel(AccessLevel.Public); builder.SetWriteAccessLevel(AccessLevel.Public);
            builder.AddSimpleField("Data", typeof(string)); schema = builder.Finish();
        }
        string cells = string.Join(";", core.OrderBy(p => p.X).ThenBy(p => p.Y)
            .Select(p => p.X.ToString(CultureInfo.InvariantCulture) + "," + p.Y.ToString(CultureInfo.InvariantCulture)));
        string value = string.Join("|", new[] { "1", enabled ? "1" : "0", vertical ? "1" : "0",
            lengthMm.ToString("R", CultureInfo.InvariantCulture), VectorText(origin), VectorText(right), VectorText(up), cells });
        Entity entity = new Entity(schema); entity.Set<string>(schema.GetField("Data"), value); region.SetEntity(entity);
    }
    static bool TryLoadAnchorData(FilledRegion region, XYZ right, XYZ up, bool vertical,
                                  ref bool enabled, ref double lengthMm, out XYZ origin, out HashSet<P> core)
    {
        origin = null; core = null;
        if (Math.Abs(BackgroundSpacingMm - 300) > 1e-6) return false; // V1 cores used a square grid.
        Schema schema = Schema.Lookup(AnchorSchemaId);
        if (schema == null) return false;
        Entity entity = region.GetEntity(schema);
        if (!entity.IsValid()) return false;
        try
        {
            string[] values = entity.Get<string>(schema.GetField("Data")).Split('|');
            if (values.Length != 8 || values[0] != "1" || (values[2] == "1") != vertical) return false;
            bool savedEnabled = values[1] == "1";
            double savedLength = double.Parse(values[3], CultureInfo.InvariantCulture);
            if (savedLength < 0 || savedLength > 100000 || double.IsNaN(savedLength)) return false;
            XYZ savedOrigin = ParseVector(values[4]);
            if (ParseVector(values[5]).DistanceTo(right) > 1e-8 || ParseVector(values[6]).DistanceTo(up) > 1e-8) return false;
            HashSet<P> savedCore = new HashSet<P>(values[7].Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Split(',')).Select(v => new P(int.Parse(v[0], CultureInfo.InvariantCulture), int.Parse(v[1], CultureInfo.InvariantCulture))));
            if (savedCore.Count == 0 || !SameRuns(ReadRuns(region, savedOrigin, right, up, vertical),
                Expand(savedCore, savedEnabled ? savedLength : 0, vertical))) return false;
            origin = savedOrigin; core = savedCore; enabled = savedEnabled; lengthMm = savedLength; return true;
        }
        catch (Exception ex) { Debug.WriteLine("GridBrush: сохранённая анкеровка не прочитана: " + ex.Message); return false; }
    }

    static void SaveZones(FilledRegion region, List<Zone> zones, XYZ right, XYZ up, bool vertical, bool enabled, double length)
    {
        Schema schema = Schema.Lookup(AnchorSchemaId);
        if (schema == null)
        {
            SchemaBuilder builder = new SchemaBuilder(AnchorSchemaId);
            builder.SetSchemaName("FilledRegionGridBrushAnchorageV1");
            builder.SetReadAccessLevel(AccessLevel.Public); builder.SetWriteAccessLevel(AccessLevel.Public);
            builder.AddSimpleField("Data", typeof(string)); schema = builder.Finish();
        }
        string data = string.Join("|", new[] { "3", enabled ? "1" : "0", vertical ? "1" : "0",
            length.ToString("R", CultureInfo.InvariantCulture), BackgroundSpacingMm.ToString("R", CultureInfo.InvariantCulture), VectorText(right), VectorText(up),
            string.Join("#", zones.Where(z => z.Cells.Count > 0).Select(z => VectorText(z.Origin) + "~"
                + string.Join(";", z.Cells.OrderBy(p => p.X).ThenBy(p => p.Y).Select(p =>
                    p.X.ToString(CultureInfo.InvariantCulture) + "," + p.Y.ToString(CultureInfo.InvariantCulture))))) });
        Entity entity = new Entity(schema); entity.Set<string>(schema.GetField("Data"), data); region.SetEntity(entity);
    }
    static List<Zone> LoadZones(FilledRegion source, XYZ right, XYZ up, bool vertical, ref bool enabled, ref double length)
    {
        Schema schema = Schema.Lookup(AnchorSchemaId);
        if (schema != null)
        {
            Entity entity = source.GetEntity(schema);
            if (entity.IsValid())
                try
                {
                    string[] data = entity.Get<string>(schema.GetField("Data")).Split('|');
                    bool v3 = data.Length == 8 && data[0] == "3", v2 = data.Length == 7 && data[0] == "2";
                    int rightIndex = v3 ? 5 : 4, upIndex = v3 ? 6 : 5, zonesIndex = v3 ? 7 : 6;
                    double savedSpacing = v3 ? double.Parse(data[4], CultureInfo.InvariantCulture) : 300;
                    if ((v3 || v2) && Math.Abs(savedSpacing - BackgroundSpacingMm) < 1e-6 && (data[2] == "1") == vertical
                        && ParseVector(data[rightIndex]).DistanceTo(right) < 1e-8 && ParseVector(data[upIndex]).DistanceTo(up) < 1e-8)
                    {
                        double savedLength = double.Parse(data[3], CultureInfo.InvariantCulture);
                        bool savedEnabled = data[1] == "1";
                        if (savedLength >= 0 && savedLength <= 100000 && !double.IsNaN(savedLength))
                        {
                            List<Zone> saved = data[zonesIndex].Split('#').Select(text => text.Split('~')).Select(v => new Zone
                            {
                                Origin = ParseVector(v[0]),
                                Prepared = true,
                                Cells = new HashSet<P>(v[1].Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries)
                                    .Select(p => p.Split(',')).Select(p => new P(int.Parse(p[0], CultureInfo.InvariantCulture), int.Parse(p[1], CultureInfo.InvariantCulture))))
                            }).ToList();
                            if (saved.Count > 0 && saved.All(z => z.Cells.Count > 0)
                                && SameRects(SourceRects(source.GetBoundaries(), saved[0].Origin, right, up),
                                    ZoneRects(saved, saved[0].Origin, right, up, vertical, savedEnabled ? savedLength : 0)))
                            { enabled = savedEnabled; length = savedLength; return saved; }
                        }
                    }
                }
                catch (Exception ex) { Debug.WriteLine("GridBrush: данные зон проверены повторно по геометрии: " + ex.Message); }
        }
        // Read old saved cores too, then assign their cells to actual filled islands.
        XYZ legacyOrigin; HashSet<P> legacyCore;
        if (TryLoadAnchorData(source, right, up, vertical, ref enabled, ref length, out legacyOrigin, out legacyCore))
        {
            List<Zone> saved = new List<Zone>();
            foreach (List<CurveLoop> group in SplitSourceZones(source, right, up))
            {
                List<List<UV>> polygons = group.Select(loop => loop.Select(c => c.GetEndPoint(0))
                    .Select(p => new UV(p.DotProduct(right), p.DotProduct(up))).ToList()).ToList();
                HashSet<P> cells = new HashSet<P>(legacyCore.Where(p => {
                    XYZ point = legacyOrigin + right.Multiply((p.X + 0.5) * CellX(vertical)) + up.Multiply((p.Y + 0.5) * CellY(vertical));
                    UV uv = new UV(point.DotProduct(right), point.DotProduct(up));
                    return polygons.Count(poly => Inside(uv, poly)) % 2 == 1;
                }));
                if (cells.Count > 0) saved.Add(new Zone { Origin = legacyOrigin, Cells = cells, Prepared = true });
            }
            if (saved.Sum(z => z.Cells.Count) == legacyCore.Count) return saved;
        }
        List<Zone> zones = new List<Zone>();
        foreach (List<CurveLoop> group in SplitSourceZones(source, right, up))
        {
            Zone z = new Zone { Prepared = true };
            try { z.Cells = InferCore(group, right, up, enabled ? length : 0, vertical, out z.Origin); }
            catch (InvalidOperationException ex)
            {
                z.Repair = true; z.Message = ex.Message;
                HashSet<P> partialGrid;
                z.Cells = ReadRepairCells(group, right, up, vertical, out z.Origin, out partialGrid); z.Partial = partialGrid;
                z.OriginalContours = group.Select(loop => loop.Select(c => c.GetEndPoint(0)).ToList()).ToList();
                ProposeCore(z, right, up, vertical, enabled ? length : 0);
            }
            zones.Add(z);
        }
        if (zones.Count == 0) throw new InvalidOperationException("Не найдено замкнутых зон.");
        return zones;
    }

    static bool ImportSettings(string error, ref bool enabled, ref double length)
    {
        using (F.Form form = new F.Form
        {
            Text = "Разделение штриховки",
            ClientSize = new D.Size(460, 240),
            StartPosition = F.FormStartPosition.CenterScreen,
            FormBorderStyle = F.FormBorderStyle.FixedDialog,
            MinimizeBox = false,
            MaximizeBox = false
        })
        {
            F.Label explanation = new F.Label { Text = error + "\nИсходная штриховка сохранена. Можно изменить настройки и повторить.", Bounds = new D.Rectangle(12, 12, 436, 125) };
            F.CheckBox check = new F.CheckBox { Text = "Анкеровка", Checked = enabled, Bounds = new D.Rectangle(12, 145, 130, 26) };
            F.NumericUpDown input = new F.NumericUpDown
            {
                Minimum = 0,
                Maximum = 100000,
                DecimalPlaces = 1,
                Value = (decimal)length,
                Bounds = new D.Rectangle(160, 145, 110, 26)
            };
            F.Button retry = new F.Button { Text = "Повторить", DialogResult = F.DialogResult.OK, Bounds = new D.Rectangle(220, 195, 110, 30) };
            F.Button cancel = new F.Button { Text = "Отмена", DialogResult = F.DialogResult.Cancel, Bounds = new D.Rectangle(340, 195, 108, 30) };
            form.Controls.AddRange(new F.Control[] { explanation, check, input, retry, cancel,
                new F.Label { Text = "мм с каждой стороны", Bounds = new D.Rectangle(280, 148, 165, 24) } });
            form.AcceptButton = retry; form.CancelButton = cancel;
            if (form.ShowDialog(new Owner()) != F.DialogResult.OK) return false;
            enabled = check.Checked; length = (double)input.Value; return true;
        }
    }

    public Result Execute(ExternalCommandData data, ref string message, ElementSet elements)
    {
        UIDocument ui = data.Application.ActiveUIDocument;
        if (ui == null) return Result.Cancelled;
        Document doc = ui.Document;
        ViewPlan view = doc.ActiveView as ViewPlan;
        if (view == null || view.IsTemplate)
        {
            TaskDialog.Show("Кисть 300", "Откройте план.");
            return Result.Cancelled;
        }
        try
        {
            BrushSettings settings = BrushSettings.Load();
            bool anchorEnabled = true;
            double anchorLength = settings.AnchorLengthMm;
            List<FilledRegion> selected = ui.Selection.GetElementIds().Select(id => doc.GetElement(id))
                .OfType<FilledRegion>().ToList();
            if (selected.Count > 1)
            {
                TaskDialog.Show("Кисть 300", "Для редактирования выберите одну штриховку.");
                return Result.Cancelled;
            }
            FilledRegion original = selected.FirstOrDefault();
            bool vertical;
            double spacingMm = DefaultSpacing(original, settings.SpacingMm);
            if (!TrySavedDirection(original, out vertical))
                if (!ChooseDirection(out vertical, ref spacingMm)) return Result.Cancelled;
            BackgroundSpacingMm = spacingMm;
            List<FilledRegionType> choices = new FilteredElementCollector(doc).OfClass(typeof(FilledRegionType))
                .Cast<FilledRegionType>().OrderBy(t => t.Id.IntegerValue).Take(3).ToList();
            FilledRegionType type = original == null
                ? choices.FirstOrDefault()
                : doc.GetElement(original.GetTypeId()) as FilledRegionType;
            if (type == null) throw new InvalidOperationException("Нет типов областей заливки.");
            XYZ origin;
            List<Zone> zones;
            if (original != null)
            {
                if (!original.OwnerViewId.Equals(view.Id))
                {
                    TaskDialog.Show("Кисть 300", "Откройте вид выбранной штриховки.");
                    return Result.Cancelled;
                }
                if (!original.GroupId.Equals(ElementId.InvalidElementId))
                {
                    TaskDialog.Show("Кисть 300", "Штриховка входит в группу. Сначала исключите её из группы.");
                    return Result.Cancelled;
                }
                zones = LoadZones(original, view.RightDirection, view.UpDirection, vertical, ref anchorEnabled, ref anchorLength);
                origin = zones[0].Origin;
            }
            else
            {
                origin = ui.Selection.PickPoint("Укажите узел сетки " + GridSize(vertical));
                zones = new List<Zone> { new Zone { Origin = origin } };
            }
            UIView window = ui.GetOpenUIViews().FirstOrDefault(v => v.ViewId.Equals(view.Id));
            if (window == null) throw new InvalidOperationException("Не найдено окно вида.");
            List<BoundaryStyle> boundaryStyles = original == null ? new List<BoundaryStyle>() : ReadBoundaryStyles(original);
            using (Editor editor = new Editor(ui, window, origin, view.RightDirection, view.UpDirection, zones, choices, type,
                                              vertical, anchorEnabled, anchorLength))
            {
                editor.ShowDialog(new Owner());
                if (editor.Failure != null) throw editor.Failure;
                if (!editor.Accepted) return Result.Cancelled;
                origin = editor.ReferenceOrigin;
                type = editor.SelectedType;
                List<GridRect> finalRects = ZoneRects(editor.Zones, origin, view.RightDirection, view.UpDirection,
                    vertical, editor.AnchorEnabled ? editor.AnchorLength : 0);
                List<List<UV>> finalContours = RectBoundaries(finalRects);
                int presetIndex = editor.ApplyPresetLineStyle ? choices.FindIndex(t => t.Id.Equals(type.Id)) : -1;
                if (original != null && SameRects(SourceRects(original.GetBoundaries(), origin, view.RightDirection, view.UpDirection), finalRects))
                {
                    using (Transaction t = new Transaction(doc, "Кисть 300: изменить тип штриховки"))
                    {
                        t.Start();
                        bool pinned = original.Pinned;
                        if (pinned) original.Pinned = false;
                        if (!original.GetTypeId().Equals(type.Id)) original.ChangeTypeId(type.Id);
                        if (presetIndex >= 0) original.SetLineStyleId(EnsurePresetLineStyles(doc)[presetIndex]);
                        SaveZones(original, editor.Zones, view.RightDirection, view.UpDirection,
                            vertical, editor.AnchorEnabled, editor.AnchorLength);
                        original.Pinned = pinned;
                        if (t.Commit() != TransactionStatus.Committed)
                            throw new InvalidOperationException("Тип не сохранён.");
                    }
                    BrushSettings.Save(editor.AnchorLength, spacingMm);
                    return Result.Succeeded;
                }
                List<CurveLoop> loops = new List<CurveLoop>();
                foreach (List<UV> polygon in finalContours)
                {
                    CurveLoop loop = new CurveLoop();
                    List<XYZ> points = polygon.Select(p => origin
                        + view.RightDirection.Multiply(p.U)
                        + view.UpDirection.Multiply(p.V)).ToList();
                    for (int i = 0; i < points.Count; i++)
                        foreach (Line line in SplitBoundary(points[i], points[(i + 1) % points.Count],
                            presetIndex < 0 ? boundaryStyles : new List<BoundaryStyle>()))
                            loop.Append(line);
                    loops.Add(loop);
                }
                using (Transaction t = new Transaction(doc, "Кисть 300: единая штриховка"))
                {
                    t.Start();
                    ElementId[] presetStyles = presetIndex >= 0 ? EnsurePresetLineStyles(doc) : null;
                    FilledRegion replacement = FilledRegion.Create(doc, type.Id, view.Id, loops);
                    SaveZones(replacement, editor.Zones, view.RightDirection, view.UpDirection,
                        vertical, editor.AnchorEnabled, editor.AnchorLength);
                    if (presetStyles != null) replacement.SetLineStyleId(presetStyles[presetIndex]);
                    if (original != null)
                    {
                        CopyParameters(original, replacement);
                        replacement.ChangeTypeId(type.Id);
                        if (presetStyles == null) RestoreBoundaryStyles(replacement, boundaryStyles);
                        else replacement.SetLineStyleId(presetStyles[presetIndex]);
                        view.SetElementOverrides(replacement.Id, view.GetElementOverrides(original.Id));
                        bool pinned = original.Pinned;
                        if (pinned) original.Pinned = false;
                        doc.Delete(original.Id);
                        replacement.Pinned = pinned;
                    }
                    if (t.Commit() != TransactionStatus.Committed)
                        throw new InvalidOperationException("Транзакция не сохранена.");
                    ui.Selection.SetElementIds(new List<ElementId> { replacement.Id });
                }
                BrushSettings.Save(editor.AnchorLength, spacingMm);
                TaskDialog.Show("Кисть 300", string.Format(
                    "{0}\nОсновных клеток: {1}\nОбщая площадь: {2:F2} м²\nТип: {3}\nАнкеровка: {4}",
                    original == null ? "Создана одна штриховка." : "Штриховка заменена отредактированной.",
                    editor.Zones.Sum(z => z.Cells.Count), Math.Abs(finalContours.Sum(loop => loop.Select((p, i) =>
                        p.U * loop[(i + 1) % loop.Count].V - loop[(i + 1) % loop.Count].U * p.V).Sum()) * 0.5) * 0.09290304, type.Name,
                    editor.AnchorEnabled ? editor.AnchorLength.ToString("0.#") + " мм с каждой стороны" : "выключена"));
            }
            return Result.Succeeded;
        }
        catch (Autodesk.Revit.Exceptions.OperationCanceledException) { return Result.Cancelled; }
        catch (Exception ex) { message = ex.Message; return Result.Failed; }
    }

    // Run only inside the final transaction. Existing styles are reused unchanged.
    static ElementId[] EnsurePresetLineStyles(Document doc)
    {
        Category lines = doc.Settings.Categories.get_Item(BuiltInCategory.OST_Lines);
        List<Category> existing = lines.SubCategories.Cast<Category>().ToList();
        bool missing = PresetLineNames.Any(name => !existing.Any(c => c.Name == name));
        LinePatternElement pattern = null;
        if (missing)
        {
            pattern = new FilteredElementCollector(doc).OfClass(typeof(LinePatternElement))
                .Cast<LinePatternElement>().FirstOrDefault(p => p.Name == PresetLinePattern);
            if (pattern == null)
                throw new InvalidOperationException("Не найден образец линий \"" + PresetLinePattern
                    + "\". Добавьте его в проект. Изменения отменены.");
        }
        Autodesk.Revit.DB.Color[] colors = {
            new Autodesk.Revit.DB.Color(255, 255, 0),
            new Autodesk.Revit.DB.Color(0, 0, 255),
            new Autodesk.Revit.DB.Color(255, 0, 0) };
        ElementId[] result = new ElementId[3];
        for (int i = 0; i < result.Length; i++)
        {
            Category category = existing.FirstOrDefault(c => c.Name == PresetLineNames[i]);
            if (category == null)
            {
                category = doc.Settings.Categories.NewSubcategory(lines, PresetLineNames[i]);
                category.SetLineWeight(4, GraphicsStyleType.Projection);
                category.LineColor = colors[i];
                category.SetLinePatternId(pattern.Id, GraphicsStyleType.Projection);
            }
            result[i] = category.GetGraphicsStyle(GraphicsStyleType.Projection).Id;
        }
        return result;
    }

    // Exact conversion in the view axes, with a 0.1 mm numerical tolerance.
    // Collinear sketch subdivisions are removed before testing grid alignment.
    internal static HashSet<P> ReadCells(FilledRegion region, XYZ right, XYZ up, bool vertical, out XYZ origin)
    {
        double tolerance = 0.1 / 304.8;
        IList<CurveLoop> loops = region.GetBoundaries();
        if (loops.Count == 0) throw new InvalidOperationException("У штриховки нет границ.");
        XYZ basis = loops[0].First().GetEndPoint(0);
        List<List<UV>> projected = new List<List<UV>>();
        foreach (CurveLoop loop in loops)
        {
            List<UV> points = new List<UV>();
            foreach (Curve curve in loop)
            {
                if (!(curve is Line)) throw new InvalidOperationException("В контуре есть дуги или кривые.");
                XYZ d = curve.GetEndPoint(0) - basis;
                points.Add(new UV(d.DotProduct(right), d.DotProduct(up)));
                XYZ edge = curve.GetEndPoint(1) - curve.GetEndPoint(0);
                if (Math.Abs(edge.DotProduct(right)) > tolerance && Math.Abs(edge.DotProduct(up)) > tolerance)
                    throw new InvalidOperationException("Есть наклонные стороны. Сетка ориентирована по горизонтали и вертикали вида.");
            }
            List<UV> turns = new List<UV>();
            for (int i = 0; i < points.Count; i++)
            {
                UV a = points[(i + points.Count - 1) % points.Count], b = points[i], c = points[(i + 1) % points.Count];
                bool isHorizontalSegment = Math.Abs(a.V - b.V) <= tolerance && Math.Abs(b.V - c.V) <= tolerance
                    && (b.U - a.U) * (c.U - b.U) > 0;
                bool isVerticalSegment = Math.Abs(a.U - b.U) <= tolerance && Math.Abs(b.U - c.U) <= tolerance
                    && (b.V - a.V) * (c.V - b.V) > 0;
                if (!isHorizontalSegment && !isVerticalSegment) turns.Add(b);
            }
            if (turns.Count < 4) throw new InvalidOperationException("Контур не образует прямоугольную сеточную область.");
            projected.Add(turns);
        }
        UV shift = projected[0][0];
        origin = basis + right.Multiply(shift.U) + up.Multiply(shift.V);
        List<List<P>> polygons = new List<List<P>>();
        foreach (List<UV> loop in projected)
        {
            List<P> polygon = new List<P>();
            foreach (UV p in loop)
            {
                double u = (p.U - shift.U) / CellX(vertical), v = (p.V - shift.V) / CellY(vertical);
                if (Math.Abs(u - Math.Round(u)) * CellX(vertical) > tolerance || Math.Abs(v - Math.Round(v)) * CellY(vertical) > tolerance)
                    throw new InvalidOperationException("Повороты контура не попадают на общую сетку " + GridSize(vertical) + ". Требуется изменение формы.");
                polygon.Add(new P(checked((int)Math.Round(u)), checked((int)Math.Round(v))));
            }
            for (int i = 0; i < polygon.Count; i++)
            {
                P a = polygon[i], b = polygon[(i + 1) % polygon.Count];
                if ((a.X == b.X) == (a.Y == b.Y))
                    throw new InvalidOperationException("Обнаружен наклонный или вырожденный участок.");
            }
            polygons.Add(polygon);
        }
        // Even/odd scanline filling preserves holes and disconnected islands.
        HashSet<P> cells = Rasterize(polygons);
        Boundaries(cells);
        return cells;
    }

    internal static HashSet<P> Rasterize(List<List<P>> polygons)
    {
        HashSet<P> cells = new HashSet<P>();
        int bottom = polygons.SelectMany(p => p).Min(p => p.Y), top = polygons.SelectMany(p => p).Max(p => p.Y);
        for (int y = bottom; y < top; y++)
        {
            List<int> crossings = new List<int>();
            foreach (List<P> polygon in polygons)
                for (int i = 0; i < polygon.Count; i++)
                {
                    P a = polygon[i], b = polygon[(i + 1) % polygon.Count];
                    if (a.X == b.X && y >= Math.Min(a.Y, b.Y) && y < Math.Max(a.Y, b.Y)) crossings.Add(a.X);
                }
            crossings.Sort();
            if (crossings.Count % 2 != 0) throw new InvalidOperationException("Не удалось замкнуть границы.");
            for (int i = 0; i < crossings.Count; i += 2)
                for (int x = crossings[i]; x < crossings[i + 1]; x++) cells.Add(new P(x, y));
        }
        if (cells.Count == 0) throw new InvalidOperationException("Внутри контура нет целых ячеек выбранной сетки.");
        return cells;
    }

    sealed class BoundaryStyle
    {
        public XYZ A, B;
        public ElementId StyleId;
    }

    static List<CurveElement> BoundaryCurves(FilledRegion region)
    {
        Document doc = region.Document;
        HashSet<ElementId> ids = new HashSet<ElementId>(region.GetDependentElements(null));
        foreach (ElementId id in ids.ToList())
        {
            Sketch sketch = doc.GetElement(id) as Sketch;
            if (sketch != null) ids.UnionWith(sketch.GetDependentElements(null));
        }
        return ids.Select(id => doc.GetElement(id)).OfType<CurveElement>().ToList();
    }

    static List<BoundaryStyle> ReadBoundaryStyles(FilledRegion region)
    {
        List<BoundaryStyle> styles = new List<BoundaryStyle>();
        foreach (CurveElement curve in BoundaryCurves(region))
            if (curve.GeometryCurve is Line && curve.LineStyle != null)
                styles.Add(new BoundaryStyle
                {
                    A = curve.GeometryCurve.GetEndPoint(0),
                    B = curve.GeometryCurve.GetEndPoint(1),
                    StyleId = curve.LineStyle.Id
                });
        if (styles.Count == 0)
            throw new InvalidOperationException("Не удалось прочитать стили границы исходной штриховки. Замена отменена.");
        return styles;
    }

    static bool OnSameLine(XYZ a, XYZ b, BoundaryStyle style)
    {
        XYZ direction = (b - a).Normalize();
        double tolerance = 0.1 / 304.8;
        return (style.A - a).CrossProduct(direction).GetLength() <= tolerance
            && (style.B - a).CrossProduct(direction).GetLength() <= tolerance;
    }

    static IEnumerable<Line> SplitBoundary(XYZ a, XYZ b, List<BoundaryStyle> styles)
    {
        double length = a.DistanceTo(b), minPart = 1.0 / 304.8;
        XYZ direction = (b - a).Normalize();
        List<double> cuts = new List<double> { 0, length };
        foreach (BoundaryStyle style in styles)
            if (OnSameLine(a, b, style))
                foreach (XYZ end in new[] { style.A, style.B })
                {
                    double t = (end - a).DotProduct(direction);
                    if (t > minPart && t < length - minPart) cuts.Add(t);
                }
        cuts.Sort();
        double previous = 0;
        foreach (double t in cuts.Skip(1))
            if (t - previous >= minPart)
            {
                yield return Line.CreateBound(a + direction.Multiply(previous), a + direction.Multiply(t));
                previous = t;
            }
    }

    static void RestoreBoundaryStyles(FilledRegion region, List<BoundaryStyle> styles)
    {
        ElementId dominant = styles.GroupBy(s => s.StyleId)
            .OrderByDescending(g => g.Sum(s => s.A.DistanceTo(s.B))).First().Key;
        region.SetLineStyleId(dominant);
        region.Document.Regenerate();
        foreach (CurveElement curve in BoundaryCurves(region))
        {
            XYZ a = curve.GeometryCurve.GetEndPoint(0), b = curve.GeometryCurve.GetEndPoint(1);
            XYZ middle = (a + b).Multiply(0.5);
            BoundaryStyle match = styles.FirstOrDefault(s => OnSameLine(a, b, s)
                && (middle - s.A).DotProduct(middle - s.B) <= 1e-8);
            if (match != null) curve.LineStyle = region.Document.GetElement(match.StyleId);
        }
    }

    static void CopyParameters(Element source, Element target)
    {
        // Preserve writable instance values using parameter IDs, not display names.
        foreach (Parameter p in source.Parameters)
        {
            if (p.Id.IntegerValue == (int)BuiltInParameter.ELEM_TYPE_PARAM) continue;
            Parameter q = target.Parameters.Cast<Parameter>().FirstOrDefault(v => v.Id.Equals(p.Id));
            if (q == null || q.IsReadOnly || !p.HasValue || q.StorageType != p.StorageType) continue;
            bool ok = true;
            switch (p.StorageType)
            {
                case StorageType.String: ok = q.Set(p.AsString() ?? ""); break;
                case StorageType.Integer: ok = q.Set(p.AsInteger()); break;
                case StorageType.Double: ok = q.Set(p.AsDouble()); break;
                case StorageType.ElementId: ok = q.Set(p.AsElementId()); break;
            }
            if (!ok) throw new InvalidOperationException("Не удалось сохранить параметр: " + p.Definition.Name);
        }
    }

    // Exact traversal of grid cells; fast mouse movements cannot skip cells.
    internal static IEnumerable<P> Trace(UV a, UV b)
    {
        int x = (int)Math.Floor(a.U), y = (int)Math.Floor(a.V);
        int endX = (int)Math.Floor(b.U), endY = (int)Math.Floor(b.V);
        double dx = b.U - a.U, dy = b.V - a.V;
        int sx = dx > 0 ? 1 : -1, sy = dy > 0 ? 1 : -1;
        double tx = dx == 0 ? double.PositiveInfinity : (x + (dx > 0 ? 1 : 0) - a.U) / dx;
        double ty = dy == 0 ? double.PositiveInfinity : (y + (dy > 0 ? 1 : 0) - a.V) / dy;
        double stepX = dx == 0 ? double.PositiveInfinity : Math.Abs(1 / dx);
        double stepY = dy == 0 ? double.PositiveInfinity : Math.Abs(1 / dy);
        yield return new P(x, y);
        while (x != endX || y != endY)
        {
            if (x == endX) { y += sy; ty += stepY; }
            else if (y == endY || tx <= ty) { x += sx; tx += stepX; }
            else { y += sy; ty += stepY; }
            yield return new P(x, y);
        }
    }

    internal static HashSet<P> Fill(HashSet<P> cells)
    {
        if (cells.Count == 0) return new HashSet<P>();
        int left = cells.Min(p => p.X) - 1, right = cells.Max(p => p.X) + 1;
        int bottom = cells.Min(p => p.Y) - 1, top = cells.Max(p => p.Y) + 1;
        HashSet<P> outside = new HashSet<P>();
        Queue<P> queue = new Queue<P>();
        P start = new P(left, bottom);
        outside.Add(start); queue.Enqueue(start);
        while (queue.Count > 0)
        {
            P p = queue.Dequeue();
            foreach (P q in new[] { new P(p.X - 1, p.Y), new P(p.X + 1, p.Y),
                                   new P(p.X, p.Y - 1), new P(p.X, p.Y + 1) })
                if (q.X >= left && q.X <= right && q.Y >= bottom && q.Y <= top
                    && !cells.Contains(q) && outside.Add(q)) queue.Enqueue(q);
        }
        HashSet<P> result = new HashSet<P>();
        for (int x = left + 1; x < right; x++)
            for (int y = bottom + 1; y < top; y++)
                if (!outside.Contains(new P(x, y))) result.Add(new P(x, y));
        return result;
    }

    internal static List<List<P>> Boundaries(HashSet<P> cells)
    {
        Dictionary<P, P> edges = new Dictionary<P, P>();
        foreach (P p in cells)
        {
            int x = p.X, y = p.Y;
            P[] corners = { new P(x, y), new P(x + 1, y), new P(x + 1, y + 1), new P(x, y + 1) };
            P[] neighbors = { new P(x, y - 1), new P(x + 1, y), new P(x, y + 1), new P(x - 1, y) };
            for (int k = 0; k < 4; k++)
                if (!cells.Contains(neighbors[k]))
                {
                    if (edges.ContainsKey(corners[k]))
                        throw new InvalidOperationException("Клетки касаются уголками. Добавьте соседнюю клетку или сотрите лишнюю.");
                    edges.Add(corners[k], corners[(k + 1) % 4]);
                }
        }
        if (edges.Count == 0) throw new InvalidOperationException("Нарисуйте область.");
        List<List<P>> result = new List<List<P>>();
        while (edges.Count > 0)
        {
            P start = edges.Keys.First(), current = start;
            List<P> points = new List<P>();
            do
            {
                points.Add(current);
                P next;
                if (!edges.TryGetValue(current, out next))
                    throw new InvalidOperationException("Контур разомкнут.");
                edges.Remove(current); current = next;
            } while (current != start);
            List<P> turns = new List<P>();
            for (int i = 0; i < points.Count; i++)
            {
                P a = points[(i + points.Count - 1) % points.Count], b = points[i], c = points[(i + 1) % points.Count];
                if ((long)(b.X - a.X) * (c.Y - b.Y) != (long)(b.Y - a.Y) * (c.X - b.X)) turns.Add(b);
            }
            if (turns.Count < 4) throw new InvalidOperationException("Контур не образует область.");
            result.Add(turns); // Opposite winding preserves holes made with the eraser.
        }
        return result;
    }

    private sealed class Owner : F.IWin32Window
    {
        public IntPtr Handle { get { return Process.GetCurrentProcess().MainWindowHandle; } }
    }

    private sealed class Snapshot
    {
        public List<Zone> Zones;
        public int ActiveIndex;
        public FilledRegionType Type;
        public bool ApplyPresetLineStyle, AnchorEnabled;
        public double AnchorLength;
    }

    private sealed class Editor : F.Form
    {
        public List<Zone> Zones { get; private set; }
        Zone active;
        public HashSet<P> Cells { get { return active.Cells; } set { active.Cells = value; } }
        public XYZ ReferenceOrigin { get; private set; }
        public bool Accepted;
        public Exception Failure;
        public FilledRegionType SelectedType { get; private set; }
        public bool ApplyPresetLineStyle { get; private set; }
        public bool AnchorEnabled { get; private set; }
        public double AnchorLength { get; private set; }
        bool repairMode { get { return active.Repair; } set { active.Repair = value; } }
        HashSet<P> partialCells { get { return active.Partial; } set { active.Partial = value; } }
        HashSet<P> problemCells { get { return active.Problems; } set { active.Problems = value; } }
        string repairMessage { get { return active.Message; } set { active.Message = value; } }
        readonly F.Button repairButton = new F.Button();
        readonly F.Button replaceBrokenButton = new F.Button();
        readonly bool vertical;
        readonly F.CheckBox anchorCheck = new F.CheckBox();
        readonly F.NumericUpDown anchorInput = new F.NumericUpDown();
        bool syncingAnchor;
        readonly F.CheckBox brightPreviewCheck = new F.CheckBox();
        bool BrightPreview { get { return brightPreviewCheck.Checked; } }
        void UpdatePreviewBrightness()
        {
            // Preview only: do not change Filled Region types, geometry or saved data.
            Opacity = BrightPreview ? 0.65 : 0.40;
            Invalidate();
        }
        readonly List<FilledRegionType> types;
        readonly F.Panel typeSwatch = new F.Panel();
        readonly F.Label typeName = new F.Label();
        readonly UIDocument ui;
        readonly UIView window;
        XYZ origin { get { return active.Origin; } set { active.Origin = value; } }
        readonly XYZ right, up;
        readonly F.Label status = new F.Label();
        readonly List<Snapshot> history = new List<Snapshot>();
        List<UV[]> closures { get { return active.Closures; } set { active.Closures = value; } }
        double u0, u1, v0, v1;
        double[] panBounds;
        P panStart;
        UV first, last;
        bool drawing, panning, erase, polygonMode;
        readonly List<UV> polygon = new List<UV>();
        UV polygonHover;
        bool prepared { get { return active.Prepared; } set { active.Prepared = value; } }
        EditorKeyFilter keyFilter;
        F.Button drawModeButton, eraseModeButton, polygonModeButton;

        // Scoped to this editor and its child controls. It is removed on close/dispose.
        sealed class EditorKeyFilter : F.IMessageFilter
        {
            readonly Editor editor;
            public EditorKeyFilter(Editor editor) { this.editor = editor; }
            public bool PreFilterMessage(ref F.Message message)
            {
                if ((message.Msg != 0x0100 && message.Msg != 0x0104) || editor.IsDisposed
                    || !editor.Visible || !editor.ContainsFocus) return false;
                F.Control target = F.Control.FromChildHandle(message.HWnd);
                if (target == null || target.FindForm() != editor) return false;
                F.Keys keyData = ((F.Keys)message.WParam.ToInt32() & F.Keys.KeyCode) | F.Control.ModifierKeys;
                return editor.HandleEditorKey(keyData);
            }
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            if (keyFilter == null)
            {
                keyFilter = new EditorKeyFilter(this); F.Application.AddMessageFilter(keyFilter);
            }
            FocusCanvas();
        }
        void RemoveKeyFilter()
        {
            if (keyFilter == null) return;
            F.Application.RemoveMessageFilter(keyFilter); keyFilter = null;
        }
        protected override void OnFormClosed(F.FormClosedEventArgs e)
        {
            RemoveKeyFilter(); base.OnFormClosed(e);
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing) RemoveKeyFilter();
            base.Dispose(disposing);
        }
        void FocusCanvas()
        {
            if (IsDisposed || Disposing || !Visible) return;
            if (anchorInput.ContainsFocus)
            {
                double value = (double)anchorInput.Value;
                if (Math.Abs(value - AnchorLength) > 1e-9) ChangeAnchor();
            }
            ActiveControl = null; Focus();
        }

        public Editor(UIDocument ui, UIView window, XYZ reference, XYZ right, XYZ up, List<Zone> initialZones,
                      List<FilledRegionType> types, FilledRegionType selectedType,
                      bool vertical, bool anchorEnabled, double anchorLength)
        {
            Zones = initialZones.Select(z => z.Clone()).ToList(); active = Zones[0]; ReferenceOrigin = reference;
            this.ui = ui; this.window = window; this.right = right; this.up = up;
            this.types = types; SelectedType = selectedType;
            this.vertical = vertical; AnchorEnabled = anchorEnabled; AnchorLength = anchorLength;
            ApplyPresetLineStyle = Zones.All(z => z.Cells.Count == 0);
            var r = window.GetWindowRectangle();
            if (r.Right <= r.Left || r.Bottom <= r.Top) throw new InvalidOperationException("Окно вида имеет нулевой размер.");
            FormBorderStyle = F.FormBorderStyle.None; StartPosition = F.FormStartPosition.Manual;
            AutoScaleMode = F.AutoScaleMode.None;
            Bounds = new D.Rectangle(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);
            ShowInTaskbar = false; TopMost = true; KeyPreview = true;
            BackColor = D.Color.White; Opacity = 0.40; Cursor = F.Cursors.Cross;
            DoubleBuffered = true; ReadBounds();
            F.Panel panel = new F.Panel
            {
                Bounds = new D.Rectangle(12, 12, 220, Math.Min(710, ClientSize.Height - 24)),
                AutoScroll = true,
                AutoScrollMinSize = new D.Size(202, 890),
                BackColor = D.Color.WhiteSmoke,
                Cursor = F.Cursors.Default
            };
            Controls.Add(panel);
            panel.Controls.Add(new F.Label { Text = "Сетка " + GridSize(vertical), Bounds = new D.Rectangle(10, 10, 182, 24) });
            anchorCheck.Text = "Анкеровка"; anchorCheck.Bounds = new D.Rectangle(10, 36, 96, 28);
            anchorInput.Bounds = new D.Rectangle(108, 36, 68, 28);
            anchorInput.Minimum = 0; anchorInput.Maximum = 100000; anchorInput.DecimalPlaces = 1; anchorInput.Increment = 50;
            panel.Controls.Add(anchorCheck); panel.Controls.Add(anchorInput);
            panel.Controls.Add(new F.Label { Text = "мм", Bounds = new D.Rectangle(178, 40, 28, 24) });
            panel.Controls.Add(new F.Label
            {
                Text = vertical ? "↕ Вверх и вниз от основных клеток" : "↔ Влево и вправо от основных клеток",
                Bounds = new D.Rectangle(10, 66, 182, 34)
            });
            SyncAnchorControls();
            anchorCheck.CheckedChanged += (s, e) => Guard(ChangeAnchor);
            anchorInput.ValueChanged += (s, e) => Guard(ChangeAnchor);
            typeSwatch.Bounds = new D.Rectangle(10, 104, 32, 32);
            typeSwatch.BorderStyle = F.BorderStyle.FixedSingle;
            panel.Controls.Add(typeSwatch);
            typeName.Bounds = new D.Rectangle(50, 100, 142, 54);
            panel.Controls.Add(typeName);
            F.Button previousType = new F.Button { Text = "← Тип", Bounds = new D.Rectangle(10, 156, 86, 28) };
            F.Button nextType = new F.Button { Text = "Тип →", Bounds = new D.Rectangle(106, 156, 86, 28) };
            previousType.Click += (s, e) => Guard(() => { CycleType(-1); FocusCanvas(); });
            nextType.Click += (s, e) => Guard(() => { CycleType(1); FocusCanvas(); });
            panel.Controls.Add(previousType); panel.Controls.Add(nextType);
            string[] captions = { "Рисовать [B]", "Ластик [E]", "Многоугольник [F]", "Замкнуть и заполнить", "Отменить шаг [Ctrl+Z]", "✓ Готово [Enter]", "Отмена [Esc]" };
            Action[] actions = { () => SetMode(false), () => SetMode(true), () => SetPolygonMode(), PrepareFill, Undo, Finish, Close };
            for (int i = 0; i < captions.Length; i++)
            {
                Action action = actions[i];
                F.Button button = new F.Button { Text = captions[i], Bounds = new D.Rectangle(10, 194 + i * 38, 182, 32) };
                if (i == 0) drawModeButton = button;
                if (i == 1) eraseModeButton = button;
                if (i == 2) polygonModeButton = button;
                button.Click += (s, e) => Guard(() => { action(); FocusCanvas(); }); panel.Controls.Add(button);
            }
            replaceBrokenButton.Text = "Заменить битые ячейки";
            replaceBrokenButton.Bounds = new D.Rectangle(10, 468, 182, 38);
            replaceBrokenButton.Click += (s, e) => Guard(() => { ReplaceBrokenCells(); FocusCanvas(); });
            panel.Controls.Add(replaceBrokenButton);
            repairButton.Bounds = new D.Rectangle(10, 512, 182, 36);
            repairButton.Click += (s, e) => Guard(() => { EndStroke(); TryRepairActive(true); UpdateRepairDiagnostics(); Status(); Invalidate(); FocusCanvas(); }); panel.Controls.Add(repairButton);
            brightPreviewCheck.Text = "Яркий режим";
            brightPreviewCheck.Bounds = new D.Rectangle(10, 558, 182, 30);
            brightPreviewCheck.Checked = true;
            brightPreviewCheck.CheckedChanged += (s, e) => UpdatePreviewBrightness();
            panel.Controls.Add(brightPreviewCheck);
            UpdatePreviewBrightness();
            status.Bounds = new D.Rectangle(10, 596, 182, 270); panel.Controls.Add(status);
            UpdateRepairDiagnostics(); Status(); UpdateType();
            MouseDown += (s, e) => Guard(() => Down(e));
            MouseMove += (s, e) => Guard(() =>
            {
                if (polygonMode) { polygonHover = PolygonPoint(e); Invalidate(); }
                if (panning)
                {
                    if ((F.Control.MouseButtons & F.MouseButtons.Middle) != 0) Pan(e);
                    else { panning = false; Capture = false; Cursor = F.Cursors.Cross; }
                }
                else if (drawing)
                {
                    if ((F.Control.MouseButtons & F.MouseButtons.Left) != 0) Stroke(e);
                    else EndStroke();
                }
            });
            MouseUp += (s, e) => Guard(() => Up(e));
        }

        void Guard(Action action)
        {
            try { action(); }
            catch (Exception ex) { Failure = ex; Close(); }
        }
        void UpdateToolButtons()
        {
            if (drawModeButton != null)
            {
                drawModeButton.BackColor = erase || polygonMode ? D.SystemColors.Control : D.Color.LightSkyBlue;
                drawModeButton.UseVisualStyleBackColor = erase || polygonMode;
            }
            if (eraseModeButton != null)
            {
                eraseModeButton.BackColor = erase ? D.Color.LightSkyBlue : D.SystemColors.Control;
                eraseModeButton.UseVisualStyleBackColor = !erase;
            }
        }
        void SetPolygonMode()
        {
            if (polygonMode) { Status(); return; }
            EndStroke(); CancelPolygon(); polygonMode = true; erase = false;
            polygon.Clear(); polygonHover = null; Invalidate(); Status();
        }
        void CancelPolygon()
        {
            if (polygonStart != null)
            {
                Zones = polygonStart.Zones; active = Zones[Math.Max(0, polygonStart.ActiveIndex)];
                polygonStart = null; ReadBounds(); UpdateRepairDiagnostics();
            }
            polygon.Clear(); polygonHover = null; Invalidate(); Status();
        }
        UV PolygonPoint(F.MouseEventArgs e)
        {
            UV p = PointAt(e);
            return new UV(Math.Round(p.U, MidpointRounding.AwayFromZero),
                          Math.Round(p.V, MidpointRounding.AwayFromZero));
        }
        void PolygonClick(F.MouseEventArgs e)
        {
            if (polygon.Count == 0)
            {
                // Select the zone once; all subsequent vertices use its origin.
                Remember();
                if (!SelectZone(e)) { history.RemoveAt(history.Count - 1); return; }
                // Do not create a permanent empty zone until the polygon is accepted.
                Snapshot before = history[history.Count - 1];
                polygonStart = before; history.RemoveAt(history.Count - 1);
            }
            UV p = PolygonPoint(e);
            if (polygon.Count >= 3 && p.DistanceTo(polygon[0]) < 1e-8)
            { CompletePolygon(); return; }
            if (polygon.Count == 0 || p.DistanceTo(polygon[polygon.Count - 1]) > 1e-8)
                polygon.Add(p);
            polygonHover = p; Invalidate(); Status();
        }
        Snapshot polygonStart;
        static double Cross(UV a, UV b, UV c)
        { return (b.U - a.U) * (c.V - a.V) - (b.V - a.V) * (c.U - a.U); }
        static bool SegmentsMeet(UV a, UV b, UV c, UV d)
        {
            return Math.Max(Math.Min(a.U, b.U), Math.Min(c.U, d.U)) <= Math.Min(Math.Max(a.U, b.U), Math.Max(c.U, d.U))
                && Math.Max(Math.Min(a.V, b.V), Math.Min(c.V, d.V)) <= Math.Min(Math.Max(a.V, b.V), Math.Max(c.V, d.V))
                && Cross(a, b, c) * Cross(a, b, d) <= 0 && Cross(c, d, a) * Cross(c, d, b) <= 0;
        }
        bool CompletePolygon()
        {
            EndStroke();
            if (polygon.Count < 3) { Status("Укажите минимум три вершины. Esc — отменить контур."); return false; }
            int n = polygon.Count;
            for (int i = 0; i < n; i++)
                for (int j = i + 1; j < n; j++)
                    if (j != i + 1 && !(i == 0 && j == n - 1)
                        && SegmentsMeet(polygon[i], polygon[(i + 1) % n], polygon[j], polygon[(j + 1) % n]))
                    { Status("Стороны пересекаются. Ctrl+Z — убрать последнюю вершину."); return false; }
            double area = Math.Abs(polygon.Select((p, i) => p.U * polygon[(i + 1) % n].V - polygon[(i + 1) % n].U * p.V).Sum());
            if (area < 1e-8) { Status("Контур лежит на одной линии."); return false; }
            int left = (int)polygon.Min(p => p.U), rightEdge = (int)polygon.Max(p => p.U);
            int bottom = (int)polygon.Min(p => p.V), top = (int)polygon.Max(p => p.V);
            if ((double)(rightEdge - left) * (top - bottom) > 250000)
            { Status("Слишком большой контур: более 250000 клеток в габарите."); return false; }
            HashSet<P> added = new HashSet<P>();
            for (int x = left; x < rightEdge; x++)
                for (int y = bottom; y < top; y++)
                    if (Inside(new UV(x + 0.5, y + 0.5), polygon)) added.Add(new P(x, y));
            if (added.Count == 0) { Status("Внутри контура нет центров клеток."); return false; }
            // Validate before changing the core; corner-only contact cannot form a Revit boundary.
            HashSet<P> combined = new HashSet<P>(Cells); combined.UnionWith(added);
            try { AnchoredBoundaries(Expand(combined, AnchorEnabled ? AnchorLength : 0, vertical), vertical); }
            catch (InvalidOperationException ex) { Status(ex.Message + " Ctrl+Z — изменить контур."); return false; }
            if (polygonStart != null) history.Add(polygonStart); else Remember();
            if (history.Count > 40) history.RemoveAt(0);
            polygonStart = null; Cells = combined; active.UserEdited = true;
            partialCells.ExceptWith(added); problemCells.ExceptWith(added);
            polygon.Clear(); polygonHover = null; prepared = true;
            UpdateRepairDiagnostics(); Invalidate(); Status(); return true;
        }
        void Status(string text = null)
        {
            UpdateToolButtons();
            polygonModeButton.BackColor = polygonMode ? D.Color.LightSkyBlue : D.SystemColors.Control;
            polygonModeButton.UseVisualStyleBackColor = !polygonMode;
            if (text == null && polygonMode)
                text = "Инструмент: МНОГОУГОЛЬНИК [F]\nВершин: " + polygon.Count
                    + "\nЛКМ — вершина на узле исходной сетки.\nПервая точка / Enter — заполнить.\nCtrl+Z — убрать вершину.\nEsc / ПКМ — сбросить контур.\nB — кисть; E — ластик.\nЗаполняются клетки с центром внутри.\nГотово — сохранить штриховку.";
            int index = types.FindIndex(t => t.Id.Equals(SelectedType.Id));
            string line = ApplyPresetLineStyle && index >= 0 ? PresetLineNames[index] : "исходная";
            status.Text = text ?? (erase ? "Инструмент: ЛАСТИК\n" : "Инструмент: КИСТЬ\n") + string.Format("Зона {0}/{1}: {2}\nОсновных клеток: {3}\nЛиния: {4}\nАнкеровка: {5}\nК уточнению зон: {7}\n\n{6}",
                Zones.IndexOf(active) + 1, Zones.Count, repairMode ? "уточнение формы" : "готова", Cells.Count, line,
                AnchorEnabled ? AnchorLength.ToString("0.#") + " мм с двух сторон" : "выключена",
                repairMode ? "Оранжевый контур — исходная форма. Кисть / ластик правят основные клетки; тени пересчитываются. Примите эту зону после проверки."
                    : "Колёсико: масштаб / перемещение. Кисть всегда рисует основные клетки.", Zones.Count(z => z.Repair));
        }
        void SyncAnchorControls()
        {
            syncingAnchor = true;
            anchorCheck.Checked = AnchorEnabled; anchorInput.Value = (decimal)AnchorLength;
            anchorInput.Enabled = AnchorEnabled;
            syncingAnchor = false;
        }
        void ChangeAnchor()
        {
            if (syncingAnchor) return;
            EndStroke(); Remember();
            AnchorEnabled = anchorCheck.Checked; AnchorLength = (double)anchorInput.Value;
            anchorInput.Enabled = AnchorEnabled; Invalidate(); Status();
            UpdateRepairDiagnostics(); Status();
        }
        void UpdateRepairDiagnostics()
        {
            foreach (Zone zone in Zones)
            {
                if (!zone.Repair) zone.Problems.Clear();
                else zone.Problems.IntersectWith(zone.Cells);
            }
            repairButton.Visible = active.Repair;
            repairButton.Text = "Принять эту зону";
            replaceBrokenButton.Enabled = active.Repair && (active.Problems.Count > 0 || active.Partial.Count > 0);
        }

        void ReplaceBrokenCells()
        {
            EndStroke();
            int count = active.Problems.Union(active.Partial).Count();
            if (!active.Repair || count == 0)
            {
                Status("В выбранной зоне нет отмеченных битых ячеек.");
                return;
            }
            // Marked cells already show the regular-grid replacement computed at import.
            // Commit that proposal only for this zone; validation and one undo snapshot
            // are handled by the same path as accepting an edited zone.
            if (!TryRepairActive(true)) return;
            active.UserEdited = true;
            UpdateRepairDiagnostics(); Invalidate();
            Status("Зона " + (Zones.IndexOf(active) + 1) + ": заменено битых ячеек — " + count
                + ". Анкеровка пересчитана. Ctrl+Z — отменить. Для сохранения нажмите «Готово».");
        }

        bool TryRepair(bool acceptGrid)
        {
            EndStroke();
            Zone selected = active;
            foreach (Zone zone in Zones.Where(z => z.Repair).ToList())
            {
                active = zone;
                TryRepairActive(acceptGrid);
            }
            active = selected; ReadBounds(); UpdateRepairDiagnostics(); Status(); Invalidate();
            bool accepted = !Zones.Any(z => z.Repair);
            if (!accepted) Status("Требуют подтверждения зоны: " + string.Join(", ", Zones.Select((z, i) => new { z, i })
                .Where(p => p.z.Repair).Select(p => (p.i + 1).ToString())) + ". Щёлкните по нужной зоне и нажмите «Принять эту зону» либо отредактируйте её основные клетки.");
            return accepted;
        }
        bool TryRepairActive(bool acceptProposal)
        {
            EndStroke();
            if (!repairMode) return true;
            if (!acceptProposal && !active.UserEdited)
            {
                Status("Зона " + (Zones.IndexOf(active) + 1) + ": проверьте предложенную основную область и нажмите «Принять эту зону». Исходный контур показан оранжевым.");
                return false;
            }
            try
            {
                if (Cells.Count > 0) AnchoredBoundaries(Expand(Cells, AnchorEnabled ? AnchorLength : 0, vertical), vertical);
            }
            catch (InvalidOperationException ex) { Status(ex.Message); return false; }
            Remember(); repairMode = false; partialCells.Clear(); problemCells.Clear();
            active.OriginalContours.Clear(); closures.Clear(); prepared = true; first = last = null;
            UpdateRepairDiagnostics(); Status(); Invalidate(); return true;
        }
        D.Color TypeColor()
        {
            int index = types.FindIndex(t => t.Id.Equals(SelectedType.Id));
            return index == 0 ? D.Color.Yellow : index == 1 ? D.Color.Blue : index == 2 ? D.Color.Red : D.Color.Silver;
        }
        void UpdateType()
        {
            int index = types.FindIndex(t => t.Id.Equals(SelectedType.Id));
            typeSwatch.BackColor = TypeColor();
            typeName.Text = (index < 0 ? "Исходный тип\n" : string.Format("Тип {0}/{1}\n", index + 1, types.Count)) + SelectedType.Name;
            Invalidate();
        }
        void CycleType(int direction)
        {
            EndStroke();
            if (types.Count == 0) return;
            int index = types.FindIndex(t => t.Id.Equals(SelectedType.Id));
            int next = index < 0 ? (direction > 0 ? 0 : types.Count - 1)
                : (index + direction + types.Count) % types.Count;
            if (types[next].Id.Equals(SelectedType.Id) && ApplyPresetLineStyle) return;
            Remember(); SelectedType = types[next]; ApplyPresetLineStyle = true; UpdateType(); Status();
        }
        void Remember()
        {
            history.Add(new Snapshot
            {
                Zones = Zones.Select(z => z.Clone()).ToList(),
                ActiveIndex = Zones.IndexOf(active),
                Type = SelectedType,
                ApplyPresetLineStyle = ApplyPresetLineStyle,
                AnchorEnabled = AnchorEnabled,
                AnchorLength = AnchorLength
            });
            if (history.Count > 40) history.RemoveAt(0);
        }
        void Undo()
        {
            if (polygon.Count > 0)
            {
                polygon.RemoveAt(polygon.Count - 1);
                if (polygon.Count == 0) CancelPolygon();
                else { polygonHover = polygon[polygon.Count - 1]; Invalidate(); Status(); }
                return;
            }
            EndStroke(); panning = false; Capture = false; Cursor = F.Cursors.Cross;
            if (history.Count > 0)
            {
                Snapshot snapshot = history[history.Count - 1]; history.RemoveAt(history.Count - 1);
                Zones = snapshot.Zones; active = Zones[Math.Min(snapshot.ActiveIndex, Zones.Count - 1)];
                SelectedType = snapshot.Type; ApplyPresetLineStyle = snapshot.ApplyPresetLineStyle;
                AnchorEnabled = snapshot.AnchorEnabled; AnchorLength = snapshot.AnchorLength; SyncAnchorControls();
                first = last = null; ReadBounds(); UpdateRepairDiagnostics(); UpdateType(); Invalidate();
            }
            Status();
        }
        void SetMode(bool value)
        {
            if (erase == value && !polygonMode) { Status(); return; }
            CancelPolygon(); polygonMode = false;
            EndStroke();
            erase = value; first = last = null; Status();
        }
        void PrepareFill()
        {
            EndStroke();
            if (polygon.Count > 0) { CompletePolygon(); return; }
            if (Cells.Count == 0) return;
            Remember();
            // Close each continuous stroke independently; never connect separate strokes.
            foreach (UV[] pair in closures) Cells.UnionWith(Trace(pair[1], pair[0]));
            closures.Clear();
            Cells = Fill(Cells); prepared = true; first = last = null;
            active.UserEdited = true;
            UpdateRepairDiagnostics(); Invalidate(); Status();
        }
        void Finish()
        {
            if (polygon.Count > 0 && !CompletePolygon()) return;
            if (panning || drawing) { Status("Отпустите кнопку мыши."); return; }
            if (Zones.Any(z => z.Repair) && !TryRepair(false)) return;
            if (Zones.All(z => z.Cells.Count == 0)) { Status("Нарисуйте область."); return; }
            if (Cells.Count == 0) { active = Zones.First(z => z.Cells.Count > 0); ReadBounds(); }
            // Save exactly the painted core cells plus their anchorage.
            // Filling enclosed space is exclusively the explicit panel command.
            try { RectBoundaries(ZoneRects(Zones, ReferenceOrigin, right, up, vertical, AnchorEnabled ? AnchorLength : 0)); }
            catch (Exception ex) { Status(ex.Message + "\nИсправьте клетки или отмените шаг."); return; }
            Accepted = true; Close();
        }
        UV PointAt(F.MouseEventArgs e)
        {
            return new UV((u0 + e.X * (u1 - u0) / ClientSize.Width) / CellX(vertical),
                          (v1 - e.Y * (v1 - v0) / ClientSize.Height) / CellY(vertical));
        }
        void Stroke(F.MouseEventArgs e)
        {
            UV current = PointAt(e);
            if (first == null) first = current;
            List<P> segment = Trace(last ?? current, current).ToList();
            if (erase) Cells.ExceptWith(segment);
            else Cells.UnionWith(segment);
            active.UserEdited = true;
            if (repairMode) { partialCells.ExceptWith(segment); problemCells.ExceptWith(segment); }
            last = current; UpdateRepairDiagnostics(); Invalidate(); Status();
        }
        void EndStroke()
        {
            if (drawing && !erase && first != null && last != null)
                closures.Add(new[] { first, last });
            drawing = false; first = last = null;
            if (!panning) Capture = false;
        }
        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            base.OnMouseCaptureChanged(e);
            if (!Capture)
            {
                EndStroke(); panning = false; Cursor = F.Cursors.Cross;
            }
        }
        bool SelectZone(F.MouseEventArgs e)
        {
            XYZ world = origin + right.Multiply(u0 + e.X * (u1 - u0) / ClientSize.Width)
                               + up.Multiply(v1 - e.Y * (v1 - v0) / ClientSize.Height);
            if (Zones.Count == 1 && active.Cells.Count == 0) return true;
            Zone chosen = null; double best = double.PositiveInfinity;
            foreach (Zone zone in Zones.OrderBy(z => z == active ? 0 : 1))
            {
                XYZ d = world - zone.Origin;
                double x = d.DotProduct(right), y = d.DotProduct(up);
                P cell = new P((int)Math.Floor(x / CellX(vertical)), (int)Math.Floor(y / CellY(vertical)));
                if (zone.Cells.Contains(cell)) { chosen = zone; best = 0; break; }
                foreach (AxisRun r in Expand(zone.Cells, AnchorEnabled ? AnchorLength : 0, vertical))
                {
                    double left = vertical ? r.Row * TransverseStep : r.A / 304800.0;
                    double rightEdge = vertical ? (r.Row + 1) * TransverseStep : r.B / 304800.0;
                    double bottom = vertical ? r.A / 304800.0 : r.Row * TransverseStep;
                    double top = vertical ? r.B / 304800.0 : (r.Row + 1) * TransverseStep;
                    double dx = Math.Max(left - x, Math.Max(0, x - rightEdge));
                    double dy = Math.Max(bottom - y, Math.Max(0, y - top));
                    double distance = dx * dx / (CellX(vertical) * CellX(vertical)) + dy * dy / (CellY(vertical) * CellY(vertical));
                    if (distance < best) { best = distance; chosen = zone; }
                }
            }
            if (chosen == null || best > 0.36)
            {
                if (erase) return false;
                chosen = new Zone { Origin = ReferenceOrigin };
                Zones.Add(chosen);
            }
            if (chosen != active) { active = chosen; ReadBounds(); UpdateRepairDiagnostics(); Status(); }
            return true;
        }
        void Down(F.MouseEventArgs e)
        {
            if (e.Button == F.MouseButtons.Right) { if (polygon.Count > 0) CancelPolygon(); else Close(); return; }
            if (e.Button == F.MouseButtons.Middle)
            {
                FocusCanvas(); EndStroke(); panning = true; Capture = true; Cursor = F.Cursors.Hand;
                panStart = e.Location; panBounds = new[] { u0, u1, v0, v1 };
            }
            else if (e.Button == F.MouseButtons.Left && !panning)
            {
                FocusCanvas();
                if (polygonMode) { PolygonClick(e); return; }
                EndStroke(); Remember();
                if (!SelectZone(e)) { history.RemoveAt(history.Count - 1); return; }
                first = last = null;
                drawing = true; Capture = true; Stroke(e);
            }
        }
        void Up(F.MouseEventArgs e)
        {
            if (panning && e.Button == F.MouseButtons.Middle)
            { Pan(e); panning = false; Capture = false; Cursor = F.Cursors.Cross; }
            else if (drawing && e.Button == F.MouseButtons.Left)
            { Stroke(e); EndStroke(); }
        }
        void ReadBounds()
        {
            IList<XYZ> corners = window.GetZoomCorners();
            double[] us = corners.Select(p => (p - origin).DotProduct(right)).ToArray();
            double[] vs = corners.Select(p => (p - origin).DotProduct(up)).ToArray();
            u0 = us.Min(); u1 = us.Max(); v0 = vs.Min(); v1 = vs.Max();
        }
        void Pan(F.MouseEventArgs e)
        {
            double du = -(e.X - panStart.X) * (panBounds[1] - panBounds[0]) / ClientSize.Width;
            double dv = (e.Y - panStart.Y) * (panBounds[3] - panBounds[2]) / ClientSize.Height;
            SetBoundsInModel(panBounds[0] + du, panBounds[1] + du, panBounds[2] + dv, panBounds[3] + dv);
        }
        void SetBoundsInModel(double left, double rightEdge, double bottom, double top)
        {
            window.ZoomAndCenterRectangle(
                origin + right.Multiply(left) + up.Multiply(bottom),
                origin + right.Multiply(rightEdge) + up.Multiply(top));
            ReadBounds();
            if (polygonMode)
            {
                P cursor = PointToClient(F.Cursor.Position);
                polygonHover = ClientRectangle.Contains(cursor)
                    ? PolygonPoint(new F.MouseEventArgs(F.MouseButtons.None, 0, cursor.X, cursor.Y, 0)) : null;
            }
            ui.RefreshActiveView(); Invalidate(); Update();
        }
        bool HandleEditorKey(F.Keys keyData)
        {
            F.Keys code = keyData & F.Keys.KeyCode;
            F.Keys modifiers = keyData & F.Keys.Modifiers;
            bool noCtrlAlt = (modifiers & (F.Keys.Control | F.Keys.Alt)) == F.Keys.None;
            // B/E are physical key codes, handled before the numeric field can consume them.
            // Shift is allowed; Ctrl/Alt combinations keep their normal meaning.
            if (noCtrlAlt && (code == F.Keys.B || code == F.Keys.E || code == F.Keys.F))
            {
                Guard(() => { FocusCanvas(); if (code == F.Keys.F) SetPolygonMode(); else SetMode(code == F.Keys.E); });
                return true;
            }
            if (code == F.Keys.Escape && noCtrlAlt)
            {
                Guard(() => { if (polygon.Count > 0) CancelPolygon(); else Close(); }); return true;
            }
            if (anchorInput.ContainsFocus)
            {
                if (code == F.Keys.Enter && modifiers == F.Keys.None)
                {
                    Guard(FocusCanvas); return true;
                }
                // Preserve digits, caret arrows and the field's native Ctrl+Z.
                return false;
            }
            Action action = null;
            if (code == F.Keys.Enter && modifiers == F.Keys.None) action = polygon.Count > 0 ? (Action)(() => CompletePolygon()) : Finish;
            else if (code == F.Keys.Z && modifiers == F.Keys.Control) action = Undo;
            else if (code == F.Keys.Left && modifiers == F.Keys.None) action = () => CycleType(-1);
            else if (code == F.Keys.Right && modifiers == F.Keys.None) action = () => CycleType(1);
            if (action == null) return false;
            Guard(() => { action(); FocusCanvas(); }); return true;
        }
        protected override bool ProcessCmdKey(ref F.Message msg, F.Keys keyData)
        {
            return HandleEditorKey(keyData) || base.ProcessCmdKey(ref msg, keyData);
        }
        protected override void OnPaint(F.PaintEventArgs e)
        {
            base.OnPaint(e);
            double sx = ClientSize.Width / (u1 - u0), sy = ClientSize.Height / (v1 - v0);
            foreach (Zone zone in Zones)
            {
                double du = (zone.Origin - origin).DotProduct(right), dv = (zone.Origin - origin).DotProduct(up);
                if (AnchorEnabled && AnchorLength > 0)
                    using (D.SolidBrush shadow = new D.SolidBrush(BrightPreview
                        ? D.Color.FromArgb(205, 0, 210, 255)
                        : D.Color.FromArgb(110, 180, 180, 180)))
                    using (D.Pen outline = new D.Pen(BrightPreview
                        ? D.Color.FromArgb(0, 85, 170) : D.Color.FromArgb(150, TypeColor()), BrightPreview ? 2f : 1f))
                    {
                        outline.DashStyle = System.Drawing.Drawing2D.DashStyle.Dash;
                        foreach (AxisRun r in Expand(zone.Cells, AnchorLength, vertical))
                        {
                            double left = vertical ? r.Row * TransverseStep : r.A / 304800.0;
                            double rightEdge = vertical ? (r.Row + 1) * TransverseStep : r.B / 304800.0;
                            double bottom = vertical ? r.A / 304800.0 : r.Row * TransverseStep;
                            double top = vertical ? r.B / 304800.0 : (r.Row + 1) * TransverseStep;
                            float x = (float)((left + du - u0) * sx), y = (float)((v1 - top - dv) * sy);
                            float w = (float)((rightEdge - left) * sx), h = (float)((top - bottom) * sy);
                            e.Graphics.FillRectangle(shadow, x, y, w, h); e.Graphics.DrawRectangle(outline, x, y, w, h);
                        }
                    }
                using (D.SolidBrush brush = new D.SolidBrush(TypeColor()))
                using (D.Pen pen = new D.Pen(zone == active ? D.Color.Navy
                    : (BrightPreview ? D.Color.DarkSlateGray : D.Color.DimGray),
                    BrightPreview ? (zone == active ? 2f : 1.5f) : 1f))
                    foreach (P p in zone.Cells)
                    {
                        float x = (float)((p.X * CellX(vertical) + du - u0) * sx), y = (float)((v1 - (p.Y + 1) * CellY(vertical) - dv) * sy);
                        float w = (float)(CellX(vertical) * sx), h = (float)(CellY(vertical) * sy);
                        e.Graphics.FillRectangle(brush, x, y, w, h); e.Graphics.DrawRectangle(pen, x, y, w, h);
                    }
                if (zone.Repair && zone.OriginalContours.Count > 0)
                    using (D.Pen backing = new D.Pen(D.Color.White, 4))
                    using (D.Pen original = new D.Pen(D.Color.DarkOrange, 2))
                    {
                        original.DashStyle = System.Drawing.Drawing2D.DashStyle.DashDot;
                        foreach (List<XYZ> contour in zone.OriginalContours)
                        {
                            D.PointF[] points = contour.Concat(new[] { contour[0] }).Select(p => {
                                XYZ d = p - origin;
                                return new D.PointF((float)((d.DotProduct(right) - u0) * sx),
                                    (float)((v1 - d.DotProduct(up)) * sy));
                            }).ToArray();
                            if (points.Length >= 2) { e.Graphics.DrawLines(backing, points); e.Graphics.DrawLines(original, points); }
                        }
                    }
                if (zone.Repair)
                    using (D.Pen backing = new D.Pen(D.Color.White, 5))
                    using (D.Pen warning = new D.Pen(D.Color.DarkOrange, 2.5f))
                        foreach (P p in zone.Problems)
                        {
                            float x = (float)((p.X * CellX(vertical) + du - u0) * sx), y = (float)((v1 - (p.Y + 1) * CellY(vertical) - dv) * sy);
                            float w = (float)(CellX(vertical) * sx), h = (float)(CellY(vertical) * sy);
                            e.Graphics.DrawRectangle(backing, x, y, w, h); e.Graphics.DrawRectangle(warning, x, y, w, h);
                            e.Graphics.DrawLine(backing, x, y, x + w, y + h); e.Graphics.DrawLine(warning, x, y, x + w, y + h);
                            e.Graphics.DrawLine(backing, x + w, y, x, y + h); e.Graphics.DrawLine(warning, x + w, y, x, y + h);
                        }
                if (zone.Cells.Count > 0)
                {
                    float x = (float)((zone.Cells.Min(p => p.X) * CellX(vertical) + du - u0) * sx);
                    float y = (float)((v1 - (zone.Cells.Max(p => p.Y) + 1) * CellY(vertical) - dv) * sy);
                    e.Graphics.FillRectangle(D.Brushes.White, x, y, 62, 18);
                    e.Graphics.DrawString("Зона " + (Zones.IndexOf(zone) + 1) + (zone.Repair ? " ?" : " ✓"),
                        D.SystemFonts.MessageBoxFont, D.Brushes.Black, x + 2, y + 1);
                }
            }
            PaintPolygon(e.Graphics);
        }
        void PaintPolygon(D.Graphics graphics)
        {
            if (!polygonMode) return;
            Func<UV, D.PointF> screen = p => new D.PointF(
                (float)((p.U * CellX(vertical) - u0) * ClientSize.Width / (u1 - u0)),
                (float)((v1 - p.V * CellY(vertical)) * ClientSize.Height / (v1 - v0)));
            // PolygonPoint still snaps vertices to the cell lattice; no grid overlay.
            if (polygonHover != null)
            {
                D.PointF snap = screen(polygonHover);
                using (D.Pen marker = new D.Pen(D.Color.DarkGreen, 2))
                    graphics.DrawRectangle(marker, snap.X - 5, snap.Y - 5, 10, 10);
            }
            List<D.PointF> points = polygon.Select(screen).ToList();
            if (polygonHover != null && polygon.Count > 0) points.Add(screen(polygonHover));
            using (D.Pen pen = new D.Pen(D.Color.DarkGreen, 2))
            {
                if (points.Count > 1) graphics.DrawLines(pen, points.ToArray());
                pen.DashStyle = System.Drawing.Drawing2D.DashStyle.Dash;
                if (points.Count > 2) graphics.DrawLine(pen, points[points.Count - 1], points[0]);
                foreach (D.PointF p in polygon.Select(screen)) graphics.FillEllipse(D.Brushes.DarkGreen, p.X - 4, p.Y - 4, 8, 8);
            }
        }
        protected override void OnMouseWheel(F.MouseEventArgs e)
        {
            if (panning || e.Delta == 0) return;
            Guard(() =>
            {
                EndStroke();
                P cursor = PointToClient(F.Cursor.Position);
                if (!ClientRectangle.Contains(cursor)) return;
                double u = u0 + cursor.X * (u1 - u0) / ClientSize.Width;
                double v = v1 - cursor.Y * (v1 - v0) / ClientSize.Height;
                double factor = Math.Pow(1.2, -e.Delta / 120.0);
                double width = (u1 - u0) * factor, height = (v1 - v0) * factor;
                if (width < CellX(vertical) * 0.1 || height < CellY(vertical) * 0.1
                    || width > CellX(vertical) * 1000000 || height > CellY(vertical) * 1000000) return;
                SetBoundsInModel(u + (u0 - u) * factor, u + (u1 - u) * factor,
                                 v + (v0 - v) * factor, v + (v1 - v) * factor);
            });
        }
    }
}
}
