using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Windows.Media.Imaging;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Events;
using FilledRegionBrush.Mosaic;

namespace FilledRegionBrush
{
    public class BrushApplication : IExternalApplication
    {
        private EventHandler<IdlingEventArgs> reconcileMosaicButton;

        public Result OnStartup(UIControlledApplication application)
        {
            const string tabName = "Инструменты армирования";
            const string panelName = "Армирование плиты";

            try { application.CreateRibbonTab(tabName); }
            catch (Autodesk.Revit.Exceptions.ArgumentException) { /* Вкладка уже создана другим плагином. */ }

            RibbonPanel panel = application.GetRibbonPanels(tabName)
                .FirstOrDefault(item => item.Name == panelName)
                ?? application.CreateRibbonPanel(tabName, panelName);

            var data = new PushButtonData(
                "FilledRegionGridBrush",
                "Кисть\nштриховки",
                Assembly.GetExecutingAssembly().Location,
                typeof(FilledRegionGridBrushCommand).FullName)
            {
                ToolTip = "Рисовать штриховку ячейками с настраиваемым шагом",
                LongDescription = "Создаёт новую штриховку или позволяет выбрать и исправить существующую."
            };
            var button = panel.AddItem(data) as PushButton;
            if (button == null) return Result.Failed;
            button.Image = LoadIcon("FilledRegionBrush.Resources.Brush16.png");
            button.LargeImage = LoadIcon("FilledRegionBrush.Resources.Brush32.png");

            panel.AddItem(new PushButtonData(
                "FilledRegionBrush.Mosaic.Average",
                "Среднее\nпо линии",
                Assembly.GetExecutingAssembly().Location,
                typeof(AverageMosaicCommand).FullName)
            {
                ToolTip = "Показать число пересечённых ячеек и среднюю интенсивность армирования",
                Image = LoadIcon("FilledRegionBrush.Resources.Average16.png"),
                LargeImage = LoadIcon("FilledRegionBrush.Resources.Average32.png")
            });

            var areas = new PushButtonData("FilledRegionBrush.SlabAreas", "Обновить площади\nв семействах",
                Assembly.GetExecutingAssembly().Location, typeof(SlabAreaCommand).FullName)
            {
                ToolTip = "Записать площадь плиты и площади штриховок по направлениям и диаметрам",
                LargeImage = AreaIcon(), Image = AreaIcon()
            };
            panel.AddItem(areas);

            // Older standalone versions may register these buttons before or after this application.
            reconcileMosaicButton = (sender, args) =>
            {
                application.Idling -= reconcileMosaicButton;
                reconcileMosaicButton = null;
                try
                {
                    foreach (var oldPanel in application.GetRibbonPanels("Рисование штриховки").Where(item => item.Name == "Мозаика ЛИРА"))
                    {
                        var items = oldPanel.GetItems();
                        var duplicates = items.Where(item => item.Name == "MosaicValuePicker.Average" || item.Name == "MosaicValuePicker.Pick").ToList();
                        foreach (var item in duplicates) item.Visible = false;
                        if (duplicates.Count != 0 && duplicates.Count == items.Count) oldPanel.Visible = false;
                    }
                }
                catch (Autodesk.Revit.Exceptions.ArgumentException) { /* The older ribbon tab is absent. */ }
            };
            application.Idling += reconcileMosaicButton;
            return Result.Succeeded;
        }

        public Result OnShutdown(UIControlledApplication application)
        {
            if (reconcileMosaicButton != null) application.Idling -= reconcileMosaicButton;
            return Result.Succeeded;
        }

        private static System.Windows.Media.ImageSource AreaIcon()
        {
            var drawing = new System.Windows.Media.DrawingGroup();
            using (var context = drawing.Open())
            {
                var blue = System.Windows.Media.Brushes.SteelBlue;
                context.DrawGeometry(null, new System.Windows.Media.Pen(blue, 2.5),
                    System.Windows.Media.Geometry.Parse("M3,15 A13,13 0 0 1 27,9 M29,17 A13,13 0 0 1 5,23"));
                context.DrawGeometry(blue, null, System.Windows.Media.Geometry.Parse("M21,10 L29,11 L28,3 Z M11,22 L3,21 L4,29 Z"));
                var pen = new System.Windows.Media.Pen(System.Windows.Media.Brushes.DarkOrange, 2);
                context.DrawLine(pen, new System.Windows.Point(6,18), new System.Windows.Point(26,14));
                for (int x = 9; x <= 23; x += 4)
                {
                    double y = 18 - (x - 6) * 0.2;
                    context.DrawLine(pen, new System.Windows.Point(x-1,y-2), new System.Windows.Point(x+1,y+2));
                }
            }
            var icon = new System.Windows.Media.DrawingImage(drawing);
            icon.Freeze();
            return icon;
        }

        private static BitmapImage LoadIcon(string resourceName)
        {
            using (Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(resourceName))
            {
                if (stream == null) throw new InvalidOperationException("Не найдена иконка " + resourceName);
                var image = new BitmapImage();
                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.StreamSource = stream;
                image.EndInit();
                image.Freeze();
                return image;
            }
        }
    }
}
