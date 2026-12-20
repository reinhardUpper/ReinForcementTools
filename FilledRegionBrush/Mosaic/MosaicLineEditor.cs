using System;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Autodesk.Revit.UI;
using D = System.Drawing;
using XYZ = Autodesk.Revit.DB.XYZ;

namespace FilledRegionBrush.Mosaic
{
    internal sealed class MosaicLineEditor : Window
    {
        internal const uint KeepZOrderAndActivation = 0x0004 | 0x0010;
        private readonly UIView plan;
        private readonly XYZ right;
        private readonly XYZ up;
        private readonly Func<XYZ, XYZ, MosaicLineLabel> calculate;
        private readonly LineCanvas canvas = new LineCanvas(true);
        private readonly MosaicLineMeasurement measurement = new MosaicLineMeasurement();
        private ViewFrame frame;
        private bool panning;
        private Point panStart;
        private ViewFrame panFrame;
        private Exception error;

        public MosaicLineEditor(UIView plan, XYZ right, XYZ up, Func<XYZ, XYZ, MosaicLineLabel> calculate)
        {
            this.plan = plan;
            this.right = right;
            this.up = up;
            this.calculate = calculate;
            frame = ReadFrame();

            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            WindowStartupLocation = WindowStartupLocation.Manual;
            ShowInTaskbar = false;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            Cursor = Cursors.Cross;
            Content = canvas;
            PreviewKeyDown += OnKeyDown;
            canvas.MouseDown += OnCanvasDown;
            canvas.MouseUp += OnCanvasUp;
            canvas.MouseMove += OnCanvasMove;
            canvas.MouseLeave += (sender, args) => Redraw(null);
            canvas.MouseWheel += OnCanvasWheel;
            canvas.SizeChanged += (sender, args) => Redraw(null);
        }

        public void ShowOnPlan(IntPtr owner)
        {
            new WindowInteropHelper(this).Owner = owner;
            var bounds = plan.GetWindowRectangle();
            int width = bounds.Right - bounds.Left;
            int height = bounds.Bottom - bounds.Top;
            if (width <= 0 || height <= 0)
                throw new InvalidOperationException("Окно плана имеет нулевой размер.");

            SourceInitialized += (sender, args) =>
            {
                var handle = new WindowInteropHelper(this).Handle;
                // Revit supplies device pixels. Set the native rectangle before WPF lays out the canvas.
                var deviceScale = PresentationSource.FromVisual(this).CompositionTarget.TransformFromDevice;
                Width = width * deviceScale.M11;
                Height = height * deviceScale.M22;
                if (!SetWindowPos(handle, IntPtr.Zero, bounds.Left, bounds.Top, width, height, KeepZOrderAndActivation))
                {
                    error = new InvalidOperationException("Не удалось разместить редактор над планом.");
                    Dispatcher.BeginInvoke(new Action(Close));
                }
            };
            using (var monitor = new PlanWindowMonitor(owner, plan, (show, rect) =>
            {
                if (!IsVisible) return;
                if (!show)
                {
                    panning = false;
                    canvas.ReleaseMouseCapture();
                    Cursor = Cursors.Cross;
                    Opacity = 0;
                    return;
                }
                var handle = new WindowInteropHelper(this).Handle;
                if (!SetWindowPos(handle, IntPtr.Zero, rect.Left, rect.Top, rect.Width, rect.Height, KeepZOrderAndActivation))
                    throw new InvalidOperationException("Не удалось совместить редактор с окном плана.");
                frame = ReadFrame();
                Opacity = 1;
                Redraw(Mouse.GetPosition(canvas));
            }, StopWithError))
                ShowDialog();
            if (error != null) throw new InvalidOperationException(error.Message, error);
        }

        private void OnKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            Close();
        }

        private void OnCanvasDown(object sender, MouseButtonEventArgs e)
        {
            var position = e.GetPosition(canvas);
            if (e.ChangedButton == MouseButton.Middle)
            {
                panning = canvas.CaptureMouse();
                panStart = position;
                panFrame = frame;
                if (panning) Cursor = Cursors.Hand;
                e.Handled = true;
                return;
            }
            if (panning || e.ChangedButton != MouseButton.Left) return;
            e.Handled = true;
            if (measurement.Pending && (position - ToScreen(measurement.Start)).Length < 3) return;
            try { measurement.Pick(AtScreen(position), calculate); }
            catch (Exception exception) { StopWithError(exception); return; }
            Redraw(position);
        }

