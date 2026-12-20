using System;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Autodesk.Revit.UI;
using Rectangle = System.Drawing.Rectangle;

namespace FilledRegionBrush.Mosaic
{
    // Keep the modal editing session alive while its drawing surface is off screen.
    internal sealed class PlanWindowMonitor : IDisposable
    {
        private readonly Timer timer = new Timer { Interval = 150 };
        private readonly IntPtr owner;
        private readonly UIView plan;
        private readonly Action<bool, Rectangle> update;
        private readonly Action<Exception> failed;
        private bool? visible;
        private Rectangle previous;

        public PlanWindowMonitor(IntPtr owner, UIView plan, Action<bool, Rectangle> update, Action<Exception> failed)
        {
            this.owner = owner;
            this.plan = plan;
            this.update = update;
            this.failed = failed;
            timer.Tick += OnTick;
            timer.Start();
        }

        private void OnTick(object sender, EventArgs args)
        {
            try
            {
                const uint rootOwner = 3;
                IntPtr foreground = GetForegroundWindow();
                bool show = foreground != IntPtr.Zero && IsWindowVisible(owner) && !IsIconic(owner) &&
                    GetAncestor(foreground, rootOwner) == GetAncestor(owner, rootOwner);
                var bounds = Rectangle.Empty;
                if (show)
                {
                    using (var rect = plan.GetWindowRectangle())
                        bounds = Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
                    show = bounds.Width > 0 && bounds.Height > 0;
                }
                if (visible == show && (!show || previous == bounds)) return;
                visible = show;
                previous = bounds;
                update(show, bounds);
            }
            catch (Exception error)
            {
                timer.Stop();
                failed(error);
            }
        }

        public void Dispose() { timer.Dispose(); }

        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr window, uint flags);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);
    }
}
