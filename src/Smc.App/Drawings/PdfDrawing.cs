using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Smc.App.Drawings
{
    /// <summary>
    /// A PDF drawing rendered with PDFium on the CPU (DESIGN.md 14). Loaded
    /// from bytes in memory, so a decrypted contest drawing never touches disk.
    /// </summary>
    /// <remarks>
    /// M0 first used Windows.Data.Pdf. Inside a WPF process it left a thread
    /// stuck in the kernel at exit (the process never fully ended and kept
    /// its files locked), most likely in its Direct2D/Direct3D path. PDFium
    /// uses no GPU, so it doesn't depend on the contest PCs' graphics drivers.
    /// </remarks>
    public sealed class PdfDrawing : IDisposable
    {
        private const double PointsToDip = 96.0 / 72.0;
        private const int MaxPixels = 12000;

        private readonly (double Width, double Height)[] pageSizes;
        private IntPtr buffer;   // unmanaged copy of the PDF; PDFium reads it until close
        private IntPtr document;

        private PdfDrawing(IntPtr buffer, IntPtr document, (double, double)[] pageSizes)
        {
            this.buffer = buffer;
            this.document = document;
            this.pageSizes = pageSizes;
        }

        public int PageCount => pageSizes.Length;

        public static Task<PdfDrawing> LoadAsync(byte[] pdf) => Task.Run(() => Load(pdf));

        public static PdfDrawing Load(byte[] pdf)
        {
            if (pdf == null || pdf.Length == 0) throw new ArgumentException("The drawing file is empty.");
            var buffer = Marshal.AllocHGlobal(pdf.Length);
            Marshal.Copy(pdf, 0, buffer, pdf.Length);
            lock (Pdfium.Sync)
            {
                Pdfium.EnsureInitialized();
                var document = Pdfium.FPDF_LoadMemDocument(buffer, pdf.Length, null);
                if (document == IntPtr.Zero)
                {
                    var error = Pdfium.FPDF_GetLastError();
                    Marshal.FreeHGlobal(buffer);
                    throw new InvalidDataException("Couldn't open the drawing: " + Pdfium.ErrorText(error) + ".");
                }

                var count = Pdfium.FPDF_GetPageCount(document);
                var sizes = new (double, double)[Math.Max(0, count)];
                for (var i = 0; i < sizes.Length; i++)
                {
                    if (Pdfium.FPDF_GetPageSizeByIndex(document, i, out var w, out var h) == 0) { w = 612; h = 792; }
                    sizes[i] = (w * PointsToDip, h * PointsToDip);
                }
                return new PdfDrawing(buffer, document, sizes);
            }
        }

        /// <summary>Page size in device-independent pixels (1/96 inch).</summary>
        public (double Width, double Height) PageSize(int pageIndex) => pageSizes[pageIndex];

        /// <summary>Renders one page exactly <paramref name="widthPx"/> pixels wide, on a background thread.</summary>
        public Task<BitmapSource> RenderAsync(int pageIndex, int widthPx) => Task.Run(() => Render(pageIndex, widthPx));

        /// <summary>Renders one page to PNG bytes exactly <paramref name="widthPx"/> pixels wide.</summary>
        public Task<byte[]> RenderPngAsync(int pageIndex, int widthPx) => Task.Run(() =>
        {
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(Render(pageIndex, widthPx)));
            using (var stream = new MemoryStream())
            {
                encoder.Save(stream);
                return stream.ToArray();
            }
        });

        public BitmapSource Render(int pageIndex, int widthPx)
        {
            if (pageIndex < 0 || pageIndex >= pageSizes.Length) throw new ArgumentOutOfRangeException(nameof(pageIndex));
            var (w, h) = pageSizes[pageIndex];
            var width = Math.Max(1, Math.Min(MaxPixels, widthPx));
            var height = Math.Max(1, Math.Min(MaxPixels, (int)Math.Round(width * h / w)));

            lock (Pdfium.Sync)
            {
                if (document == IntPtr.Zero) throw new ObjectDisposedException(nameof(PdfDrawing));
                var page = Pdfium.FPDF_LoadPage(document, pageIndex);
                if (page == IntPtr.Zero) throw new InvalidDataException("Couldn't read sheet " + (pageIndex + 1) + ".");
                var bitmap = Pdfium.FPDFBitmap_Create(width, height, 0);
                if (bitmap == IntPtr.Zero)
                {
                    Pdfium.FPDF_ClosePage(page);
                    throw new OutOfMemoryException("Not enough memory to render the sheet at " + width + " x " + height + ".");
                }
                try
                {
                    Pdfium.FPDFBitmap_FillRect(bitmap, 0, 0, width, height, 0xFFFFFFFF);
                    Pdfium.FPDF_RenderPageBitmap(bitmap, page, 0, 0, width, height, 0, Pdfium.FPDF_ANNOT);
                    var stride = Pdfium.FPDFBitmap_GetStride(bitmap);
                    var image = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr32, null,
                        Pdfium.FPDFBitmap_GetBuffer(bitmap), stride * height, stride);
                    image.Freeze();
                    return image;
                }
                finally
                {
                    Pdfium.FPDFBitmap_Destroy(bitmap);
                    Pdfium.FPDF_ClosePage(page);
                }
            }
        }

        public void Dispose()
        {
            lock (Pdfium.Sync)
            {
                if (document != IntPtr.Zero)
                {
                    Pdfium.FPDF_CloseDocument(document);
                    document = IntPtr.Zero;
                }
                if (buffer != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(buffer);
                    buffer = IntPtr.Zero;
                }
            }
        }
    }
}
