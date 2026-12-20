using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Forms;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Selection;

namespace FilledRegionBrush.Mosaic
{
    internal sealed class MosaicSource
    {
        private static readonly ConditionalWeakTable<Document, Dictionary<string, Binding>> SessionChoices =
            new ConditionalWeakTable<Document, Dictionary<string, Binding>>();
        public readonly ImportInstance Import;
        public readonly string FilePath;
        private readonly string linkIdentity;

        private MosaicSource(ImportInstance import, string filePath, string linkIdentity)
        { Import = import; FilePath = filePath; this.linkIdentity = linkIdentity; }

        public static MosaicSource Choose(UIDocument uiDoc, ViewPlan view, bool change = false, string pathHint = null,
            string chosenFile = null)
        {
            var remembered = ReadBinding(view);
            var import = FindImport(uiDoc, view, remembered, change);
            if (import == null)
            {
                var reference = uiDoc.Selection.PickObject(ObjectType.Element, new CadInstanceFilter(view),
                    "Выберите размещённый DXF на плане");
                import = view.Document.GetElement(reference) as ImportInstance;
                if (import == null) return null;
            }

            var known = change ? null : ResolveFile(import, remembered, chosenFile);
            if (known != null) return known;
            string linkedPath = LinkedPath(import);
            string path = PickDxfPath(linkedPath ?? remembered?.Path ?? pathHint);
            return path == null ? null : new MosaicSource(import, path, linkedPath ?? TypeName(import));
        }

        public static MosaicSource KnownOnView(UIDocument uiDoc, ViewPlan view, out string unavailableLink)
        {
            var remembered = ReadBinding(view);
            var import = FindImport(uiDoc, view, remembered, false);
            var source = import == null ? null : ResolveFile(import, remembered, null);
            unavailableLink = source == null && import != null && import.IsLinked
                ? LinkedPath(import) ?? TypeName(import) : null;
            return source;
        }

        private static ImportInstance FindImport(UIDocument uiDoc, ViewPlan view, Binding remembered, bool change)
        {
            using (var collector = new FilteredElementCollector(view.Document, view.Id))
            {
                var placed = collector.OfClass(typeof(ImportInstance)).Cast<ImportInstance>()
                    .Where(i => IsOnPlan(i, view)).ToList();
                var dxf = placed.Where(i => IsDxf(LinkedPath(i)) || IsDxf(TypeName(i)) ||
                    IsDxf(i.Category?.Name)).ToList();
                var links = dxf.Where(i => i.IsLinked).ToList();
                var candidates = links.Count > 0 ? links : dxf;
                if (candidates.Count == 1) return candidates[0];
                if (candidates.Count == 0 && placed.Count == 1 && !Path.HasExtension(TypeName(placed[0])))
                    return placed[0];
                if (change) return null;

                var ids = uiDoc.Selection.GetElementIds();
                var selected = candidates.Where(i => ids.Contains(i.Id)).ToList();
                if (selected.Count == 1) return selected[0];
                return remembered == null ? null : candidates.FirstOrDefault(i => i.UniqueId == remembered.ImportId);
            }
        }

        private static bool ReadableDxf(string path)
        {
            if (!IsDxf(path) || !File.Exists(path)) return false;
            try
            {
                using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    return file.Length > 0;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            { return false; }
        }

        private static MosaicSource ResolveFile(ImportInstance import, Binding remembered, string chosenFile)
        {
            string linkedPath = LinkedPath(import);
            string identity = linkedPath ?? TypeName(import);
            if (ReadableDxf(chosenFile)) return new MosaicSource(import, chosenFile, identity);
            if (import.IsLinked)
                return ReadableDxf(linkedPath) ? new MosaicSource(import, linkedPath, identity) : null;
            if (remembered != null && remembered.Matches(import, identity) && ReadableDxf(remembered.Path))
                return new MosaicSource(import, remembered.Path, identity);
            return null;
        }

        public void Remember(ViewPlan view)
        {
            string path = BindingPath(view);
            var previous = ReadBinding(view);
            if (previous != null && previous.Matches(Import, linkIdentity) && previous.Path == FilePath &&
                (path == null || File.Exists(path))) return;

            var choice = new Binding(Import.UniqueId, linkIdentity, FilePath);
            SessionChoices.GetOrCreateValue(view.Document)[view.UniqueId] = choice;
            if (path == null) return;

            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllLines(temporary, new[] { choice.ImportId, choice.Identity, choice.Path });
                if (File.Exists(path)) File.Replace(temporary, path, null);
                else File.Move(temporary, path);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            { Debug.WriteLine("GridBrush DXF: " + ex.Message); }
            finally
            {
                try { File.Delete(temporary); }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                { Debug.WriteLine("GridBrush DXF: " + ex.Message); }
            }
        }

        private static Binding ReadBinding(ViewPlan view)
        {
            var session = SessionChoices.GetOrCreateValue(view.Document);
            Binding choice;
            if (session.TryGetValue(view.UniqueId, out choice)) return choice;
            string path = BindingPath(view);
            if (path == null || !File.Exists(path)) return null;
            try
            {
                var lines = File.ReadAllLines(path);
                if (lines.Length != 3 || string.IsNullOrEmpty(lines[0]) || !IsDxf(lines[2])) return null;
                choice = new Binding(lines[0], lines[1], lines[2]);
                session[view.UniqueId] = choice;
                return choice;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            { Debug.WriteLine("GridBrush DXF: " + ex.Message); return null; }
        }

        private static string BindingPath(ViewPlan view)
        {
            string modelPath = view.Document.PathName;
            if (string.IsNullOrEmpty(modelPath)) return null;
            string key = modelPath.ToUpperInvariant() + "|" + view.UniqueId;
            using (var sha = SHA256.Create())
            {
                string name = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(key))).Replace("-", "");
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "FilledRegionGridBrush", "MosaicSources", name + ".txt");
            }
        }

