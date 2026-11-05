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
            ShowWindow(solidWorks, SwRestore); // a maximized window won't move
            SetWindowPos(solidWorks, IntPtr.Zero, work.Left + appWidth, work.Top, width - appWidth, height, NoZOrder | ShowWindowFlag);
            SetForegroundWindow(solidWorks);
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
        private const uint ShowWindowFlag = 0x0040;
        private const int SwRestore = 9;
        private const int SwShowMinNoActive = 7;

        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr hwnd);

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
