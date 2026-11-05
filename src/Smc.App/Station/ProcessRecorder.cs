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

        /// <summary>Held-frame slot: the sketch being edited, kept until it is exited.</summary>
        public const string SketchSlot = "sketch";

        /// <summary>Held-frame slot: a feature's PropertyManager, kept until the feature appears.</summary>
        public const string SettingsSlot = "settings";

        private readonly string attemptFolder;
        private List<ProcessShot> shots = new List<ProcessShot>();
        private Task pending = Task.CompletedTask;
        private int next = 1;
        private bool warned;
        private readonly Dictionary<string, HeldFrame> held = new Dictionary<string, HeldFrame>(); // UI thread only

        private sealed class HeldFrame
        {
            public HeldFrame(Bitmap image, long clockMs, string key)
            {
                Image = image;
                ClockMs = clockMs;
                Key = key;
            }

            public Bitmap Image { get; }
            public long ClockMs { get; }
            public string Key { get; }
        }

        public ProcessRecorder(string attemptFolder)
        {
            this.attemptFolder = attemptFolder;
            var folder = Path.Combine(attemptFolder, FolderName);
            Directory.CreateDirectory(folder);
            next = Directory.GetFiles(folder).Length + 1; // after a crash: don't overwrite the shots so far
        }

        /// <summary>Hands over the current part's shots (for its record) and starts the next part's list.</summary>
        public List<ProcessShot> TakePart()
        {
            var taken = shots;
            shots = new List<ProcessShot>();
            DropHeld(SketchSlot);
            DropHeld(SettingsSlot);
            return taken;
        }

        /// <summary>
        /// Keeps the newest frame of something still open: a sketch (dimensions showing) or a
        /// feature's PropertyManager (its settings and preview), in memory only, replacing the
        /// frame before. <see cref="CommitHeldAsync"/> saves it once the sketch is exited or the
        /// feature appears; nothing is written otherwise. Screen only: SolidWorks isn't asked to
        /// render while a command is open, so a locked PC gets the shots after the fact.
        /// </summary>
        public Task HoldAsync(IntPtr window, long clockMs, string slot, string key)
        {
            pending = HoldAfterAsync(pending, window, clockMs, slot, key);
            return pending;
        }

        private async Task HoldAfterAsync(Task before, IntPtr window, long clockMs, string slot, string key)
        {
            await before;
            try
            {
                var image = await Task.Run(() => ScreenCapture.Window(window));
                if (image == null) return;
                DropHeld(slot);
                held[slot] = new HeldFrame(image, clockMs, key);
            }
            catch (Exception ex)
            {
                if (!warned) Log.Warn("Holding a process frame: " + ex.Message);
                warned = true;
            }
        }

        /// <summary>The key of the frame held in a slot (the sketch name, the PropertyManager title), or null.</summary>
        public string? HeldKey(string slot) => held.TryGetValue(slot, out var h) ? h.Key : null;

        /// <summary>
        /// Saves the frame held in <paramref name="slot"/> as a shot, at the contest clock it was taken.
        /// False if none is held. <paramref name="label"/> defaults to the frame's key.
        /// </summary>
        public Task<bool> CommitHeldAsync(string slot, string kind, string? label = null)
        {
            var task = CommitAfterAsync(pending, slot, kind, label);
            pending = task;
            return task;
        }

        private async Task<bool> CommitAfterAsync(Task before, string slot, string kind, string? label)
        {
            await before;
            if (!held.TryGetValue(slot, out var frame)) return false;
            held.Remove(slot);
            using (frame.Image)
            {
                if (shots.Count >= MaxShotsPerPart) return false;
                var file = Path.Combine(FolderName, (next++).ToString("0000", CultureInfo.InvariantCulture) + "-" + kind + ".jpg");
                try
                {
                    await Task.Run(() => SaveJpeg(frame.Image, Path.Combine(attemptFolder, file)));
                    shots.Add(new ProcessShot { ClockMs = frame.ClockMs, Kind = kind, Label = label ?? frame.Key, File = file, Source = "screen" });
                    Log.Info(string.Format(CultureInfo.InvariantCulture, "Process shot {0} at {1} ms (screen, held): {2}", file, frame.ClockMs, label ?? frame.Key));
                    return true;
                }
                catch (Exception ex)
                {
                    Log.Warn("Process shot " + file + ": " + ex.Message);
                    return false;
                }
            }
        }

        /// <summary>Forgets the frame held in a slot (the PropertyManager was cancelled, the part ended).</summary>
        public void DropHeld(string slot)
        {
            if (!held.TryGetValue(slot, out var frame)) return;
            held.Remove(slot);
            frame.Image.Dispose();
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
