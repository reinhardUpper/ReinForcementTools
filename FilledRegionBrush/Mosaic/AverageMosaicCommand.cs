using System;
using System.Globalization;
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

                var import = MosaicSource.PickImport(uiDoc);
                if (import == null) return Result.Cancelled;
                var mosaic = MosaicSource.OpenOriginalDxf();
                if (mosaic == null) return Result.Cancelled;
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

                var inverse = import.GetTotalTransform().Inverse;
                CoordinateMode chosenMode = null;
                var editor = new MosaicLineEditor(window, view.RightDirection, view.UpDirection,
                    (start, end) => Analyze(mosaic, inverse.OfPoint(start), inverse.OfPoint(end), ref chosenMode));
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

        private static MosaicLineLabel Analyze(MosaicIndex mosaic, XYZ start, XYZ end,
            ref CoordinateMode chosenMode)
        {
            MosaicLineAnalysis result = null;
            if (chosenMode != null)
            {
                result = AnalyzeInMode(mosaic, start, end, chosenMode);
            }
            else
            {
                CoordinateMode matchedMode = null;
                foreach (var mode in CoordinateMode.Supported)
                {
                    var candidate = AnalyzeInMode(mosaic, start, end, mode);
                    if (candidate.CrossedCount == 0) continue;
                    if (matchedMode != null)
                        return new MosaicLineLabel("Масштаб неоднозначен. Начните с короткого отрезка внутри мозаики.");
                    matchedMode = mode;
                    result = candidate;
                }
                chosenMode = matchedMode;
            }

            return MosaicLineLabel.FromAnalysis(result, mosaic.Palette);
        }

        private static MosaicLineAnalysis AnalyzeInMode(MosaicIndex mosaic, XYZ start, XYZ end, CoordinateMode mode)
        {
            double scale = mode.FeetPerDxfUnit;
            return MosaicLineAnalysis.Calculate(mosaic,
                new DxfPoint(start.X / scale, start.Y / scale), new DxfPoint(end.X / scale, end.Y / scale));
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
