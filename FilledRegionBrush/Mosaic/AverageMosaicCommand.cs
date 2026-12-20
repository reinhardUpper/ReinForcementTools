using System;
using System.Globalization;
using D = System.Drawing;
using System.Linq;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace FilledRegionBrush.Mosaic
{
    [Transaction(TransactionMode.ReadOnly)]
    public sealed class AverageMosaicCommand : IExternalCommand
    {
        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            try
            {
                var uiDoc = commandData.Application.ActiveUIDocument;
                var view = uiDoc == null ? null : uiDoc.ActiveView as ViewPlan;
                if (view == null)
                {
                    TaskDialog.Show("Среднее по линии", "Откройте план плиты и запустите команду снова.");
                    return Result.Cancelled;
                }

                var source = MosaicSource.Choose(uiDoc, view);
                if (source == null) return Result.Cancelled;
                var mosaic = MosaicIndex.Load(source.FilePath);
                if (mosaic.Faces.Count == 0 || mosaic.MatchedValueCount == 0 || mosaic.Ambiguous != 0)
                {
                    TaskDialog.Show("Среднее по линии", string.Format(CultureInfo.CurrentCulture,
                        "Не удалось надёжно прочитать подписи. Граней: {0}, подписей: {1}, сопоставлено: {2}. Выберите исходный DXF ЛИРА-САПР.",
                        mosaic.Faces.Count, mosaic.ValueCount, mosaic.MatchedValueCount));
                    return Result.Cancelled;
                }

                var window = uiDoc.GetOpenUIViews().FirstOrDefault(item => item.ViewId == view.Id);
                if (window == null)
                    throw new InvalidOperationException("Не удалось определить границы открытого плана.");

                var probe = new MosaicLineProbe(mosaic, source.Import.GetTotalTransform());
                source.Remember(view);
                var scale = FilledRegionGridBrushCommand.BrushSettings.Load().LoadScale();
                var editor = new MosaicLineEditor(window, view.RightDirection, view.UpDirection,
                    (start, end) => probe.CalculateWithScale(start, end, scale));
                editor.ShowOnPlan(commandData.Application.MainWindowHandle);
                return Result.Succeeded;
            }
            catch (Autodesk.Revit.Exceptions.OperationCanceledException)
            {
                return Result.Cancelled;
            }
            catch (Exception exception)
            {
                message = exception.Message;
                return Result.Failed;
            }
        }
    }

    internal sealed class MosaicLineProbe
    {
        private readonly MosaicIndex mosaic;
        private readonly Transform inverse;
        private CoordinateMode chosenMode;

        public MosaicLineProbe(MosaicIndex mosaic, Transform transform, CoordinateMode mode = null)
        {
            this.mosaic = mosaic;
            inverse = transform.Inverse;
            chosenMode = mode;
        }

        public D.Bitmap CellOutlines(D.Size size, XYZ topLeft, XYZ right, XYZ up, double sx, double sy)
        {
            var transform = inverse.Inverse;
            var mode = chosenMode;
            if (mode == null)
            {
                var widths = mosaic.Faces.Take(101).Select(f => {
                    var a = f.Vertices[0]; var b = f.Vertices[1];
                    return transform.OfVector(new XYZ(b.X - a.X, b.Y - a.Y, 0)).GetLength();
                }).OrderBy(w => w).ToList();
                if (widths.Count > 0)
                    mode = CoordinateMode.Supported.FirstOrDefault(m =>
                        Math.Abs(widths[widths.Count / 2] * m.FeetPerDxfUnit - MosaicFillGrid.CellSize) < 1.0 / 304.8);
            }
            if (mode == null || Math.Min(sx, sy) * MosaicFillGrid.CellSize < 6) return null;
            var delta = transform.Origin - topLeft;
            double x0 = delta.DotProduct(right) * sx, y0 = -delta.DotProduct(up) * sy;
            double xx = transform.BasisX.DotProduct(right) * sx * mode.FeetPerDxfUnit;
            double xy = transform.BasisY.DotProduct(right) * sx * mode.FeetPerDxfUnit;
            double yx = -transform.BasisX.DotProduct(up) * sy * mode.FeetPerDxfUnit;
            double yy = -transform.BasisY.DotProduct(up) * sy * mode.FeetPerDxfUnit;
            var image = new D.Bitmap(size.Width, size.Height);
            using (var g = D.Graphics.FromImage(image))
            using (var turquoise = new D.Pen(D.Color.LightSeaGreen))
            using (var red = new D.Pen(D.Color.Firebrick))
            {
                turquoise.DashStyle = red.DashStyle = System.Drawing.Drawing2D.DashStyle.DashDot;
                foreach (var face in mosaic.Faces)
                {
                    var points = face.Vertices.Select(p => new D.PointF((float)(x0 + xx*p.X + xy*p.Y),
                        (float)(y0 + yx*p.X + yy*p.Y))).ToArray();
                    if (points.Length < 3 || points.All(p => p.X < 0) || points.All(p => p.X > size.Width) ||
                        points.All(p => p.Y < 0) || points.All(p => p.Y > size.Height)) continue;
                    var color = D.Color.FromArgb(face.Rgb ?? 0);
                    bool cyan = color.GetHue() >= 150 && color.GetHue() <= 200 && color.GetSaturation() > 0.2;
                    g.DrawPolygon(cyan ? red : turquoise, points);
                }
            }
            return image;
        }

        public bool HasValues { get { return mosaic.MatchedValueCount > 0 && mosaic.Ambiguous == 0; } }

        public MosaicLineLabel CalculateWithScale(XYZ start, XYZ end, MosaicRebarScale scale)
        {
            start = inverse.OfPoint(start);
            end = inverse.OfPoint(end);
            MosaicLineAnalysis result = null;
            if (chosenMode != null)
            {
                result = AnalyzeInMode(start, end, chosenMode);
            }
            else
            {
                CoordinateMode matchedMode = null;
                foreach (var mode in CoordinateMode.Supported)
                {
                    var candidate = AnalyzeInMode(start, end, mode);
                    if (candidate.CrossedCount == 0) continue;
                    if (matchedMode != null)
                        return new MosaicLineLabel("Масштаб неоднозначен. Начните с короткого отрезка внутри мозаики.");
                    matchedMode = mode;
                    result = candidate;
                }
                chosenMode = matchedMode;
            }

            return MosaicLineLabel.FromAnalysis(result, scale == null ? mosaic.LinePalette : scale.Palette);
        }

        private MosaicLineAnalysis AnalyzeInMode(XYZ start, XYZ end, CoordinateMode mode)
        {
            double scale = mode.FeetPerDxfUnit;
            return MosaicLineAnalysis.Calculate(mosaic,
                new DxfPoint(start.X / scale, start.Y / scale), new DxfPoint(end.X / scale, end.Y / scale));
        }
    }

    internal sealed class MosaicLineMeasurement
    {
        public XYZ Start { get; private set; }
        public XYZ End { get; private set; }
        public MosaicLineLabel Result { get; private set; }
        public bool Pending { get { return Start != null && End == null; } }

        public void Pick(XYZ point, Func<XYZ, XYZ, MosaicLineLabel> calculate)
        {
            if (Pending)
            {
                Result = calculate(Start, point);
                End = point;
                return;
            }
            Start = point;
            End = null;
            Result = null;
        }

        public void Clear() { Start = null; End = null; Result = null; }

        public void RefreshResult(Func<XYZ, XYZ, MosaicLineLabel> calculate)
        {
            if (End != null) Result = calculate(Start, End);
        }
    }

    internal sealed class MosaicLineLabel
    {
        private static readonly CultureInfo LabelCulture = CultureInfo.GetCultureInfo("ru-RU");
        public readonly string Text;
        public readonly int? Rgb;
        public MosaicLineLabel(string text, int? rgb = null) { Text = text; Rgb = rgb; }

        public static MosaicLineLabel FromAnalysis(MosaicLineAnalysis result, MosaicPalette palette)
        {
            if (result == null || result.CrossedCount == 0) return new MosaicLineLabel("Ячеек: 0    Среднее: —");
            string label = "Ячеек: " + result.Count;
            if (result.MissingCount > 0) label += "    Без числа: " + result.MissingCount;
            if (!result.Mean.HasValue) return new MosaicLineLabel(label + "    Среднее: —");

            decimal mean = result.Mean.Value;
            int? rgb = palette.ColorFor(mean);
            string average = mean.ToString("0.##", LabelCulture);
            if (rgb.HasValue && palette.ColorFor(decimal.Parse(average, LabelCulture)) != rgb)
            {
                for (int digits = 3; digits <= 6; digits++)
                {
                    average = mean.ToString("0." + new string('#', digits), LabelCulture);
                    if (palette.ColorFor(decimal.Parse(average, LabelCulture)) == rgb) break;
                }
                if (palette.ColorFor(decimal.Parse(average, LabelCulture)) != rgb)
                    average = mean.ToString("G29", LabelCulture);
            }
            return new MosaicLineLabel(label + "    Среднее: " + average, rgb);
        }
    }
}
