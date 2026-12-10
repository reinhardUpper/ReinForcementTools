using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Windows.Forms;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Selection;

namespace MosaicValuePicker
{
    public sealed class App : IExternalApplication
    {
        public Result OnStartup(UIControlledApplication application)
        {
            const string tabName = "Рисование штриховки";
            try { application.CreateRibbonTab(tabName); }
            catch (Autodesk.Revit.Exceptions.ArgumentException) { }
            var panel = application.GetRibbonPanels(tabName)
                .FirstOrDefault(item => item.Name == "Мозаика ЛИРА")
                ?? application.CreateRibbonPanel(tabName, "Мозаика ЛИРА");
            panel.AddItem(new PushButtonData(
                "MosaicValuePicker.Pick",
                "Значение\nмозаики",
                Assembly.GetExecutingAssembly().Location,
                typeof(PickMosaicValueCommand).FullName)
            {
                ToolTip = "Показать значение конечного элемента из DXF ЛИРА-САПР по точке на плане"
            });
            panel.AddItem(new PushButtonData(
                "MosaicValuePicker.Average",
                "Среднее\nпо линии",
                Assembly.GetExecutingAssembly().Location,
                typeof(AverageMosaicCommand).FullName)
            {
                ToolTip = "Показать число пересечённых ячеек и среднюю интенсивность армирования"
            });
            return Result.Succeeded;
        }

        public Result OnShutdown(UIControlledApplication application) { return Result.Succeeded; }
    }

    [Transaction(TransactionMode.Manual)]
    public sealed class PickMosaicValueCommand : IExternalCommand
    {
        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            try
            {
                var uiDoc = commandData.Application.ActiveUIDocument;
                if (uiDoc == null) { message = "Нет открытого документа."; return Result.Failed; }
                if (!(uiDoc.ActiveView is ViewPlan))
                {
                    TaskDialog.Show("Мозаика ЛИРА", "Откройте план плиты и запустите команду снова.");
                    return Result.Cancelled;
                }

                var import = MosaicSource.PickImport(uiDoc);
                if (import == null) { message = "Не выбран экземпляр DXF."; return Result.Failed; }

                var mosaic = MosaicSource.OpenOriginalDxf();
                if (mosaic == null) return Result.Cancelled;
                if (mosaic.MatchedValueCount == 0 || mosaic.Unmatched != 0 || mosaic.Ambiguous != 0)
                {
                    message = string.Format(CultureInfo.InvariantCulture,
                        "Связь подписей и граней не однозначна: пропущено {0}, неоднозначно {1}.",
                        mosaic.Unmatched, mosaic.Ambiguous);
                    TaskDialog.Show("Мозаика ЛИРА", message);
                    return Result.Failed;
                }

                TaskDialog.Show("Мозаика ЛИРА",
                    string.Format(CultureInfo.InvariantCulture,
                    "Найдено {0} граней и {1} подписей. Щёлкайте внутри ячеек на плане; Esc завершает команду.",
                    mosaic.Faces.Count, mosaic.ValueCount));

                // Revit stores model coordinates in feet. Depending on CAD import settings,
                // GetTotalTransform().Inverse can return either source coordinates or feet.
                // For this DXF the two possibilities are distinguishable by its bounds.
                var modes = CoordinateMode.Supported;
                CoordinateMode chosenMode = null;
                while (true)
                {
                    XYZ picked;
                    try
                    {
                        picked = uiDoc.Selection.PickPoint(ObjectSnapTypes.None,
                            "Щёлкните внутри ячейки мозаики; Esc — завершить");
                    }
                    catch (Autodesk.Revit.Exceptions.OperationCanceledException)
                    {
                        return Result.Succeeded;
                    }

                    // Read the transform for every click so a moved or rotated CAD instance
                    // is never handled with a stale placement.
                    var local = import.GetTotalTransform().Inverse.OfPoint(picked);
                    var candidates = new List<ModeHit>();
                    foreach (var mode in chosenMode == null ? modes : new[] { chosenMode })
                    {
                        var hits = mosaic.Find(local.X / mode.FeetPerDxfUnit,
                            local.Y / mode.FeetPerDxfUnit);
                        if (hits.Count > 0) candidates.Add(new ModeHit(mode, hits));
                    }

                    if (candidates.Count == 1) chosenMode = candidates[0].Mode;
                    var output = new StringBuilder();
                    if (candidates.Count == 0)
                    {
                        output.AppendLine("В этой точке грань DXF не найдена.");
                        output.AppendFormat(CultureInfo.InvariantCulture,
                            "Локальная точка Revit: X={0:F4}, Y={1:F4} фут.", local.X, local.Y);
                        output.AppendLine();
                        output.AppendLine("Проверьте, что выбран тот же DXF и его единицы/масштаб при вставке.");
                    }
                    else if (candidates.Count > 1)
                    {
                        output.AppendLine("Масштаб подложки неоднозначен. Результат не выбран.");
                        foreach (var candidate in candidates)
                            output.AppendLine(candidate.Mode.Name + ": " + FormatHits(candidate.Hits));
                    }
                    else
                    {
                        var candidate = candidates[0];
                        output.AppendLine(candidate.Mode.Name);
                        if (candidate.Hits.Count != 1 || candidate.Hits[0].OnBoundary)
                            output.AppendLine("Точка на границе: значение неоднозначно.");
                        output.AppendLine(FormatHits(candidate.Hits));
                    }
                    TaskDialog.Show("Значение мозаики", output.ToString());
                }
            }
            catch (Autodesk.Revit.Exceptions.OperationCanceledException) { return Result.Cancelled; }
            catch (Exception exception) { message = exception.Message; return Result.Failed; }
        }

