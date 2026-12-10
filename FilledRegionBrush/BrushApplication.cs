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
            const string tabName = "Рисование штриховки";
            const string panelName = "Кисть";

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

            const string mosaicPanelName = "Мозаика ЛИРА";
            var mosaicPanel = application.GetRibbonPanels(tabName)
                .FirstOrDefault(item => item.Name == mosaicPanelName)
                ?? application.CreateRibbonPanel(tabName, mosaicPanelName);
            mosaicPanel.AddItem(new PushButtonData(
                "FilledRegionBrush.Mosaic.Average",
                "Среднее\nпо линии",
                Assembly.GetExecutingAssembly().Location,
                typeof(AverageMosaicCommand).FullName)
            {
                ToolTip = "Показать число пересечённых ячеек и среднюю интенсивность армирования"
            });

            // The standalone mosaic add-in can register its button before or after this application.
            reconcileMosaicButton = (sender, args) =>
            {
                application.Idling -= reconcileMosaicButton;
                reconcileMosaicButton = null;
                foreach (var item in mosaicPanel.GetItems().Where(item => item.Name == "MosaicValuePicker.Average"))
                    item.Visible = false;
            };
            application.Idling += reconcileMosaicButton;
            return Result.Succeeded;
        }

        public Result OnShutdown(UIControlledApplication application)
        {
            if (reconcileMosaicButton != null) application.Idling -= reconcileMosaicButton;
            return Result.Succeeded;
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
