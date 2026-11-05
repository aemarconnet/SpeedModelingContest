using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace Smc.App.Station
{
    /// <summary>
    /// Puts the station panel on the left of the monitor's work area and
    /// SolidWorks on the right (DESIGN.md 5.2), in physical pixels.
    /// </summary>
    internal static class WindowDocking
    {
        public static void SideBySide(Window app, IntPtr solidWorks, double appFraction)
        {
            var appHandle = new WindowInteropHelper(app).Handle;
            if (appHandle == IntPtr.Zero) return;
            app.WindowState = WindowState.Normal;

            var info = new MonitorInfo { Size = Marshal.SizeOf(typeof(MonitorInfo)) };
            if (!GetMonitorInfo(MonitorFromWindow(appHandle, MonitorDefaultToNearest), ref info)) return;
            var work = info.Work;
            var width = work.Right - work.Left;
            var height = work.Bottom - work.Top;
            var appWidth = (int)Math.Round(width * Math.Max(0.25, Math.Min(0.6, appFraction)));

            SetWindowPos(appHandle, IntPtr.Zero, work.Left, work.Top, appWidth, height, NoZOrder | ShowWindowFlag);
            if (solidWorks == IntPtr.Zero) return;
            // A maximized window won't move. Restoring a minimized window brings back the state it
            // had before (maximized, if staff left it so), so restore until it is a normal window.
            for (var i = 0; i < 3 && (IsIconic(solidWorks) || IsZoomed(solidWorks)); i++)
                ShowWindow(solidWorks, SwRestore);
            SetWindowPos(solidWorks, IntPtr.Zero, work.Left + appWidth, work.Top, width - appWidth, height, NoZOrder | ShowWindowFlag);
            SetForegroundWindow(solidWorks);
        }

        /// <summary>
        /// Moves a normal (not maximized) window fully onto its monitor's work area, shrinking it
        /// if it is too big. WPF's CenterScreen can leave the title bar above the top of a monitor
        /// whose scaling differs from the main one's, out of reach (found 2026-11-05). Physical pixels.
        /// </summary>
        public static void FitToWorkArea(Window window)
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero || window.WindowState != WindowState.Normal || !GetWindowRect(hwnd, out var r)) return;
            var info = new MonitorInfo { Size = Marshal.SizeOf(typeof(MonitorInfo)) };
            if (!GetMonitorInfo(MonitorFromWindow(hwnd, MonitorDefaultToNearest), ref info)) return;
            var work = info.Work;
            var width = Math.Min(r.Right - r.Left, work.Right - work.Left);
            var height = Math.Min(r.Bottom - r.Top, work.Bottom - work.Top);
            var x = Math.Max(work.Left, Math.Min(r.Left, work.Right - width));
            var y = Math.Max(work.Top, Math.Min(r.Top, work.Bottom - height));
            if (x != r.Left || y != r.Top || width != r.Right - r.Left || height != r.Bottom - r.Top)
                SetWindowPos(hwnd, IntPtr.Zero, x, y, width, height, NoZOrder | NoActivate);
        }

        public static void FillScreen(Window app)
        {
            app.WindowState = WindowState.Normal;
            app.WindowState = WindowState.Maximized;
            app.Activate();
        }

        /// <summary>Minimizes a window without activating another; true if it is now minimized.</summary>
        public static bool Minimize(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return false;
            ShowWindow(hwnd, SwShowMinNoActive);
            return IsIconic(hwnd);
        }

        public static bool IsMinimized(IntPtr hwnd) => hwnd != IntPtr.Zero && IsIconic(hwnd);

        private const uint MonitorDefaultToNearest = 2;
        private const uint NoZOrder = 0x0004;
        private const uint NoActivate = 0x0010;
        private const uint ShowWindowFlag = 0x0040;
        private const int SwRestore = 9;
        private const int SwShowMinNoActive = 7;

        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr hwnd);

        [DllImport("user32.dll")]
        private static extern bool IsZoomed(IntPtr hwnd);

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);

        [StructLayout(LayoutKind.Sequential)]
        private struct Rect
        {
            public int Left, Top, Right, Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MonitorInfo
        {
            public int Size;
            public Rect Monitor;
            public Rect Work;
            public uint Flags;
        }

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

        [DllImport("user32.dll")]
        private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hwnd, int cmd);

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hwnd);
    }
}
