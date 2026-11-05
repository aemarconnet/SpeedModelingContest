using System;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace Smc.App.Station
{
    /// <summary>
    /// Copies what is on screen inside a window without touching the window: nothing is sent
    /// to it, so SolidWorks and the participant can't tell (DESIGN.md 5.4). Physical pixels
    /// (the app is per-monitor DPI aware).
    /// </summary>
    internal static class ScreenCapture
    {
        /// <summary>The window as it looks now; null if the screen can't be read (locked PC, minimized window).</summary>
        public static Bitmap? Window(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero || IsIconic(hwnd) || !IsWindowVisible(hwnd)) return null;
            // The frame as drawn, without the invisible resize borders GetWindowRect includes.
            if (DwmGetWindowAttribute(hwnd, DwmwaExtendedFrameBounds, out var r, Marshal.SizeOf(typeof(Rect))) != 0 && !GetWindowRect(hwnd, out r))
                return null;
            var width = r.Right - r.Left;
            var height = r.Bottom - r.Top;
            if (width < 64 || height < 64) return null;

            var bmp = new Bitmap(width, height, PixelFormat.Format24bppRgb);
            try
            {
                using (var g = Graphics.FromImage(bmp))
                    g.CopyFromScreen(r.Left, r.Top, 0, 0, new Size(width, height), CopyPixelOperation.SourceCopy);
                if (!IsBlank(bmp)) return bmp;
            }
            catch (Win32Exception)
            {
                // "The handle is invalid": the desktop is locked or on a secure screen.
            }
            bmp.Dispose();
            return null;
        }

        // A locked or switched desktop can also come back as one flat colour.
        private static bool IsBlank(Bitmap bmp)
        {
            var first = bmp.GetPixel(bmp.Width / 2, bmp.Height / 2).ToArgb();
            for (var y = 1; y < 8; y++)
            {
                for (var x = 1; x < 8; x++)
                    if (bmp.GetPixel(bmp.Width * x / 8, bmp.Height * y / 8).ToArgb() != first) return false;
            }
            return true;
        }

        private const int DwmwaExtendedFrameBounds = 9;

        [StructLayout(LayoutKind.Sequential)]
        private struct Rect
        {
            public int Left, Top, Right, Bottom;
        }

        [DllImport("dwmapi.dll")]
        private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out Rect value, int size);

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);

        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr hwnd);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hwnd);
    }
}