        private void OnCanvasMove(object sender, MouseEventArgs e)
        {
            var position = e.GetPosition(canvas);
            if (panning && e.MiddleButton == MouseButtonState.Released) EndPan(position);
            Redraw(position);
        }

        private void OnCanvasUp(object sender, MouseButtonEventArgs e)
        {
            if (!panning || e.ChangedButton != MouseButton.Middle) return;
            e.Handled = true;
            EndPan(e.GetPosition(canvas));
        }

        private void EndPan(Point position)
        {
            panning = false;
            canvas.ReleaseMouseCapture();
            Cursor = Cursors.Cross;
            var displacement = position - panStart;
            if (displacement.Length < 2) return;
            double dx = -displacement.X * panFrame.Width / canvas.ActualWidth;
            double dy = displacement.Y * panFrame.Height / canvas.ActualHeight;
            Navigate(panFrame.Left + dx, panFrame.Bottom + dy, panFrame.Width, panFrame.Height, position);
        }

        private void OnCanvasWheel(object sender, MouseWheelEventArgs e)
        {
            if (panning || e.Delta == 0) return;
            e.Handled = true;
            var position = e.GetPosition(canvas);
            double x = position.X / canvas.ActualWidth;
            double y = 1 - position.Y / canvas.ActualHeight;
            double factor = Math.Pow(1.2, -e.Delta / 120.0);
            Navigate(frame.Left + x * frame.Width * (1 - factor),
                frame.Bottom + y * frame.Height * (1 - factor), frame.Width * factor, frame.Height * factor, position);
        }

        private void Navigate(double left, double bottom, double width, double height, Point cursor)
        {
            try
            {
                plan.ZoomAndCenterRectangle(frame.At(left, bottom), frame.At(left + width, bottom + height));
                frame = ReadFrame();
                Redraw(cursor);
            }
            catch (Exception exception) { StopWithError(exception); }
        }

        private void StopWithError(Exception exception)
        {
            error = exception;
            Close();
        }

        private ViewFrame ReadFrame()
        {
            var corners = plan.GetZoomCorners();
            if (corners.Count != 2) throw new InvalidOperationException("Не удалось определить масштаб плана.");
            return new ViewFrame(corners[0], corners[1], right, up);
        }

        private XYZ AtScreen(Point point)
        {
            return frame.At(frame.Left + point.X / canvas.ActualWidth * frame.Width,
                frame.Bottom + (1 - point.Y / canvas.ActualHeight) * frame.Height);
        }

        private Point ToScreen(XYZ point)
        {
            var relative = point - frame.Origin;
            return new Point(
                (relative.DotProduct(right) - frame.Left) / frame.Width * canvas.ActualWidth,
                (1 - (relative.DotProduct(up) - frame.Bottom) / frame.Height) * canvas.ActualHeight);
        }

        private void Redraw(Point? cursor)
        {
            canvas.Start = measurement.Start == null ? (Point?)null : ToScreen(measurement.Start);
            canvas.End = measurement.End == null ? cursor : ToScreen(measurement.End);
            canvas.Result = measurement.Result;
            canvas.InvalidateVisual();
        }

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool SetWindowPos(IntPtr window, IntPtr insertAfter, int x, int y,
            int width, int height, uint flags);

        private sealed class ViewFrame
        {
            public readonly XYZ Origin;
            public readonly double Left, Bottom, Width, Height;
            private readonly XYZ right, up;

            public ViewFrame(XYZ first, XYZ second, XYZ right, XYZ up)
            {
                Origin = first;
                this.right = right;
                this.up = up;
                var diagonal = second - first;
                double horizontal = diagonal.DotProduct(right);
                double vertical = diagonal.DotProduct(up);
                Left = Math.Min(0, horizontal);
                Bottom = Math.Min(0, vertical);
                Width = Math.Abs(horizontal);
                Height = Math.Abs(vertical);
                if (Width <= 1e-9 || Height <= 1e-9)
                    throw new InvalidOperationException("Не удалось определить масштаб плана.");
            }

