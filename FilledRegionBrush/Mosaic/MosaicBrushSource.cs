using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.ExtensibleStorage;

namespace FilledRegionBrush.Mosaic
{
    internal sealed class MosaicBrushSource
    {
        public readonly string FilePath;
        public readonly MosaicFillGrid Grid;
        public readonly IReadOnlyList<MosaicBrushStyle> Styles;
        public readonly MosaicRebarScale Scale;
        public MosaicBrushStyle AboveScaleStyle
        {
            get { return Scale == null ? null : new MosaicBrushStyle(Styles[0].Key, Styles[0].Group, Scale.Bands.Last(), -1); }
        }
        private MosaicBrushSource(string path, MosaicFillGrid grid, List<MosaicBrushStyle> styles,
            MosaicRebarScale scale)
        {
            FilePath = path; Grid = grid; Styles = styles; Scale = scale;
        }

        public static MosaicBrushSource Load(Document doc, string path, Transform transform, XYZ origin, XYZ right, XYZ up,
            IEnumerable<MosaicBrushStyle> reserved, MosaicRebarScale scale = null, MosaicIndex index = null)
        {
            var mosaic = index ?? MosaicIndex.LoadForFill(path);
            if (mosaic.MatchedValueCount == 0 || mosaic.Ambiguous != 0)
                throw new InvalidDataException("В DXF не удалось однозначно связать подписи интенсивности с ячейками.");

            MosaicFillGrid grid = null;
            foreach (var unit in CoordinateMode.Supported)
            {
                double feetPerUnit = unit.FeetPerDxfUnit;
                Func<DxfPoint, DxfPoint> candidateProjection = p =>
                {
                    var point = transform.OfPoint(new XYZ(p.X * feetPerUnit, p.Y * feetPerUnit, 0)) - origin;
                    return new DxfPoint(point.DotProduct(right), point.DotProduct(up));
                };
                var candidate = scale == null ? MosaicFillGrid.TryCreate(mosaic, candidateProjection) :
                    MosaicFillGrid.CreateWithBands(mosaic, candidateProjection, scale.Bands, true) ??
                    MosaicFillGrid.Resample(mosaic, candidateProjection, scale.Bands);
                if (candidate == null) continue;
                if (grid != null) throw new InvalidDataException("Масштаб подложки определился неоднозначно.");
                grid = candidate;
            }
            if (grid == null)
                throw new InvalidDataException("Не найдена сетка DXF 300 × 300 мм, параллельная осям плана. Проверьте масштаб и поворот подложки.");

            return Build(doc, path, mosaic, grid, scale, reserved);
        }

