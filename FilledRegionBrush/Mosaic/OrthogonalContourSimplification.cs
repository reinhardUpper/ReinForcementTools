using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;

namespace FilledRegionBrush.Mosaic
{
    internal static class OrthogonalContourSimplification
    {
        private const int Step = 4;
        private static readonly Point[] Sides = { new Point(1, 0), new Point(-1, 0), new Point(0, 1), new Point(0, -1) };

        public static HashSet<Point> Simplify(HashSet<Point> source)
        {
            if (source.Count <= 1) return new HashSet<Point>(source);
            var tips = new HashSet<Point>(source.Where(cell => IsIsolatedTip(source, cell)));
            var remaining = new HashSet<Point>(source);
            remaining.ExceptWith(tips);
            var result = new HashSet<Point>(remaining);

            foreach (var start in remaining.ToArray())
            {
                if (!remaining.Remove(start)) continue;
                var component = TakeComponent(remaining, start);
                LevelOutsideEdges(component, result, true);
                LevelOutsideEdges(component, result, false);
            }
            result.ExceptWith(tips);
            return result;
        }

        private static bool IsIsolatedTip(HashSet<Point> cells, Point cell)
        {
            Point? support = null;
            foreach (var side in Sides)
            {
                var neighbor = new Point(cell.X + side.X, cell.Y + side.Y);
                if (!cells.Contains(neighbor)) continue;
                if (support.HasValue) return false;
                support = neighbor;
            }
            if (!support.HasValue) return true;

            // A one-cell protrusion ends against a wider run. A narrow run's endpoint stays in place.
            var p = support.Value;
            int acrossX = p.Y - cell.Y, acrossY = cell.X - p.X;
            return cells.Contains(new Point(2 * p.X - cell.X, 2 * p.Y - cell.Y)) &&
                (cells.Contains(new Point(p.X + acrossX, p.Y + acrossY)) || cells.Contains(new Point(p.X - acrossX, p.Y - acrossY)));
        }

        private static HashSet<Point> TakeComponent(HashSet<Point> remaining, Point start)
        {
            var result = new HashSet<Point> { start };
            var queue = new Queue<Point>();
            queue.Enqueue(start);
            while (queue.Count != 0)
            {
                var p = queue.Dequeue();
                foreach (var side in Sides)
                {
                    var next = new Point(p.X + side.X, p.Y + side.Y);
                    if (!remaining.Remove(next)) continue;
                    result.Add(next);
                    queue.Enqueue(next);
                }
            }
            return result;
        }

        private static void LevelOutsideEdges(HashSet<Point> source, HashSet<Point> result, bool byColumn)
        {
            var lines = source.GroupBy(p => byColumn ? p.X : p.Y).OrderBy(g => g.Key)
                .Select(g => new EdgeSpan(g.Key, g.Min(p => byColumn ? p.Y : p.X), g.Max(p => byColumn ? p.Y : p.X)))
                .ToArray();
            LevelEdge(source, result, lines, byColumn, -1);
            LevelEdge(source, result, lines, byColumn, 1);
        }

        private static void LevelEdge(HashSet<Point> source, HashSet<Point> result, EdgeSpan[] lines, bool byColumn, int direction)
        {
            for (int start = 0; start < lines.Length;)
            {
                int end = start + 1;
                int near = lines[start].End(direction), far = near;
                int block = BlockIndex(lines[start].Index);
                while (end < lines.Length && lines[end].Index == lines[end - 1].Index + 1 && BlockIndex(lines[end].Index) == block)
                {
                    int endpoint = lines[end].End(direction);
                    if (endpoint < far - 1 || endpoint > near + 1) break;
                    int common = Math.Min(near, endpoint) * direction;
                    if (!source.Contains(Address(lines[end].Index, common, byColumn))) break;
                    if (endpoint < near && !Enumerable.Range(start, end - start)
                        .All(i => source.Contains(Address(lines[i].Index, common, byColumn)))) break;
                    near = Math.Min(near, endpoint);
                    far = Math.Max(far, endpoint);
                    end++;
                }

                // Only extend outside edges. Rows and columns crossing a hole retain the internal gap.
                for (int i = start; i < end; i++) result.Add(Address(lines[i].Index, far * direction, byColumn));
                if (result.Count > MosaicFillGrid.MaxBrushCells)
                    throw new InvalidOperationException("В упрощённом контуре больше 250 000 клеток.");
                start = end;
            }
        }

        private static int BlockIndex(int index)
        { return index / Step - (index % Step < 0 ? 1 : 0); }

        private static Point Address(int line, int position, bool byColumn)
        { return byColumn ? new Point(line, position) : new Point(position, line); }

        private struct EdgeSpan
        {
            public readonly int Index;
            readonly int first, last;
            public EdgeSpan(int index, int first, int last) { Index = index; this.first = first; this.last = last; }
            public int End(int direction) { return direction < 0 ? -first : last; }
        }
    }
}