            public XYZ At(double x, double y)
            {
                return Origin + right.Multiply(x) + up.Multiply(y);
            }
        }

        internal sealed class LineCanvas : FrameworkElement
        {
            private const double SwatchSize = 12;
            private const double SwatchGap = 8;
            private static readonly Brush HitSurface = MakeBrush(1, 255, 255, 255);
            private static readonly Brush Blue = MakeBrush(255, 0, 93, 204);
            private static readonly Brush Ink = MakeBrush(255, 27, 46, 70);
            private static readonly Brush Paper = MakeBrush(250, 255, 255, 255);
            private static readonly Pen Halo = MakePen(Paper, 5);
            private static readonly Pen Line = MakePen(Blue, 2);
            private static readonly Pen SwatchBorder = MakePen(MakeBrush(110, 27, 46, 70), 1);
            private static readonly Typeface LabelFont = new Typeface("Segoe UI Semibold");
            private readonly bool interactive;
            public Point? Start, End;
            public MosaicLineLabel Result;
            public Rect? Obstruction;

            public LineCanvas(bool interactive) { this.interactive = interactive; }

            protected override void OnRender(DrawingContext drawing)
            {
                var bounds = new Rect(RenderSize);
                var clip = new RectangleGeometry(bounds);
                drawing.PushClip(Obstruction.HasValue
                    ? (Geometry)new CombinedGeometry(GeometryCombineMode.Exclude, clip, new RectangleGeometry(Obstruction.Value)) : clip);
                if (interactive) drawing.DrawRectangle(HitSurface, null, bounds);
                if (Start.HasValue)
                {
                    var first = Start.Value;
                    if (End.HasValue)
                    {
                        var second = End.Value;
                        drawing.DrawLine(Halo, first, second);
                        drawing.DrawLine(Line, first, second);
                        drawing.DrawEllipse(Paper, Line, second, 3.5, 3.5);
                        if (Result != null) DrawResult(drawing, first, second);
                    }
                    drawing.DrawEllipse(Blue, Halo, first, 4, 4);
                    drawing.DrawEllipse(Blue, null, first, 4, 4);
                }
                if (interactive)
                {
                    string hint = Start == null ? "Укажите начало отрезка" : Result == null
                        ? "Укажите конец отрезка" : "Щёлкните, чтобы начать новый отрезок";
                    DrawBadge(drawing, MakeLabel(hint + "   ·   Esc — выход", 12), 12, 12);
                }
                drawing.Pop();
            }

            private void DrawResult(DrawingContext drawing, Point first, Point second)
            {
                var text = MakeLabel(Result.Text, 14);
                var labelSize = BadgeSize(text, Result.Rgb.HasValue);
                var middle = first + (second - first) * 0.5;
                var direction = second - first;
                var normal = new Vector(direction.Y, -direction.X);
                if (normal.Y > 0) normal = -normal;
                if (normal.LengthSquared > 1e-6) normal.Normalize();
                double gap = 9 + (Math.Abs(normal.X) * labelSize.Width + Math.Abs(normal.Y) * labelSize.Height) * 0.5;
                var center = middle + normal * gap;
                double x = Math.Max(4, Math.Min(center.X - labelSize.Width * 0.5, ActualWidth - labelSize.Width - 4));
                double y = Math.Max(4, Math.Min(center.Y - labelSize.Height * 0.5, ActualHeight - labelSize.Height - 4));
                if (Obstruction.HasValue && Obstruction.Value.IntersectsWith(new Rect(new Point(x, y), labelSize)))
                {
                    Rect blocked = Obstruction.Value;
                    if (blocked.Right + labelSize.Width + 8 <= ActualWidth) x = blocked.Right + 4;
                    else if (blocked.Bottom + labelSize.Height + 8 <= ActualHeight) y = blocked.Bottom + 4;
                }
                DrawBadge(drawing, text, x, y, Result.Rgb);
            }

