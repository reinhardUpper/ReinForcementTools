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
using FilledRegionBrush.Mosaic;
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
    internal sealed class BrushSettings
    {
        public double AnchorLengthMm = 600;
        public double SpacingMm = 250;
        public bool Vertical;
        public string DxfPath;
        public string ScalePath;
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
            try
            {
                if (System.IO.File.Exists(FilePath)) return Parse(System.IO.File.ReadAllText(FilePath));
            }
            catch (Exception ex) { Debug.WriteLine("GridBrush: настройки не прочитаны: " + ex.Message); }
            return new BrushSettings();
        }

        static BrushSettings Parse(string text)
        {
            var result = new BrushSettings();
            string[] parts = text.TrimEnd('\r', '\n').Split('|');
            bool hasScale = parts.Length == 6 && parts[0] == "3";
            bool hasPaths = hasScale || parts.Length == 5 && parts[0] == "2";
            if (!hasPaths && (parts.Length != 3 || parts[0] != "1")) return result;
            double value;
            if (ReadNumber(parts[1], 0, 100000, out value)) result.AnchorLengthMm = value;
            if (ReadNumber(parts[2], 1, 10000, out value)) result.SpacingMm = value;
            if (hasPaths) { result.Vertical = parts[3] == "1"; result.DxfPath = parts[4]; }
            if (hasScale && parts[5].Length != 0) result.ScalePath = parts[5];
            return result;
        }

        string Serialize()
        {
            return string.Join("|", "3", AnchorLengthMm.ToString("R", CultureInfo.InvariantCulture),
                SpacingMm.ToString("R", CultureInfo.InvariantCulture), Vertical ? "1" : "0", DxfPath ?? "", ScalePath ?? "");
        }

        public MosaicRebarScale LoadScale()
        {
            if (string.IsNullOrEmpty(ScalePath)) return null;
            try { return MosaicRebarScale.Load(ScalePath); }
            catch (Exception ex) when (ex is System.IO.IOException || ex is System.IO.InvalidDataException ||
                ex is UnauthorizedAccessException || ex is ArgumentException)
            {
                Debug.WriteLine("GridBrush SHK: " + ex.Message);
                return null;
            }
        }

        public void Save()
        {
            string temporary = null;
            try
            {
                string path = FilePath;
                System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path));
                temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                System.IO.File.WriteAllText(temporary, Serialize());
                if (System.IO.File.Exists(path)) System.IO.File.Replace(temporary, path, null);
                else System.IO.File.Move(temporary, path);
            }
            catch (Exception ex)
            {
                Debug.WriteLine("GridBrush: настройки не сохранены: " + ex.Message);
                TaskDialog.Show("Кисть 300", "Не удалось запомнить настройки кисти.\n" + ex.Message);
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
        public MosaicBrushStyle DxfStyle;
        public MosaicFillGrid.FillSelection DxfSelection;
        public string DxfSourcePath;
        public double? AnchorOverrideMm;
        public bool AnchorEdited;
        public List<AxisRun> PreviewRuns;
        public List<AxisRun> PreviewExtensions;
        public bool Simplified;
        public bool AutomaticDxf;
        public bool FromOriginal;
        public Zone Draft;
        public HashSet<P> Cells = new HashSet<P>();
        public HashSet<P> ExactCells;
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
                DxfStyle = DxfStyle,
                DxfSelection = DxfSelection,
                DxfSourcePath = DxfSourcePath,
                AnchorOverrideMm = AnchorOverrideMm,
                AnchorEdited = AnchorEdited,
                Simplified = Simplified,
                AutomaticDxf = AutomaticDxf,
                FromOriginal = FromOriginal,
                Cells = new HashSet<P>(Cells),
                ExactCells = ExactCells == null ? null : new HashSet<P>(ExactCells),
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

    static HashSet<P> SimplifiedCore(Zone zone, bool vertical)
    {
        double stepX = CellX(vertical), stepY = CellY(vertical);
        var source = zone.DxfSelection;
        // An untouched automatic contour can be simplified on the original DXF grid.
        bool useDxf = source != null && zone.Cells.SetEquals(MosaicFillGrid.ToBrushCells(source, stepX, stepY));
        var cells = OrthogonalContourSimplification.Simplify(useDxf ? source.Cells : zone.Cells);
        return useDxf ? MosaicFillGrid.ProjectSimplifiedCells(source, cells, stepX, stepY) : cells;
    }

    static void ToggleSimplification(Zone zone)
    {
        if (zone.Simplified && zone.ExactCells != null)
        {
            zone.Cells = zone.ExactCells;
            zone.ExactCells = null;
        }
        zone.Simplified = !zone.Simplified;
    }

    static bool EditCore(Zone zone, IReadOnlyList<P> stroke, bool erase, bool vertical)
    {
        var visible = zone.Simplified && zone.ExactCells == null ? SimplifiedCore(zone, vertical) : zone.Cells;
        var changed = stroke.Where(cell => visible.Contains(cell) == erase).ToList();
        if (changed.Count == 0) return false;

        // Keep the exact contour available and edit the visible contour without running simplification again.
        if (!ReferenceEquals(visible, zone.Cells))
        {
            zone.ExactCells = zone.Cells;
            zone.Cells = visible;
        }
        if (erase)
        {
            zone.Cells.ExceptWith(changed);
            zone.ExactCells?.ExceptWith(changed);
        }
        else
        {
            zone.Cells.UnionWith(changed);
            zone.ExactCells?.UnionWith(changed);
        }
        return true;
    }

    sealed class GridRect
    {
        public long L, R, B, T;
        public GridRect(long l, long r, long b, long t) { L = l; R = r; B = b; T = t; }
    }
    static long Tick(double feet) { return (long)Math.Round(feet * 304800.0); }
    static List<GridRect> ZoneRects(IEnumerable<Zone> zones, XYZ reference, XYZ right, XYZ up, bool vertical, double length, bool anchorEnabled)
    {
        List<GridRect> result = new List<GridRect>();
        foreach (Zone z in zones)
        {
            long x = Tick((z.Origin - reference).DotProduct(right)), y = Tick((z.Origin - reference).DotProduct(up));
            foreach (AxisRun r in Expand(z.Cells, anchorEnabled ? z.AnchorOverrideMm ?? length : 0, vertical))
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
    static List<List<UV>> RectBoundaries(List<GridRect> rects, double shortCurveTolerance)
    {
        if (rects.Count == 0) throw new InvalidOperationException("Нарисуйте область.");
        List<long> xs = rects.SelectMany(r => new[] { r.L, r.R }).Distinct().OrderBy(x => x).ToList();
        List<long> ys = rects.SelectMany(r => new[] { r.B, r.T }).Distinct().OrderBy(y => y).ToList();
        var cells = RectCells(rects, xs, ys);
        if (shortCurveTolerance > 0)
        {
            // Give corner-only contacts an area without changing the underlying brush cells.
            long radius = Math.Max(2000, (long)Math.Ceiling(shortCurveTolerance * 2 * 304800.0));
            int originalCount = rects.Count;
            foreach (var p in cells)
            {
                if (cells.Contains(new P(p.X, p.Y + 1))) continue;
                long y = ys[p.Y + 1];
                for (int dx = -1; dx <= 1; dx += 2)
                {
                    int x = p.X + dx;
                    if (!cells.Contains(new P(x, p.Y + 1)) || cells.Contains(new P(x, p.Y))) continue;
                    long corner = xs[dx < 0 ? p.X : x];
                    rects.Add(new GridRect(corner - radius, corner + radius, y - radius, y + radius));
                }
            }
            if (rects.Count != originalCount) return RectBoundaries(rects, 0);
        }
        return Boundaries(cells).Select(loop => loop.Select(p => new UV(xs[p.X] / 304800.0, ys[p.Y] / 304800.0)).ToList()).ToList();
    }

    static bool MatchesSavedZones(FilledRegion source, List<Zone> zones, XYZ right, XYZ up, bool vertical, double length, bool anchorEnabled)
    {
        var origin = zones[0].Origin;
        var actual = SourceRects(source.GetBoundaries(), origin, right, up);
        var expected = ZoneRects(zones, origin, right, up, vertical, length, anchorEnabled);
        if (SameRects(actual, expected)) return true;

        int count = expected.Count;
        RectBoundaries(expected, source.Document.Application.ShortCurveTolerance);
        return expected.Count != count && SameRects(actual, expected);
    }
    static bool SameRects(List<GridRect> a, List<GridRect> b)
    {
        if (a.Count == 0 || b.Count == 0) return a.Count == b.Count;
        List<long> xs = a.Concat(b).SelectMany(r => new[] { r.L, r.R }).Distinct().OrderBy(x => x).ToList();
        List<long> ys = a.Concat(b).SelectMany(r => new[] { r.B, r.T }).Distinct().OrderBy(y => y).ToList();
        return RectCells(a, xs, ys).SetEquals(RectCells(b, xs, ys));
    }

    static List<FilledRegion> PlanHatchings(View view)
    {
        var primary = view.GetPrimaryViewId();
        using (var collector = new FilteredElementCollector(view.Document))
            return collector.OfClass(typeof(FilledRegion)).Cast<FilledRegion>()
                .Where(region => region.OwnerViewId.Equals(view.Id) || region.OwnerViewId.Equals(primary)).ToList();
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

    static bool PickRebarScale(F.IWin32Window owner, MosaicRebarScale previous, out MosaicRebarScale scale)
    {
        scale = null;
        using (var dialog = new F.OpenFileDialog { Filter = "Шкала ЛИРА-САПР (*.shk)|*.shk",
            CheckFileExists = true, RestoreDirectory = true })
        {
            if (previous != null) dialog.FileName = previous.FilePath;
            if (dialog.ShowDialog(owner) != F.DialogResult.OK) return false;
            try { scale = MosaicRebarScale.Load(dialog.FileName); return true; }
            catch (Exception ex) when (ex is System.IO.IOException || ex is System.IO.InvalidDataException ||
                ex is UnauthorizedAccessException || ex is InvalidOperationException)
            { F.MessageBox.Show(owner, ex.Message, "Шкала ЛИРА", F.MessageBoxButtons.OK, F.MessageBoxIcon.Error); return false; }
        }
    }

    static bool ChooseDirection(out bool vertical, ref double spacingMm, bool lastVertical, ref string dxfPath,
        ref MosaicRebarScale scale, out string chosenFile, string unavailableLink)
    {
        bool chosenVertical = false;
        string path = dxfPath, explicitFile = null;
        MosaicRebarScale pickedScale = scale;
        decimal manualSpacing = (decimal)spacingMm;
        chosenFile = null;
        using (F.Form form = new F.Form
        {
            Text = "Настройки раскладки",
            ClientSize = new D.Size(470, 230),
            StartPosition = F.FormStartPosition.CenterScreen,
            FormBorderStyle = F.FormBorderStyle.FixedDialog,
            MaximizeBox = false,
            MinimizeBox = false,
            ShowInTaskbar = false
        })
        {
            var scaleLabel = new F.Label { Text = "Без дополнительной шкалы", AutoEllipsis = true,
                Bounds = new D.Rectangle(14, 20, 271, 22) };
            var chooseScale = new F.Button { Text = "Выбрать шкалу…", Bounds = new D.Rectangle(288, 14, 134, 30) };
            var clearScale = new F.Button { Text = "×", Bounds = new D.Rectangle(426, 14, 30, 30),
                AccessibleName = "Снять шкалу ЛИРА" };
            string dxfStatus = unavailableLink == null ? "не выбран" :
                "недоступен · " + System.IO.Path.GetFileName(unavailableLink);
            var dxfLabel = new F.Label { Text = "DXF · " + (path == null ? dxfStatus : System.IO.Path.GetFileName(path)),
                AutoEllipsis = true, Bounds = new D.Rectangle(14, 59, 298, 22) };
            var chooseDxf = new F.Button { Text = "Выбрать DXF…", Bounds = new D.Rectangle(319, 53, 137, 30) };
            chooseDxf.Click += (s, e) =>
            {
                string candidate = MosaicSource.PickDxfPath(path ?? unavailableLink, form);
                if (candidate == null) return;
                path = explicitFile = candidate;
                dxfLabel.Text = "DXF · " + System.IO.Path.GetFileName(path);
            };

            form.Controls.Add(new F.Label { Text = "Шаг фонового армирования", Bounds = new D.Rectangle(14, 104, 238, 28) });
            F.NumericUpDown spacing = new F.NumericUpDown
            {
                Minimum = 1,
                Maximum = 10000,
                DecimalPlaces = 1,
                Increment = 25,
                Value = manualSpacing,
                Bounds = new D.Rectangle(258, 100, 110, 28)
            };
            Action updateScale = () =>
            {
                scaleLabel.Text = pickedScale == null ? "Без дополнительной шкалы" : System.IO.Path.GetFileName(pickedScale.FilePath);
                clearScale.Enabled = pickedScale != null;
                spacing.Value = pickedScale == null ? manualSpacing : pickedScale.PitchMm;
                spacing.Enabled = pickedScale == null;
            };
            chooseScale.Click += (s, e) =>
            {
                MosaicRebarScale candidate;
                if (!PickRebarScale(form, pickedScale, out candidate)) return;
                if (pickedScale == null) manualSpacing = spacing.Value;
                pickedScale = candidate; updateScale();
            };
            clearScale.Click += (s, e) => { pickedScale = null; updateScale(); };
            updateScale();
            form.Controls.Add(spacing);
            form.Controls.Add(new F.Label { Text = "мм", Bounds = new D.Rectangle(376, 104, 40, 24) });
            form.Controls.Add(new F.Label { Text = "Направление анкеровки", Bounds = new D.Rectangle(14, 143, 422, 22) });
            F.Button horizontal = new F.Button { Text = "↔ По горизонтали", Bounds = new D.Rectangle(14, 169, 213, 43) };
            F.Button verticalButton = new F.Button { Text = "↕ По вертикали", Bounds = new D.Rectangle(243, 169, 213, 43) };
            form.AcceptButton = lastVertical ? verticalButton : horizontal;
            horizontal.Click += (s, e) => { chosenVertical = false; form.DialogResult = F.DialogResult.OK; };
            verticalButton.Click += (s, e) => { chosenVertical = true; form.DialogResult = F.DialogResult.OK; };
            form.Controls.AddRange(new F.Control[] { scaleLabel, chooseScale, clearScale, dxfLabel, chooseDxf, horizontal, verticalButton });
            form.ActiveControl = chooseScale;
            bool accepted = form.ShowDialog(new Owner()) == F.DialogResult.OK;
            vertical = chosenVertical;
            if (accepted)
            {
                spacingMm = (double)(pickedScale == null ? spacing.Value : manualSpacing);
                scale = pickedScale; dxfPath = path; chosenFile = explicitFile;
            }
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
            if ((data.Length == 8 && (data[0] == "1" || data[0] == "3" || data[0] == "4" || data[0] == "5")) || (data.Length == 7 && data[0] == "2"))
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
            if (data.Length == 8 && (data[0] == "3" || data[0] == "4" || data[0] == "5"))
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

    static List<AxisRun> AnchorageExtensions(List<AxisRun> anchored, List<AxisRun> core)
    {
        var result = new List<AxisRun>();
        int index = 0;
        foreach (var run in anchored)
        {
            while (index < core.Count && (core[index].Row < run.Row ||
                core[index].Row == run.Row && core[index].B <= run.A)) index++;
            long start = run.A;
            while (index < core.Count && core[index].Row == run.Row && core[index].A < run.B)
            {
                var inside = core[index++];
                if (inside.A > start) result.Add(new AxisRun(run.Row, start, inside.A));
                start = Math.Max(start, inside.B);
            }
            if (start < run.B) result.Add(new AxisRun(run.Row, start, run.B));
        }
        return result;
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
        string data = string.Join("|", new[] { "5", enabled ? "1" : "0", vertical ? "1" : "0",
            length.ToString("R", CultureInfo.InvariantCulture), BackgroundSpacingMm.ToString("R", CultureInfo.InvariantCulture), VectorText(right), VectorText(up),
            string.Join("#", zones.Where(z => z.Cells.Count > 0).Select(WriteZone)) });
        Entity entity = new Entity(schema); entity.Set<string>(schema.GetField("Data"), data); region.SetEntity(entity);
    }

    static string WriteCells(IEnumerable<P> cells)
    {
        return string.Join(";", cells.OrderBy(p => p.X).ThenBy(p => p.Y).Select(p =>
            p.X.ToString(CultureInfo.InvariantCulture) + "," + p.Y.ToString(CultureInfo.InvariantCulture)));
    }

    static HashSet<P> ReadCells(string text)
    {
        return new HashSet<P>(text.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Split(',')).Select(p => new P(int.Parse(p[0], CultureInfo.InvariantCulture), int.Parse(p[1], CultureInfo.InvariantCulture))));
    }

    static string WriteZone(Zone zone)
    {
        return VectorText(zone.Origin) + "~" + WriteCells(zone.Cells) + "~" +
            (zone.AnchorOverrideMm.HasValue ? zone.AnchorOverrideMm.Value.ToString("R", CultureInfo.InvariantCulture) : "");
    }

    static Zone ReadZone(string text, bool hasAnchorOverride)
    {
        // Version 4 also appended rounding settings and the old contour after the saved cells.
        string[] fields = text.Split(new[] { '~' }, 3);
        var zone = new Zone { Origin = ParseVector(fields[0]), Prepared = true, Cells = ReadCells(fields[1]) };
        if (hasAnchorOverride && fields.Length == 3 && fields[2].Length > 0)
        {
            double length = double.Parse(fields[2], CultureInfo.InvariantCulture);
            if (double.IsNaN(length) || length < 0 || length > 100000) throw new FormatException("Неверная анкеровка зоны.");
            zone.AnchorOverrideMm = length;
        }
        return zone;
    }

    static decimal ReadConcreteClass(UIDocument ui)
    {
        Document doc = ui.Document;
        var floors = new FilteredElementCollector(doc, ui.ActiveView.Id).OfClass(typeof(Floor)).Cast<Floor>()
            .Where(floor => floor.Category != null &&
                (floor.Category.Id.IntegerValue == (int)BuiltInCategory.OST_Floors ||
                 floor.Category.Id.IntegerValue == (int)BuiltInCategory.OST_StructuralFoundation)).ToList();
        if (floors.Count == 0)
            throw new InvalidOperationException("На активном виде не найдены плиты перекрытий или фундаментные плиты.");
        return ConcreteClassForFloors(doc, floors);
    }

    internal static decimal ConcreteClassForFloors(Document doc, IEnumerable<Floor> floors)
    {
        var materialIds = new HashSet<ElementId>();
        var checkedTypes = new HashSet<ElementId>();
        foreach (var floor in floors)
        {
            ElementId typeId = floor.GetTypeId();
            if (!checkedTypes.Add(typeId)) continue;
            var floorType = doc.GetElement(typeId) as FloorType;
            var structure = floorType == null ? null : floorType.GetCompoundStructure();
            var layers = structure == null ? new List<CompoundStructureLayer>() :
                structure.GetLayers().Where(layer => layer.Function == MaterialFunctionAssignment.Structure).ToList();
            if (layers.Count == 0)
                throw new InvalidOperationException("Не удалось определить класс бетона в типе «" +
                    (floorType == null ? floor.Name : floorType.Name) + "».");
            foreach (var layer in layers) materialIds.Add(layer.MaterialId);
        }
        var classes = new HashSet<decimal>();
        foreach (var id in materialIds)
        {
            var material = doc.GetElement(id) as Material;
            var concrete = RebarAnchorage.ConcreteClass(material == null ? null : material.Name);
            if (!concrete.HasValue)
                throw new InvalidOperationException("Не удалось определить класс бетона" +
                    (material == null ? "." : " в материале «" + material.Name + "»."));
            classes.Add(concrete.Value);
        }
        if (classes.Count != 1)
            throw new InvalidOperationException("На активном виде найдены плиты с разными классами бетона. " +
                "Для автозаполнения по одной мозаике нужен один класс бетона.");
        return classes.First();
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
                    bool hasSpacing = data.Length == 8 && (data[0] == "3" || data[0] == "4" || data[0] == "5");
                    bool v2 = data.Length == 7 && data[0] == "2";
                    int rightIndex = hasSpacing ? 5 : 4, upIndex = hasSpacing ? 6 : 5, zonesIndex = hasSpacing ? 7 : 6;
                    double savedSpacing = hasSpacing ? double.Parse(data[4], CultureInfo.InvariantCulture) : 300;
                    if ((hasSpacing || v2) && Math.Abs(savedSpacing - BackgroundSpacingMm) < 1e-6 && (data[2] == "1") == vertical
                        && ParseVector(data[rightIndex]).DistanceTo(right) < 1e-8 && ParseVector(data[upIndex]).DistanceTo(up) < 1e-8)
                    {
                        double savedLength = double.Parse(data[3], CultureInfo.InvariantCulture);
                        bool savedEnabled = data[1] == "1";
                        if (savedLength >= 0 && savedLength <= 100000 && !double.IsNaN(savedLength))
                        {
                            List<Zone> saved = data[zonesIndex].Split('#').Select(zone => ReadZone(zone, data[0] == "5")).ToList();
                            if (saved.Count > 0 && saved.All(z => z.Cells.Count > 0)
                                && MatchesSavedZones(source, saved, right, up, vertical, savedLength, savedEnabled))
                            {
                                enabled = savedEnabled; length = savedLength; return saved;
                            }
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
            string unavailableLink;
            var knownMosaic = MosaicSource.KnownOnView(ui, view, out unavailableLink);
            string dxfPath = knownMosaic?.FilePath;
            MosaicRebarScale initialScale = settings.LoadScale();
            string requestedDxf = null;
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
            double spacingMm;
            if (TrySavedDirection(original, out vertical))
                spacingMm = DefaultSpacing(original, settings.SpacingMm);
            else
            {
                if (!ChooseDirection(out vertical, ref settings.SpacingMm, settings.Vertical, ref dxfPath, ref initialScale, out requestedDxf, unavailableLink))
                    return Result.Cancelled;
                spacingMm = initialScale == null ? settings.SpacingMm : initialScale.PitchMm;
                settings.Vertical = vertical;
                settings.ScalePath = initialScale?.FilePath;
                settings.Save();
            }
            BackgroundSpacingMm = spacingMm;
            List<FilledRegionType> choices = new FilteredElementCollector(doc).OfClass(typeof(FilledRegionType))
                .Cast<FilledRegionType>().OrderBy(t => t.Id.IntegerValue).Take(3).ToList();
            FilledRegionType type = original == null
                ? choices.FirstOrDefault()
                : doc.GetElement(original.GetTypeId()) as FilledRegionType;
            if (type == null) throw new InvalidOperationException("Нет типов областей заливки.");
            UIView window = ui.GetOpenUIViews().FirstOrDefault(v => v.ViewId.Equals(view.Id));
            if (window == null) throw new InvalidOperationException("Не найдено окно вида.");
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
                int diameter = RebarAnchorage.TypeDiameter(type.Name);
                double? typeAnchor = diameter > 0 ? (double?)RebarAnchorage.ForDiameter(ReadConcreteClass(ui), diameter) : null;
                if (typeAnchor.HasValue) anchorLength = typeAnchor.Value;
                zones = LoadZones(original, view.RightDirection, view.UpDirection, vertical, ref anchorEnabled, ref anchorLength);
                foreach (var zone in zones)
                {
                    zone.FromOriginal = true;
                    if (!zone.AnchorOverrideMm.HasValue) zone.AnchorOverrideMm = typeAnchor;
                }
                origin = zones[0].Origin;
            }
            else
            {
                var corners = window.GetZoomCorners();
                origin = (corners[0] + corners[1]).Multiply(0.5);
                zones = new List<Zone> { new Zone { Origin = origin } };
            }
            List<BoundaryStyle> boundaryStyles = original == null ? new List<BoundaryStyle>() : ReadBoundaryStyles(original);
            MosaicIndex preview = null;
            if (dxfPath != null)
            {
                try { preview = MosaicIndex.LoadForFill(dxfPath); }
                catch (Exception ex) when (ex is System.IO.IOException || ex is System.IO.InvalidDataException ||
                    ex is UnauthorizedAccessException) { Debug.WriteLine("GridBrush DXF: " + ex.Message); }
            }
            var lineProbe = preview != null && string.Equals(dxfPath, knownMosaic?.FilePath, StringComparison.OrdinalIgnoreCase)
                ? new MosaicLineProbe(preview, knownMosaic.Import.GetTotalTransform()) : null;
            using (var visibility = new PlanHatchingPreview(ui, view))
            using (Editor editor = new Editor(ui, window, origin, view.RightDirection, view.UpDirection, zones, choices, type,
                vertical, anchorEnabled, anchorLength, dxfPath, preview, initialScale, requestedDxf, visibility, settings,
                original?.Id, lineProbe))
            {
                var revitWindow = new Owner(data.Application.MainWindowHandle);
                while (editor.ShowOnPlan(revitWindow) == F.DialogResult.Retry)
                {
                    visibility.Restore();
                    try
                    {
                        if (editor.Request == EditorRequest.BrushPoint)
                        {
                            editor.StartBrushAt(ui.Selection.PickPoint("Укажите опорную точку сетки " + GridSize(vertical)));
                        }
                        else
                        {
                            var choice = MosaicSource.Choose(ui, view, editor.ChoosingOtherMosaic,
                                editor.LastDxfPath ?? settings.DxfPath, editor.RequestedDxfPath);
                            if (choice != null)
                            {
                                var index = editor.ReadDxf(choice.FilePath);
                                var transform = choice.Import.GetTotalTransform();
                                if (editor.Request == EditorRequest.LineSource)
                                    editor.SetLineSource(new MosaicLineProbe(index, transform));
                                else
                                {
                                    var source = MosaicBrushSource.Load(doc, choice.FilePath, transform, origin,
                                        view.RightDirection, view.UpDirection, editor.Zones.Where(z => z.DxfStyle != null).Select(z => z.DxfStyle),
                                        editor.SelectedScale, index);
                                    editor.SetMosaicSource(source);
                                }
                                choice.Remember(view);
                                settings.DxfPath = editor.LastDxfPath;
                                settings.Save();
                            }
                        }
                    }
                    catch (Autodesk.Revit.Exceptions.OperationCanceledException) { }
                    catch (Exception ex) when (ex is System.IO.IOException || ex is System.IO.InvalidDataException ||
                        ex is UnauthorizedAccessException || ex is InvalidOperationException ||
                        ex is Autodesk.Revit.Exceptions.InvalidOperationException)
                    {
                        string title = editor.Request == EditorRequest.BrushPoint ? "Опорная точка кисти" :
                            editor.Request == EditorRequest.LineSource ? "Среднее по линии" : "Заполнение по DXF";
                        TaskDialog.Show(title, ex.Message);
                    }
                    editor.RefreshViewport();
                }
                visibility.Restore();
                if (editor.Failure != null) throw editor.Failure;
                if (!editor.Accepted) return Result.Cancelled;
                origin = editor.ReferenceOrigin;
                type = editor.SelectedType;
                int presetIndex = editor.ApplyPresetLineStyle ? choices.FindIndex(t => t.Id.Equals(type.Id)) : -1;
                var batches = editor.SavedBatches;
                var created = new List<ElementId>();
                using (Transaction t = new Transaction(doc, "Кисть 300: сохранить штриховки"))
                {
                    t.Start();
                    var savedTypes = new Dictionary<string, ElementId>(StringComparer.OrdinalIgnoreCase);
                    var savedLines = new Dictionary<string, ElementId>(StringComparer.OrdinalIgnoreCase);
                    foreach (var batch in batches)
                    {
                        var style = batch.Zones[0].DxfStyle;
                        FilledRegion result;
                        if (style == null)
                        {
                            ElementId line = presetIndex < 0 ? null : EnsurePresetLineStyles(doc)[presetIndex];
                            result = SaveManualRegion(doc, view, original, type, line, origin, batch, boundaryStyles);
                        }
                        else
                        {
                            ElementId typeId, lineId;
                            if (!savedTypes.TryGetValue(style.Name, out typeId))
                            {
                                typeId = style.EnsureType(doc, type).Id;
                                lineId = style.EnsureLineStyle(doc, PresetLinePattern);
                                savedTypes.Add(style.Name, typeId);
                                savedLines.Add(style.Name, lineId);
                            }
                            else lineId = savedLines[style.Name];
                            result = FilledRegion.Create(doc, typeId, view.Id, BuildLoops(batch.Contours, origin,
                                view.RightDirection, view.UpDirection, new List<BoundaryStyle>()));
                            result.SetLineStyleId(lineId);
                        }
                        bool pinned = result.Pinned;
                        if (pinned) result.Pinned = false;
                        SaveZones(result, batch.Zones, view.RightDirection, view.UpDirection,
                            vertical, editor.AnchorEnabled, editor.AnchorLength);
                        if (pinned) result.Pinned = true;
                        created.Add(result.Id);
                    }
                    if (original != null && !batches.Any(b => b.Zones[0].DxfStyle == null))
                    {
                        if (original.Pinned) original.Pinned = false;
                        doc.Delete(original.Id);
                    }
                    if (t.Commit() != TransactionStatus.Committed)
                        throw new InvalidOperationException("Транзакция не сохранена.");
                }
                ui.Selection.SetElementIds(created);
                settings.AnchorLengthMm = editor.AnchorLength;
                settings.Vertical = vertical;
                settings.DxfPath = editor.LastDxfPath ?? settings.DxfPath;
                settings.Save();
                if (created.Count == 0)
                {
                    TaskDialog.Show("Кисть 300", "Штриховка удалена.");
                    return Result.Succeeded;
                }
                TaskDialog.Show("Кисть 300", string.Format(
                    "Сохранено штриховок: {0}\nОсновных клеток: {1}\nОбщая площадь: {2:F2} м²\nТипы: {3}",
                    created.Count, batches.Sum(b => b.Zones.Sum(z => z.Cells.Count)), batches.Sum(b => Math.Abs(b.Contours.Sum(loop => loop.Select((p, i) =>
                        p.U * loop[(i + 1) % loop.Count].V - loop[(i + 1) % loop.Count].U * p.V).Sum()) * 0.5)) * 0.09290304,
                    string.Join(", ", batches.Select(b => b.Zones[0].DxfStyle == null ? type.Name : b.Zones[0].DxfStyle.Name).Distinct())));
            }
            return Result.Succeeded;
        }
        catch (Autodesk.Revit.Exceptions.OperationCanceledException) { return Result.Cancelled; }
        catch (Exception ex) { message = ex.Message; return Result.Failed; }
    }

    sealed class RegionBatch
    {
        public List<Zone> Zones;
        public List<GridRect> Rects;
        public List<List<UV>> Contours;
    }

    sealed class RegionRun
    {
        public int Batch;
        public long AcrossStart, AcrossEnd, Start, End;
    }

    static int Root(int[] parents, int index)
    {
        while (parents[index] != index)
        {
            parents[index] = parents[parents[index]];
            index = parents[index];
        }
        return index;
    }

    static long RowBucket(long offset)
    {
        long remainder;
        long row = Math.DivRem(offset, TransverseTicks, out remainder);
        return remainder < 0 ? row - 1 : row;
    }

    static List<List<RegionBatch>> IntersectingBatches(List<RegionBatch> batches, bool vertical)
    {
        var parents = Enumerable.Range(0, batches.Count).ToArray();
        var rows = new Dictionary<long, List<RegionRun>>();
        for (int i = 0; i < batches.Count; i++)
            foreach (var rect in batches[i].Rects)
            {
                var run = new RegionRun { Batch = i,
                    AcrossStart = vertical ? rect.L : rect.B, AcrossEnd = vertical ? rect.R : rect.T,
                    Start = vertical ? rect.B : rect.L, End = vertical ? rect.T : rect.R };
                for (long row = RowBucket(run.AcrossStart), last = RowBucket(run.AcrossEnd - 1); row <= last; row++)
                {
                    List<RegionRun> runs;
                    if (!rows.TryGetValue(row, out runs)) rows.Add(row, runs = new List<RegionRun>());
                    runs.Add(run);
                }
            }
        foreach (var row in rows.Values)
        {
            var active = new List<RegionRun>();
            foreach (var run in row.OrderBy(r => r.Start))
            {
                active.RemoveAll(r => r.End <= run.Start);
                foreach (var other in active)
                {
                    if (run.Batch == other.Batch || run.AcrossStart >= other.AcrossEnd || other.AcrossStart >= run.AcrossEnd) continue;
                    int a = Root(parents, run.Batch), b = Root(parents, other.Batch);
                    if (a != b) parents[b] = a;
                }
                active.Add(run);
            }
        }
        return batches.Select((batch, index) => new { batch, index }).GroupBy(item => Root(parents, item.index))
            .Select(group => group.Select(item => item.batch).ToList()).ToList();
    }

    static IEnumerable<RegionBatch> DxfBatches(IEnumerable<Zone> zones, XYZ origin, XYZ right, XYZ up,
        bool vertical, double length, bool anchorEnabled)
    {
        foreach (var layer in zones.GroupBy(z => new { z.DxfStyle.Key, z.DxfStyle.Number }))
        {
            var batches = layer.Select(z => new RegionBatch { Zones = new List<Zone> { z },
                Rects = ZoneRects(new[] { z }, origin, right, up, vertical, length, anchorEnabled) }).ToList();
            while (batches.Count > 1)
            {
                var groups = IntersectingBatches(batches, vertical);
                if (groups.Count == batches.Count) break;
                var merged = new List<RegionBatch>(groups.Count);
                foreach (var group in groups)
                {
                    if (group.Count == 1) { merged.Add(group[0]); continue; }
                    var members = group.SelectMany(batch => batch.Zones).ToList();
                    var dominant = members.OrderByDescending(z => z.DxfStyle.Diameter).First().DxfStyle;
                    double longest = members.Where(z => z.DxfStyle.Diameter == dominant.Diameter)
                        .Max(z => z.AnchorOverrideMm ?? length);
                    for (int i = 0; i < members.Count; i++)
                    {
                        var zone = members[i];
                        if (zone.DxfStyle.Diameter == dominant.Diameter) continue;
                        var promoted = zone.Clone();
                        promoted.Draft = zone.Draft ?? zone;
                        promoted.DxfStyle = dominant;
                        promoted.AnchorOverrideMm = Math.Max(zone.AnchorOverrideMm ?? length, longest);
                        members[i] = promoted;
                    }
                    merged.Add(new RegionBatch { Zones = members,
                        Rects = ZoneRects(members, origin, right, up, vertical, length, anchorEnabled) });
                }
                batches = merged;
            }
            foreach (var batch in batches) yield return batch;
        }
    }

    static List<RegionBatch> PrepareBatches(IEnumerable<Zone> zones, XYZ origin, XYZ right, XYZ up, bool vertical,
        double length, double shortCurveTolerance, bool anchorEnabled)
    {
        var nonempty = zones.Where(z => z.Cells.Count > 0).ToList();
        var batches = DxfBatches(nonempty.Where(z => z.DxfStyle != null), origin, right, up, vertical, length, anchorEnabled).ToList();
        var manual = nonempty.Where(z => z.DxfStyle == null).ToList();
        if (manual.Count > 0)
            batches.Insert(0, new RegionBatch { Zones = manual, Rects = ZoneRects(manual, origin, right, up, vertical, length, anchorEnabled) });
        foreach (var batch in batches)
        {
            batch.Contours = RectBoundaries(batch.Rects, shortCurveTolerance);
            foreach (var contour in batch.Contours)
                for (int i = 0; i < contour.Count; i++)
                {
                    var a = contour[i]; var b = contour[(i + 1) % contour.Count];
                    if (Math.Abs(a.U - b.U) + Math.Abs(a.V - b.V) < Math.Max(shortCurveTolerance, 1.0 / 304.8))
                        throw new InvalidOperationException("В контуре есть сторона короче допустимого размера Revit.");
                }
        }
        return batches;
    }

    static List<CurveLoop> BuildLoops(List<List<UV>> contours, XYZ origin, XYZ right, XYZ up, List<BoundaryStyle> styles)
    {
        var loops = new List<CurveLoop>();
        foreach (var polygon in contours)
        {
            var loop = new CurveLoop();
            var points = polygon.Select(p => origin + right.Multiply(p.U) + up.Multiply(p.V)).ToList();
            for (int i = 0; i < points.Count; i++)
                foreach (Line line in SplitBoundary(points[i], points[(i + 1) % points.Count], styles)) loop.Append(line);
            loops.Add(loop);
        }
        return loops;
    }

    static FilledRegion SaveManualRegion(Document doc, ViewPlan view, FilledRegion original, FilledRegionType type, ElementId line,
        XYZ origin, RegionBatch batch, List<BoundaryStyle> boundaryStyles)
    {
        if (original != null && SameRects(SourceRects(original.GetBoundaries(), origin, view.RightDirection, view.UpDirection), batch.Rects))
        {
            bool pinned = original.Pinned;
            if (pinned) original.Pinned = false;
            if (!original.GetTypeId().Equals(type.Id)) original.ChangeTypeId(type.Id);
            if (line != null) original.SetLineStyleId(line);
            original.Pinned = pinned;
            return original;
        }

        var replacement = FilledRegion.Create(doc, type.Id, view.Id, BuildLoops(batch.Contours, origin,
            view.RightDirection, view.UpDirection, line == null ? boundaryStyles : new List<BoundaryStyle>()));
        if (original != null)
        {
            CopyParameters(original, replacement);
            replacement.ChangeTypeId(type.Id);
            if (line == null) RestoreBoundaryStyles(replacement, boundaryStyles);
            view.SetElementOverrides(replacement.Id, view.GetElementOverrides(original.Id));
            bool pinned = original.Pinned;
            if (pinned) original.Pinned = false;
            doc.Delete(original.Id);
            replacement.Pinned = pinned;
        }
        if (line != null) replacement.SetLineStyleId(line);
        return replacement;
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
        public IntPtr Handle { get; }
        public Owner() : this(Process.GetCurrentProcess().MainWindowHandle) { }
        public Owner(IntPtr handle) { Handle = handle; }
    }

    private sealed class PlanHatchingPreview : IDisposable
    {
        readonly UIDocument ui;
        readonly View view;
        HashSet<ElementId> hiddenIds = new HashSet<ElementId>();
        TransactionGroup hidden;

        public PlanHatchingPreview(UIDocument ui, View view)
        { this.ui = ui; this.view = view; }

        public void SetHidden(bool all, Func<FilledRegion, bool> filterOut)
        {
            var ids = new HashSet<ElementId>();
            if (all || filterOut != null)
                ids.UnionWith(PlanHatchings(view).Where(region => (all || filterOut(region)) && region.CanBeHidden(view) &&
                    (hiddenIds.Contains(region.Id) || !region.IsHidden(view))).Select(region => region.Id));
            if (ids.SetEquals(hiddenIds)) return;
            if (ids.Count == 0) { Restore(); return; }

            var group = hidden ?? new TransactionGroup(view.Document, "Предпросмотр штриховок");
            try
            {
                if (hidden == null && group.Start() != TransactionStatus.Started)
                    throw new InvalidOperationException("Не удалось начать временное скрытие штриховок.");
                using (var change = new Transaction(view.Document, "Обновить видимость штриховок"))
                {
                    if (change.Start() != TransactionStatus.Started)
                        throw new InvalidOperationException("Не удалось изменить видимость штриховок на плане.");
                    var show = hiddenIds.Except(ids).ToList();
                    var hide = ids.Except(hiddenIds).ToList();
                    if (show.Count > 0) view.UnhideElements(show);
                    if (hide.Count > 0) view.HideElements(hide);
                    if (change.Commit() != TransactionStatus.Committed)
                        throw new InvalidOperationException("Не удалось изменить видимость штриховок на плане.");
                }
            }
            catch { if (hidden == null) group.Dispose(); throw; }
            hidden = group;
            hiddenIds = ids;
            ui.RefreshActiveView();
        }

        public void Restore()
        {
            if (hidden == null) return;
            if (hidden.RollBack() != TransactionStatus.RolledBack)
                throw new InvalidOperationException("Не удалось восстановить видимость штриховок.");
            hidden.Dispose();
            hidden = null;
            hiddenIds.Clear();
            ui.RefreshActiveView();
        }

        public void Dispose() { Restore(); }
    }

    private sealed class Snapshot
    {
        public HashSet<P> AboveScale;
        public List<Zone> Zones;
        public int ActiveIndex;
        public FilledRegionType Type;
        public bool ApplyPresetLineStyle, AnchorEnabled;
        public double AnchorLength, SpacingMm;
        public XYZ MosaicGridOrigin;
    }

    enum EditorRequest { Mosaic, BrushPoint, LineSource }

    private sealed class Editor : F.Form
    {
        const int LegendLeft = 39, LegendWidth = 253, LegendRowHeight = 24;
        public List<Zone> Zones { get; private set; }
        public List<RegionBatch> SavedBatches { get; private set; }
        readonly bool editingOriginal;
        readonly BrushSettings settings;
        Zone active;
        public HashSet<P> Cells { get { return active.Cells; } set { active.Cells = value; } }
        public XYZ ReferenceOrigin { get; }
        XYZ manualGridOrigin, mosaicGridOrigin;
        XYZ BrushGridOrigin { get { return mosaicGridOrigin ?? manualGridOrigin; } }
        public EditorRequest Request { get; private set; }
        public bool Accepted;
        public Exception Failure;
        public FilledRegionType SelectedType { get; private set; }
        public bool ApplyPresetLineStyle { get; private set; }
        public bool AnchorEnabled { get; private set; }
        public double AnchorLength { get; private set; }
        public string LastDxfPath { get; private set; }
        public string RequestedDxfPath { get; private set; }
        public bool ChoosingOtherMosaic { get; private set; }
        public MosaicRebarScale SelectedScale { get; private set; }
        MosaicBrushSource mosaicSource;
        MosaicIndex dxfPreview;
        MosaicRebarLayout rebarLayout;
        MosaicLineProbe lineProbe;
        readonly MosaicLineMeasurement measurement = new MosaicLineMeasurement();
        MosaicLineOverlay lineOverlay;
        bool lineMode;
        HashSet<P> aboveScale = new HashSet<P>();
        readonly F.Label anchorZone = new F.Label();
        readonly F.Button scaleButton = new F.Button();
        readonly F.Button clearScaleButton = new F.Button();
        readonly F.Label scaleStepLabel = new F.Label();
        readonly F.Label gridSizeLabel = new F.Label();
        readonly F.Panel legendPanel = new F.Panel();
        LegendRange[] dxfLegend = new LegendRange[0], liraLegend = new LegendRange[0];
        LegendSelection legendSelection, selectionBeforeDrag;
        bool legendDragShk, legendCrossedBand;
        int legendAnchor = -1;
        Dictionary<string, MosaicBrushStyle> legendStyles = new Dictionary<string, MosaicBrushStyle>(StringComparer.OrdinalIgnoreCase);
        string lastLegendTip;
        bool dxfMode, fillMosaicOnLoad, selectOnly = true;
        Zone hoveredZone;
        P hoverPoint;
        P? layerCyclePoint;
        F.Panel sidebar;
        readonly F.Label dxfPathLabel = new F.Label();
        readonly F.ToolTip dxfPathTip = new F.ToolTip();
        readonly F.Button dxfModeButton = new F.Button();
        readonly F.Button selectModeButton = new F.Button();
        readonly F.Button lineModeButton = new F.Button();
        readonly F.Button simplifyZone = new F.Button();
        readonly F.Button deleteZone = new F.Button();
        readonly F.Label brushLayerLabel = new F.Label();
        readonly F.ComboBox brushLayers = new F.ComboBox();
        MosaicBrushStyle BrushLayer { get { return brushLayers.SelectedItem as MosaicBrushStyle; } }
        bool BrushMode { get { return !selectOnly && !erase && !polygonMode && !dxfMode; } }
        List<Zone> outputPreview;
        InvalidOperationException outputPreviewError;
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
        readonly F.Button toggleHatchingButton = new F.Button();
        readonly PlanHatchingPreview visibility;
        readonly ElementId originalRegionId;
        bool hatchingVisible = true;
        bool planSuspended;

        void ToggleHatchingPreview()
        {
            if (!TryPreviewVisibility(hatchingVisible, legendSelection)) return;
            hatchingVisible = !hatchingVisible;
            UpdateHatchingPreview();
        }
        void UpdateHatchingPreview()
        {
            toggleHatchingButton.Text = hatchingVisible ? "Скрыть" : "Показать";
            dxfPathTip.SetToolTip(toggleHatchingButton, hatchingVisible ? "Скрыть штриховку [V]" : "Показать штриховку [V]");
            if (!hatchingVisible) ShowHover(null, P.Empty);
            Opacity = planSuspended ? 0 : hatchingVisible ? 0.65 : 0.34;
            Invalidate();
        }
        readonly List<FilledRegionType> types;
        D.Color selectedTypeColor = D.Color.Silver;
        readonly F.Panel typeSwatch = new F.Panel();
        readonly F.Label typeName = new F.Label();
        readonly UIDocument ui;
        readonly UIView window;
        XYZ origin { get { return active.Origin; } set { active.Origin = value; } }
        readonly XYZ right, up;
        readonly F.TextBox status = new F.TextBox();
        readonly F.TabControl tools = new F.TabControl();
        readonly F.TabPage zonesPage = new F.TabPage("Зоны");
        readonly F.TabPage cellsPage = new F.TabPage("Ячейки");
        readonly List<Snapshot> history = new List<Snapshot>();
        List<UV[]> closures { get { return active.Closures; } set { active.Closures = value; } }
        double u0, u1, v0, v1;
        double[] panBounds;
        P panStart;
        UV first, last;
        F.MouseEventArgs pendingStroke;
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
                return editor.HandleEditorKey(keyData, IsRepeatedKey(message));
            }
        }

        public F.DialogResult ShowOnPlan(Owner owner)
        {
            using (var monitor = new PlanWindowMonitor(owner.Handle, window, SyncPlanWindow,
                ex => { Failure = ex; Close(); }))
                return ShowDialog(owner);
        }

        void SyncPlanWindow(bool show, D.Rectangle bounds)
        {
            if (!Visible || Disposing) return;
            planSuspended = !show;
            if (planSuspended)
            {
                lineOverlay?.Hide();
                Capture = false;
                Opacity = 0;
                return;
            }
            if (Bounds != bounds) Bounds = bounds;
            ReadBounds();
            UpdateHatchingPreview();
            if (lineMode && ContainsFocus) DrawMeasurement(PointToClient(F.Cursor.Position));
        }

        protected override void OnActivated(EventArgs e)
        {
            base.OnActivated(e);
            if (keyFilter == null)
            {
                keyFilter = new EditorKeyFilter(this); F.Application.AddMessageFilter(keyFilter);
            }
            if (lineMode) DrawMeasurement(PointToClient(F.Cursor.Position));
        }
        protected override void OnDeactivate(EventArgs e)
        {
            lineOverlay?.Hide();
            base.OnDeactivate(e);
        }
        void RemoveKeyFilter()
        {
            if (keyFilter == null) return;
            F.Application.RemoveMessageFilter(keyFilter); keyFilter = null;
        }
        protected override void OnFormClosed(F.FormClosedEventArgs e)
        {
            lineOverlay?.Hide(); RemoveKeyFilter(); base.OnFormClosed(e);
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                RemoveKeyFilter();
                lineOverlay?.Dispose(); lineOverlay = null;
                lineModeButton.Image?.Dispose();
                lineModeButton.Image = null;
                cellOverlay?.Dispose();
                dxfPathTip.Dispose();
            }
            base.Dispose(disposing);
        }
        void FocusCanvas()
        {
            if (IsDisposed || Disposing || !Visible) return;
            if (anchorInput.ContainsFocus)
            {
                double value = (double)anchorInput.Value;
                if (Math.Abs(value - (active.AnchorOverrideMm ?? AnchorLength)) > 1e-9) ChangeAnchor();
            }
            ActiveControl = null; Focus();
        }

        public Editor(UIDocument ui, UIView window, XYZ reference, XYZ right, XYZ up, List<Zone> initialZones,
                      List<FilledRegionType> types, FilledRegionType selectedType,
                      bool vertical, bool anchorEnabled, double anchorLength, string lastDxfPath, MosaicIndex preview,
                      MosaicRebarScale scale, string requestedDxf, PlanHatchingPreview visibility, BrushSettings settings,
                      ElementId originalRegionId, MosaicLineProbe lineProbe)
        {
            Zones = initialZones.Select(z => z.Clone()).ToList(); active = Zones[0]; ReferenceOrigin = reference;
            editingOriginal = Zones.Any(z => z.FromOriginal);
            if (editingOriginal) manualGridOrigin = reference;
            this.ui = ui; this.window = window; this.right = right; this.up = up;
            this.visibility = visibility; this.settings = settings;
            this.originalRegionId = originalRegionId;
            this.lineProbe = lineProbe;
            this.types = types; SelectedType = selectedType;
            this.vertical = vertical; AnchorEnabled = anchorEnabled; AnchorLength = anchorLength;
            LastDxfPath = lastDxfPath; dxfPreview = preview; SelectedScale = scale; RequestedDxfPath = requestedDxf;
            ApplyPresetLineStyle = !editingOriginal;
            var r = window.GetWindowRectangle();
            if (r.Right <= r.Left || r.Bottom <= r.Top) throw new InvalidOperationException("Окно вида имеет нулевой размер.");
            FormBorderStyle = F.FormBorderStyle.None; StartPosition = F.FormStartPosition.Manual;
            AutoScaleMode = F.AutoScaleMode.None;
            Bounds = new D.Rectangle(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);
            ShowInTaskbar = false; KeyPreview = true;
            BackColor = D.Color.White; Cursor = F.Cursors.Default;
            DoubleBuffered = true; ReadBounds();
            BuildSidebar();
            UpdateBrushLayers();
            UpdateRepairDiagnostics(); Status(); UpdateType();
            MouseDown += (s, e) => Guard(() => Down(e));
            MouseMove += (s, e) => Guard(() =>
            {
                if (polygonMode) { polygonHover = PolygonPoint(e); Invalidate(); }
                if (panning)
                {
                    if ((F.Control.MouseButtons & F.MouseButtons.Middle) != 0) Pan(e);
                    else { panning = false; Capture = false; UpdateCanvasCursor(); }
                }
                else if (pendingStroke != null)
                {
                    if ((F.Control.MouseButtons & F.MouseButtons.Left) == 0) EndStroke();
                    else if (Math.Abs(e.X - pendingStroke.X) >= 3 || Math.Abs(e.Y - pendingStroke.Y) >= 3)
                    {
                        var start = pendingStroke;
                        pendingStroke = null;
                        Remember(); drawing = true; Stroke(start); Stroke(e);
                    }
                }
                else if (drawing)
                {
                    if ((F.Control.MouseButtons & F.MouseButtons.Left) != 0) Stroke(e);
                    else EndStroke();
                }
                else if (lineMode)
                {
                    if (measurement.Pending) DrawMeasurement(e.Location);
                }
                else if (!polygonMode) UpdateHover(e.Location);
            });
            MouseUp += (s, e) => Guard(() => Up(e));
            MouseLeave += (s, e) => Guard(() =>
            {
                if (lineMode && measurement.Pending) DrawMeasurement(null);
                else ShowHover(null, P.Empty);
            });
        }

        F.Button AddButton(F.Control parent, string text, int y, Action action, F.Button button = null, int x = 8, int width = 272)
        {
            button = button ?? new F.Button();
            button.Text = text;
            button.Bounds = new D.Rectangle(x, y, width, 30);
            button.Click += (s, e) => Guard(() => { action(); FocusCanvas(); });
            parent.Controls.Add(button);
            return button;
        }

        static void AddSeparator(F.Control parent, int y)
        {
            parent.Controls.Add(new F.Label { Bounds = new D.Rectangle(8, y, 272, 1), BackColor = D.SystemColors.ControlDark });
        }

        void BuildSidebar()
        {
            sidebar = new F.Panel
            {
                Bounds = new D.Rectangle(12, 12, 310, Math.Max(0, Math.Min(675, ClientSize.Height - 24))),
                BackColor = D.Color.WhiteSmoke,
                Cursor = F.Cursors.Default
            };
            var header = new F.Panel { Dock = F.DockStyle.Top, Height = 206 };
            var footer = new F.Panel { Dock = F.DockStyle.Bottom, Height = 39 };
            var general = new F.TabPage("Общее");
            foreach (var page in new[] { zonesPage, cellsPage, general })
            {
                page.AutoScroll = true;
                tools.TabPages.Add(page);
            }
            tools.Dock = F.DockStyle.Fill;
            status.Dock = F.DockStyle.Bottom;
            status.Height = Math.Min(82, Math.Max(32, sidebar.Height - 389));
            status.ReadOnly = true;
            status.Multiline = true;
            status.ScrollBars = F.ScrollBars.Vertical;
            status.BackColor = D.Color.WhiteSmoke;
            status.TabStop = false;
            sidebar.Controls.AddRange(new F.Control[] { tools, status, footer, header });
            Controls.Add(sidebar);
            sidebar.MouseEnter += (s, e) => ShowHover(null, P.Empty);

            var anchorage = new F.Panel { Bounds = new D.Rectangle(8, 4, 294, 60), BackColor = D.Color.FromArgb(226, 240, 250) };
            anchorZone.Bounds = new D.Rectangle(8, 3, 278, 20);
            anchorZone.AutoEllipsis = true;
            anchorCheck.Text = "Анкеровка";
            anchorCheck.Font = new D.Font(anchorCheck.Font, D.FontStyle.Bold);
            anchorCheck.Bounds = new D.Rectangle(8, 25, 111, 29);
            anchorInput.Bounds = new D.Rectangle(121, 28, 91, 26);
            anchorInput.Minimum = 0; anchorInput.Maximum = 100000; anchorInput.DecimalPlaces = 1; anchorInput.Increment = 50;
            anchorage.Controls.AddRange(new F.Control[] { anchorZone, anchorCheck, anchorInput,
                new F.Label { Text = "мм / сторона", Bounds = new D.Rectangle(217, 31, 73, 23) } });
            header.Controls.Add(anchorage);
            AddButton(header, "Выбрать шкалу…", 67, ChooseScale, scaleButton, width: 260);
            AddButton(header, "×", 67, ClearScale, clearScaleButton, x: 271, width: 31);
            dxfPathTip.SetToolTip(clearScaleButton, "Снять шкалу ЛИРА");
            scaleStepLabel.Bounds = new D.Rectangle(10, 100, 291, 17);
            scaleStepLabel.AutoEllipsis = true;
            legendPanel.Bounds = new D.Rectangle(8, 117, 294, 48);
            legendPanel.Paint += (s, e) => DrawLegends(e.Graphics);
            legendPanel.MouseDown += (s, e) => Guard(() => BeginLegendSelection(e));
            legendPanel.MouseMove += (s, e) => Guard(() => MoveLegendSelection(e));
            legendPanel.MouseUp += (s, e) => Guard(() => EndLegendSelection(e));
            legendPanel.MouseLeave += (s, e) => { lastLegendTip = null; dxfPathTip.SetToolTip(legendPanel, ""); };
            header.Controls.AddRange(new F.Control[] { scaleStepLabel, legendPanel });
            AddButton(header, "Заармировать", 169, () => StartDxfMode(false, true), width: 122);
            AddButton(header, "Выбрать [S]", 169, SetSelectMode, selectModeButton, x: 135, width: 89);
            AddButton(header, "", 169, ToggleHatchingPreview, toggleHatchingButton, x: 229, width: 73);
            dxfPathTip.SetToolTip(selectModeButton, "Щелчок выбирает зону. Tab переключает вложенные слои под указателем.");
            var undo = AddButton(footer, "Отменить шаг", 4, Undo, width: 97);
            dxfPathTip.SetToolTip(undo, "Ctrl+Z");
            AddButton(footer, "Готово [Enter]", 4, Finish, x: 109, width: 94);
            var cancel = AddButton(footer, "Отмена", 4, CancelEditing, x: 207, width: 95);
            dxfPathTip.SetToolTip(cancel, "Esc — подтверждение выхода. Повторный Esc — отмена.");
            UpdateHatchingPreview();

            drawModeButton = AddButton(cellsPage, "Кисть [B]", 8, () => SetMode(false));
            eraseModeButton = AddButton(cellsPage, "Ластик [E]", 43, () => SetMode(true));
            polygonModeButton = AddButton(cellsPage, "Многоугольник [F]", 78, SetPolygonMode);
            brushLayerLabel.Text = "Слой кисти";
            brushLayerLabel.Bounds = new D.Rectangle(10, 118, 270, 18);
            brushLayers.Bounds = new D.Rectangle(8, 138, 272, 26);
            brushLayers.DropDownStyle = F.ComboBoxStyle.DropDownList;
            brushLayers.DrawMode = F.DrawMode.OwnerDrawFixed;
            brushLayers.ItemHeight = 19;
            brushLayers.DrawItem += DrawBrushLayer;
            brushLayers.SelectionChangeCommitted += (s, e) => Guard(() => { Status(null, false); FocusCanvas(); });
            cellsPage.Controls.AddRange(new F.Control[] { brushLayerLabel, brushLayers });

            AddButton(zonesPage, "Создать зону по DXF [D]", 8, () => StartDxfMode(false), dxfModeButton);
            AddButton(zonesPage, "Замкнуть и заполнить", 43, PrepareFill);
            AddButton(zonesPage, "Удалить зону [Del]", 78, DeleteActiveZone, deleteZone);
            dxfPathTip.SetToolTip(deleteZone, "Del удаляет выбранную зону. Ctrl+Z возвращает её.");
            AddButton(zonesPage, "Среднее по линии [M]", 113, StartLineMode, lineModeButton);
            using (var image = new D.Bitmap(typeof(BrushApplication), "Resources.Average16.png"))
                lineModeButton.Image = new D.Bitmap(image);
            lineModeButton.ImageAlign = D.ContentAlignment.MiddleLeft;
            AddSeparator(zonesPage, 150);
            AddButton(zonesPage, "Ортогональное упрощение контура", 157, ToggleContourSimplification, simplifyZone);
            dxfPathTip.SetToolTip(simplifyZone, "Выравнивает края группами до четырёх клеток и убирает одиночные выступы.");
            AddSeparator(zonesPage, 194);
            AddButton(zonesPage, "Заменить битые ячейки", 201, ReplaceBrokenCells, replaceBrokenButton);
            AddButton(zonesPage, "Принять эту зону", 236, () => { EndStroke(); TryRepairActive(true); UpdateRepairDiagnostics(); Status(); Invalidate(); }, repairButton);

            gridSizeLabel.Bounds = new D.Rectangle(10, 8, 272, 23);
            general.Controls.Add(gridSizeLabel);
            general.Controls.Add(new F.Label
            {
                Text = vertical ? "↕ Вверх и вниз от основных клеток" : "↔ Влево и вправо от основных клеток",
                Bounds = new D.Rectangle(10, 68, 270, 23)
            });
            SyncAnchorControls();
            anchorCheck.CheckedChanged += (s, e) => Guard(ChangeAnchor);
            anchorInput.ValueChanged += (s, e) => Guard(ChangeAnchor);
            typeSwatch.Bounds = new D.Rectangle(10, 94, 28, 28);
            typeSwatch.BorderStyle = F.BorderStyle.FixedSingle;
            typeName.Bounds = new D.Rectangle(46, 91, 234, 38);
            general.Controls.AddRange(new F.Control[] { typeSwatch, typeName });
            AddButton(general, "← Тип", 131, () => CycleType(-1), width: 132);
            AddButton(general, "Тип →", 131, () => CycleType(1), x: 148, width: 132);
            dxfPathLabel.Bounds = new D.Rectangle(10, 170, 152, 31);
            dxfPathLabel.AutoEllipsis = true;
            AddButton(general, "Сменить DXF…", 168, () => StartDxfMode(true), x: 166, width: 114);
            general.Controls.Add(dxfPathLabel);
            UpdateDxfLabel(); UpdateScaleLegend();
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
                bool brush = BrushMode;
                drawModeButton.BackColor = brush ? D.Color.LightSkyBlue : D.SystemColors.Control;
                drawModeButton.UseVisualStyleBackColor = !brush;
            }
            if (eraseModeButton != null)
            {
                eraseModeButton.BackColor = erase ? D.Color.LightSkyBlue : D.SystemColors.Control;
                eraseModeButton.UseVisualStyleBackColor = !erase;
            }
            dxfModeButton.BackColor = dxfMode ? D.Color.LightSkyBlue : D.SystemColors.Control;
            dxfModeButton.UseVisualStyleBackColor = !dxfMode;
            selectModeButton.BackColor = selectOnly && !lineMode ? D.Color.LightSkyBlue : D.SystemColors.Control;
            selectModeButton.UseVisualStyleBackColor = !selectOnly || lineMode;
            lineModeButton.BackColor = lineMode ? D.Color.LightSkyBlue : D.SystemColors.Control;
            lineModeButton.UseVisualStyleBackColor = !lineMode;
            UpdateCanvasCursor();
        }

        void UpdateCanvasCursor() { Cursor = panning ? F.Cursors.Hand : selectOnly && !lineMode ? F.Cursors.Default : F.Cursors.Cross; }
        void UpdateDxfLabel()
        {
            dxfPathLabel.Text = "DXF: " + (string.IsNullOrEmpty(LastDxfPath) ? "не выбран" : System.IO.Path.GetFileName(LastDxfPath));
            dxfPathTip.SetToolTip(dxfPathLabel, LastDxfPath ?? "Выберите DXF для заполнения по мозаике.");
        }

        void ChooseScale()
        {
            MosaicRebarScale scale;
            if (PickRebarScale(this, SelectedScale, out scale)) ApplyScale(scale);
        }

        void ClearScale() { ApplyScale(null); }

        void ApplyScale(MosaicRebarScale scale)
        {
            EndStroke();
            if (legendSelection != null && !SetLegendSelection(null)) return;
            mosaicSource = null;
            SelectedScale = scale;
            if (lineMode && lineProbe != null)
            {
                measurement.RefreshResult(CalculateLine);
                DrawMeasurement(PointToClient(F.Cursor.Position));
            }
            rebarLayout = null;
            aboveScale = new HashSet<P>();
            if (dxfMode) SetSelectMode();
            if (!HasGridGeometry()) BackgroundSpacingMm = scale == null ? settings.SpacingMm : scale.PitchMm;
            settings.ScalePath = scale?.FilePath;
            settings.Save();
            UpdateScaleLegend(); UpdateBrushLayers();
            string message = null;
            if (ScalePitchDiffers)
                message = CanRebuildGrid(LastDxfPath)
                    ? "Шаг из шкалы применится, когда вы снова нажмёте «Заармировать»."
                    : ScalePitchMessage();
            Status(message); Invalidate();
        }

        void UpdateBrushLayers()
        {
            var previous = BrushLayer;
            bool keepNativeType = brushLayers.Items.Count > 1 && previous == null;
            var styles = mosaicSource?.Styles;
            if (styles == null && dxfPreview != null && (SelectedScale != null || dxfPreview.Palette.Bands.Count >= 2))
                styles = MosaicBrushSource.CreateStyles(ui.Document, LastDxfPath, dxfPreview, SelectedScale,
                    Zones.Where(zone => zone.DxfStyle != null).Select(zone => zone.DxfStyle));
            legendStyles = (styles ?? Array.Empty<MosaicBrushStyle>()).ToDictionary(style => style.Name, StringComparer.OrdinalIgnoreCase);
            brushLayers.BeginUpdate();
            try
            {
                brushLayers.Items.Clear();
                brushLayers.Items.Add("Текущий тип штриховки");
                if (styles != null)
                    brushLayers.Items.AddRange(styles.OrderBy(style => style.Number).ThenBy(style => style.Diameter).ToArray());
                int previousIndex = BrushLayerIndex(previous);
                if (previousIndex >= 0 || keepNativeType)
                    brushLayers.SelectedIndex = previousIndex >= 0 ? previousIndex : 0;
                else if (active.FromOriginal || active.DxfStyle != null || active.Cells.Count > 0)
                    UseZoneLayerForBrush(active);
                else
                    brushLayers.SelectedIndex = SelectedScale != null && brushLayers.Items.Count > 1 ? 1 : 0;
                UpdateBrushLayerVisibility();
            }
            finally { brushLayers.EndUpdate(); }
        }

        int BrushLayerIndex(MosaicBrushStyle style)
        {
            if (style == null) return -1;
            for (int i = 1; i < brushLayers.Items.Count; i++)
            {
                var item = (MosaicBrushStyle)brushLayers.Items[i];
                if (item.Key == style.Key && item.Number == style.Number && item.Diameter == style.Diameter) return i;
            }
            return -1;
        }

        void UpdateBrushLayerVisibility()
        { brushLayerLabel.Visible = brushLayers.Visible = brushLayers.Items.Count > 1; }

        void UseZoneLayerForBrush(Zone draft)
        {
            var layer = DisplayedZone(draft).DxfStyle;
            if (layer == null && draft.FromOriginal)
            {
                MosaicBrushStyle saved;
                if (legendStyles.TryGetValue("100_" + MosaicBrushStyle.SavedCaption(SelectedType), out saved) && saved.MatchesType(SelectedType)) layer = saved;
            }
            int index = BrushLayerIndex(layer);
            if (layer != null && index < 0) index = brushLayers.Items.Add(layer);
            brushLayers.SelectedIndex = Math.Max(0, index);
            UpdateBrushLayerVisibility();
        }

        void DrawBrushLayer(object sender, F.DrawItemEventArgs e)
        {
            if (e.Index < 0) return;
            var style = brushLayers.Items[e.Index] as MosaicBrushStyle;
            e.DrawBackground();
            using (var color = new D.SolidBrush(TypeColor(style)))
                e.Graphics.FillRectangle(color, e.Bounds.X + 4, e.Bounds.Y + 3, 14, e.Bounds.Height - 6);
            var textBounds = new D.Rectangle(e.Bounds.X + 24, e.Bounds.Y, e.Bounds.Width - 24, e.Bounds.Height);
            F.TextRenderer.DrawText(e.Graphics, style == null ? SelectedType.Name : style.Caption, e.Font, textBounds, e.ForeColor,
                F.TextFormatFlags.VerticalCenter | F.TextFormatFlags.EndEllipsis);
            e.DrawFocusRectangle();
        }

        bool ScalePitchDiffers
        { get { return SelectedScale != null && Math.Abs(BackgroundSpacingMm - SelectedScale.PitchMm) > 1e-6; } }

        bool HasGridGeometry()
        { return polygon.Count > 0 || Zones.Any(z => z.FromOriginal || z.Cells.Count > 0); }

        bool CanRebuildGrid(string path)
        {
            return !string.IsNullOrEmpty(path) && polygon.Count == 0 && Zones.All(z => !z.FromOriginal &&
                (z.Cells.Count == 0 || z.AutomaticDxf && !z.UserEdited && !z.AnchorEdited && !z.Simplified &&
                    string.Equals(z.DxfSourcePath, path, StringComparison.OrdinalIgnoreCase)));
        }

        string ScalePitchMessage()
        {
            return "Шаг существующей раскладки — " + BackgroundSpacingMm.ToString("0.#") +
                " мм, шаг шкалы — " + SelectedScale.PitchMm + " мм. Для другого шага откройте новую раскладку.";
        }

        void UpdateScaleLegend()
        {
            scaleButton.Text = SelectedScale == null ? "Выбрать шкалу…" : System.IO.Path.GetFileName(SelectedScale.FilePath);
            dxfPathTip.SetToolTip(scaleButton, SelectedScale == null ? "Загрузить шкалу из ЛИРА-САПР" : SelectedScale.FilePath);
            clearScaleButton.Enabled = SelectedScale != null;
            gridSizeLabel.Text = "Сетка " + GridSize(vertical);
            scaleStepLabel.Text = ScalePitchDiffers ?
                "Сетка " + BackgroundSpacingMm.ToString("0.#") + " мм  ·  ЛИРА " + SelectedScale.PitchMm + " мм" :
                "Шаг фоновой арматуры " + BackgroundSpacingMm.ToString("0.#") + " мм";
            dxfLegend = ReadLegendRanges(false);
            liraLegend = ReadLegendRanges(true);
            legendPanel.Invalidate();
        }

        sealed class LegendRange
        {
            public decimal From, To;
            public int Rgb;
            public string Caption;
        }

        sealed class LegendSelection
        {
            public readonly bool Shk;
            public readonly LegendRange[] Bands;
            public readonly int First, Last;

            public LegendSelection(bool shk, LegendRange[] bands, int start, int end)
            {
                Shk = shk; Bands = bands; First = Math.Min(start, end); Last = Math.Max(start, end);
            }

            public bool Includes(int index) { return index >= First && index <= Last; }

            public bool IncludesColor(int rgb)
            {
                for (int i = First; i <= Last; i++)
                    if (Bands[i].Rgb == rgb) return true;
                return false;
            }

            public bool IncludesStyle(MosaicBrushStyle style)
            {
                // Resolve across different DXF and SHK boundaries by the greatest intensity overlap.
                int best = -1;
                decimal width = 0;
                for (int i = 0; i < Bands.Length; i++)
                {
                    var band = Bands[i];
                    decimal lower = Math.Max(band.From, style.From), upper = Math.Min(band.To, style.To);
                    if (upper <= lower) continue;
                    decimal overlap = upper - lower;
                    if (overlap > width || overlap == width && band.Rgb == style.Rgb)
                    {
                        best = i; width = overlap;
                    }
                }
                return best >= 0 ? Includes(best) : IncludesColor(style.Rgb);
            }
        }

        LegendRange[] ReadLegendRanges(bool shk)
        {
            if (shk)
                return SelectedScale == null ? new LegendRange[0] : SelectedScale.Intervals.Select(b =>
                    new LegendRange { From = b.From, To = b.To, Rgb = b.Rgb, Caption = b.Caption }).ToArray();
            return dxfPreview == null ? new LegendRange[0] : dxfPreview.Palette.Bands.Select(b =>
                new LegendRange { From = b.From, To = b.To, Rgb = b.Rgb }).ToArray();
        }

        LegendRange[] LegendRanges(bool shk) { return shk ? liraLegend : dxfLegend; }

        static int LegendEdge(int index, int count) { return LegendLeft + index * LegendWidth / count; }

        static int LegendBandAt(int x, int count)
        {
            if (x < LegendLeft || x >= LegendLeft + LegendWidth) return -1;
            for (int i = 0; i < count; i++)
                if (x < LegendEdge(i + 1, count)) return i;
            return -1;
        }

        void BeginLegendSelection(F.MouseEventArgs e)
        {
            if (e.Button != F.MouseButtons.Left) return;
            bool shk = e.Y >= LegendRowHeight;
            var bands = LegendRanges(shk);
            int band = LegendBandAt(e.X, bands.Length);
            if (band < 0) return;
            legendDragShk = shk;
            legendAnchor = band;
            legendCrossedBand = false;
            selectionBeforeDrag = legendSelection;
            if (selectionBeforeDrag == null) SetLegendSelection(new LegendSelection(shk, bands, band, band));
            legendPanel.Capture = true;
        }

        void MoveLegendSelection(F.MouseEventArgs e)
        {
            if (legendAnchor >= 0 && e.Button == F.MouseButtons.Left)
            {
                ExtendLegendSelection(e.X);
                if (!legendPanel.Capture) legendPanel.Capture = true;
                return;
            }
            legendAnchor = -1;
            selectionBeforeDrag = null;
            UpdateLegendTip(e.Location);
        }

        void ExtendLegendSelection(int x)
        {
            var bands = LegendRanges(legendDragShk);
            int band = LegendBandAt(Math.Max(LegendLeft, Math.Min(LegendLeft + LegendWidth - 1, x)), bands.Length);
            if (band < 0) return;
            legendCrossedBand |= band != legendAnchor;
            if (legendCrossedBand)
                SetLegendSelection(new LegendSelection(legendDragShk, bands, legendAnchor, band));
        }

        void EndLegendSelection(F.MouseEventArgs e)
        {
            if (e.Button != F.MouseButtons.Left || legendAnchor < 0) return;
            ExtendLegendSelection(e.X);
            bool reset = !legendCrossedBand && selectionBeforeDrag != null;
            legendAnchor = -1;
            selectionBeforeDrag = null;
            legendPanel.Capture = false;
            if (reset) SetLegendSelection(null);
            UpdateLegendTip(e.Location);
            FocusCanvas();
        }

        bool SetLegendSelection(LegendSelection selection)
        {
            if (hatchingVisible && (selection == legendSelection || selection != null && legendSelection != null &&
                selection.Bands == legendSelection.Bands && selection.First == legendSelection.First && selection.Last == legendSelection.Last))
                return true;
            if (!TryPreviewVisibility(false, selection)) return false;
            legendSelection = selection;
            hatchingVisible = true;
            legendPanel.Invalidate();
            ShowHover(null, P.Empty);
            Status(selection == null ? null : (selection.Shk ? "ЛИРА" : "DXF") + " · " +
                selection.Bands[selection.First].From.ToString("0.###") + " – " +
                selection.Bands[selection.Last].To.ToString("0.###") + "\nЩелчок по шкале — показать все зоны.", false);
            UpdateHatchingPreview();
            return true;
        }

        bool ShowType(FilledRegionType type, LegendSelection selection)
        {
            MosaicBrushStyle style;
            if (legendStyles.TryGetValue("100_" + MosaicBrushStyle.SavedCaption(type), out style) && style.MatchesType(type))
                return selection.IncludesStyle(style);
            return selection.IncludesColor(ManualTypeColor(type).ToArgb() & 0xffffff);
        }

        bool ShowZone(Zone zone)
        {
            if (legendSelection == null) return true;
            if (zone.DxfStyle != null) return legendSelection.IncludesStyle(zone.DxfStyle);
            return zone.FromOriginal ? ShowType(SelectedType, legendSelection) :
                legendSelection.IncludesColor(selectedTypeColor.ToArgb() & 0xffffff);
        }

        bool TryPreviewVisibility(bool hideAll, LegendSelection selection)
        {
            try
            {
                Func<FilledRegion, bool> filterOut = null;
                if (!hideAll && selection != null)
                {
                    var schema = Schema.Lookup(AnchorSchemaId);
                    var typesShown = new Dictionary<ElementId, bool>();
                    filterOut = region =>
                    {
                        // The editor already draws the zones of the region being edited.
                        if (region.Id.Equals(originalRegionId)) return true;
                        var typeId = region.GetTypeId();
                        var type = ui.Document.GetElement(typeId) as FilledRegionType;
                        if (type == null || !MosaicBrushStyle.IsSavedType(type) && (schema == null || !region.GetEntity(schema).IsValid()))
                            return false;
                        bool show;
                        if (!typesShown.TryGetValue(typeId, out show))
                            typesShown.Add(typeId, show = ShowType(type, selection));
                        return !show;
                    };
                }
                visibility.SetHidden(hideAll, filterOut);
                return true;
            }
            catch (Exception ex) when (ex is InvalidOperationException || ex is Autodesk.Revit.Exceptions.InvalidOperationException ||
                ex is Autodesk.Revit.Exceptions.ArgumentException)
            {
                Status("Видимость штриховок: " + ex.Message, false);
                return false;
            }
        }

        void DrawLegends(D.Graphics graphics)
        {
            foreach (bool shk in new[] { false, true })
            {
                int y = shk ? LegendRowHeight : 0;
                var bands = LegendRanges(shk);
                graphics.DrawString(shk ? "ЛИРА" : "DXF", D.SystemFonts.MessageBoxFont, D.Brushes.DimGray, 2, y + 3);
                if (bands.Length == 0)
                {
                    string message = shk ? "Дополнительная шкала не выбрана" :
                        LastDxfPath == null ? "Выберите исходный DXF" : "Шкала в DXF недоступна";
                    graphics.DrawString(message, D.SystemFonts.MessageBoxFont, D.Brushes.DimGray, LegendLeft, y + 3);
                    continue;
                }
                for (int i = 0; i < bands.Length; i++)
                {
                    int left = LegendEdge(i, bands.Length), rightEdge = LegendEdge(i + 1, bands.Length);
                    bool dim = legendSelection != null && (legendSelection.Shk != shk || !legendSelection.Includes(i));
                    using (var color = new D.SolidBrush(D.Color.FromArgb(bands[i].Rgb | unchecked((int)0xff000000))))
                        graphics.FillRectangle(color, left, y + 2, rightEdge - left, 6);
                    if (dim)
                        using (var shade = new D.SolidBrush(D.Color.FromArgb(175, D.Color.WhiteSmoke)))
                            graphics.FillRectangle(shade, left, y + 2, rightEdge - left, 6);
                    if (rightEdge - left >= 26)
                        graphics.DrawString(bands[i].From.ToString("0.##"), D.SystemFonts.MessageBoxFont, D.Brushes.DimGray, left, y + 8);
                    if (i == bands.Length - 1 && rightEdge - left >= 44)
                    {
                        var text = bands[i].To.ToString("0.##");
                        float width = graphics.MeasureString(text, D.SystemFonts.MessageBoxFont).Width;
                        graphics.DrawString(text, D.SystemFonts.MessageBoxFont, D.Brushes.DimGray, rightEdge - width, y + 8);
                    }
                }
                if (legendSelection != null && legendSelection.Shk == shk)
                {
                    int left = LegendEdge(legendSelection.First, bands.Length);
                    int right = LegendEdge(legendSelection.Last + 1, bands.Length);
                    graphics.DrawRectangle(D.Pens.DimGray, left, y + 1, right - left, 8);
                }
            }
        }

        void UpdateLegendTip(P point)
        {
            var bands = LegendRanges(point.Y >= LegendRowHeight);
            int index = point.Y >= 0 && point.Y < 2 * LegendRowHeight ? LegendBandAt(point.X, bands.Length) : -1;
            legendPanel.Cursor = index >= 0 ? F.Cursors.Hand : F.Cursors.Default;
            if (index < 0)
            {
                lastLegendTip = null;
                dxfPathTip.SetToolTip(legendPanel, "");
                return;
            }
            var band = bands[index];
            string tip = band.From.ToString("0.###") + " – " + band.To.ToString("0.###") +
                (string.IsNullOrEmpty(band.Caption) ? "" : "\n" + band.Caption) +
                "\nУдерживайте ЛКМ и ведите по шкале. Следующий щелчок сбрасывает фильтр.";
            if (tip == lastLegendTip) return;
            lastLegendTip = tip;
            dxfPathTip.SetToolTip(legendPanel, tip);
        }

        bool AskCommonAnchor(out double length)
        {
            length = AnchorLength;
            using (var form = new F.Form { Text = "Анкеровка всей плиты", FormBorderStyle = F.FormBorderStyle.FixedDialog,
                StartPosition = F.FormStartPosition.CenterParent, ClientSize = new D.Size(365, 115),
                MinimizeBox = false, MaximizeBox = false, ShowInTaskbar = false })
            {
                var label = new F.Label { Text = "Длина анкеровки всех зон, мм с каждой стороны",
                    Bounds = new D.Rectangle(12, 10, 341, 22) };
                var input = new F.NumericUpDown { Minimum = 0, Maximum = 100000, DecimalPlaces = 1, Increment = 50,
                    Value = AnchorEnabled ? (decimal)AnchorLength : 0, Bounds = new D.Rectangle(12, 36, 118, 24) };
                var ok = new F.Button { Text = "Применить", DialogResult = F.DialogResult.OK, Bounds = new D.Rectangle(174, 74, 83, 28) };
                var cancel = new F.Button { Text = "Отмена", DialogResult = F.DialogResult.Cancel, Bounds = new D.Rectangle(264, 74, 89, 28) };
                form.Controls.AddRange(new F.Control[] { label, input, ok, cancel });
                form.AcceptButton = ok; form.CancelButton = cancel;
                form.ActiveControl = input;
                if (form.ShowDialog(this) != F.DialogResult.OK) return false;
                length = (double)input.Value;
                return true;
            }
        }

        decimal? brushConcrete;
        decimal BrushConcrete()
        {
            if (!brushConcrete.HasValue) brushConcrete = ReadConcreteClass(ui);
            return brushConcrete.Value;
        }

        void PaintRebarLayout(MosaicPalette.Band clicked, P seed = default(P), XYZ point = null)
        {
            try
            {
                var scale = mosaicSource.Scale;
                var start = MosaicOrigin();
                bool changePitch = ScalePitchDiffers;
                if (changePitch && (clicked != null || !CanRebuildGrid(mosaicSource.FilePath) ||
                    Zones.Any(z => z.Cells.Count > 0 && z.Origin.DistanceTo(start) >= 1e-6)))
                    throw new InvalidOperationException(ScalePitchMessage());

                decimal? concrete = clicked == null ? ReadConcreteClass(ui) : (decimal?)null;
                double transverse = scale.PitchMm / 304.8;
                if (rebarLayout == null || changePitch)
                    rebarLayout = MosaicRebarLayout.Calculate(mosaicSource.Grid, scale, vertical,
                        vertical ? transverse : Step, vertical ? Step : transverse);
                IEnumerable<MosaicRebarLayout.Layer> layers = rebarLayout.Layers;
                if (clicked != null)
                {
                    int number = scale.WorkingIntervals[clicked.Number - 1].Diameters.Length;
                    var target = rebarLayout.LayerAt(seed, number);
                    if (target == null) layers = Enumerable.Empty<MosaicRebarLayout.Layer>();
                    else
                    {
                        var requiredStyle = MosaicStyle(target);
                        var existing = MosaicZoneAt(point, requiredStyle);
                        if (existing != null) { PickExistingMosaicZone(existing); return; }
                        // Keep the lower layers required by the scale when building a new target.
                        layers = layers.Where(layer => layer.Number <= number && layer.Selection.Component.Contains(seed));
                    }
                }
                var old = MosaicDrafts(start);
                var remove = clicked == null ? old.Where(z => z.AutomaticDxf).ToList() : new List<Zone>();
                var add = new List<Zone>();
                Zone selection = null;
                foreach (var item in layers)
                {
                    var style = MosaicStyle(item);
                    if (point != null)
                    {
                        var existing = MosaicZoneAt(point, style);
                        if (existing != null) { selection = existing; continue; }
                    }
                    var prior = changePitch ? null : old.FirstOrDefault(z => z.DxfStyle.Name == style.Name && z.DxfSelection != null &&
                        z.DxfSelection.Component.Contains(item.Selection.Seed));
                    if (!concrete.HasValue) concrete = ReadConcreteClass(ui);
                    double length = prior != null && prior.AnchorEdited ? prior.AnchorOverrideMm.Value :
                        RebarAnchorage.ForDiameter(concrete.Value, item.Diameter);
                    if (prior != null && (!prior.AutomaticDxf || prior.Cells.SetEquals(item.Cells) && prior.AnchorOverrideMm == length))
                    {
                        remove.Remove(prior);
                        selection = prior;
                        continue;
                    }
                    if (prior != null && !remove.Contains(prior)) remove.Add(prior);
                    var draft = new Zone { Origin = start, DxfSourcePath = mosaicSource.FilePath, DxfStyle = style,
                        DxfSelection = item.Selection, Cells = new HashSet<P>(item.Cells), AutomaticDxf = clicked == null,
                        Prepared = true, Simplified = prior != null && prior.Simplified,
                        AnchorOverrideMm = length, AnchorEdited = prior != null && prior.AnchorEdited };
                    add.Add(draft);
                    selection = draft;
                }
                bool gridChanged = clicked == null && (mosaicGridOrigin == null || mosaicGridOrigin.DistanceTo(start) >= 1e-6);
                if (gridChanged || changePitch || add.Count > 0 || remove.Count > 0 || !aboveScale.SetEquals(rebarLayout.AboveScale))
                {
                    Remember();
                    if (clicked == null) mosaicGridOrigin = start;
                    if (changePitch)
                    {
                        BackgroundSpacingMm = scale.PitchMm;
                        UpdateScaleLegend();
                    }
                    Zones.RemoveAll(remove.Contains);
                    Zones.AddRange(add);
                    if (Zones.Count == 0) Zones.Add(new Zone { Origin = ReferenceOrigin });
                }
                aboveScale = rebarLayout.AboveScale;
                active = selection ?? (Zones.Contains(active) ? active : Zones[0]);
                if (selection != null) UseZoneLayerForBrush(active);
                ReadBounds(); UpdateRepairDiagnostics(); UpdateType(); Invalidate();
                Status((clicked == null ? "Зон по шкале ЛИРА: " + (old.Count - remove.Count + add.Count) :
                    selection == null ? "На этом участке нет рассчитанной зоны." : ZoneLabel(selection)) +
                    (aboveScale.Count == 0 ? "" : "\nРозовым выделены участки свыше шкалы.") +
                    (mosaicSource.Grid.Resampled ? "\nКЭ привязаны к сетке 300 мм по центрам." : ""));
            }
            catch (InvalidOperationException ex)
            {
                F.MessageBox.Show(this, ex.Message, "Армирование по DXF", F.MessageBoxButtons.OK, F.MessageBoxIcon.Error);
            }
        }

        MosaicBrushStyle MosaicStyle(MosaicRebarLayout.Layer layer)
        { return mosaicSource.Styles.First(style => style.Number == layer.Number && style.Diameter == layer.Diameter); }

        void StartDxfMode(bool chooseOther, bool fillSlab = false)
        {
            EndStroke(); CancelPolygon();
            if (!chooseOther && ScalePitchDiffers)
            {
                if (!HasGridGeometry())
                {
                    BackgroundSpacingMm = SelectedScale.PitchMm;
                    rebarLayout = null;
                    UpdateScaleLegend();
                }
                else if (!fillSlab || !CanRebuildGrid(LastDxfPath))
                {
                    Status(ScalePitchMessage(), false);
                    return;
                }
            }
            LeaveLineMode();
            if (!chooseOther)
            {
                polygonMode = false; erase = false; selectOnly = fillSlab; dxfMode = !fillSlab;
                tools.SelectedTab = zonesPage;
                UpdateCanvasCursor();
            }
            ShowHover(null, P.Empty);
            if (mosaicSource == null || chooseOther)
            {
                ChoosingOtherMosaic = chooseOther;
                fillMosaicOnLoad = fillSlab;
                Request = EditorRequest.Mosaic;
                DialogResult = F.DialogResult.Retry;
                return;
            }
            if (fillSlab) PaintSlab();
            else Status();
            FocusCanvas();
        }
        public void SetMosaicSource(MosaicBrushSource source)
        {
            mosaicSource = source;
            lineProbe = source.LineProbe;
            rebarLayout = null;
            aboveScale = new HashSet<P>();
            LastDxfPath = source.FilePath;
            RequestedDxfPath = LastDxfPath;
            UpdateDxfLabel(); UpdateScaleLegend(); UpdateBrushLayers(); UpdateType(); Status();
            if (fillMosaicOnLoad)
            {
                fillMosaicOnLoad = false;
                PaintSlab();
            }
        }

        public MosaicIndex ReadDxf(string path)
        {
            if (!ChoosingOtherMosaic && dxfPreview != null && string.Equals(path, LastDxfPath, StringComparison.OrdinalIgnoreCase))
                return dxfPreview;

            var preview = MosaicIndex.LoadForFill(path);
            if (legendSelection != null) SetLegendSelection(null);
            LastDxfPath = path;
            dxfPreview = preview;
            mosaicSource = null;
            lineProbe = null;
            rebarLayout = null;
            aboveScale = new HashSet<P>();
            UpdateDxfLabel(); UpdateScaleLegend(); UpdateBrushLayers();
            return preview;
        }
        public void RefreshViewport()
        {
            if (dxfMode && mosaicSource == null) SetSelectMode();
            TryPreviewVisibility(!hatchingVisible, legendSelection);
            ReadBounds(); Invalidate();
        }

        XYZ MosaicOrigin()
        { return ReferenceOrigin + right.Multiply(mosaicSource.Grid.Origin.X) + up.Multiply(mosaicSource.Grid.Origin.Y); }

        List<Zone> MosaicZones(XYZ start, string key)
        { return Zones.Where(z => z.DxfStyle != null && z.DxfStyle.Key == key && z.Origin.DistanceTo(start) < 1e-6).ToList(); }

        List<Zone> MosaicDrafts(XYZ start)
        {
            return Zones.Where(z => z.DxfStyle != null && z.Origin.DistanceTo(start) < 1e-6 &&
                string.Equals(z.DxfSourcePath, mosaicSource.FilePath, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        void PaintMosaic(F.MouseEventArgs e)
        {
            ShowHover(null, P.Empty);
            XYZ point = WorldAt(e);
            XYZ delta = point - ReferenceOrigin;
            var relative = new DxfPoint(delta.DotProduct(right), delta.DotProduct(up));
            P seed;
            MosaicPalette.Band band;
            if (!mosaicSource.Grid.TryGetBand(relative, out seed, out band)) { Status("В этой точке ячейки DXF нет.", false); return; }
            if (band == null) { Status("У ячейки не найден диапазон интенсивности.", false); return; }
            if (band.Number == 1) { Status("Слой 1 — фоновое армирование.", false); return; }
            if (mosaicSource.Scale != null) { PaintRebarLayout(band, seed, point); return; }
            var style = mosaicSource.Styles.First(s => s.Number == band.Number);
            Zone existing;
            try { existing = MosaicZoneAt(point, style); }
            catch (InvalidOperationException ex) { Status(ex.Message, false); return; }
            if (existing != null) { PickExistingMosaicZone(existing); return; }
            var input = mosaicSource.Grid.Select(relative, vertical);
            HashSet<P> painted;
            try { painted = MosaicFillGrid.ToBrushCells(input, CellX(vertical), CellY(vertical)); }
            catch (InvalidOperationException ex) { Status(ex.Message); return; }
            var start = MosaicOrigin();
            var related = MosaicZones(start, style.Key);
            var zone = related.FirstOrDefault(z => z.DxfStyle.Number == style.Number && z.DxfSelection != null &&
                z.DxfSelection.Component.Contains(input.Seed));
            bool includesHigher = related.Any(z => z.DxfStyle.Number > style.Number && z.Cells.Count > 0 &&
                z.DxfSelection != null && input.Component.Contains(z.DxfSelection.Seed));
            if (painted.Count == 0 && !includesHigher)
            {
                if (input.BelowThresholdRuns > 0) Status("Среднее по четырём не достигло порога слоя " + style.Number + ".");
                else Status("Не нашлось ряда из четырёх ячеек с известными значениями.");
                return;
            }
            if (zone != null && painted.IsSubsetOf(zone.Cells))
            {
                PickExistingMosaicZone(zone);
                return;
            }

            Remember();
            if (zone == null)
            {
                zone = new Zone { Origin = start, DxfStyle = style, DxfSelection = input, Prepared = true, DxfSourcePath = mosaicSource.FilePath };
                Zones.Add(zone);
            }
            zone.Cells.UnionWith(painted);
            zone.ExactCells?.UnionWith(painted);
            zone.AutomaticDxf = false;
            zone.UserEdited = true;
            active = zone;
            UseZoneLayerForBrush(zone);
            ReadBounds(); UpdateRepairDiagnostics(); UpdateType(); Invalidate();
            Status(style.Name + "\nРядов ниже порога: " + input.BelowThresholdRuns + "\nНеполных рядов: " + input.IncompleteRuns +
                "\nЩёлкните следующую зону или нажмите «Готово».");
        }

        bool MatchesMosaicLayer(Zone zone, MosaicBrushStyle style, bool allowLargerDiameter = false)
        {
            var actual = zone.DxfStyle;
            if (actual == null) return zone.FromOriginal && style.MatchesType(SelectedType);
            return actual.Key == style.Key && actual.Number == style.Number &&
                (allowLargerDiameter ? actual.Diameter >= style.Diameter : actual.Diameter == style.Diameter);
        }

        bool MatchesBrushLayer(Zone zone, MosaicBrushStyle style)
        { return style == null ? zone.DxfStyle == null : MatchesMosaicLayer(zone, style); }

        Zone MosaicZoneAt(XYZ point, MosaicBrushStyle style)
        {
            var hit = OutputZones().AsEnumerable().Reverse().FirstOrDefault(zone =>
                MatchesMosaicLayer(zone, style, true) && zone.Cells.Contains(CellAt(point - zone.Origin)));
            return hit?.Draft ?? hit;
        }

        void PickExistingMosaicZone(Zone zone)
        {
            active = zone;
            UseZoneLayerForBrush(zone);
            ReadBounds(); UpdateRepairDiagnostics(); UpdateType();
            Status(ZoneLabel(zone) + "\nУчасток уже рассчитан.", false);
        }

        void PaintSlab()
        {
            if (PlanHatchings(ui.ActiveView).Any(OnCurrentMosaic))
            {
                F.IWin32Window owner = Visible ? (F.IWin32Window)this : new Owner();
                if (F.MessageBox.Show(owner, "На этой плите уже есть штриховка. Повторное армирование может создать дубликаты. Продолжить?",
                    "Заармировать плиту", F.MessageBoxButtons.YesNo, F.MessageBoxIcon.Warning, F.MessageBoxDefaultButton.Button2) != F.DialogResult.Yes)
                {
                    Status("Автозаполнение отменено.", false);
                    return;
                }
            }
            if (mosaicSource.Scale != null) { PaintRebarLayout(null); return; }
            double commonAnchor;
            if (!AskCommonAnchor(out commonAnchor)) { Status("Автозаполнение отменено.", false); return; }
            var start = MosaicOrigin();
            var styles = mosaicSource.Styles.ToDictionary(style => style.Number);
            var previous = MosaicDrafts(start).Where(z => z.AutomaticDxf).ToList();
            var manual = MosaicZones(start, mosaicSource.Styles[0].Key).Where(z => !z.AutomaticDxf).ToList();
            var generated = new List<Zone>();
            Zone replacement = null;
            long total = 0;
            try
            {
                foreach (var selection in mosaicSource.Grid.SelectAll(vertical))
                {
                    int number = selection.ClickedBand.Number;
                    if (manual.Any(z => z.DxfStyle.Number == number && z.DxfSelection != null &&
                        selection.Component.Contains(z.DxfSelection.Seed))) continue;

                    var cells = MosaicFillGrid.ToBrushCells(selection, CellX(vertical), CellY(vertical));
                    if (cells.Count == 0 && !generated.Concat(manual).Any(z => z.DxfStyle.Number > number && z.Cells.Count > 0 &&
                        z.DxfSelection != null && selection.Component.Contains(z.DxfSelection.Seed))) continue;
                    total += cells.Count;
                    if (total > MosaicFillGrid.MaxBrushCells)
                        throw new InvalidOperationException("Во всех слоях больше 250 000 клеток сетки кисти.");

                    var prior = previous.FirstOrDefault(z => z.DxfStyle.Key == styles[number].Key &&
                        z.DxfStyle.Number == number && selection.Component.Contains(z.DxfSelection.Seed));
                    var zone = prior != null && prior.AnchorOverrideMm == commonAnchor && prior.Cells.SetEquals(cells) && prior.DxfSelection.Component.SetEquals(selection.Component)
                        ? prior : new Zone { Origin = start, DxfStyle = styles[number], DxfSelection = selection, Cells = cells,
                            Simplified = prior != null && prior.Simplified,
                            AutomaticDxf = true, Prepared = true, AnchorOverrideMm = commonAnchor, DxfSourcePath = mosaicSource.FilePath };
                    generated.Add(zone);
                    if (prior == active) replacement = zone;
                }
            }
            catch (InvalidOperationException ex) { Status(ex.Message); return; }

            var retired = new HashSet<Zone>(previous.Except(generated));
            var added = generated.Except(previous).ToList();
            bool changed = added.Count > 0 || retired.Count > 0 || AnchorEnabled != (commonAnchor > 0) ||
                mosaicGridOrigin == null || mosaicGridOrigin.DistanceTo(start) >= 1e-6;
            if (changed)
            {
                Remember();
                mosaicGridOrigin = start;
                AnchorEnabled = commonAnchor > 0;
                Zones.RemoveAll(retired.Contains);
                Zones.AddRange(added);
                active = replacement ?? generated.OrderBy(z => z.DxfStyle.Number).FirstOrDefault() ?? Zones[0];
                if (active.DxfStyle != null) UseZoneLayerForBrush(active);
                ReadBounds(); UpdateRepairDiagnostics(); UpdateType();
            }
            Status("Рассчитано зон: " + generated.Count + "\nЩёлкните по зоне, чтобы выбрать её.\n«Готово» — сохранить штриховки.", changed);
            Invalidate();
        }

        bool OnCurrentMosaic(FilledRegion region)
        {
            var grid = mosaicSource.Grid;
            try
            {
                return SourceRects(region.GetBoundaries(), ReferenceOrigin, right, up).Any(rect =>
                    grid.Intersects(rect.L / 304800.0, rect.R / 304800.0, rect.B / 304800.0, rect.T / 304800.0));
            }
            catch (InvalidOperationException)
            {
                // Curved or rotated regions still warrant a warning if their bounds intersect the mosaic.
                var box = region.get_BoundingBox(ui.ActiveView);
                if (box == null) return false;
                var offsets = (from x in new[] { box.Min.X, box.Max.X }
                               from y in new[] { box.Min.Y, box.Max.Y }
                               from z in new[] { box.Min.Z, box.Max.Z }
                               select box.Transform.OfPoint(new XYZ(x, y, z)) - ReferenceOrigin).ToList();
                return grid.Intersects(offsets.Min(p => p.DotProduct(right)), offsets.Max(p => p.DotProduct(right)),
                    offsets.Min(p => p.DotProduct(up)), offsets.Max(p => p.DotProduct(up)));
            }
        }

        List<Zone> ZonesAt(P position, bool savedOnly)
        {
            if (!hatchingVisible || !IsCanvasPoint(position)) return new List<Zone>();
            XYZ point = WorldAt(position);
            double stepX = CellX(vertical), stepY = CellY(vertical);
            var core = new List<Zone>();
            var extension = new List<Zone>();
            foreach (var zone in OutputZones().AsEnumerable().Reverse())
            {
                if (savedOnly && !zone.FromOriginal || zone.Cells.Count == 0 || !ShowZone(zone)) continue;
                XYZ offset = point - zone.Origin;
                double x = offset.DotProduct(right), y = offset.DotProduct(up);
                var cell = new P((int)Math.Floor(x / stepX), (int)Math.Floor(y / stepY));
                var draft = zone.Draft ?? zone;
                if (zone.Cells.Contains(cell)) core.Add(draft);
                else if (!savedOnly && AnchorFor(zone) > 0)
                {
                    int row = vertical ? cell.X : cell.Y;
                    long distance = Tick(vertical ? y : x);
                    if (AnchorRuns(zone).Any(run => run.Row == row && run.A <= distance && distance < run.B))
                        extension.Add(draft);
                }
            }
            core.AddRange(extension);
            return core;
        }

        bool IsCanvasPoint(P point)
        { return ClientRectangle.Contains(point) && !sidebar.Bounds.Contains(point); }

        List<AxisRun> AnchorRuns(Zone zone)
        { return zone.PreviewRuns ?? (zone.PreviewRuns = Expand(zone.Cells, AnchorFor(zone), vertical)); }

        void UpdateHover(P position)
        {
            List<Zone> choices;
            try { choices = ZonesAt(position, false); }
            catch (InvalidOperationException) { ShowHover(null, position); return; }
            if (layerCyclePoint.HasValue && Math.Abs(position.X - layerCyclePoint.Value.X) <= 4 &&
                Math.Abs(position.Y - layerCyclePoint.Value.Y) <= 4 && choices.Contains(hoveredZone)) return;
            layerCyclePoint = null;
            ShowHover(choices.FirstOrDefault(), position);
        }

        void ShowHover(Zone zone, P position)
        {
            if (zone == null) layerCyclePoint = null;
            if (hoveredZone == zone) return;
            hoveredZone = zone;
            hoverPoint = position;
            Invalidate();
        }

        bool TrySelectPreviewZone(P position, bool savedOnly = false, bool cycle = false, MosaicBrushStyle style = null)
        {
            List<Zone> choices;
            try { choices = ZonesAt(position, savedOnly); }
            catch (InvalidOperationException ex) { Status(ex.Message, false); return false; }
            if (style != null) choices.RemoveAll(zone => !MatchesMosaicLayer(zone, style));
            if (choices.Count == 0) return false;
            int index = choices.IndexOf(hoveredZone);
            if (cycle) index = (index + 1) % choices.Count;
            active = choices[Math.Max(0, index)];
            if (!savedOnly) UseZoneLayerForBrush(active);
            layerCyclePoint = position;
            ShowHover(active, position);
            ReadBounds(); UpdateRepairDiagnostics(); UpdateType();
            Status(ZoneLabel(active) + (choices.Count > 1 ? "\nTab — следующий слой под указателем." : ""), false);
            Invalidate();
            return true;
        }

        bool CanSimplifyActiveZone()
        { return polygon.Count == 0 && ShowZone(DisplayedZone(active)) && !active.Repair &&
            (active.Simplified || active.DxfStyle != null || active.Cells.Count > 0); }

        void ToggleContourSimplification()
        {
            if (!CanSimplifyActiveZone()) return;
            EndStroke(); Remember();
            ToggleSimplification(active);
            Status(); Invalidate();
        }

        string ZoneLabel(Zone zone)
        {
            var style = DisplayedZone(zone).DxfStyle;
            return style == null ? "Зона " + (Zones.IndexOf(zone) + 1) : "Зона «" + style.Caption + "»";
        }

        Zone DisplayedZone(Zone draft)
        { return outputPreview?.FirstOrDefault(zone => (zone.Draft ?? zone) == draft) ?? draft; }

        bool CanDeleteActiveZone()
        { return polygon.Count == 0 && ShowZone(DisplayedZone(active)) &&
            (active.FromOriginal || active.DxfStyle != null || active.Cells.Count > 0); }

        void DeleteActiveZone()
        {
            if (!CanDeleteActiveZone()) return;
            EndStroke(); Remember();
            string label = ZoneLabel(active);
            ShowHover(null, P.Empty);
            int index = Zones.IndexOf(active);
            Zones.RemoveAt(index);
            if (Zones.Count == 0) Zones.Add(new Zone { Origin = ReferenceOrigin });
            active = Zones[Math.Min(index, Zones.Count - 1)];
            ReadBounds(); UpdateRepairDiagnostics(); UpdateType();
            Status(label + " удалена из черновика.\n«Готово» — сохранить.\nCtrl+Z — вернуть зону.");
        }
        void SetPolygonMode()
        {
            LeaveLineMode();
            tools.SelectedTab = cellsPage;
            if (polygonMode) { Status(); return; }
            EndStroke(); CancelPolygon(); polygonMode = true; erase = false; dxfMode = false; selectOnly = false;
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
            try { AnchoredBoundaries(Expand(combined, AnchorFor(active), vertical), vertical); }
            catch (InvalidOperationException ex) { Status(ex.Message + " Ctrl+Z — изменить контур."); return false; }
            if (polygonStart != null) history.Add(polygonStart); else Remember();
            if (history.Count > 40) history.RemoveAt(0);
            polygonStart = null;
            active.ExactCells?.UnionWith(added.Where(cell => !Cells.Contains(cell)));
            Cells = combined; active.UserEdited = true; active.AutomaticDxf = false;
            partialCells.ExceptWith(added); problemCells.ExceptWith(added);
            polygon.Clear(); polygonHover = null; prepared = true;
            UpdateRepairDiagnostics(); Invalidate(); Status(); return true;
        }
        void Status(string text = null, bool geometryChanged = true)
        {
            if (geometryChanged)
            {
                outputPreview = null;
                outputPreviewError = null;
                foreach (var zone in Zones)
                {
                    zone.PreviewRuns = null;
                    zone.PreviewExtensions = null;
                }
                ShowHover(null, P.Empty);
            }
            SyncAnchorControls();
            UpdateToolButtons();
            simplifyZone.Text = active.Simplified ? "Вернуть точный контур" : "Ортогональное упрощение контура";
            simplifyZone.Enabled = CanSimplifyActiveZone();
            deleteZone.Enabled = CanDeleteActiveZone();
            polygonModeButton.BackColor = polygonMode ? D.Color.LightSkyBlue : D.SystemColors.Control;
            polygonModeButton.UseVisualStyleBackColor = !polygonMode;
            if (text == null && polygonMode)
                text = "Инструмент: МНОГОУГОЛЬНИК [F]\nВершин: " + polygon.Count
                    + "\nЛКМ — вершина на узле исходной сетки.\nПервая точка / Enter — заполнить.\nCtrl+Z — убрать вершину.\nПКМ — сбросить контур.\nB — кисть; E — ластик.\nЗаполняются клетки с центром внутри.\nГотово — сохранить штриховку.";
            if (text == null && dxfMode)
                text = "Щелчок — создать или выбрать слой ячейки DXF.\nTab — следующий слой под указателем.";
            if (text == null && lineMode)
                text = "Среднее по линии [M]\n" + (measurement.Pending ? "Укажите конец отрезка." :
                    measurement.Result == null ? "Укажите начало отрезка." : "Щёлкните, чтобы начать новый отрезок.") +
                    "\nEsc — вернуться к выбору зон.";
            if (text == null && selectOnly)
                text = "Щелчок — выбрать зону. Tab — следующий слой под указателем.";
            int index = types.FindIndex(t => t.Id.Equals(SelectedType.Id));
            string line = active.DxfStyle != null ? active.DxfStyle.Name : ApplyPresetLineStyle && index >= 0 ? PresetLineNames[index] : "исходная";
            var brushStyle = BrushMode ? BrushLayer : null;
            string tool = erase ? "Инструмент: ЛАСТИК" : "Инструмент: КИСТЬ";
            if (brushStyle != null) tool += " · " + brushStyle.Caption;
            string message = text ?? tool + "\n" + string.Format("Зона {0}/{1}: {2}\nОсновных клеток: {3}\nЛиния: {4}\nАнкеровка: {5}\nК уточнению зон: {7}\n\n{6}",
                Zones.IndexOf(active) + 1, Zones.Count, repairMode ? "уточнение формы" : "готова", Cells.Count, line,
                AnchorEnabled ? AnchorFor(active).ToString("0.#") + " мм с двух сторон" : "выключена",
                repairMode ? "Оранжевый контур — исходная форма. Кисть / ластик правят основные клетки; тени пересчитываются. Примите эту зону после проверки."
                    : "Колёсико: масштаб / перемещение. Кисть всегда рисует основные клетки.", Zones.Count(z => z.Repair));
            status.Text = message.Replace("\r\n", "\n").Replace("\n", Environment.NewLine);
        }

        Zone ProjectZone(Zone zone, IEnumerable<Zone> upperLayers)
        {
            var projected = zone.Clone();
            projected.Draft = zone;
            if (zone.Simplified && zone.ExactCells == null)
                projected.Cells = SimplifiedCore(zone, vertical);
            foreach (var upper in upperLayers)
                projected.Cells.UnionWith(upper.Cells);
            if (projected.Cells.Count > MosaicFillGrid.MaxBrushCells && (zone.Simplified || zone.DxfStyle != null))
                throw new InvalidOperationException("В контуре слоя больше 250 000 клеток сетки кисти.");
            return projected;
        }

        List<Zone> OutputZones()
        {
            if (outputPreviewError != null) throw outputPreviewError;
            if (outputPreview != null) return outputPreview;

            try
            {
                var result = Zones.Where(z => z.DxfStyle == null).Select(z => z.Simplified
                    ? ProjectZone(z, Enumerable.Empty<Zone>()) : z).ToList();
                var mosaics = Zones.Where(z => z.DxfStyle != null)
                    .GroupBy(z => new { z.DxfStyle.Key, X = Tick(z.Origin.X), Y = Tick(z.Origin.Y), Z = Tick(z.Origin.Z) });
                foreach (var mosaic in mosaics)
                {
                    var layers = new List<Zone>();
                    foreach (var zone in mosaic.OrderByDescending(z => z.DxfStyle.Number))
                    {
                        // Use the DXF component rather than contact introduced by rounding.
                        var upperLayers = layers.Where(z => zone.DxfStyle.Diameter == 0 && zone.DxfSelection != null && z.DxfStyle.Number > zone.DxfStyle.Number &&
                            z.DxfSelection != null && zone.DxfSelection.Component.Contains(z.DxfSelection.Seed));
                        var projected = ProjectZone(zone, upperLayers);
                        if (projected.Cells.Count > 0) layers.Add(projected);
                    }
                    result.AddRange(layers.OrderBy(z => z.DxfStyle.Number));
                }
                var mixed = result.Where(z => z.DxfStyle != null).GroupBy(z => new { z.DxfStyle.Key, z.DxfStyle.Number })
                    .Where(group => group.Select(z => z.DxfStyle.Diameter).Distinct().Skip(1).Any()).SelectMany(group => group).ToList();
                if (mixed.Count > 0)
                {
                    var adjusted = DxfBatches(mixed, ReferenceOrigin, right, up, vertical, AnchorLength, AnchorEnabled)
                        .SelectMany(batch => batch.Zones).ToDictionary(zone => zone.Draft ?? zone);
                    for (int i = 0; i < result.Count; i++)
                    {
                        Zone zone;
                        if (adjusted.TryGetValue(result[i].Draft ?? result[i], out zone)) result[i] = zone;
                    }
                }
                outputPreview = result;
                return result;
            }
            catch (InvalidOperationException ex)
            {
                outputPreviewError = ex;
                throw;
            }
        }
        void SyncAnchorControls()
        {
            syncingAnchor = true;
            var visible = DisplayedZone(active);
            anchorZone.Text = active.Cells.Count == 0 && active.DxfStyle == null ? "Анкеровка по умолчанию" :
                visible.DxfStyle == null ? "Зона " + (Zones.IndexOf(active) + 1) +
                    (editingOriginal ? " · " + SelectedType.Name : "") : visible.DxfStyle.Caption;
            anchorCheck.Checked = AnchorEnabled; anchorInput.Value = (decimal)(active.AnchorOverrideMm ?? AnchorLength);
            anchorInput.Enabled = AnchorEnabled;
            dxfPathTip.SetToolTip(anchorInput, AnchorFor(visible) == AnchorFor(active)
                ? "Анкеровка выбранной зоны с каждой стороны."
                : "После объединения действует анкеровка " + AnchorFor(visible).ToString("0.#") + " мм.");
            syncingAnchor = false;
        }
        void ChangeAnchor()
        {
            if (syncingAnchor) return;
            EndStroke(); Remember();
            AnchorEnabled = anchorCheck.Checked;
            double value = (double)anchorInput.Value;
            if (Math.Abs(value - (active.AnchorOverrideMm ?? AnchorLength)) > 1e-9)
            {
                if (active.Cells.Count == 0 && active.DxfStyle == null) AnchorLength = value;
                else { active.AnchorOverrideMm = value; active.AnchorEdited = true; }
            }
            anchorInput.Enabled = AnchorEnabled; Invalidate(); Status();
            UpdateRepairDiagnostics(); Status();
        }
        double AnchorFor(Zone zone) { return AnchorEnabled ? zone.AnchorOverrideMm ?? AnchorLength : 0; }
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
                if (Cells.Count > 0) AnchoredBoundaries(Expand(Cells, AnchorFor(active), vertical), vertical);
            }
            catch (InvalidOperationException ex) { Status(ex.Message); return false; }
            Remember(); repairMode = false; partialCells.Clear(); problemCells.Clear();
            active.OriginalContours.Clear(); closures.Clear(); prepared = true; first = last = null;
            UpdateRepairDiagnostics(); Status(); Invalidate(); return true;
        }
        D.Color TypeColor(MosaicBrushStyle style)
        { return style == null ? selectedTypeColor : D.Color.FromArgb(unchecked((int)0xff000000) | style.Rgb); }

        D.Color ManualTypeColor(FilledRegionType type)
        {
            int index = types.FindIndex(t => t.Id.Equals(type.Id));
            MosaicBrushStyle style;
            if (legendStyles.TryGetValue("100_" + MosaicBrushStyle.SavedCaption(type), out style))
                return D.Color.FromArgb(unchecked((int)0xff000000) | style.Rgb);
            int? savedRgb = MosaicBrushStyle.SavedRgb(type);
            return savedRgb.HasValue ? D.Color.FromArgb(unchecked((int)0xff000000) | savedRgb.Value)
                : (index == 0 ? D.Color.Yellow : index == 1 ? D.Color.Blue : index == 2 ? D.Color.Red : D.Color.Silver);
        }

        void UpdateType()
        {
            int index = types.FindIndex(t => t.Id.Equals(SelectedType.Id));
            selectedTypeColor = ManualTypeColor(SelectedType);
            typeSwatch.BackColor = TypeColor(active.DxfStyle);
            typeName.Text = active.DxfStyle != null ? active.DxfStyle.Name + "\n" + active.DxfStyle.From + " – " + active.DxfStyle.To
                : (index < 0 ? "Исходный тип\n" : string.Format("Тип {0}/{1}\n", index + 1, types.Count)) + SelectedType.Name;
            Invalidate();
        }
        void CycleType(int direction)
        {
            EndStroke();
            if (brushLayers.Items.Count > 1 && BrushMode)
            {
                brushLayers.SelectedIndex = (brushLayers.SelectedIndex + direction + brushLayers.Items.Count) % brushLayers.Items.Count;
                Status(null, false);
                return;
            }
            if (active.DxfStyle != null || dxfMode)
            {
                if (active.DxfStyle == null || mosaicSource == null || active.DxfStyle.Key != mosaicSource.Styles[0].Key)
                { Status("Сначала выберите область в текущей мозаике."); return; }
                int previous = mosaicSource.Styles.ToList().FindIndex(style => style.Name == active.DxfStyle.Name);
                if (previous < 0) return;
                int nextBand = (previous + direction + mosaicSource.Styles.Count) % mosaicSource.Styles.Count;
                if (nextBand == previous) return;
                Remember(); active.DxfStyle = mosaicSource.Styles[nextBand]; active.DxfSelection = null;
                active.AutomaticDxf = false; Status(); UseZoneLayerForBrush(active); UpdateType(); return;
            }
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
                AboveScale = aboveScale,
                MosaicGridOrigin = mosaicGridOrigin,
                Zones = Zones.Select(z => z.Clone()).ToList(),
                ActiveIndex = Zones.IndexOf(active),
                Type = SelectedType,
                ApplyPresetLineStyle = ApplyPresetLineStyle,
                AnchorEnabled = AnchorEnabled,
                AnchorLength = AnchorLength,
                SpacingMm = BackgroundSpacingMm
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
            EndStroke(); panning = false; Capture = false; UpdateCanvasCursor();
            if (history.Count > 0)
            {
                Snapshot snapshot = history[history.Count - 1]; history.RemoveAt(history.Count - 1);
                Zones = snapshot.Zones; active = Zones[Math.Min(snapshot.ActiveIndex, Zones.Count - 1)];
                aboveScale = snapshot.AboveScale ?? new HashSet<P>();
                mosaicGridOrigin = snapshot.MosaicGridOrigin;
                SelectedType = snapshot.Type; ApplyPresetLineStyle = snapshot.ApplyPresetLineStyle;
                AnchorEnabled = snapshot.AnchorEnabled; AnchorLength = snapshot.AnchorLength; SyncAnchorControls();
                if (Math.Abs(BackgroundSpacingMm - snapshot.SpacingMm) > 1e-6)
                {
                    BackgroundSpacingMm = snapshot.SpacingMm;
                    rebarLayout = null;
                    UpdateScaleLegend();
                }
                first = last = null; ReadBounds(); UpdateRepairDiagnostics(); UpdateType(); Invalidate();
                if (BrushGridOrigin == null && !selectOnly && !erase && !dxfMode && !polygonMode) SetSelectMode();
            }
            Status();
        }
        void SetMode(bool value)
        {
            LeaveLineMode();
            if (!value && BrushGridOrigin == null)
            {
                Request = EditorRequest.BrushPoint;
                DialogResult = F.DialogResult.Retry;
                return;
            }
            tools.SelectedTab = cellsPage;
            if (!selectOnly && erase == value && !polygonMode && !dxfMode) { Status(); return; }
            CancelPolygon(); polygonMode = false; dxfMode = false;
            EndStroke();
            selectOnly = false; erase = value; first = last = null; Status();
        }

        public void StartBrushAt(XYZ point)
        {
            manualGridOrigin = point;
            SetMode(false);
        }

        void SetSelectMode()
        {
            LeaveLineMode();
            EndStroke(); CancelPolygon();
            polygonMode = false; dxfMode = false; erase = false; selectOnly = true;
            tools.SelectedTab = zonesPage;
            Status(null, false);
        }

        void StartLineMode()
        {
            if (lineMode) { SetSelectMode(); return; }
            if (lineProbe == null)
            {
                ChoosingOtherMosaic = false;
                Request = EditorRequest.LineSource;
                DialogResult = F.DialogResult.Retry;
                return;
            }
            if (!lineProbe.HasValues)
            {
                Status("Не удалось однозначно связать подписи интенсивности с ячейками DXF.", false);
                return;
            }
            SetSelectMode();
            ShowHover(null, P.Empty);
            lineMode = true;
            Status(null, false);
        }

        public void SetLineSource(MosaicLineProbe probe)
        {
            lineProbe = probe;
            RequestedDxfPath = LastDxfPath;
            StartLineMode();
        }

        void LeaveLineMode()
        {
            if (!lineMode) return;
            lineMode = false;
            measurement.Clear();
            lineOverlay?.Hide();
        }

        D.PointF ScreenAt(XYZ point)
        {
            var offset = point - origin;
            return new D.PointF((float)((offset.DotProduct(right) - u0) * ClientSize.Width / (u1 - u0)),
                (float)((v1 - offset.DotProduct(up)) * ClientSize.Height / (v1 - v0)));
        }

        void PickMeasurement(P position)
        {
            if (!IsCanvasPoint(position)) return;
            if (measurement.Pending)
            {
                var start = ScreenAt(measurement.Start);
                double dx = position.X - start.X, dy = position.Y - start.Y;
                if (dx * dx + dy * dy < 9) return;
            }
            try { measurement.Pick(WorldAt(position), CalculateLine); }
            catch (Exception ex) when (ex is ArithmeticException || ex is InvalidOperationException ||
                ex is Autodesk.Revit.Exceptions.InvalidOperationException || ex is Autodesk.Revit.Exceptions.ArgumentException)
            {
                Status("Среднее по линии: " + ex.Message, false);
                return;
            }
            Status(null, false);
            DrawMeasurement(position);
        }

        MosaicLineLabel CalculateLine(XYZ start, XYZ end)
        { return lineProbe.CalculateWithScale(start, end, SelectedScale); }

        void DrawMeasurement(P? cursor)
        {
            if (!Visible || planSuspended || !ContainsFocus || !lineMode || measurement.Start == null) return;
            var frame = RectangleToScreen(ClientRectangle);
            D.PointF? end = measurement.End != null ? ScreenAt(measurement.End) :
                cursor.HasValue && IsCanvasPoint(cursor.Value) ? new D.PointF(cursor.Value.X, cursor.Value.Y) : (D.PointF?)null;
            try
            {
                if (lineOverlay == null) lineOverlay = new MosaicLineOverlay(Handle, frame);
                lineOverlay.Draw(frame, sidebar.Bounds, ScreenAt(measurement.Start), end, measurement.Result);
            }
            catch (Exception ex) when (ex is InvalidOperationException || ex is System.ComponentModel.Win32Exception)
            {
                SetSelectMode();
                Status("Среднее по линии: " + ex.Message, false);
            }
        }
        void PrepareFill()
        {
            EndStroke();
            if (polygon.Count > 0) { CompletePolygon(); return; }
            if (Cells.Count == 0) return;
            Remember();
            // Close each continuous stroke independently; never connect separate strokes.
            var outline = active.ExactCells == null ? Cells : new HashSet<P>(Cells);
            foreach (UV[] pair in closures) outline.UnionWith(Trace(pair[1], pair[0]));
            closures.Clear();
            var filled = Fill(outline);
            active.ExactCells?.UnionWith(filled.Where(cell => !Cells.Contains(cell)));
            Cells = filled; prepared = true; first = last = null;
            active.UserEdited = true;
            active.AutomaticDxf = false;
            UpdateRepairDiagnostics(); Invalidate(); Status();
        }
        void Finish()
        {
            if (polygon.Count > 0 && !CompletePolygon()) return;
            if (panning || drawing || pendingStroke != null) { Status("Отпустите кнопку мыши."); return; }
            if (Zones.Any(z => z.Repair) && !TryRepair(false)) return;
            try
            {
                var output = OutputZones();
                if (aboveScale.Count > 0 && mosaicSource != null && mosaicSource.AboveScaleStyle != null)
                {
                    output = new List<Zone>(output)
                    {
                        new Zone { Origin = MosaicOrigin(), Cells = aboveScale, AnchorOverrideMm = 0,
                            DxfStyle = mosaicSource.AboveScaleStyle, Prepared = true }
                    };
                }
                if (output.All(z => z.Cells.Count == 0) && (!editingOriginal || Zones.Any(z => z.FromOriginal)))
                {
                    Status("Нарисуйте область."); return;
                }
                SavedBatches = PrepareBatches(output, ReferenceOrigin, right, up, vertical, AnchorLength,
                    ui.Document.Application.ShortCurveTolerance, AnchorEnabled);
            }
            catch (Exception ex) { Status(ex.Message + "\nИсправьте клетки или отмените шаг."); return; }
            Accepted = true; Close();
        }

        void CancelEditing()
        {
            Accepted = false;
            Close();
        }

        void ConfirmExit()
        {
            using (var prompt = new ExitPrompt())
                if (prompt.ShowDialog(this) == F.DialogResult.Abort) CancelEditing();
        }

        sealed class ExitPrompt : F.Form
        {
            public ExitPrompt()
            {
                Text = "Выйти из редактора";
                ClientSize = new D.Size(424, 120);
                StartPosition = F.FormStartPosition.CenterParent;
                FormBorderStyle = F.FormBorderStyle.FixedDialog;
                MinimizeBox = false; MaximizeBox = false; ShowInTaskbar = false;
                var message = new F.Label
                {
                    Text = "Нажмите Esc ещё раз, чтобы выйти.\nНесохранённые правки будут отменены.",
                    Bounds = new D.Rectangle(14, 14, 396, 47)
                };
                var stay = new F.Button { Text = "Продолжить редактирование", DialogResult = F.DialogResult.Cancel,
                    Bounds = new D.Rectangle(14, 74, 192, 30) };
                var cancel = new F.Button { Text = "Выйти без сохранения", DialogResult = F.DialogResult.Abort,
                    Bounds = new D.Rectangle(218, 74, 192, 30) };
                Controls.AddRange(new F.Control[] { message, stay, cancel });
                AcceptButton = stay;
                ActiveControl = stay;
            }

            protected override bool ProcessCmdKey(ref F.Message message, F.Keys keys)
            {
                if (keys == F.Keys.Escape)
                {
                    if (!IsRepeatedKey(message)) DialogResult = F.DialogResult.Abort;
                    return true;
                }
                return base.ProcessCmdKey(ref message, keys);
            }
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
            last = current;
            if (!EditCore(active, segment, erase, vertical) && active.Simplified) return;
            active.UserEdited = true;
            active.AutomaticDxf = false;
            if (repairMode) { partialCells.ExceptWith(segment); problemCells.ExceptWith(segment); }
            UpdateRepairDiagnostics(); Invalidate(); Status();
        }
        void EndStroke()
        {
            if (drawing && !erase && first != null && last != null)
                closures.Add(new[] { first, last });
            drawing = false; pendingStroke = null; first = last = null;
            if (!panning) Capture = false;
        }
        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            base.OnMouseCaptureChanged(e);
            if (!Capture)
            {
                EndStroke(); panning = false; UpdateCanvasCursor();
            }
        }
        XYZ WorldAt(F.MouseEventArgs e)
        { return WorldAt(e.Location); }

        XYZ WorldAt(P point)
        {
            return origin + right.Multiply(u0 + point.X * (u1 - u0) / ClientSize.Width)
                          + up.Multiply(v1 - point.Y * (v1 - v0) / ClientSize.Height);
        }

        P CellAt(XYZ offset)
        {
            return new P((int)Math.Floor(offset.DotProduct(right) / CellX(vertical)),
                (int)Math.Floor(offset.DotProduct(up) / CellY(vertical)));
        }

        bool SelectZone(F.MouseEventArgs e)
        {
            XYZ world = WorldAt(e);
            bool brush = BrushMode;
            var style = brush ? BrushLayer : null;
            List<Zone> visible;
            try { visible = OutputZones(); }
            catch (InvalidOperationException ex) { Status(ex.Message, false); return false; }
            if (Zones.Count == 1 && active.Simplified && ShowZone(active) &&
                (!brush || MatchesBrushLayer(active, style)) && visible.All(zone => zone.Cells.Count == 0)) return !erase;
            Zone chosen = null; double best = double.PositiveInfinity;
            foreach (Zone zone in visible.OrderBy(z => (z.Draft ?? z) == active ? 0 : 1))
            {
                var draft = zone.Draft ?? zone;
                if (!ShowZone(zone) || brush && !MatchesBrushLayer(draft, style)) continue;
                XYZ d = world - zone.Origin;
                double x = d.DotProduct(right), y = d.DotProduct(up);
                if (zone.Cells.Contains(CellAt(d))) { chosen = draft; best = 0; break; }
                foreach (AxisRun r in AnchorRuns(zone))
                {
                    double left = vertical ? r.Row * TransverseStep : r.A / 304800.0;
                    double rightEdge = vertical ? (r.Row + 1) * TransverseStep : r.B / 304800.0;
                    double bottom = vertical ? r.A / 304800.0 : r.Row * TransverseStep;
                    double top = vertical ? r.B / 304800.0 : (r.Row + 1) * TransverseStep;
                    double dx = Math.Max(left - x, Math.Max(0, x - rightEdge));
                    double dy = Math.Max(bottom - y, Math.Max(0, y - top));
                    double distance = dx * dx / (CellX(vertical) * CellX(vertical)) + dy * dy / (CellY(vertical) * CellY(vertical));
                    if (distance < best) { best = distance; chosen = draft; }
                }
            }
            if (chosen == null || best > 0.36)
            {
                if (erase) return false;
                // The first polygon vertex can also serve as its original grid node.
                int diameter = style == null ? RebarAnchorage.TypeDiameter(SelectedType.Name) : style.Diameter;
                double? typeAnchor = diameter > 0 ? (double?)RebarAnchorage.ForDiameter(BrushConcrete(), diameter) : null;
                if (BrushGridOrigin == null) manualGridOrigin = world;
                chosen = Zones.FirstOrDefault(zone => !zone.FromOriginal && !zone.UserEdited && !zone.Prepared &&
                    zone.DxfStyle == null && zone.Cells.Count == 0);
                if (chosen == null) { chosen = new Zone(); Zones.Add(chosen); }
                chosen.Origin = BrushGridOrigin;
                chosen.DxfStyle = style;
                chosen.AnchorOverrideMm = typeAnchor;
                chosen.DxfSourcePath = style == null ? null :
                    MatchesMosaicLayer(DisplayedZone(active), style) ? active.DxfSourcePath ?? LastDxfPath : LastDxfPath;
                active = chosen;
                ReadBounds(); UpdateRepairDiagnostics(); UpdateType(); Status();
                return true;
            }
            if (chosen != active) { active = chosen; ReadBounds(); UpdateRepairDiagnostics(); UpdateType(); Status(); }
            return true;
        }
        void Down(F.MouseEventArgs e)
        {
            if (e.Button == F.MouseButtons.Right)
            {
                if (polygon.Count > 0) CancelPolygon();
                return;
            }
            if (e.Button == F.MouseButtons.Middle)
            {
                ShowHover(null, P.Empty);
                FocusCanvas(); EndStroke(); panning = true; Capture = true; Cursor = F.Cursors.Hand;
                panStart = e.Location; panBounds = new[] { u0, u1, v0, v1 };
            }
            else if (e.Button == F.MouseButtons.Left && !panning)
            {
                FocusCanvas();
                if (lineMode) { PickMeasurement(e.Location); return; }
                if (selectOnly) { TrySelectPreviewZone(e.Location); return; }
                if (dxfMode)
                {
                    PaintMosaic(e);
                    return;
                }
                if (polygonMode) { PolygonClick(e); return; }
                EndStroke();
                if (editingOriginal && !erase && TrySelectPreviewZone(e.Location, savedOnly: true, style: BrushLayer))
                {
                    pendingStroke = e; Capture = true; return;
                }
                Remember();
                if (!SelectZone(e)) { history.RemoveAt(history.Count - 1); return; }
                first = last = null;
                drawing = true; Capture = true; Stroke(e);
            }
        }
        void Up(F.MouseEventArgs e)
        {
            if (panning && e.Button == F.MouseButtons.Middle)
            { Pan(e); panning = false; Capture = false; UpdateCanvasCursor(); }
            else if (e.Button == F.MouseButtons.Left && (drawing || pendingStroke != null))
            {
                if (drawing) Stroke(e);
                EndStroke();
            }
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
            ShowHover(null, P.Empty);
            if (polygonMode)
            {
                P cursor = PointToClient(F.Cursor.Position);
                polygonHover = ClientRectangle.Contains(cursor)
                    ? PolygonPoint(new F.MouseEventArgs(F.MouseButtons.None, 0, cursor.X, cursor.Y, 0)) : null;
            }
            ui.RefreshActiveView(); Invalidate(); Update();
            if (lineMode) DrawMeasurement(PointToClient(F.Cursor.Position));
        }
        static bool IsRepeatedKey(F.Message message)
        { return (message.LParam.ToInt64() & (1L << 30)) != 0; }

        bool HandleEditorKey(F.Keys keyData, bool isRepeated)
        {
            F.Keys code = keyData & F.Keys.KeyCode;
            F.Keys modifiers = keyData & F.Keys.Modifiers;
            bool noCtrlAlt = (modifiers & (F.Keys.Control | F.Keys.Alt)) == F.Keys.None;
            if (noCtrlAlt && code == F.Keys.D) { Guard(() => StartDxfMode(false)); return true; }
            if (modifiers == F.Keys.None && code == F.Keys.S)
            {
                if (!isRepeated) Guard(() => { FocusCanvas(); SetSelectMode(); });
                return true;
            }
            if (modifiers == F.Keys.None && code == F.Keys.M)
            {
                if (!isRepeated) Guard(() => { FocusCanvas(); StartLineMode(); });
                return true;
            }
            if (modifiers == F.Keys.None && code == F.Keys.Tab && !anchorInput.ContainsFocus &&
                !lineMode && !drawing && !panning && !polygonMode && hatchingVisible)
            {
                P pointer = PointToClient(F.Cursor.Position);
                if (IsCanvasPoint(pointer))
                {
                    bool used = false;
                    if (!isRepeated) Guard(() => used = TrySelectPreviewZone(pointer, cycle: true));
                    if (used || isRepeated && hoveredZone != null) return true;
                }
            }
            if (modifiers == F.Keys.None && code == F.Keys.V)
            {
                if (!isRepeated) Guard(ToggleHatchingPreview);
                return true;
            }
            // B/E are physical key codes, handled before the numeric field can consume them.
            // Shift is allowed; Ctrl/Alt combinations keep their normal meaning.
            if (noCtrlAlt && (code == F.Keys.B || code == F.Keys.E || code == F.Keys.F))
            {
                if (!isRepeated)
                    Guard(() => { FocusCanvas(); if (code == F.Keys.F) SetPolygonMode(); else SetMode(code == F.Keys.E); });
                return true;
            }
            if (code == F.Keys.Escape && modifiers == F.Keys.None)
            {
                if (!isRepeated) Guard(lineMode ? (Action)SetSelectMode : ConfirmExit);
                return true;
            }
            if (anchorInput.ContainsFocus)
            {
                if (code == F.Keys.Enter && modifiers == F.Keys.None)
                {
                    Guard(FocusCanvas); return true;
                }
                // Preserve digits, Delete, caret arrows and the field's native Ctrl+Z.
                return false;
            }
            if (code == F.Keys.Delete && modifiers == F.Keys.None)
            {
                if (!isRepeated && !drawing && !panning && pendingStroke == null)
                    Guard(() => { DeleteActiveZone(); FocusCanvas(); });
                return true;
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
            return HandleEditorKey(keyData, IsRepeatedKey(msg)) || base.ProcessCmdKey(ref msg, keyData);
        }
        D.Bitmap cellOverlay;
        MosaicLineProbe overlaySource;
        XYZ overlayTopLeft;
        D.Size overlaySize;
        double overlaySx, overlaySy;
        void PaintDxfCells(D.Graphics graphics, double sx, double sy)
        {
            if (lineProbe == null || ClientSize.Width <= 0 || ClientSize.Height <= 0) return;
            XYZ topLeft = origin + right.Multiply(u0) + up.Multiply(v1);
            if (overlaySource != lineProbe || overlaySize != ClientSize || overlaySx != sx || overlaySy != sy ||
                !topLeft.IsAlmostEqualTo(overlayTopLeft))
            {
                cellOverlay?.Dispose();
                cellOverlay = lineProbe.CellOutlines(ClientSize, topLeft, right, up, sx, sy);
                overlaySource = lineProbe; overlayTopLeft = topLeft;
                overlaySx = sx; overlaySy = sy; overlaySize = ClientSize;
            }
            if (cellOverlay != null) graphics.DrawImageUnscaled(cellOverlay, 0, 0);
        }
        protected override void OnPaint(F.PaintEventArgs e)
        {
            base.OnPaint(e);
            if (!hatchingVisible)
            {
                PaintPolygon(e.Graphics);
                return;
            }
            double sx = ClientSize.Width / (u1 - u0), sy = ClientSize.Height / (v1 - v0);
            float cellWidth = (float)(CellX(vertical) * sx), cellHeight = (float)(CellY(vertical) * sy);
            List<Zone> visible = Zones;
            try { visible = OutputZones(); }
            catch (InvalidOperationException ex) { status.Text = ex.Message; }
            for (int i = 0; i < visible.Count; i++)
            {
                Zone zone = visible[i];
                if (!ShowZone(zone)) continue;
                bool highlighted = zone == active || zone.Draft == active;
                D.Color zoneColor = TypeColor(zone.DxfStyle);
                double du = (zone.Origin - origin).DotProduct(right), dv = (zone.Origin - origin).DotProduct(up);
                double anchorage = AnchorFor(zone);
                if (anchorage > 0)
                    using (D.SolidBrush shadow = new D.SolidBrush(D.Color.FromArgb(205, 0, 210, 255)))
                    using (D.Pen outline = new D.Pen(D.Color.FromArgb(0, 85, 170), 2f))
                    {
                        outline.DashStyle = System.Drawing.Drawing2D.DashStyle.Dash;
                        PaintAnchorRuns(e.Graphics, AnchorRuns(zone), shadow, outline, du, dv, sx, sy);
                    }
                bool drawCellGrid = !zone.Simplified || highlighted && !selectOnly && !dxfMode && !polygonMode;
                using (D.SolidBrush brush = new D.SolidBrush(zoneColor))
                using (D.Pen pen = new D.Pen(highlighted ? D.Color.Navy : D.Color.DarkSlateGray, highlighted ? 2f : 1.5f))
                    foreach (P p in zone.Cells)
                    {
                        float x = (float)((p.X * CellX(vertical) + du - u0) * sx), y = (float)((v1 - (p.Y + 1) * CellY(vertical) - dv) * sy);
                        e.Graphics.FillRectangle(brush, x, y, cellWidth, cellHeight);
                        if (drawCellGrid) e.Graphics.DrawRectangle(pen, x, y, cellWidth, cellHeight);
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
                if (zone.Cells.Count > 0 && zone.DxfStyle == null)
                {
                    float x = (float)((zone.Cells.Min(p => p.X) * CellX(vertical) + du - u0) * sx);
                    float y = (float)((v1 - (zone.Cells.Max(p => p.Y) + 1) * CellY(vertical) - dv) * sy);
                    e.Graphics.FillRectangle(D.Brushes.White, x, y, 62, 18);
                    e.Graphics.DrawString("Зона " + (i + 1) + (zone.Repair ? " ?" : " ✓"),
                        D.SystemFonts.MessageBoxFont, D.Brushes.Black, x + 2, y + 1);
                }
            }
            PaintDxfCells(e.Graphics, sx, sy);
            DrawAboveScale(e.Graphics, sx, sy, cellWidth, cellHeight);
            var selected = visible.FirstOrDefault(z => (z == active || z.Draft == active) && ShowZone(z));
            if (selected != null)
            {
                if (AnchorFor(selected) > 0) PaintSelectedAnchorage(e.Graphics, selected, sx, sy);
                if (selected.DxfStyle != null || selected.Simplified)
                    PaintZoneOutline(e.Graphics, selected, sx, sy, D.Color.Navy, 2);
            }
            PaintPolygon(e.Graphics);
            if (hoveredZone != null && IsCanvasPoint(PointToClient(F.Cursor.Position)))
            {
                var hovered = visible.FirstOrDefault(zone => (zone.Draft ?? zone) == hoveredZone && ShowZone(zone));
                if (hovered != null) PaintHover(e.Graphics, hovered, sx, sy);
            }
        }

        void PaintAnchorRuns(D.Graphics graphics, IEnumerable<AxisRun> runs, D.Brush fill, D.Pen outline,
            double du, double dv, double sx, double sy)
        {
            foreach (AxisRun run in runs)
            {
                double left = vertical ? run.Row * TransverseStep : run.A / 304800.0;
                double rightEdge = vertical ? (run.Row + 1L) * TransverseStep : run.B / 304800.0;
                double bottom = vertical ? run.A / 304800.0 : run.Row * TransverseStep;
                double top = vertical ? run.B / 304800.0 : (run.Row + 1L) * TransverseStep;
                float x = (float)((left + du - u0) * sx), y = (float)((v1 - top - dv) * sy);
                float width = (float)((rightEdge - left) * sx), height = (float)((top - bottom) * sy);
                graphics.FillRectangle(fill, x, y, width, height);
                graphics.DrawRectangle(outline, x, y, width, height);
            }
        }

        void PaintSelectedAnchorage(D.Graphics graphics, Zone zone, double sx, double sy)
        {
            var extensions = zone.PreviewExtensions ??
                (zone.PreviewExtensions = AnchorageExtensions(AnchorRuns(zone), Expand(zone.Cells, 0, vertical)));
            double du = (zone.Origin - origin).DotProduct(right), dv = (zone.Origin - origin).DotProduct(up);
            using (var fill = new D.SolidBrush(D.Color.FromArgb(210, 255, 187, 59)))
            using (var outline = new D.Pen(D.Color.FromArgb(119, 62, 0), 2.5f))
            {
                outline.DashStyle = System.Drawing.Drawing2D.DashStyle.Dash;
                PaintAnchorRuns(graphics, extensions, fill, outline, du, dv, sx, sy);
            }
        }

        void DrawAboveScale(D.Graphics graphics, double sx, double sy, float cellWidth, float cellHeight)
        {
            if (aboveScale.Count == 0 || mosaicSource == null) return;
            var style = mosaicSource.AboveScaleStyle;
            if (style == null || legendSelection != null && !legendSelection.IncludesStyle(style)) return;
            XYZ offset = MosaicOrigin() - origin;
            double du = offset.DotProduct(right), dv = offset.DotProduct(up);
            int rgb = style.Rgb;
            using (var brush = new D.SolidBrush(D.Color.FromArgb(rgb | unchecked((int)0xb0000000))))
                foreach (P cell in aboveScale)
                    graphics.FillRectangle(brush, (float)((cell.X * CellX(vertical) + du - u0) * sx),
                        (float)((v1 - (cell.Y + 1) * CellY(vertical) - dv) * sy), cellWidth, cellHeight);
        }

        void PaintHover(D.Graphics graphics, Zone zone, double sx, double sy)
        {
            PaintZoneOutline(graphics, zone, sx, sy, D.Color.FromArgb(24, 45, 67), 4);
            PaintZoneOutline(graphics, zone, sx, sy, D.Color.White, 2);
            string text;
            if (zone.DxfStyle != null)
                text = zone.DxfStyle.Diameter == 0 ? zone.DxfStyle.Caption :
                    "Слой " + zone.DxfStyle.Number + "  ·  Ø" + zone.DxfStyle.Diameter;
            else
                text = (zone.FromOriginal ? MosaicBrushStyle.SavedCaption(SelectedType) : null) ?? ZoneLabel(zone.Draft ?? zone);
            var font = D.SystemFonts.MessageBoxFont;
            var size = graphics.MeasureString(text, font);
            int width = (int)Math.Ceiling(size.Width) + 24, height = (int)Math.Ceiling(size.Height) + 10;
            int left = hoverPoint.X + 16, top = hoverPoint.Y + 18;
            if (left + width >= ClientSize.Width) left = hoverPoint.X - width - 8;
            if (top + height >= ClientSize.Height) top = hoverPoint.Y - height - 8;
            if (sidebar.Bounds.IntersectsWith(new D.Rectangle(left, top, width, height))) left = sidebar.Right + 6;
            var box = new D.Rectangle(Math.Max(4, left), Math.Max(4, top), width, height);
            graphics.FillRectangle(D.Brushes.White, box);
            graphics.DrawRectangle(D.Pens.DarkSlateGray, box);
            using (var color = new D.SolidBrush(TypeColor(zone.DxfStyle)))
                graphics.FillRectangle(color, box.Left + 4, box.Top + 4, 7, height - 8);
            graphics.DrawString(text, font, D.Brushes.Black, box.Left + 15, box.Top + 4);
        }

        void PaintZoneOutline(D.Graphics graphics, Zone zone, double sx, double sy, D.Color color, float lineWidth)
        {
            double du = (zone.Origin - origin).DotProduct(right), dv = (zone.Origin - origin).DotProduct(up);
            float width = (float)(CellX(vertical) * sx), height = (float)(CellY(vertical) * sy);
            using (var pen = new D.Pen(color, lineWidth))
                foreach (P p in zone.Cells)
                {
                    float left = (float)((p.X * CellX(vertical) + du - u0) * sx);
                    float top = (float)((v1 - (p.Y + 1) * CellY(vertical) - dv) * sy);
                    float rightEdge = left + width, bottom = top + height;
                    if (!zone.Cells.Contains(new P(p.X - 1, p.Y))) graphics.DrawLine(pen, left, top, left, bottom);
                    if (!zone.Cells.Contains(new P(p.X + 1, p.Y))) graphics.DrawLine(pen, rightEdge, top, rightEdge, bottom);
                    if (!zone.Cells.Contains(new P(p.X, p.Y + 1))) graphics.DrawLine(pen, left, top, rightEdge, top);
                    if (!zone.Cells.Contains(new P(p.X, p.Y - 1))) graphics.DrawLine(pen, left, bottom, rightEdge, bottom);
                }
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