        private static MosaicBrushSource Build(Document doc, string path, MosaicIndex mosaic, MosaicFillGrid grid,
            MosaicRebarScale scale, IEnumerable<MosaicBrushStyle> reserved)
        {
            if (scale == null && mosaic.Palette.Bands.Count < 2)
                throw new InvalidDataException("В DXF нужна шкала layer_result_palette либо загруженная шкала ЛИРА.");
            string signature = scale == null ? string.Join(";", mosaic.Palette.Bands.Select(b =>
                b.From.ToString(CultureInfo.InvariantCulture) + ":" + b.To.ToString(CultureInfo.InvariantCulture) + ":" + b.Rgb)) :
                "SHK|" + scale.Identity;
            string data = Path.GetFullPath(path).ToUpperInvariant() + "|" + signature;
            string key;
            using (var sha = SHA256.Create()) key = Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(data)));
            int group = MosaicBrushStyle.FindGroup(doc, key, reserved);
            var styles = new List<MosaicBrushStyle>();
            if (scale == null)
                styles.AddRange(mosaic.Palette.Bands.Skip(1).Select(b => new MosaicBrushStyle(key, group, b)));
            else
            {
                foreach (var band in scale.Bands)
                {
                    var diameters = scale.WorkingIntervals[band.Number - 1].Diameters;
                    for (int i = 1; i < diameters.Length; i++)
                    {
                        int layer = i + 1, diameter = diameters[i];
                        if (styles.Any(style => style.Number == layer && style.Diameter == diameter)) continue;
                        styles.Add(new MosaicBrushStyle(key, group, band, layer, diameter));
                    }
                }
            }
            if (styles.Count == 0) throw new InvalidDataException("В шкале нет слоёв дополнительного армирования.");
            return new MosaicBrushSource(path, grid, styles, scale);
        }
    }

    internal sealed class MosaicBrushStyle
    {
        private static readonly Guid SchemaId = new Guid("9feecb7b-d632-4946-8cf8-aa9e91c338f9");
        private const string OwnerField = "MosaicKey";
        public readonly string Key;
        public readonly int Group, Number, Rgb, Diameter;
        public readonly decimal From, To;
        public string Caption
        { get { return Number < 0 ? "Свыше шкалы" : Diameter == 0 ? "Слой " + Number : "Ф" + Diameter + " — слой " + Number; } }
        public string Name { get { return Group.ToString(CultureInfo.InvariantCulture) + "_" + Caption; } }

        public MosaicBrushStyle(string key, int group, MosaicPalette.Band band, int layer = 0, int diameter = 0)
        {
            Key = key; Group = group; Number = layer == 0 ? band.Number : layer;
            Rgb = band.Rgb; From = band.From; To = band.To; Diameter = diameter;
        }

        private static string Owner(FilledRegionType type)
        {
            var schema = Schema.Lookup(SchemaId);
            if (schema == null) return null;
            var entity = type.GetEntity(schema);
            return entity.IsValid() ? entity.Get<string>(schema.GetField(OwnerField)) : null;
        }

        private static int GroupOf(string name)
        {
            int split = name.IndexOf('_');
            int group;
            if (split <= 0 || !int.TryParse(name.Substring(0, split), out group) || group < 100) return 0;
            string caption = name.Substring(split + 1);
            return System.Text.RegularExpressions.Regex.IsMatch(caption, @"\A(?:(?:Слой|Ф[0-9]+ — слой) [0-9]+|Свыше шкалы)\z") ? group : 0;
        }

        public static bool IsSavedType(FilledRegionType type)
        { return GroupOf(type.Name) != 0 || !string.IsNullOrEmpty(Owner(type)); }

        public static string SavedCaption(FilledRegionType type)
        { return GroupOf(type.Name) == 0 ? null : type.Name.Substring(type.Name.IndexOf('_') + 1); }

        public static int? SavedRgb(FilledRegionType type)
        {
            if (!IsSavedType(type)) return null;
            var color = type.ForegroundPatternColor;
            if (color == null || !color.IsValid) return null;
            return (color.Red << 16) | (color.Green << 8) | color.Blue;
        }

        public static int FindGroup(Document doc, string key, IEnumerable<MosaicBrushStyle> reserved)
        {
            var staged = reserved.FirstOrDefault(style => style.Key == key);
            if (staged != null) return staged.Group;
            var types = new FilteredElementCollector(doc).OfClass(typeof(FilledRegionType)).Cast<FilledRegionType>().ToList();
            int existing = types.Where(t => GroupOf(t.Name) >= 100 && Owner(t) == key).Select(t => GroupOf(t.Name)).DefaultIfEmpty(0).Min();
            if (existing != 0) return existing;
            var categories = doc.Settings.Categories.get_Item(BuiltInCategory.OST_Lines).SubCategories.Cast<Category>();
            return 1 + types.Select(t => GroupOf(t.Name)).Concat(categories.Select(c => GroupOf(c.Name)))
                .Concat(reserved.Select(s => s.Group)).Concat(new[] { 99 }).Max();
        }

        public FilledRegionType EnsureType(Document doc, FilledRegionType template)
        {
            var type = new FilteredElementCollector(doc).OfClass(typeof(FilledRegionType)).Cast<FilledRegionType>()
                .FirstOrDefault(t => string.Equals(t.Name, Name, StringComparison.OrdinalIgnoreCase));
            if (type != null)
            {
                if (Owner(type) != Key) throw new InvalidOperationException("Тип «" + Name + "» уже занят другой мозаикой.");
                return type;
            }
            type = (FilledRegionType)template.Duplicate(Name);
            if (type.ForegroundPatternId == ElementId.InvalidElementId)
            {
                var solid = new FilteredElementCollector(doc).OfClass(typeof(FillPatternElement)).Cast<FillPatternElement>()
                    .FirstOrDefault(p => p.GetFillPattern().IsSolidFill && p.GetFillPattern().Target == FillPatternTarget.Drafting);
                if (solid != null) type.ForegroundPatternId = solid.Id;
            }
            type.ForegroundPatternColor = Color();
            var schema = Schema.Lookup(SchemaId);
            if (schema == null)
            {
                var builder = new SchemaBuilder(SchemaId);
                builder.SetSchemaName("FilledRegionMosaicStyleV1");
                builder.SetReadAccessLevel(AccessLevel.Public);
                builder.SetWriteAccessLevel(AccessLevel.Public);
                builder.AddSimpleField(OwnerField, typeof(string));
                schema = builder.Finish();
            }
            var entity = new Entity(schema);
            entity.Set<string>(schema.GetField(OwnerField), Key);
            type.SetEntity(entity);
            return type;
        }

        public ElementId EnsureLineStyle(Document doc, string linePattern)
        {
            var lines = doc.Settings.Categories.get_Item(BuiltInCategory.OST_Lines);
            var category = lines.SubCategories.Cast<Category>().FirstOrDefault(c => c.Name == Name);
            if (category == null)
            {
                category = doc.Settings.Categories.NewSubcategory(lines, Name);
                category.LineColor = Color();
                category.SetLineWeight(4, GraphicsStyleType.Projection);
                var pattern = new FilteredElementCollector(doc).OfClass(typeof(LinePatternElement)).Cast<LinePatternElement>()
                    .FirstOrDefault(p => p.Name == linePattern);
                if (pattern != null) category.SetLinePatternId(pattern.Id, GraphicsStyleType.Projection);
            }
            return category.GetGraphicsStyle(GraphicsStyleType.Projection).Id;
        }

        private Color Color() { return new Color((byte)(Rgb >> 16), (byte)(Rgb >> 8), (byte)Rgb); }
    }
}
