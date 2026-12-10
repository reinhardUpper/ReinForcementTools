using System;
using System.Collections.Generic;

namespace FilledRegionBrush.Mosaic
{
    internal sealed class MosaicLineAnalysis
    {
        public int Count { get; private set; }
        public int MissingCount { get; private set; }
        public int CrossedCount { get { return Count + MissingCount; } }
        public decimal? Mean { get; private set; }

        public static MosaicLineAnalysis Calculate(MosaicIndex mosaic, DxfPoint start, DxfPoint end)
        {
            var result = new MosaicLineAnalysis();
            var direction = new DxfPoint(end.X - start.X, end.Y - start.Y);
            double length = Math.Sqrt(direction.X * direction.X + direction.Y * direction.Y);
            const double distanceTolerance = 1e-8;
            if (length <= distanceTolerance) return result;

            double parameterTolerance = distanceTolerance / length;
            double minX = Math.Min(start.X, end.X), maxX = Math.Max(start.X, end.X);
            double minY = Math.Min(start.Y, end.Y), maxY = Math.Max(start.Y, end.Y);
            var cuts = new List<double>(6);
            decimal total = 0;
            foreach (var face in mosaic.Faces)
            {
                if (face.MinX >= maxX || face.MaxX <= minX || face.MinY >= maxY || face.MaxY <= minY)
                    continue;
                if (!CrossesInterior(face, start, direction, length, parameterTolerance, cuts)) continue;

                decimal value;
                if (DxfText.TryParseDecimal(face.Value, out value))
                {
                    result.Count++;
                    total += value;
                }
                else
                {
                    result.MissingCount++;
                }
            }
            if (result.Count > 0) result.Mean = total / result.Count;
            return result;
        }

        private static bool CrossesInterior(Face face, DxfPoint start, DxfPoint direction, double length,
            double parameterTolerance, List<double> cuts)
        {
            // Split the segment at polygon edges. A subsegment counts only if its midpoint is inside.
            cuts.Clear();
            cuts.Add(0);
            cuts.Add(1);
            for (int i = 0; i < face.Vertices.Count; i++)
            {
                var a = face.Vertices[i];
                var b = face.Vertices[(i + 1) % face.Vertices.Count];
                double edgeX = b.X - a.X, edgeY = b.Y - a.Y;
                double determinant = Cross(direction.X, direction.Y, edgeX, edgeY);
                if (Math.Abs(determinant) <= 1e-12 * length * Math.Sqrt(edgeX * edgeX + edgeY * edgeY))
                    continue;

                double offsetX = a.X - start.X, offsetY = a.Y - start.Y;
                double t = Cross(offsetX, offsetY, edgeX, edgeY) / determinant;
                double u = Cross(offsetX, offsetY, direction.X, direction.Y) / determinant;
                if (t > 0 && t < 1 && u >= -1e-10 && u <= 1 + 1e-10) cuts.Add(t);
            }

            cuts.Sort();
            for (int i = 1; i < cuts.Count; i++)
            {
                if (cuts[i] - cuts[i - 1] <= parameterTolerance) continue;
                double midpoint = (cuts[i] + cuts[i - 1]) / 2;
                bool onBoundary;
                if (face.Contains(start.X + midpoint * direction.X, start.Y + midpoint * direction.Y,
                    out onBoundary) && !onBoundary) return true;
            }
            return false;
        }

        private static double Cross(double ax, double ay, double bx, double by)
        {
            return ax * by - ay * bx;
        }
    }
}
