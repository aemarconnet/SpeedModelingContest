using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Smc.Core;
using Smc.Core.Attempts;

namespace Smc.App.Station
{
    /// <summary>
    /// The silent process shots of one attempt (DESIGN.md 5.4): JPEGs in the attempt's
    /// process folder, listed per part for the attempt record and the process video.
    /// Nothing is shown or played to the participant, and a failed shot never stops the contest.
    /// </summary>
    internal sealed class ProcessRecorder
    {
        public const string FolderName = "process";
        private const int MaxShotsPerPart = 300; // runaway guard; the video shows them faster, not longer
        private const long JpegQuality = 85;
        private static readonly ImageCodecInfo Jpeg = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);

        private readonly string attemptFolder;
        private List<ProcessShot> shots = new List<ProcessShot>();
        private Task pending = Task.CompletedTask;
        private int next = 1;
        private bool warned;

        public ProcessRecorder(string attemptFolder)
        {
            this.attemptFolder = attemptFolder;
            Directory.CreateDirectory(Path.Combine(attemptFolder, FolderName));
        }

        /// <summary>Hands over the current part's shots (for its record) and starts the next part's list.</summary>
        public List<ProcessShot> TakePart()
        {
            var taken = shots;
            shots = new List<ProcessShot>();
            return taken;
        }

        /// <summary>Completes when no shot is being saved.</summary>
        public Task IdleAsync() => pending;

        /// <summary>
        /// Takes a shot of <paramref name="window"/> now. If the screen can't be read,
        /// <paramref name="viaSolidWorks"/> is asked to render the graphics area to a BMP instead.
        /// </summary>
        public Task CaptureAsync(IntPtr window, long clockMs, string kind, string label, Func<string, Task<bool>> viaSolidWorks)
        {
            pending = CaptureAfterAsync(pending, window, clockMs, kind, label, viaSolidWorks);
            return pending;
        }

        private async Task CaptureAfterAsync(Task before, IntPtr window, long clockMs, string kind, string label, Func<string, Task<bool>> viaSolidWorks)
        {
            await before; // never faults: failures are caught below
            var list = shots;
            if (list.Count >= MaxShotsPerPart) return;
            var file = Path.Combine(FolderName, (next++).ToString("0000", CultureInfo.InvariantCulture) + "-" + kind + ".jpg");
            var path = Path.Combine(attemptFolder, file);
            try
            {
                var source = await Task.Run(() => SaveScreen(window, path)) ? "screen" : "";
                if (source.Length == 0)
                {
                    var bmp = Path.ChangeExtension(path, ".bmp");
                    if (await viaSolidWorks(bmp))
                    {
                        await Task.Run(() => BmpToJpeg(bmp, path));
                        source = "view";
                    }
                }
                if (source.Length == 0)
                {
                    if (!warned) Log.Warn("Process shot " + file + ": neither the screen nor SolidWorks gave an image");
                    warned = true;
                    return;
                }
                list.Add(new ProcessShot { ClockMs = clockMs, Kind = kind, Label = label, File = file, Source = source });
                Log.Info(string.Format(CultureInfo.InvariantCulture, "Process shot {0} at {1} ms ({2}): {3}", file, clockMs, source, label));
            }
            catch (Exception ex)
            {
                Log.Warn("Process shot " + file + ": " + ex.Message);
            }
        }

        private static bool SaveScreen(IntPtr window, string path)
        {
            using (var image = ScreenCapture.Window(window))
            {
                if (image == null) return false;
                SaveJpeg(image, path);
                return true;
            }
        }

        private static void BmpToJpeg(string bmp, string path)
        {
            using (var image = new Bitmap(bmp)) SaveJpeg(image, path);
            File.Delete(bmp);
        }

        private static void SaveJpeg(Image image, string path)
        {
            using (var parameters = new EncoderParameters(1))
            {
                parameters.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, JpegQuality);
                image.Save(path, Jpeg, parameters);
            }
        }
    }
}
