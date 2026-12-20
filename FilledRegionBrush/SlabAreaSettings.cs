using System;
using System.Drawing;
using System.Windows.Forms;
using FilledRegionBrush.Mosaic;

namespace FilledRegionBrush
{
    internal sealed class SlabAreaSettings : Form
    {
        public readonly NumericUpDown TopDiameter, BottomDiameter, TopPitch, BottomPitch, Staple;
        public readonly NumericUpDown TopCover, BottomCover, SideCover, ChairCount;
        readonly Label scaleLabel;

        public SlabAreaSettings(double thickness, decimal concrete)
        {
            Text = "Фон плиты · " + thickness.ToString("0.#") + " мм · B" + concrete;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.CenterParent;
            MaximizeBox = MinimizeBox = false;
            ClientSize = new Size(410, 408);
            var browse = new Button { Text = "Шкала ЛИРА…", Bounds = new Rectangle(268,10,127,27) };
            scaleLabel = LabelAt("Ручной ввод", 16);
            Controls.Add(browse);
            TopDiameter = Field("Верх · диаметр, мм", 50, 10, 1, 40);
            TopPitch = Field("Верх · шаг, мм", 82, 250, 1, 10000);
            BottomDiameter = Field("Низ · диаметр, мм", 114, 10, 1, 40);
            BottomPitch = Field("Низ · шаг, мм", 146, 250, 1, 10000);
            Staple = Field("Диаметр скобы, мм", 178, 10, 1, 40);
            Action updateStaple = () => {
                Staple.Value = Math.Max(TopDiameter.Value, BottomDiameter.Value);
                ((Label)Staple.Tag).Visible = Staple.Visible = TopDiameter.Value != BottomDiameter.Value;
            };
            TopDiameter.ValueChanged += (s,e) => updateStaple();
            BottomDiameter.ValueChanged += (s,e) => updateStaple();
            updateStaple();
            decimal cover = thickness >= 400 ? 40 : 30;
            TopCover = Field("Защитный слой сверху, мм", 210, cover, 0, 300);
            BottomCover = Field("Защитный слой снизу, мм", 242, cover, 0, 300);
            SideCover = Field("Защитный слой с торца, мм", 274, cover, 0, 300);
            ChairCount = Field("Лягушки, шт./м²", 306, 2, 0.01m, 100);
            ChairCount.DecimalPlaces = 2;
            ChairCount.Increment = 0.1m;
            ChairCount.Enabled = thickness < 1000;
            LoadScale(FilledRegionGridBrushCommand.BrushSettings.Load().LoadScale());
            browse.Click += (s,e) => {
                using (var file = new OpenFileDialog { Filter = "Шкала ЛИРА (*.shk)|*.shk" })
                {
                    if (file.ShowDialog(this) != DialogResult.OK) return;
                    try { LoadScale(MosaicRebarScale.Load(file.FileName)); }
                    catch (Exception ex) { MessageBox.Show(this, ex.Message, "Шкала ЛИРА"); }
                }
            };
            var ok = new Button { Text = "Применить", DialogResult = DialogResult.OK, Bounds = new Rectangle(181,362,103,30) };
            var cancel = new Button { Text = "Отмена", DialogResult = DialogResult.Cancel, Bounds = new Rectangle(292,362,103,30) };
            Controls.AddRange(new Control[] { ok, cancel });
            AcceptButton = ok; CancelButton = cancel;
        }

        void LoadScale(MosaicRebarScale scale)
        {
            if (scale == null) return;
            int diameter = scale.WorkingIntervals[0].Diameters[0];
            if (diameter > TopDiameter.Maximum) throw new InvalidOperationException("Диаметр фона выходит за пределы 1–40 мм.");
            TopDiameter.Value = BottomDiameter.Value = diameter;
            TopPitch.Value = BottomPitch.Value = scale.PitchMm;
            scaleLabel.Text = System.IO.Path.GetFileName(scale.FilePath);
        }

        Label LabelAt(string text, int y)
        {
            var label = new Label { Text = text, AutoEllipsis = true, Bounds = new Rectangle(12,y,248,22) };
            Controls.Add(label);
            return label;
        }

        NumericUpDown Field(string text, int y, decimal value, decimal min, decimal max)
        {
            var field = new NumericUpDown { Minimum = min, Maximum = max, Value = value, Tag = LabelAt(text,y+4),
                Bounds = new Rectangle(268,y,127,24) };
            Controls.Add(field);
            return field;
        }
    }
}