        private static bool IsOnPlan(ImportInstance import, ViewPlan view)
        {
            if (view.AreImportCategoriesHidden || import.IsHidden(view)) return false;
            if (import.ViewSpecific && !import.OwnerViewId.Equals(view.Id) &&
                !import.OwnerViewId.Equals(view.GetPrimaryViewId())) return false;
            if (view.IsTemporaryHideIsolateActive() &&
                !view.IsElementVisibleInTemporaryViewMode(TemporaryViewMode.TemporaryHideIsolate, import.Id)) return false;
            var category = import.Category;
            if (category == null) return true;
            if (view.GetCategoryHidden(category.Id)) return false;
            var layers = category.SubCategories;
            return layers.Size == 0 || layers.Cast<Category>().Any(layer => !view.GetCategoryHidden(layer.Id));
        }

        private static string TypeName(ImportInstance import)
        { return import.Document.GetElement(import.GetTypeId())?.Name ?? string.Empty; }

        private static string LinkedPath(ImportInstance import)
        {
            if (!import.IsLinked) return null;
            var type = import.Document.GetElement(import.GetTypeId());
            if (type == null) return null;
            try
            {
                using (var reference = ExternalFileUtils.GetExternalFileReference(import.Document, type.Id))
                {
                    using (var path = reference?.GetAbsolutePath())
                    {
                        string absolute = path == null ? null : ModelPathUtils.ConvertModelPathToUserVisiblePath(path);
                        if (!string.IsNullOrEmpty(absolute)) return absolute;
                    }
                    using (var path = reference?.GetPath())
                    {
                        if (path == null) return null;
                        string saved = ModelPathUtils.ConvertModelPathToUserVisiblePath(path);
                        if (Path.IsPathRooted(saved)) return saved;
                        string folder = Path.GetDirectoryName(import.Document.PathName);
                        return string.IsNullOrEmpty(folder) ? null : Path.GetFullPath(Path.Combine(folder, saved));
                    }
                }
            }
            catch (Autodesk.Revit.Exceptions.ArgumentException) { return null; }
            catch (Autodesk.Revit.Exceptions.InvalidOperationException) { return null; }
        }

        private static bool IsDxf(string path)
        { return path != null && path.EndsWith(".dxf", StringComparison.OrdinalIgnoreCase); }

        public static string PickDxfPath(string lastPath, IWin32Window owner = null)
        {
            using (var dialog = new OpenFileDialog())
            {
                dialog.Title = "Выберите исходный DXF этой подложки";
                dialog.Filter = "DXF (*.dxf)|*.dxf";
                dialog.RestoreDirectory = true;
                if (!string.IsNullOrWhiteSpace(lastPath))
                {
                    dialog.FileName = Path.GetFileName(lastPath);
                    string folder = Path.GetDirectoryName(lastPath);
                    if (Directory.Exists(folder)) dialog.InitialDirectory = folder;
                }
                var result = owner == null ? dialog.ShowDialog() : dialog.ShowDialog(owner);
                return result == DialogResult.OK ? dialog.FileName : null;
            }
        }

        private sealed class Binding
        {
            public readonly string ImportId, Identity, Path;
            public Binding(string importId, string identity, string path)
            { ImportId = importId; Identity = identity; Path = path; }

            public bool Matches(ImportInstance import, string identity)
            { return ImportId == import.UniqueId && string.Equals(Identity, identity, StringComparison.OrdinalIgnoreCase); }
        }

        private sealed class CadInstanceFilter : ISelectionFilter
        {
            private readonly ViewPlan view;
            public CadInstanceFilter(ViewPlan view) { this.view = view; }
            public bool AllowElement(Element element) { return element is ImportInstance import && IsOnPlan(import, view); }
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

    internal sealed class Face
    {
        public readonly List<DxfPoint> Vertices;
        public readonly DxfPoint Center;
        public readonly double MinX, MaxX, MinY, MaxY;
        public string ElementId;
        public string Value;
        public int? Rgb;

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
        public MosaicPalette LinePalette { get; private set; }

        public static MosaicIndex Load(string path)
        { return Load(path, false); }

        public static MosaicIndex LoadForFill(string path)
        { return Load(path, true); }

        private static MosaicIndex Load(string path, bool includeHiddenPalette)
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
            index.Palette = palette.Build(includeHiddenPalette);
            index.LinePalette = includeHiddenPalette ? palette.Build() : index.Palette;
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
                if (vertices.Count >= 3)
                {
                    var face = new Face(vertices);
                    int rgb;
                    if (int.TryParse(Text(groups, 420), NumberStyles.Integer, CultureInfo.InvariantCulture, out rgb)
                        && rgb >= 0 && rgb <= 0xffffff) face.Rgb = rgb;
                    index.Faces.Add(face);
                }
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