        private static string FormatHits(IEnumerable<FaceHit> hits)
        {
            return string.Join(Environment.NewLine, hits.Select(hit =>
                "Элемент " + (hit.Face.ElementId ?? "?") + ": " + hit.Face.Value));
        }
    }

    internal static class MosaicSource
    {
        public static ImportInstance PickImport(UIDocument uiDoc)
        {
            var selectedImport = uiDoc.Selection.GetElementIds()
                .Select(id => uiDoc.Document.GetElement(id))
                .OfType<ImportInstance>().FirstOrDefault();
            if (selectedImport != null) return selectedImport;

            var reference = uiDoc.Selection.PickObject(
                ObjectType.Element, new CadInstanceFilter(), "Выберите размещённый DXF на плане");
            return uiDoc.Document.GetElement(reference) as ImportInstance;
        }

        public static MosaicIndex OpenOriginalDxf()
        {
            using (var dialog = new OpenFileDialog())
            {
                dialog.Title = "Выберите исходный DXF этой подложки";
                dialog.Filter = "DXF (*.dxf)|*.dxf";
                dialog.RestoreDirectory = true;
                return dialog.ShowDialog() == DialogResult.OK ? MosaicIndex.Load(dialog.FileName) : null;
            }
        }

        private sealed class CadInstanceFilter : ISelectionFilter
        {
            public bool AllowElement(Element element) { return element is ImportInstance; }
            public bool AllowReference(Reference reference, XYZ position) { return false; }
        }
    }

    internal sealed class CoordinateMode
    {
        public static readonly CoordinateMode[] Supported =
        {
            new CoordinateMode("координаты DXF", 1.0),
            new CoordinateMode("DXF в метрах", 3.280839895013123),
            new CoordinateMode("DXF в миллиметрах", 0.003280839895013123)
        };

        public readonly string Name;
        public readonly double FeetPerDxfUnit;
        public CoordinateMode(string name, double feetPerDxfUnit)
        { Name = name; FeetPerDxfUnit = feetPerDxfUnit; }
    }

    internal sealed class ModeHit
    {
        public readonly CoordinateMode Mode;
        public readonly List<FaceHit> Hits;
        public ModeHit(CoordinateMode mode, List<FaceHit> hits) { Mode = mode; Hits = hits; }
    }

    internal sealed class FaceHit
    {
        public readonly Face Face;
        public readonly bool OnBoundary;
        public FaceHit(Face face, bool onBoundary) { Face = face; OnBoundary = onBoundary; }
    }

    internal sealed class Face
    {
        public readonly List<DxfPoint> Vertices;
        public readonly DxfPoint Center;
        public readonly double MinX, MaxX, MinY, MaxY;
        public string ElementId;
        public string Value;

        public Face(List<DxfPoint> vertices)
        {
            Vertices = vertices;
            Center = new DxfPoint(vertices.Average(p => p.X), vertices.Average(p => p.Y));
            MinX = vertices.Min(p => p.X);
            MaxX = vertices.Max(p => p.X);
            MinY = vertices.Min(p => p.Y);
            MaxY = vertices.Max(p => p.Y);
        }

        public bool Contains(double x, double y, out bool onBoundary)
        {
            const double tolerance = 1e-8;
            bool inside = false;
            onBoundary = false;
            for (int i = 0, j = Vertices.Count - 1; i < Vertices.Count; j = i++)
            {
                var a = Vertices[j]; var b = Vertices[i];
                double cross = (x - a.X) * (b.Y - a.Y) - (y - a.Y) * (b.X - a.X);
                if (Math.Abs(cross) <= tolerance &&
                    x >= Math.Min(a.X, b.X) - tolerance && x <= Math.Max(a.X, b.X) + tolerance &&
                    y >= Math.Min(a.Y, b.Y) - tolerance && y <= Math.Max(a.Y, b.Y) + tolerance)
                    onBoundary = true;
                if ((a.Y > y) != (b.Y > y) &&
                    x < (b.X - a.X) * (y - a.Y) / (b.Y - a.Y) + a.X)
                    inside = !inside;
            }
            return inside || onBoundary;
        }
    }

    internal sealed class DxfPoint
    {
        public readonly double X;
        public readonly double Y;
        public DxfPoint(double x, double y) { X = x; Y = y; }
    }

    internal sealed class DxfText
    {
        public readonly DxfPoint Anchor;
        public readonly double Height;
        public readonly string Text;
        public DxfText(DxfPoint anchor, double height, string text)
        { Anchor = anchor; Height = height; Text = text; }

        public static bool TryParseDecimal(string text, out decimal value)
        {
            return decimal.TryParse(text == null ? null : text.Replace(',', '.'), NumberStyles.Float,
                CultureInfo.InvariantCulture, out value);
        }
    }

    internal sealed class MosaicIndex
    {
        public readonly List<Face> Faces = new List<Face>();
        public int ValueCount { get; private set; }
        public int MatchedValueCount { get; private set; }
        public int Unmatched { get; private set; }
        public int Ambiguous { get; private set; }
        public MosaicPalette Palette { get; private set; }

        public static MosaicIndex Load(string path)
        {
            var index = new MosaicIndex();
            var values = new List<DxfText>();
            var ids = new List<DxfText>();
            var palette = new MosaicPalette.Reader();
            string section = null;
            bool sectionNameNext = false;
            string type = null;
            var groups = new List<KeyValuePair<int, string>>();
            using (var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var reader = new StreamReader(source, Encoding.Default, true))
            {
                string codeLine;
                while ((codeLine = reader.ReadLine()) != null)
                {
                    string value = reader.ReadLine();
                    if (value == null) throw new InvalidDataException("Неполная пара DXF в конце файла.");
                    int code;
                    if (!int.TryParse(codeLine.Trim(), NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out code)) continue;
                    if (code == 0)
                    {
                        Flush(index, values, ids, palette, type, groups);
                        groups.Clear(); type = null;
                        if (value == "SECTION") { sectionNameNext = true; section = null; }
                        else if (value == "ENDSEC") section = null;
                        else if (section == "ENTITIES" || (section == "TABLES" && value == "LAYER")) type = value;
                    }
                    else if (sectionNameNext && code == 2)
                    {
                        section = value.Trim();
                        sectionNameNext = false;
                    }
                    else if (type != null) groups.Add(new KeyValuePair<int, string>(code, value));
                }
            }
            Flush(index, values, ids, palette, type, groups);
            index.Palette = palette.Build();
            index.ValueCount = values.Count;
            index.PairValues(values);
            if (ids.Count == index.Faces.Count)
            {
                for (int i = 0; i < ids.Count; i++)
                    if (Distance(ids[i].Anchor, index.Faces[i].Center) < 0.001)
                        index.Faces[i].ElementId = ids[i].Text;
            }
            return index;
        }

        private static void Flush(MosaicIndex index, List<DxfText> values,
            List<DxfText> ids, MosaicPalette.Reader palette, string type, List<KeyValuePair<int, string>> groups)
        {
            if (type == null) return;
            if (type == "LAYER")
            {
                palette.ReadLayer(code => Text(groups, code));
                return;
            }
            string layer = Text(groups, 8);
            if (string.Equals(layer.Trim(), MosaicPalette.LayerName, StringComparison.OrdinalIgnoreCase))
            {
                palette.ReadEntity(type, code => Text(groups, code));
            }
            else if (type == "3DFACE" && layer == "layer_elements")
            {
                var vertices = new List<DxfPoint>();
                for (int i = 0; i < 4; i++)
                {
                    var point = new DxfPoint(Number(groups, 10 + i), Number(groups, 20 + i));
                    if (!vertices.Any(other => Distance(other, point) < 1e-9)) vertices.Add(point);
                }
                if (vertices.Count >= 3) index.Faces.Add(new Face(vertices));
            }
            else if (type == "TEXT" && (layer == "layer_result_values" || layer == "layer_elements_ids"))
            {
                var item = new DxfText(TextAnchor(groups),
                    Number(groups, 40), Text(groups, 1).Trim());
                if (layer == "layer_result_values") values.Add(item); else ids.Add(item);
            }
        }

        private void PairValues(List<DxfText> values)
        {
            var buckets = new Dictionary<string, List<Face>>();
            foreach (var face in Faces)
            {
                string key = Key(face.Center.X, face.Center.Y);
                List<Face> bucket;
                if (!buckets.TryGetValue(key, out bucket)) buckets[key] = bucket = new List<Face>();
                bucket.Add(face);
            }
            var pairs = new Dictionary<Face, string>();
            foreach (var text in values)
            {
                decimal number;
                if (!DxfText.TryParseDecimal(text.Text, out number))
                {
                    Unmatched++;
                    continue;
                }
                bool ambiguous;
                var face = FindCenter(buckets, text.Anchor.X - text.Height, text.Anchor.Y - text.Height, out ambiguous);
                if (ambiguous || (face != null && pairs.ContainsKey(face))) Ambiguous++;
                else if (face == null) Unmatched++;
                else pairs.Add(face, text.Text);
            }

            // Edited files can have smaller, translated labels. Accept a common offset only if
            // every numeric label maps to a distinct face center across the entire mosaic.
            Dictionary<Face, string> translated;
            if (pairs.Count != values.Count && TryPairTranslated(values, buckets, out translated))
            {
                pairs = translated;
                Unmatched = 0;
                Ambiguous = 0;
            }

            foreach (var pair in pairs) pair.Key.Value = pair.Value;
            MatchedValueCount = pairs.Count;
        }

        private bool TryPairTranslated(List<DxfText> values, Dictionary<string, List<Face>> buckets,
            out Dictionary<Face, string> pairs)
        {
            pairs = null;
            if (Faces.Count == 0 || values.Count != Faces.Count) return false;

            double offsetX = values.Min(text => text.Anchor.X) - Faces.Min(face => face.Center.X);
            double offsetY = values.Min(text => text.Anchor.Y) - Faces.Min(face => face.Center.Y);
            var mapped = new Dictionary<Face, string>();
            foreach (var text in values)
            {
                decimal number;
                if (!DxfText.TryParseDecimal(text.Text, out number)) return false;
                bool ambiguous;
                var face = FindCenter(buckets, text.Anchor.X - offsetX, text.Anchor.Y - offsetY, out ambiguous);
                if (face == null || ambiguous || mapped.ContainsKey(face)) return false;
                mapped.Add(face, text.Text);
            }
            pairs = mapped;
            return true;
        }

        private static Face FindCenter(Dictionary<string, List<Face>> buckets, double x, double y, out bool ambiguous)
        {
            const double toleranceSquared = 0.001 * 0.001;
            int bx = (int)Math.Round(x * 100), by = (int)Math.Round(y * 100);
            Face match = null;
            ambiguous = false;
            for (int dx = -1; dx <= 1; dx++) for (int dy = -1; dy <= 1; dy++)
            {
                List<Face> bucket;
                if (!buckets.TryGetValue((bx + dx) + "," + (by + dy), out bucket)) continue;
                foreach (var face in bucket)
                {
                    double deltaX = face.Center.X - x, deltaY = face.Center.Y - y;
                    if (deltaX * deltaX + deltaY * deltaY > toleranceSquared) continue;
                    if (match != null) { ambiguous = true; return null; }
                    match = face;
                }
            }
            return match;
        }

        public List<FaceHit> Find(double x, double y)
        {
            var hits = new List<FaceHit>();
            foreach (var face in Faces)
            {
                bool boundary;
                if (face.Contains(x, y, out boundary)) hits.Add(new FaceHit(face, boundary));
            }
            return hits;
        }

        private static string Key(double x, double y)
        {
            return Math.Round(x * 100) + "," + Math.Round(y * 100);
        }
        private static double Distance(DxfPoint a, DxfPoint b)
        { return Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y)); }
        private static string Text(List<KeyValuePair<int, string>> groups, int code)
        { return groups.Where(pair => pair.Key == code).Select(pair => pair.Value).FirstOrDefault() ?? ""; }
        private static DxfPoint TextAnchor(List<KeyValuePair<int, string>> groups)
        {
            int horizontal, vertical;
            int.TryParse(Text(groups, 72), out horizontal);
            int.TryParse(Text(groups, 73), out vertical);
            double x, y;
            if ((horizontal != 0 || vertical != 0) &&
                double.TryParse(Text(groups, 11), NumberStyles.Float, CultureInfo.InvariantCulture, out x) &&
                double.TryParse(Text(groups, 21), NumberStyles.Float, CultureInfo.InvariantCulture, out y))
                return new DxfPoint(x, y);
            return new DxfPoint(Number(groups, 10), Number(groups, 20));
        }
        private static double Number(List<KeyValuePair<int, string>> groups, int code)
        {
            double number;
            if (!double.TryParse(Text(groups, code), NumberStyles.Float,
                CultureInfo.InvariantCulture, out number))
                throw new InvalidDataException("Нет числового кода DXF " + code + ".");
            return number;
        }
    }
}
