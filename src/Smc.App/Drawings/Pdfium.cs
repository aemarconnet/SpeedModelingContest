using System;
using System.Runtime.InteropServices;

namespace Smc.App.Drawings
{
    /// <summary>
    /// P/Invoke surface for the parts of PDFium's C API the viewer uses
    /// (public/fpdfview.h). pdfium.dll ships in the app folder.
    /// PDFium is not thread-safe: every call must hold <see cref="Sync"/>.
    /// </summary>
    internal static class Pdfium
    {
        private const string Dll = "pdfium.dll";

        public static readonly object Sync = new object();

        private static bool initialized;

        /// <summary>Initializes the library once per process. Call under <see cref="Sync"/>.</summary>
        public static void EnsureInitialized()
        {
            if (initialized) return;
            FPDF_InitLibrary();
            initialized = true;
        }

        // Render flags (fpdfview.h)
        public const int FPDF_ANNOT = 0x01;

        // Error codes from FPDF_GetLastError
        public static string ErrorText(uint code)
        {
            switch (code)
            {
                case 0: return "no error";
                case 2: return "file not found or could not be opened";
                case 3: return "not a PDF or corrupted";
                case 4: return "password required or incorrect";
                case 5: return "unsupported security scheme";
                case 6: return "page not found or content error";
                default: return "unknown error " + code;
            }
        }

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern void FPDF_InitLibrary();

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern uint FPDF_GetLastError();

        // The buffer must stay valid until FPDF_CloseDocument.
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
        public static extern IntPtr FPDF_LoadMemDocument(IntPtr dataBuf, int size, string? password);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern void FPDF_CloseDocument(IntPtr document);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern int FPDF_GetPageCount(IntPtr document);

        // Size in points (1/72 inch). Returns non-zero on success.
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern int FPDF_GetPageSizeByIndex(IntPtr document, int pageIndex, out double width, out double height);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr FPDF_LoadPage(IntPtr document, int pageIndex);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern void FPDF_ClosePage(IntPtr page);

        // alpha = 0: 32-bit BGRx.
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr FPDFBitmap_Create(int width, int height, int alpha);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern int FPDFBitmap_FillRect(IntPtr bitmap, int left, int top, int width, int height, uint color);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern void FPDF_RenderPageBitmap(IntPtr bitmap, IntPtr page, int startX, int startY,
            int sizeX, int sizeY, int rotate, int flags);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr FPDFBitmap_GetBuffer(IntPtr bitmap);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern int FPDFBitmap_GetStride(IntPtr bitmap);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern void FPDFBitmap_Destroy(IntPtr bitmap);
    }
}