            private FormattedText MakeLabel(string text, double size)
            {
                return new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                    LabelFont, size, Ink, VisualTreeHelper.GetDpi(this).PixelsPerDip);
            }

            private static Size BadgeSize(FormattedText text, bool hasSwatch)
            {
                return new Size(text.Width + 20 + (hasSwatch ? SwatchGap + SwatchSize : 0), text.Height + 12);
            }

            private static void DrawBadge(DrawingContext drawing, FormattedText text, double x, double y, int? rgb = null)
            {
                var size = BadgeSize(text, rgb.HasValue);
                drawing.DrawRoundedRectangle(Paper, null, new Rect(new Point(x, y), size), 6, 6);
                drawing.DrawText(text, new Point(x + 10, y + 6));
                if (!rgb.HasValue) return;

                int color = rgb.Value;
                var fill = MakeBrush(255, (byte)((color >> 16) & 255), (byte)((color >> 8) & 255), (byte)(color & 255));
                drawing.DrawRectangle(fill, SwatchBorder, new Rect(x + 10 + text.Width + SwatchGap,
                    y + (size.Height - SwatchSize) / 2, SwatchSize, SwatchSize));
            }

            private static Brush MakeBrush(byte alpha, byte red, byte green, byte blue)
            {
                var brush = new SolidColorBrush(Color.FromArgb(alpha, red, green, blue));
                brush.Freeze();
                return brush;
            }

            private static Pen MakePen(Brush brush, double width)
            {
                var pen = new Pen(brush, width);
                pen.Freeze();
                return pen;
            }
        }
    }

    internal sealed class MosaicLineOverlay : IDisposable
    {
        private const uint ShowWindow = 0x0040;
        private const uint HideWithoutMoving = 0x0080 | 0x0002 | 0x0001;
        private readonly MosaicLineEditor.LineCanvas canvas = new MosaicLineEditor.LineCanvas(false) { IsHitTestVisible = false };
        private readonly HwndSource source;
        private D.Rectangle bounds;
        private bool visible;

        public MosaicLineOverlay(IntPtr owner, D.Rectangle frame)
        {
            var parameters = new HwndSourceParameters("Среднее по линии", frame.Width, frame.Height)
            {
                ParentWindow = owner,
                WindowStyle = unchecked((int)0x80000000), // WS_POPUP
                ExtendedWindowStyle = 0x08000000 | 0x0080 | 0x0020, // NOACTIVATE, TOOLWINDOW, TRANSPARENT
                UsesPerPixelOpacity = true,
                PositionX = frame.Left,
                PositionY = frame.Top
            };
            source = new HwndSource(parameters) { RootVisual = canvas };
        }

        public void Draw(D.Rectangle frame, D.Rectangle sidebar, D.PointF start, D.PointF? end, MosaicLineLabel result)
        {
            if (!visible || frame != bounds)
            {
                if (!MosaicLineEditor.SetWindowPos(source.Handle, IntPtr.Zero, frame.Left, frame.Top, frame.Width, frame.Height,
                    MosaicLineEditor.KeepZOrderAndActivation | ShowWindow))
                    throw new InvalidOperationException("Не удалось показать линию на плане.");
                bounds = frame;
                visible = true;
            }
            var toDip = source.CompositionTarget.TransformFromDevice;
            canvas.Start = toDip.Transform(new Point(start.X, start.Y));
            canvas.End = end.HasValue ? toDip.Transform(new Point(end.Value.X, end.Value.Y)) : (Point?)null;
            canvas.Result = result;
            canvas.Obstruction = new Rect(toDip.Transform(new Point(sidebar.Left, sidebar.Top)),
                toDip.Transform(new Point(sidebar.Right, sidebar.Bottom)));
            canvas.InvalidateVisual();
        }

        public void Hide()
        {
            if (!visible) return;
            MosaicLineEditor.SetWindowPos(source.Handle, IntPtr.Zero, 0, 0, 0, 0,
                MosaicLineEditor.KeepZOrderAndActivation | HideWithoutMoving);
            visible = false;
        }

        public void Dispose() { source.Dispose(); }
    }
}
