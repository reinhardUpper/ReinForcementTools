using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace FilledRegionBrush.Mosaic
{
    internal sealed class MosaicPalette
    {
        public const string LayerName = "layer_result_palette";
        private static readonly MosaicPalette Empty = new MosaicPalette(new Band[0]);
        private readonly Band[] bands;

        internal MosaicPalette(Band[] bands) { this.bands = bands; }
        public IReadOnlyList<Band> Bands { get { return bands; } }

        public int? ColorFor(decimal value)
        {
            var band = BandFor(value);
            return band == null ? (int?)null : band.Rgb;
        }

        public Band BandFor(decimal value)
        {
            for (int i = 0; i < bands.Length; i++)
            {
                var band = bands[i];
                if (value >= band.From && (value < band.To || (i == bands.Length - 1 && value == band.To)))
                    return band;
            }
            return null;
        }

        internal sealed class Reader
        {
            private readonly List<Mark> marks = new List<Mark>();
            private readonly List<Swatch> swatches = new List<Swatch>();
            private bool hidden;

            public void ReadLayer(Func<int, string> group)
            {
                if (string.Equals(group(2).Trim(), LayerName, StringComparison.OrdinalIgnoreCase))
                    hidden = Integer(group(62)) < 0 || (Integer(group(70)) & 1) != 0;
            }

            public void ReadEntity(string type, Func<int, string> group)
            {
                if (Integer(group(60)) == 1 || Integer(group(62)) < 0) return;
                if (type == "TEXT" || type == "MTEXT")
                {
                    decimal number;
                    if (!DxfText.TryParseDecimal(group(1), out number)) return;
                    DxfPoint position;
                    bool aligned = type == "TEXT" && (Integer(group(72)) != 0 || Integer(group(73)) != 0);
                    if ((aligned && TryPoint(group, 11, out position)) || TryPoint(group, 10, out position))
                        marks.Add(new Mark(number, position));
                }
                else if (type == "SOLID" || type == "TRACE" || type == "3DFACE")
                {
                    int rgb = Integer(group(420), -1);
                    if (rgb < 0 || rgb > 0xffffff) return;
                    var vertices = new List<DxfPoint>(4);
                    for (int code = 10; code <= 13; code++)
                    {
                        DxfPoint vertex;
                        if (TryPoint(group, code, out vertex)) vertices.Add(vertex);
                    }
                    if (vertices.Count >= 3) swatches.Add(new Swatch(rgb, vertices));
                }
            }

            public MosaicPalette Build(bool includeHiddenLayer = false)
            {
                if ((hidden && !includeHiddenLayer) || marks.Count < 2 || swatches.Count == 0) return Empty;
                var ordered = marks.OrderBy(mark => mark.Value).ToArray();
                var origin = ordered[0].Position;
                var end = ordered[ordered.Length - 1].Position;
                double dx = end.X - origin.X, dy = end.Y - origin.Y;
                double length = Math.Sqrt(dx * dx + dy * dy);
                if (length <= 1e-8) return Empty;
                double axisX = dx / length, axisY = dy / length;
                Func<DxfPoint, double> along = p => (p.X - origin.X) * axisX + (p.Y - origin.Y) * axisY;
                Func<DxfPoint, double> across = p => (p.Y - origin.Y) * axisX - (p.X - origin.X) * axisY;
                var positions = ordered.Select(mark => along(mark.Position)).ToArray();
                var ranges = new Band[positions.Length - 1];

                // Match each color strip by its projected edges. The order of DXF entities and the scale rotation can vary.
                var projected = swatches.Select(swatch => new
                {
                    swatch.Rgb,
                    Start = swatch.Vertices.Min(along),
                    End = swatch.Vertices.Max(along),
                    Offset = swatch.Vertices.Average(across)
                }).ToArray();
                for (int i = 0; i < ranges.Length; i++)
                {
                    double from = positions[i], to = positions[i + 1];
                    double width = to - from;
                    if (ordered[i].Value == ordered[i + 1].Value || width <= 1e-8) return Empty;
                    double edgeTolerance = width * 0.12;
                    var colors = projected.Where(strip => Math.Abs(strip.Start - from) <= edgeTolerance &&
                        Math.Abs(strip.End - to) <= edgeTolerance && Math.Abs(strip.Offset) <= width)
                        .Select(strip => strip.Rgb).Distinct().ToArray();
                    if (colors.Length != 1) return Empty;
                    ranges[i] = new Band(i + 1, ordered[i].Value, ordered[i + 1].Value, colors[0]);
                }
                return new MosaicPalette(ranges);
            }

            private static int Integer(string text, int fallback = 0)
            {
                int value;
                return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value) ? value : fallback;
            }

            private static bool TryPoint(Func<int, string> group, int xCode, out DxfPoint point)
            {
                double x, y;
                point = null;
                if (!double.TryParse(group(xCode), NumberStyles.Float, CultureInfo.InvariantCulture, out x) ||
                    !double.TryParse(group(xCode + 10), NumberStyles.Float, CultureInfo.InvariantCulture, out y) ||
                    double.IsNaN(x) || double.IsNaN(y) || double.IsInfinity(x) || double.IsInfinity(y)) return false;
                point = new DxfPoint(x, y);
                return true;
            }

            private sealed class Mark
            {
                public readonly decimal Value;
                public readonly DxfPoint Position;
                public Mark(decimal value, DxfPoint position) { Value = value; Position = position; }
            }

            private sealed class Swatch
            {
                public readonly int Rgb;
                public readonly List<DxfPoint> Vertices;
                public Swatch(int rgb, List<DxfPoint> vertices) { Rgb = rgb; Vertices = vertices; }
            }
        }

        internal sealed class Band
        {
            public readonly int Number;
            public readonly decimal From, To;
            public readonly int Rgb;
            public Band(int number, decimal from, decimal to, int rgb) { Number = number; From = from; To = to; Rgb = rgb; }
        }
    }
}
